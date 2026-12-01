using System.Collections.Concurrent;
using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Infrastructure.Socket;
using Assembly.Infrastructure.Topics;
using Assembly.Infrastructure.Updates;

namespace Assembly.Tests.Infrastructure.Updates;

public sealed class MachineUpdatesScopedStartTests
{
    private sealed class RecordingSource(ConcurrentQueue<string> started) : IUpdateSource
    {
        public Task<UpdateWanted> WantedAsync(CancellationToken ct, bool fresh = false) =>
            Task.FromResult(new UpdateWanted("0.1.0", "0.1.0", new Dictionary<string, string?>(), null, new Dictionary<string, string?>()));

        public bool StartsRemoteUpdates(string machine) => false;

        public Task InstallAsync(string machine, Action<string> progress, CancellationToken ct) => Task.CompletedTask;

        public Task UpdateAsync(IReadOnlyList<MachineBehind> machines, bool automatic, Action<string> progress, CancellationToken ct)
        {
            foreach (var machine in machines) started.Enqueue(machine.Name ?? "local");
            return Task.CompletedTask;
        }
    }

    private static UpdateItem BehindItem(string kind, string name) => new(kind, name, "1.0.0", "2.0.0", UpdateItem.Behind);

    private static async Task Until(Func<bool> done)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!done()) await Task.Delay(5, deadline.Token);
    }

    [Fact]
    public async Task Start_with_machine_updates_only_that_remote_leaving_local_and_other_remotes_idle()
    {
        var status = new MachineStatus(new Topics(), ["box-a", "box-b"]);
        status.Reachable("box-a");
        status.Reachable("box-b");
        status.Updates(null, [BehindItem("adapter", "codex-acp")]);
        status.Updates("box-a", [BehindItem("backend", "backend"), BehindItem("cli", "codex")]);
        status.Updates("box-b", [BehindItem("backend", "backend")]);

        var started = new ConcurrentQueue<string>();
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        var updates = new MachineUpdates(new RecordingSource(started), status,
            new InstalledCalls(new AgentsOnlyLauncher(() => []), TimeProvider.System),
            (_, _) => Task.FromResult<InstalledTools?>(null), null, work, TextWriter.Null);

        Assert.True(updates.Start("box-a"));
        await Until(() => !started.IsEmpty && status.Items.All(item => !item.Updating));

        Assert.Equal(["box-a"], started.ToArray());
    }

    [Fact]
    public async Task Start_with_unknown_machine_refuses_and_StartArgs_allows_empty_or_machine_payload()
    {
        var status = new MachineStatus(new Topics(), ["box-a"]);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        var updates = new MachineUpdates(new RecordingSource(new ConcurrentQueue<string>()), status,
            new InstalledCalls(new AgentsOnlyLauncher(() => []), TimeProvider.System),
            (_, _) => Task.FromResult<InstalledTools?>(null), null, work, TextWriter.Null);

        var refused = Assert.Throws<CallFailed>(() => updates.Start("missing-box"));
        Assert.Equal("unknown_machine", refused.Reason);

        Assert.Null(JsonSerializer.Deserialize("{}", UpdatesJson.Default.StartArgs)!.Machine);
        Assert.Equal("box-a", JsonSerializer.Deserialize("{\"machine\":\"box-a\"}", UpdatesJson.Default.StartArgs)!.Machine);
    }
}
