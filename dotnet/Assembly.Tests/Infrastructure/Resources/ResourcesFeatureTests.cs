using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Terminals;
using Assembly.Application.Features.Terminal;
using Assembly.Infrastructure.Resources;
using Assembly.Infrastructure.Socket;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Infrastructure.Resources;

/// <summary>
/// Kind 1 (cancellation, path containment, PID ownership &amp; Playwright safety) and
/// Kind 3 (WebSocket round-trip) tests for <see cref="ResourcesFeature"/>.
/// </summary>
public sealed class ResourcesFeatureTests
{
    [Fact]
    public async Task Disk_scan_cancels_mid_walk_on_cancelDiskScan()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-res-cancel-").FullName;
        var scanRoot = Directory.CreateDirectory(Path.Combine(temp, "workspace")).FullName;
        for (var i = 0; i < 6; i++)
            await File.WriteAllTextAsync(Path.Combine(scanRoot, $"file-{i}.txt"), "payload");

        try
        {
            using var dbFile = new TempDatabase();
            using var db = TestDatabase.Open(dbFile.Path);
            var time = new FakeTimeProvider();
            await using var work = new BackgroundWork(time, TextWriter.Null);
            var system = new FakeProcessSystem(ownPid: 500, []);

            ResourcesFeature? feature = null;
            var visited = 0;
            feature = new ResourcesFeature(
                db, terminals: null, sessions: null, work, time,
                appHome: Path.Combine(temp, "app-home"),
                system: system,
                userHome: Path.Combine(temp, "home"),
                onScanStep: _ =>
                {
                    if (Interlocked.Increment(ref visited) == 2)
                        feature!.CancelDiskScanAsync(new(), new(default, "c2", Peer: new OwnerPeer())).GetAwaiter().GetResult();
                });

            using (feature)
            {
                var rootDto = new ResourceDiskRootDto("repo-1", "ws-1", scanRoot, "build-output", "safe-candidate");
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    feature.ReadDiskScanAsync(new([rootDto], 3, 2000), new(default, "c1", Peer: new OwnerPeer())));
                Assert.True(visited < 6, $"Expected scan to cancel mid-walk before visiting all entries, visited={visited}");
            }
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task Reclaim_disk_entry_enforces_path_containment_category_allowlist_and_symlink_safety()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-res-reclaim-").FullName;
        var homeDir = Directory.CreateDirectory(Path.Combine(temp, "home")).FullName;
        var appHome = Directory.CreateDirectory(Path.Combine(temp, "app-home")).FullName;
        var workspace = Directory.CreateDirectory(Path.Combine(temp, "workspace")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(temp, "outside")).FullName;

        var safeNodeModules = Directory.CreateDirectory(Path.Combine(workspace, "node_modules")).FullName;
        await File.WriteAllTextAsync(Path.Combine(safeNodeModules, "pkg.js"), new string('a', 512));
        var fakeTargetNoCargo = Directory.CreateDirectory(Path.Combine(workspace, "target")).FullName;
        var gitDir = Directory.CreateDirectory(Path.Combine(workspace, ".git")).FullName;
        var outsideNodeModules = Directory.CreateDirectory(Path.Combine(outside, "node_modules")).FullName;
        await File.WriteAllTextAsync(Path.Combine(outsideNodeModules, "keep.js"), "keep");
        var symlinkNodeModules = Path.Combine(workspace, "sub", "node_modules");
        Directory.CreateDirectory(Path.Combine(workspace, "sub"));
        Directory.CreateSymbolicLink(symlinkNodeModules, outsideNodeModules);
        var escapeDir = Path.Combine(workspace, "escape_dir");
        Directory.CreateSymbolicLink(escapeDir, outside);
        var escapedNodeModules = Path.Combine(escapeDir, "node_modules");

