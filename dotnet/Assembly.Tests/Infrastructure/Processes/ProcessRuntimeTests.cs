using Assembly.Infrastructure.Processes;

namespace Assembly.Tests.Infrastructure.Processes;

/// <summary>
/// Kind 1 tests: OS parser edge cases (<c>ss</c>, <c>lsof</c>, <c>/proc</c>), cancellation, and PID safety/ownership
/// refusals in <see cref="UnixProcessRuntime"/> that cannot be safely reached by hand in the app.
/// </summary>
public sealed class ProcessRuntimeTests
{
    [Fact]
    public void Ss_and_lsof_parsers_handle_ipv4_ipv6_multi_pid_quoted_commands_and_proc_metadata()
    {
        const string ssOutput = """
            LISTEN 0      512             127.0.0.1:5173    0.0.0.0:*    users:(("MainThread",pid=4101,fd=21))
            LISTEN 0      128                 [::1]:5001       [::]:*    users:(("dotnet",pid=4102,fd=12))
            LISTEN 0      128    [::ffff:127.0.0.1]:8000       [::]:*    users:(("python3",pid=4103,fd=4),("python3",pid=4104,fd=4))
            LISTEN 0      128                     *:9222          *:*    users:(("my \"app\" (dev)",pid=4105,fd=9))
            LISTEN 0      128             127.0.0.1:5432    0.0.0.0:*
            ESTAB  0      0               127.0.0.1:5173  127.0.0.1:59000 users:(("node",pid=4106,fd=8))
            """;

        var ssListeners = ProcessListenersParser.ParseSsTcpListeners(ssOutput);
        Assert.Equal(
            [
                new ProcessListener(4101, "MainThread", 5173),
                new ProcessListener(4102, "dotnet", 5001),
                new ProcessListener(4103, "python3", 8000),
                new ProcessListener(4104, "python3", 8000),
                new ProcessListener(4105, "my \"app\" (dev)", 9222)
            ],
            ssListeners);

        const string lsofOutput = "p123\ncnode\nn*:5177\nn127.0.0.1:24678->127.0.0.1:51234\np456\ncdotnet\nn[::1]:5001\n";
        var lsofListeners = ProcessListenersParser.ParseLsofTcpListeners(lsofOutput);
        Assert.Equal(
            [
                new ProcessListener(123, "node", 5177),
                new ProcessListener(123, "node", 24678),
                new ProcessListener(456, "dotnet", 5001)
            ],
            lsofListeners);

        var cwds = ProcessListenersParser.ParseLsofCwdByPid("p123\nn/Users/dev/work/App\np456\nn/Users/dev/work/Api\n");
        Assert.Equal("/Users/dev/work/App", cwds[123]);
        Assert.Equal("/Users/dev/work/Api", cwds[456]);

        const string procStatus = "Name:\tpython3\nPPid:\t200\nUid:\t1000\t1000\t1000\t1000\n";
        Assert.Equal(1000u, ProcessListenersParser.ParseProcStatusUid(procStatus));
        Assert.Equal(200, ProcessListenersParser.ParseProcStatusParentPid(procStatus));
        Assert.Equal("python3", ProcessListenersParser.ParseProcCmdlineCommand("/usr/bin/python3\0-m\0http.server\08000\0"u8.ToArray()));

        var projects = new[] { new RuntimeContextProject("assembly", "Assembly", "/home/dev/work/Assembly") };
        var mainMatch = ProcessListenersParser.MatchProjectForCwd("/home/dev/work/Assembly/web", projects);
        Assert.NotNull(mainMatch);
        Assert.Equal("assembly", mainMatch.ProjectId);
        Assert.Equal("main checkout", mainMatch.RootLabel);

        var worktreeMatch = ProcessListenersParser.MatchProjectForCwd("/home/dev/work/worktrees/Assembly/tsk-1733/dotnet", projects);
        Assert.NotNull(worktreeMatch);
        Assert.Equal("assembly", worktreeMatch.ProjectId);
        Assert.Equal("worktree:tsk-1733", worktreeMatch.RootLabel);

        Assert.Null(ProcessListenersParser.MatchProjectForCwd("/tmp/unrelated", projects));
    }