        try
        {
            using var dbFile = new TempDatabase();
            using var db = TestDatabase.Open(dbFile.Path);
            var time = new FakeTimeProvider();
            await using var work = new BackgroundWork(time, TextWriter.Null);
            using var feature = new ResourcesFeature(
                db, terminals: null, sessions: null, work, time,
                appHome: appHome,
                system: new FakeProcessSystem(500, []),
                userHome: homeDir,
                extraAuthorizedRoots: _ => [workspace]);

            var owner = new CallContext(default, "c1", Peer: new OwnerPeer());

            // Protected category rejected.
            var protErr = await Assert.ThrowsAsync<CallFailed>(() =>
                feature.ReclaimDiskEntryAsync(new(gitDir, "git-directory", 100), owner));
            Assert.Equal("protected_category", protErr.Reason);

            // Outside workspace rejected.
            var outErr = await Assert.ThrowsAsync<CallFailed>(() =>
                feature.ReclaimDiskEntryAsync(new(outsideNodeModules, "node-modules", 100), owner));
            Assert.Equal("path_outside_workspace", outErr.Reason);

            // Leaf symlink rejected.
            var linkErr = await Assert.ThrowsAsync<CallFailed>(() =>
                feature.ReclaimDiskEntryAsync(new(symlinkNodeModules, "node-modules", 100), owner));
            Assert.Equal("symlink_refused", linkErr.Reason);

            // Ancestor symlink escape (workspace/escape_dir -> outside) rejected for both reclaim and disk scan.
            var ancestorErr = await Assert.ThrowsAsync<CallFailed>(() =>
                feature.ReclaimDiskEntryAsync(new(escapedNodeModules, "node-modules", 100), owner));
            Assert.Equal("symlink_refused", ancestorErr.Reason);
            Assert.True(File.Exists(Path.Combine(outsideNodeModules, "keep.js")));

            var scanAncestorErr = await Assert.ThrowsAsync<CallFailed>(() =>
                feature.ReadDiskScanAsync(
                    new([new("r", "w", escapedNodeModules, "dependency-cache", "safe-candidate")], 2, 100),
                    owner));
            Assert.Equal("symlink_refused", scanAncestorErr.Reason);

            // `target` without sibling Cargo.toml rejected.
            var noCargoErr = await Assert.ThrowsAsync<CallFailed>(() =>
                feature.ReclaimDiskEntryAsync(new(fakeTargetNoCargo, "cargo-target", 100), owner));
            Assert.Equal("category_mismatch", noCargoErr.Reason);

            // CleanupWorkspaceDisk refuses arbitrary source folder (workspace/src) even with safe-candidate/build-output.
            var srcDir = Directory.CreateDirectory(Path.Combine(workspace, "src")).FullName;
            await File.WriteAllTextAsync(Path.Combine(srcDir, "index.ts"), "export const ok = true;");
            var srcScan = await feature.ReadDiskScanAsync(
                new([new("repo1", "ws1", srcDir, "build-output", "safe-candidate")], 3, 100),
                owner);
            var srcEntry = Assert.Single(srcScan.Entries);
            var srcErr = await Assert.ThrowsAsync<CallFailed>(() =>
                feature.CleanupWorkspaceDiskAsync(
                    new("repo1", "ws1", workspace, srcDir, "build-output", "safe-candidate", srcEntry.Id, srcEntry.Bytes, 3, 100),
                    owner));
            Assert.Equal("protected_entry", srcErr.Reason);
            Assert.True(File.Exists(Path.Combine(srcDir, "index.ts")));

            // CleanupWorkspaceDisk refuses kind: "worktree" when target is not a linked Git worktree.
            var fakeWtDir = Directory.CreateDirectory(Path.Combine(workspace, "fake-wt")).FullName;
            await File.WriteAllTextAsync(Path.Combine(fakeWtDir, "file.txt"), "data");
            var wtScan = await feature.ReadDiskScanAsync(
                new([new("repo1", "ws1", fakeWtDir, "worktree", "safe-candidate")], 3, 100),
                owner);
            var wtEntry = Assert.Single(wtScan.Entries);
            var wtErr = await Assert.ThrowsAsync<CallFailed>(() =>
                feature.CleanupWorkspaceDiskAsync(
                    new("repo1", "ws1", workspace, fakeWtDir, "worktree", "safe-candidate", wtEntry.Id, wtEntry.Bytes, 3, 100),
                    owner));
            Assert.Equal("protected_entry", wtErr.Reason);
            Assert.True(File.Exists(Path.Combine(fakeWtDir, "file.txt")));

            // Valid contained node_modules succeeds and deletes only that folder.
            var write = await feature.ReclaimDiskEntryAsync(new(safeNodeModules, "node-modules", 512), owner);
            var receipt = db.Writer.Write("test.reclaim", write);
            Assert.Equal("node-modules", receipt.Category);
            Assert.Equal(512, receipt.ReclaimedBytes);
            Assert.False(Directory.Exists(safeNodeModules));
            Assert.True(Directory.Exists(outsideNodeModules));
            Assert.True(Directory.Exists(gitDir));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task Stop_process_tree_and_playwright_kill_enforce_ownership_and_pid_safety()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-res-pid-").FullName;
        var ws = Directory.CreateDirectory(Path.Combine(temp, "ws")).FullName;
        try
        {
            using var dbFile = new TempDatabase();
            using var db = TestDatabase.Open(dbFile.Path);
            var time = new FakeTimeProvider();
            var topics = new TopicSet();
            await using var work = new BackgroundWork(time, TextWriter.Null);
            await using var terminals = new TerminalHost(
                new FakePtyStarter(pid: 2000),
                topics,
                time,
                ("/bin/sh", null));
            var term = await terminals.StartAsync(new StartArgs(Cwd: ws, Owner: null));
            Assert.Equal(2000, term.Pid);

            var system = new FakeProcessSystem(ownPid: 500, [
                new(1, 0, 1, 0.0, 1024, 1024, 100, "01:40", "root", "systemd", "/sbin/init"),
                new(400, 1, 400, 1.0, 4096, 4096, 50, "00:50", "u", "assembly-desktop", "/app/assembly-desktop"),
                new(500, 400, 500, 0.5, 2048, 2048, 45, "00:45", "u", "Assembly.Desktop", "/app/Assembly.Desktop"),
                new(2000, 500, 2000, 0.2, 4096, 4096, 10, "00:10", "u", "sh", "/bin/sh -l"),
                new(2001, 2000, 2000, 0.1, 2048, 2048, 8, "00:08", "u", "sleep", "sleep 60"),
                new(3000, 1, 3000, 2.0, 8192, 8192, 90, "01:30", "u", "chrome", "/usr/bin/google-chrome --profile-directory=Default"),
                new(4000, 1, 4000, 1.5, 8192, 8192, 30, "00:30", "u", "chrome", "/usr/bin/chromium --user-data-dir=/tmp/playwright_chromiumdev_profile-abc")
            ]);

            using var feature = new ResourcesFeature(db, terminals, sessions: null, work, time, Path.Combine(temp, "app"), system);
            var owner = new CallContext(default, "c1", Peer: new OwnerPeer());

            // Refuse system PID, own PID, parent app PID, and external user Chrome.
            await Assert.ThrowsAsync<CallFailed>(() => feature.StopProcessTreeAsync(new(1, null, [1]), owner));
            await Assert.ThrowsAsync<CallFailed>(() => feature.StopProcessTreeAsync(new(500, null, [500]), owner));
            await Assert.ThrowsAsync<CallFailed>(() => feature.StopProcessTreeAsync(new(400, null, [400]), owner));
            var extErr = await Assert.ThrowsAsync<CallFailed>(() => feature.StopProcessTreeAsync(new(3000, null, [3000]), owner));
            Assert.Equal("unowned_root", extErr.Reason);

            // Refuse expectedPids containing a live PID outside the owned terminal tree.
            var outsideErr = await Assert.ThrowsAsync<CallFailed>(() =>
                feature.StopProcessTreeAsync(new(2000, null, [2000, 3000]), owner));
            Assert.Equal("requested_outside_tree", outsideErr.Reason);
            Assert.Empty(system.Signaled);

            // Valid stop signals child (2001) before parent (2000).
            var stopWrite = await feature.StopProcessTreeAsync(new(2000, null, [2000, 2001, 9999]), owner);
            var receipt = db.Writer.Write("test.stop", stopWrite);
            Assert.Equal([2001, 2000], receipt.StoppedPids);
            Assert.Equal([9999], receipt.AlreadyGonePids);
            Assert.Equal([(2001, 15), (2000, 15)], system.Signaled);

            // Playwright: lists ONLY PID 4000 (not user Chrome 3000); PROBE_PGID=-1 returns non-missing error.
            var pwList = await feature.ListPlaywrightSessionsAsync(new(), owner);
            var pwSession = Assert.Single(pwList);
            Assert.Equal(4000, pwSession.Pgid);
            Assert.Equal([4000], pwSession.Pids);

            var probeErr = await Assert.ThrowsAsync<CallFailed>(() => feature.KillPlaywrightSessionAsync(new(-1), owner));
            Assert.Equal("no_playwright_session", probeErr.Reason);
            Assert.DoesNotContain(system.Signaled, s => s.Pid == 3000);

            var pwKillWrite = await feature.KillPlaywrightSessionAsync(new(4000), owner);
            var pwKill = db.Writer.Write("test.pwkill", pwKillWrite);
            Assert.Equal([4000], pwKill.TerminatedPids);
            Assert.Contains((4000, 15), system.Signaled);
            Assert.DoesNotContain(system.Signaled, s => s.Pid == 3000);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task Socket_round_trip_exercises_resource_manager_endpoints_and_refuses_non_owner()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-res-socket-").FullName;
        var ws = Directory.CreateDirectory(Path.Combine(temp, "ws")).FullName;
        await File.WriteAllTextAsync(Path.Combine(ws, "hello.txt"), "hello world");

        try
        {
            using var dbFile = new TempDatabase();
            using var db = TestDatabase.Open(dbFile.Path);
            var time = new FakeTimeProvider();
            await using var work = new BackgroundWork(time, TextWriter.Null);
            var system = new FakeProcessSystem(ownPid: 500, [
                new(500, 1, 500, 1.2, 10_240, 12_288, 15, "00:15", "u", "Assembly.Desktop", "/app/Assembly.Desktop")
            ]);
            using var feature = new ResourcesFeature(db, null, null, work, time, Path.Combine(temp, "app"), system, extraAuthorizedRoots: _ => [ws]);

            // Non-owner peer is refused.
            var forbidden = await Assert.ThrowsAsync<CallFailed>(() =>
                feature.ReadSampleAsync(new(), new(default, "p", Peer: new PhonePeer("p1"))));
            Assert.Equal("forbidden", forbidden.Reason);

            var calls = new SocketDispatcher(db.Writer, new TopicSet(), time, new Assembly.Tests.Infrastructure.Socket.SocketTests.FakeLog());
            feature.Register(calls);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            await using var app = builder.Build();
            app.UseWebSockets();
            var endpoint = new SocketEndpoint("res-tok", calls, "local-machine", time);
            app.Map("/socket", endpoint.HandleAsync);
            app.Lifetime.ApplicationStopping.Register(endpoint.CloseAll);
            await app.StartAsync();
            var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());

            using var socket = await OpenSocketAsync(address, "res-tok");

            var sample = await CallAsync(socket, 1, "resource-manager", "readSample", new { });
            Assert.Equal("result", sample.GetProperty("t").GetString());
            Assert.Equal(1, sample.GetProperty("result").GetProperty("totals").GetProperty("processCount").GetInt32());

            var totals = await CallAsync(socket, 2, "resource-manager", "readTotals", new { });
            Assert.Equal(12_288, totals.GetProperty("result").GetProperty("physicalFootprintBytes").GetInt64());

            var snapshot = await CallAsync(socket, 3, "resource-manager", "readSnapshot", new { });
            Assert.True(snapshot.GetProperty("result").GetProperty("generation").GetInt64() >= 1);

            var scan = await CallAsync(socket, 4, "resource-manager", "readDiskScan", new
            {
                roots = new[]
                {
                    new { repositoryId = "r1", workspaceId = "w1", path = ws, kind = "build-output", protection = "safe-candidate" }
                }
            });
            Assert.Equal("result", scan.GetProperty("t").GetString());
            Assert.Equal(11, scan.GetProperty("result").GetProperty("scannedBytes").GetInt64());

            var setRoot = await CallAsync(socket, 5, "resource-manager", "setActiveSourceRoot", new { root = ws });
            Assert.Equal(ws, setRoot.GetProperty("result").GetProperty("root").GetString());

            var unavailable = await CallAsync(socket, 6, "resource-manager", "restartLanguageServer", new { root = ws });
            Assert.False(unavailable.GetProperty("result").GetProperty("available").GetBoolean());

            var pw = await CallAsync(socket, 7, "resource-manager", "listPlaywrightSessions", new { });
            Assert.Equal(JsonValueKind.Array, pw.GetProperty("result").ValueKind);

            socket.Abort();
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task Read_totals_discovers_newly_spawned_owned_processes_while_existing_pids_remain_alive()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-res-totals-").FullName;
        var ws = Directory.CreateDirectory(Path.Combine(temp, "ws")).FullName;
        try
        {
            using var dbFile = new TempDatabase();
            using var db = TestDatabase.Open(dbFile.Path);
            var time = new FakeTimeProvider();
            var topics = new TopicSet();
            await using var work = new BackgroundWork(time, TextWriter.Null);
            await using var terminals = new TerminalHost(
                new FakePtyStarter(pid: 2100),
                topics,
                time,
                ("/bin/sh", null));

            var processes = new List<LiveProcessInfo>
            {
                new(500, 1, 500, 2.5, RssBytes: 12_000, PhysicalFootprintBytes: 10_000, 100, "01:40", "dev", "Assembly.Desktop", "Assembly.Desktop serve")
            };
            var system = new FakeProcessSystem(ownPid: 500, processes);
            using var feature = new ResourcesFeature(db, terminals, sessions: null, work, time, temp, system: system);
            var owner = new CallContext(default, "c1", Peer: new OwnerPeer());

            var before = await feature.ReadTotalsAsync(new(), owner);
            Assert.Equal(1, before.ProcessCount);
            Assert.Equal(2.5, before.CpuPercent);
            Assert.Equal(10_000, before.PhysicalFootprintBytes);

            // Spawn a new terminal (PID 2100) + child (PID 2101) and a new provider adapter (PID 2200) while PID 500 stays alive.
            await terminals.StartAsync(new StartArgs(Cwd: ws, Owner: null));
            processes.Add(new(2100, 500, 2100, 3.0, RssBytes: 24_000, PhysicalFootprintBytes: 20_000, 10, "00:10", "dev", "bash", "/bin/bash"));
            processes.Add(new(2101, 2100, 2100, 4.5, RssBytes: 35_000, PhysicalFootprintBytes: 30_000, 5, "00:05", "dev", "cargo", "cargo test"));
            processes.Add(new(2200, 500, 2200, 5.0, RssBytes: 45_000, PhysicalFootprintBytes: 40_000, 8, "00:08", "dev", "node", "node acp-adapter.js"));

            var after = await feature.ReadTotalsAsync(new(), owner);
            Assert.Equal(4, after.ProcessCount);
            Assert.Equal(15.0, after.CpuPercent);
            Assert.Equal(100_000, after.PhysicalFootprintBytes);
            Assert.Equal(116_000, after.RssBytes);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private sealed class FakeProcessSystem(int ownPid, IReadOnlyList<LiveProcessInfo> processes) : IResourceProcessSystem
    {
        public int OwnPid => ownPid;
        public List<(int Pid, int Signal)> Signaled { get; } = [];
        public Task<IReadOnlyList<LiveProcessInfo>> SnapshotProcessesAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(processes);
        }
        public Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> ListeningPortsByPidAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<int>>>(new Dictionary<int, IReadOnlyList<int>>());
        public bool IsAlive(int pid) => processes.Any(p => p.Pid == pid);
        public (bool Ok, int Errno, string Error) SendSignal(int pid, int signal)
        {
            Signaled.Add((pid, signal));
            return (true, 0, "");
        }
        public Task<string?> RunGitAsync(string workingDirectory, IReadOnlyList<string> args, CancellationToken ct) =>
            Task.FromResult<string?>(null);
    }

    private sealed class FakePtyStarter(int pid) : IPtyStarter
    {
        public IPty Start(PtyRequest request) => new FakePty(pid);
    }

    private sealed class FakePty(int pid) : IPty
    {
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Pid => pid;
        public Task<int> Exited => _exit.Task;
        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            await _exit.Task.WaitAsync(cancellationToken);
            return 0;
        }
        public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public void Resize(int cols, int rows) { }
        public ValueTask DisposeAsync()
        {
            _exit.TrySetResult(0);
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<ClientWebSocket> OpenSocketAsync(Uri address, string token)
    {
        var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{address.Port}/socket"), default);
        await SendAsync(ws, new { t = "hello", protocol = 1, token });
        var welcome = await ReadAsync(ws);
        Assert.Equal("welcome", welcome.GetProperty("t").GetString());
        return ws;
    }

    private static async Task<JsonElement> CallAsync(ClientWebSocket ws, int id, string feature, string method, object args)
    {
        await SendAsync(ws, new { t = "call", id, feature, method, args });
        return await ReadAsync(ws);
    }

    private static Task SendAsync(ClientWebSocket ws, object payload) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)), WebSocketMessageType.Text, true, default);

    private static async Task<JsonElement> ReadAsync(ClientWebSocket ws)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buffer, default);
            ms.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        using var doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }
}