    [Fact]
    public async Task KillProcess_refuses_system_self_ancestor_other_user_reused_command_and_untracked_pids_without_signalling()
    {
        var system = new FakeProcessSystem
        {
            OwnPid = 500,
            CurrentUid = 1000,
            Ancestors = new HashSet<int> { 400, 300, 1 },
            Inspections =
            {
                [400] = new ProcessInspection(1000, 300, "assembly-desktop", "assembly-desktop", "/home/dev/work/Assembly"),
                [300] = new ProcessInspection(1000, 1, "systemd", "systemd", "/home/dev"),
                [600] = new ProcessInspection(0, 1, "sshd", "sshd", "/home/dev/work/Assembly"),
                [700] = new ProcessInspection(1000, 1, "nginx", "nginx", "/home/dev/work/Assembly"),
                [800] = new ProcessInspection(1000, 1, "python3", "python3", "/home/dev/work/Assembly"),
                [900] = new ProcessInspection(1000, 1, "python3", "python3", "/tmp/untracked")
            },
            Listeners =
            [
                new ProcessListener(700, "nginx", 8080),
                new ProcessListener(900, "python3", 8081)
            ]
        };
        var runtime = new UnixProcessRuntime(system, userHome: "/home/dev");
        IReadOnlyList<string> roots() => ["/home/dev/work/Assembly", "/"];
        IReadOnlyList<int> terminals() => [];

        foreach (var pid in new[] { -5, 0, 1, 500, 400, 300, 9999, 600 })
        {
            var refused = await runtime.KillProcessAsync(pid, null, roots, terminals, CancellationToken.None);
            Assert.False(refused.Ok, $"Expected refusal for pid {pid}");
        }

        // Reused PID with mismatched command.
        var reused = await runtime.KillProcessAsync(700, "python3", roots, terminals, CancellationToken.None);
        Assert.False(reused.Ok);
        Assert.Contains("reused", reused.Message, StringComparison.OrdinalIgnoreCase);

        // Owned process that is neither listening nor in any terminal process tree.
        var nonListener = await runtime.KillProcessAsync(800, "python3", roots, terminals, CancellationToken.None);
        Assert.False(nonListener.Ok);
        Assert.Contains("not a tracked", nonListener.Message, StringComparison.OrdinalIgnoreCase);

        // Listening process in an untracked folder (root "/" in authorized list must never widen scope).
        var outsideWorkspace = await runtime.KillProcessAsync(900, "python3", roots, terminals, CancellationToken.None);
        Assert.False(outsideWorkspace.Ok);
        Assert.Contains("not a tracked", outsideWorkspace.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Empty(system.Signaled);
    }

    [Fact]
    public async Task KillProcess_signals_verified_workspace_listener_and_terminal_descendant_and_honours_cancellation()
    {
        var system = new FakeProcessSystem
        {
            OwnPid = 500,
            CurrentUid = 1000,
            Listeners =
            [
                new ProcessListener(1200, "MainThread", 5173),
                new ProcessListener(1200, "MainThread", 24678)
            ],
            Cwds = { [1200] = "/tmp/demo-app" },
            PreferredCommands = { [1200] = "node" },
            Inspections =
            {
                [1200] = new ProcessInspection(1000, 1100, "MainThread", "node", "/tmp/demo-app"),
                [1301] = new ProcessInspection(1000, 1300, "python3", "python3", "/tmp/demo-app")
            },
            DescendantsByRoot = { [1300] = [1301] }
        };
        var runtime = new UnixProcessRuntime(system, userHome: "/home/dev");

        // Discover listening ports across two ports for the same PID.
        var discovered = await runtime.ListRuntimeContextsAsync(
            [new RuntimeContextProject("/tmp/demo-app", "demo-app", "/tmp/demo-app")],
            CancellationToken.None);
        Assert.Equal(2, discovered.Count);
        Assert.All(discovered, item =>
        {
            Assert.Equal(1200, item.Pid);
            Assert.Equal("node", item.Command);
            Assert.Equal("/tmp/demo-app", item.Cwd);
        });
        Assert.Equal([5173, 24678], discovered.Select(item => item.Port).ToArray());

        // Scanning a folder does NOT authorize killing its listener unless that folder is an authorized workspace root.
        var unauthorizedAfterScan = await runtime.KillProcessAsync(1200, "node", () => [], () => [], CancellationToken.None);
        Assert.False(unauthorizedAfterScan.Ok);
        Assert.Empty(system.Signaled);

        // Kill verified listening PID inside an authorized workspace root (matches argv[0] "node" even though comm is "MainThread").
        var killedListener = await runtime.KillProcessAsync(1200, "node", () => ["/tmp/demo-app"], () => [], CancellationToken.None);
        Assert.True(killedListener.Ok);

        // Kill descendant of an active TerminalHost PTY even when not listening on a port.
        var killedChild = await runtime.KillProcessAsync(1301, "python3", () => [], () => [1300], CancellationToken.None);
        Assert.True(killedChild.Ok);
        Assert.Equal([1200, 1301], system.Signaled);

        // Cancellation propagates immediately without running scan.
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runtime.ListRuntimeContextsAsync(
                [new RuntimeContextProject("/tmp/demo-app", "demo-app", "/tmp/demo-app")],
                cancelled.Token));
    }

    private sealed class FakeProcessSystem : IProcessSystem
    {
        public int OwnPid { get; init; } = 100;
        public uint CurrentUid { get; init; } = 1000;
        public IReadOnlyList<ProcessListener> Listeners { get; init; } = [];
        public Dictionary<int, string> Cwds { get; } = [];
        public Dictionary<int, string> PreferredCommands { get; } = [];
        public Dictionary<int, ProcessInspection> Inspections { get; } = [];
        public HashSet<int> Ancestors { get; init; } = [];
        public Dictionary<int, IReadOnlyList<int>> DescendantsByRoot { get; } = [];
        public List<int> Signaled { get; } = [];

        public Task<IReadOnlyList<ProcessListener>> ListListenersAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Listeners);
        }

        public Task<IReadOnlyDictionary<int, string>> ReadCwdsAsync(IReadOnlyList<int> pids, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyDictionary<int, string> map = pids.Where(Cwds.ContainsKey).ToDictionary(pid => pid, pid => Cwds[pid]);
            return Task.FromResult(map);
        }

        public Task<string?> ReadPreferredCommandAsync(int pid, string fallbackCommand, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<string?>(PreferredCommands.TryGetValue(pid, out var preferred) ? preferred : fallbackCommand);
        }

        public Task<ProcessInspection?> InspectProcessAsync(int pid, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Inspections.TryGetValue(pid, out var info) ? info : null);
        }

        public Task<IReadOnlySet<int>> CollectAncestorsAsync(int pid, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlySet<int>>(Ancestors);
        }

        public IReadOnlyList<int> Descendants(int rootPid) =>
            DescendantsByRoot.TryGetValue(rootPid, out var children) ? children : [];

        public bool IsAlive(int pid) => !Signaled.Contains(pid);

        public (bool Ok, int Errno, string Error) SendTerm(int pid)
        {
            Signaled.Add(pid);
            return (true, 0, "");
        }
    }
}
