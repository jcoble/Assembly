using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Assembly.Application.Common.Git;
using Assembly.Application.Features.Chat.AgentCwd;
using Assembly.Domain.Events;
using Assembly.Infrastructure.Chat.AgentCwd;
using Assembly.Infrastructure.Git;
using Assembly.Tests.Support;
using Microsoft.Extensions.Time.Testing;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Features.Chat.AgentCwd;

public sealed class AgentCwdTrackerTests : IAsyncDisposable
{
    // Placed under test bin output (never under /tmp or /var) so DiskAgentCwdProbe's real temp-dir noise filter runs unmodified.
    private readonly string _sandbox;
    private readonly string _repo;
    private readonly string _worktree;
    private readonly string _worktreeB;
    private readonly string _nonGit;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
    private readonly RecordingTopics _topics = new();
    private readonly CountingGit _git = new();
    private readonly DiskAgentCwdProbe _probe;
    private readonly AgentCwdTracker _tracker;

    public AgentCwdTrackerTests()
    {
        _sandbox = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "agent-cwd-tests-" + Guid.NewGuid().ToString("N"))).FullName;
        _repo = Directory.CreateDirectory(Path.Combine(_sandbox, "main-repo")).FullName;
        _worktree = Path.Combine(_sandbox, "wt-feature");
        _worktreeB = Path.Combine(_sandbox, "wt-second");
        _nonGit = Directory.CreateDirectory(Path.Combine(_sandbox, "plain-notes")).FullName;

        GitFolder.Run(_repo, "init", "-b", "main");
        File.WriteAllText(Path.Combine(_repo, "README.md"), "hello\n");
        GitFolder.Commit(_repo);
        GitFolder.Run(_repo, "worktree", "add", "-b", "feat/one", _worktree);
        GitFolder.Run(_repo, "worktree", "add", "-b", "feat/two", _worktreeB);
        Directory.CreateDirectory(Path.Combine(_repo, "submodules", "nested"));

        _probe = new DiskAgentCwdProbe(_git, homeDir: _sandbox);
        _tracker = new AgentCwdTracker(_topics, _probe, _time);
    }

    public async ValueTask DisposeAsync()
    {
        await _tracker.DisposeAsync();
        if (Directory.Exists(_sandbox))
            Directory.Delete(_sandbox, true);
    }

    [Fact]
    public async Task Noise_paths_read_tools_null_terminal_cwd_and_subfolders_emit_nothing_with_zero_git_calls()
    {
        _git.Reset();
        var subDir = Path.Combine(_repo, "submodules", "nested");
        var gitInternal = Path.Combine(_worktree, ".git");
        var claudeDir = Directory.CreateDirectory(Path.Combine(_worktree, ".claude")).FullName;
        var codexDir = Directory.CreateDirectory(Path.Combine(_worktree, ".codex")).FullName;
        var nodeModules = Directory.CreateDirectory(Path.Combine(_worktree, "node_modules", "pkg")).FullName;

        // 1. TerminalChanged with Cwd == null (terminal_output_chunk) must be ignored.
        _tracker.ObserveBatch("s1", _repo, "acp-1", [new TerminalChanged(1, "t1", Data: "hello", Cwd: null, AcpSessionId: "acp-1")]);
        // 2. Read tool in sibling worktree must be ignored.
        _tracker.ObserveBatch("s1", _repo, "acp-1", [Tool("tc-read", "read", new { path = Path.Combine(_worktree, "README.md") }, "acp-1")]);
        // 3. Temp, system, noise, and overlapping subfolder paths must be ignored with 0 git calls.
        foreach (var noise in new[] { "/tmp/build-dir", "/private/tmp/build-dir", "/var/log", subDir, gitInternal, claudeDir, codexDir, nodeModules })
        {
            _tracker.ObserveBatch("s1", _repo, "acp-1", [new TerminalChanged(2, "t2", CwdReplaced: true, Cwd: noise, AcpSessionId: "acp-1")]);
            _time.Advance(TimeSpan.FromMilliseconds(300));
            await FlushAsync();
        }

        Assert.Empty(_topics.Published);
        Assert.Equal(0, _git.Count);

        // 4. Non-git directory outside sessionFolder observes without spawning git (CountingGit == 0).
        _tracker.ObserveBatch("s1", _repo, "acp-1", [new TerminalChanged(3, "t3", CwdReplaced: true, Cwd: _nonGit, AcpSessionId: "acp-1")]);
        _time.Advance(TimeSpan.FromMilliseconds(250));
        await _topics.WaitFor(p => p.Topic == AgentCwdFeature.Topic && p.Key == "s1");
        var nonGitPublish = _topics.Snapshot().Last(p => p.Topic == AgentCwdFeature.Topic && p.Key == "s1");
        var nonGitDto = JsonSerializer.Deserialize(nonGitPublish.Json, AgentCwdJson.Default.AgentCwdChange)!;
        Assert.Equal(_nonGit, nonGitDto.ObservedFolder);
        Assert.Null(nonGitDto.ObservedRepoRoot);
        Assert.False(nonGitDto.SameRepo);
        Assert.False(nonGitDto.IsWorktree);
        Assert.Equal(0, _git.Count);
    }

    [Fact]
    public async Task Parses_shell_cd_subshell_git_C_worktree_add_explicit_cwd_and_mutating_file_tools()
    {
        // 1. Claude-style Bash persistent cd across calls vs subshell isolation.
        _tracker.ObserveBatch("s-bash", _repo, "acp-b", [
            Tool("b1", "execute", new { command = $"cd \"{_worktree}\" && ls" }, "acp-b"),
        ]);
        _time.Advance(TimeSpan.FromMilliseconds(250));
        var first = await WaitChangeAsync("s-bash", c => c.ObservedFolder == _worktree);
        Assert.Equal("feat/one", first.ObservedBranch);
        Assert.True(first.SameRepo);
        Assert.True(first.IsWorktree);

        // Subshell (cd wtB) targets wtB transiently, then relative `cd ..` in next command resolves from persistent _worktree!
        _time.Advance(TimeSpan.FromMilliseconds(2100));
        _tracker.ObserveBatch("s-bash", _repo, "acp-b", [
            Tool("b2", "execute", new { command = $"(cd \"{_worktreeB}\" && git status)" }, "acp-b"),
        ]);
        _time.Advance(TimeSpan.FromMilliseconds(250));
        var sub = await WaitChangeAsync("s-bash", c => c.ObservedFolder == _worktreeB);
        Assert.Equal("feat/two", sub.ObservedBranch);

        // Next call returns to main repo via relative path from persistent _worktree (proving subshell did not persist _worktreeB).
        _time.Advance(TimeSpan.FromMilliseconds(2100));
        _tracker.ObserveBatch("s-bash", _repo, "acp-b", [
            Tool("b3", "execute", new { command = "cd ../main-repo" }, "acp-b"),
        ]);
        _time.Advance(TimeSpan.FromMilliseconds(250));
        var cleared = await WaitChangeAsync("s-bash", c => c.ObservedFolder is null);
        Assert.Null(cleared.ObservedFolder);

        // 2. git -C <dir> and git worktree add <dir>.
        _tracker.ObserveBatch("s-git", _repo, "acp-g", [
            Tool("g1", "execute", new { command = $"git -C \"{_worktree}\" status" }, "acp-g"),
        ]);
        _time.Advance(TimeSpan.FromMilliseconds(250));
        var viaGitC = await WaitChangeAsync("s-git", c => c.ObservedFolder == _worktree);
        Assert.Equal("feat/one", viaGitC.ObservedBranch);

        _time.Advance(TimeSpan.FromMilliseconds(2100));
        var wtThree = Path.Combine(_sandbox, "wt-three");
        GitFolder.Run(_repo, "worktree", "add", "-b", "feat/three", wtThree);
        _tracker.ObserveBatch("s-git", _repo, "acp-g", [
            Tool("g2", "execute", new { command = $"git worktree add -b feat/three \"{wtThree}\" main" }, "acp-g"),
        ]);
        _time.Advance(TimeSpan.FromMilliseconds(250));
        var viaWtAdd = await WaitChangeAsync("s-git", c => c.ObservedFolder == wtThree);
        Assert.Equal("feat/three", viaWtAdd.ObservedBranch);

        // 3. Codex-style exec_command explicit cwd / workdir (per-command, non-persistent).
        _tracker.ObserveBatch("s-codex", _repo, "acp-c", [
            Tool("c1", "execute", new { command = "git status", cwd = _worktree }, "acp-c"),
        ]);
        _time.Advance(TimeSpan.FromMilliseconds(250));
        var viaCwd = await WaitChangeAsync("s-codex", c => c.ObservedFolder == _worktree);
        Assert.Equal("feat/one", viaCwd.ObservedBranch);

        // 4. Mutating edit tool touching a file inside a sibling worktree.
        _tracker.ObserveBatch("s-edit", _repo, "acp-e", [
            Tool("e1", "edit", new { file_path = Path.Combine(_worktreeB, "README.md") }, "acp-e"),
        ]);
        _time.Advance(TimeSpan.FromMilliseconds(250));
        var viaEdit = await WaitChangeAsync("s-edit", c => c.ObservedFolder == _worktreeB);
        Assert.Equal("feat/two", viaEdit.ObservedBranch);
    }

    [Fact]
    public async Task Coalesce_250ms_anti_flap_2000ms_subagent_isolation_and_auto_clear_work_deterministically()
    {
        // Rapid burst within 250ms coalesces into a single probe/publish for the final destination.
        _tracker.ObserveBatch("s1", _repo, "acp-main", [new TerminalChanged(1, "t1", CwdReplaced: true, Cwd: _worktree, AcpSessionId: "acp-main")]);
        _time.Advance(TimeSpan.FromMilliseconds(100));
        _tracker.ObserveBatch("s1", _repo, "acp-main", [new TerminalChanged(2, "t1", CwdReplaced: true, Cwd: _worktreeB, AcpSessionId: "acp-main")]);
        _time.Advance(TimeSpan.FromMilliseconds(200));
        await FlushAsync();
        Assert.Empty(_topics.Published); // Only 200ms since second event -> not fired yet.

        _time.Advance(TimeSpan.FromMilliseconds(60));
        var initial = await WaitChangeAsync("s1", c => c.ObservedFolder == _worktreeB);
        Assert.Equal("feat/two", initial.ObservedBranch);
        Assert.Single(_topics.Published);

        // Subagent event (different AcpSessionId) and another session ("s2") never leak into "s1".
        _tracker.ObserveBatch("s1", _repo, "acp-main", [new TerminalChanged(3, "t-sub", CwdReplaced: true, Cwd: _worktree, AcpSessionId: "acp-subagent")]);
        _tracker.ObserveBatch("s2", _repo, "acp-s2", [new TerminalChanged(4, "t-s2", CwdReplaced: true, Cwd: _worktree, AcpSessionId: "acp-s2")]);
        _time.Advance(TimeSpan.FromMilliseconds(250));
        await WaitChangeAsync("s2", c => c.ObservedFolder == _worktree);
        Assert.Single(_topics.Published, p => p.Key == "s1");

        // Anti-flap: moving to _worktree and back to _worktreeB within 2000ms emits zero extra publishes for s1!
        _tracker.ObserveBatch("s1", _repo, "acp-main", [new TerminalChanged(5, "t1", CwdReplaced: true, Cwd: _worktree, AcpSessionId: "acp-main")]);
        _time.Advance(TimeSpan.FromMilliseconds(500));
        await FlushAsync();
        Assert.Single(_topics.Published, p => p.Key == "s1");
        _tracker.ObserveBatch("s1", _repo, "acp-main", [new TerminalChanged(6, "t1", CwdReplaced: true, Cwd: _worktreeB, AcpSessionId: "acp-main")]);
        _time.Advance(TimeSpan.FromMilliseconds(2500));
        await FlushAsync();
        Assert.Single(_topics.Published, p => p.Key == "s1");

        // Sustained move after cooldown publishes cleanly.
        _tracker.ObserveBatch("s1", _repo, "acp-main", [new TerminalChanged(7, "t1", CwdReplaced: true, Cwd: _worktree, AcpSessionId: "acp-main")]);
        _time.Advance(TimeSpan.FromMilliseconds(250));
        await WaitChangeAsync("s1", c => c.ObservedFolder == _worktree);

        // Auto-clear on CompleteCheckout (OnSessionFolderChanged) and on worktree deletion (OnFolderDeleted).
        _tracker.OnSessionFolderChanged("s1", _worktree);
        var checkoutCleared = await WaitChangeAsync("s1", c => c.ObservedFolder is null && c.SessionFolder == _worktree);
        Assert.Null(checkoutCleared.ObservedFolder);

        _tracker.OnFolderDeleted(_worktree);
        var deletedCleared = await WaitChangeAsync("s2", c => c.ObservedFolder is null);
        Assert.Null(deletedCleared.ObservedFolder);
    }

    [Fact]
    public async Task OnSessionConnected_with_same_acpSessionId_clears_published_drift_and_cancels_pending_probe()
    {
        // 1. Observe drift into _worktree on acp-1.
        _tracker.ObserveBatch("s-resume", _repo, "acp-1", [new TerminalChanged(1, "t1", CwdReplaced: true, Cwd: _worktree, AcpSessionId: "acp-1")]);
        _time.Advance(TimeSpan.FromMilliseconds(250));
        var drifted = await WaitChangeAsync("s-resume", c => c.ObservedFolder == _worktree);
        Assert.Equal(_worktree, drifted.ObservedFolder);

        // Queue a pending probe to _worktreeB right before the idle adapter suspends/reconnects.
        _tracker.ObserveBatch("s-resume", _repo, "acp-1", [new TerminalChanged(2, "t1", CwdReplaced: true, Cwd: _worktreeB, AcpSessionId: "acp-1")]);

        // 2. Resuming the SAME provider session ID on a fresh adapter immediately clears published drift and cancels the pending probe.
        _tracker.OnSessionConnected("s-resume", "acp-1");
        var cleared = await WaitChangeAsync("s-resume", c => c.ObservedFolder is null);
        Assert.Null(cleared.ObservedFolder);
        Assert.Equal(_repo, cleared.SessionFolder);
        Assert.Empty(_tracker.SnapshotAll());

        // Advancing time past coalesce + anti-flap windows emits nothing from the cancelled pre-resume probe.
        var countBeforeAdvance = _topics.Snapshot().Count(p => p.Key == "s-resume");
        _time.Advance(TimeSpan.FromMilliseconds(3000));
        await FlushAsync();
        Assert.Equal(countBeforeAdvance, _topics.Snapshot().Count(p => p.Key == "s-resume"));
    }

    [Fact]
    public async Task Supervised_remote_bridge_forwards_clears_on_disconnect_and_resubscribes_on_reconnect()
    {
        var desktopTopics = new TopicSet();
        var received = Channel.CreateUnbounded<AgentCwdChange>();
        using var localSub = desktopTopics.Subscribe(AgentCwdFeature.Topic, null, _ => { }, (_, json) =>
        {
            if (JsonSerializer.Deserialize(json, AgentCwdJson.Default.AgentCwdChange) is { } dto)
                received.Writer.TryWrite(dto);
        });

        var streams = new Queue<Channel<JsonElement>>();
        var firstStream = Channel.CreateUnbounded<JsonElement>();
        var secondStream = Channel.CreateUnbounded<JsonElement>();
        streams.Enqueue(firstStream);
        streams.Enqueue(secondStream);
        var opens = 0;

        async IAsyncEnumerable<JsonElement> OpenFakeRemote(string machine, [EnumeratorCancellation] CancellationToken ct)
        {
            Interlocked.Increment(ref opens);
            var stream = streams.Dequeue();
            await foreach (var frame in stream.Reader.ReadAllAsync(ct))
                yield return frame;
        }

        await using var bridge = new AgentCwdRemoteBridge(
            desktopTopics,
            _ => ["workbox-test"],
            OpenFakeRemote,
            _time);
        bridge.EnsureSubscribed();

        var remoteEvent = new AgentCwdChange("remote-s1", "local", "/remote/repo", "/remote/wt-1", "feat/remote", "/remote/wt-1", true, true, _time.GetUtcNow());
        firstStream.Writer.TryWrite(JsonDocument.Parse(
            $$"""{"t":"change","item":{{JsonSerializer.Serialize(remoteEvent, AgentCwdJson.Default.AgentCwdChange)}}}""").RootElement.Clone());

        var forwarded = await received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("workbox-test", forwarded.Machine);
        Assert.Equal("/remote/wt-1", forwarded.ObservedFolder);
        Assert.Single(bridge.SnapshotAll());

        // Simulate remote disconnect -> bridge must immediately publish observedFolder: null and clear cache!
        firstStream.Writer.TryComplete();
        var cleared = await received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("remote-s1", cleared.SessionId);
        Assert.Equal("workbox-test", cleared.Machine);
        Assert.Null(cleared.ObservedFolder);
        Assert.Empty(bridge.SnapshotAll());

        // Simulate remote reconnect -> wake via mirror notification and receive fresh state snapshot!
        desktopTopics.Publish("__engine_mirrored", "workbox-test", "{}");
        var reconnectedEvent = remoteEvent with { ObservedFolder = "/remote/wt-2", ObservedBranch = "feat/reconnected", ObservedRepoRoot = "/remote/wt-2" };
        secondStream.Writer.TryWrite(JsonDocument.Parse(
            $$"""{"t":"state","items":[{"key":"remote-s1","item":{{JsonSerializer.Serialize(reconnectedEvent, AgentCwdJson.Default.AgentCwdChange)}}}]}""").RootElement.Clone());

        var reconnected = await received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("workbox-test", reconnected.Machine);
        Assert.Equal("/remote/wt-2", reconnected.ObservedFolder);
        Assert.Equal(2, Volatile.Read(ref opens));
    }

    private static ToolCallChanged Tool(string id, string kind, object input, string acpSessionId, string status = "completed") =>
        new(10, id, Started: true, new ToolCallFields(
            Name: kind,
            Kind: kind,
            Status: status,
            Input: JsonSerializer.SerializeToElement(input),
            AcpSessionId: acpSessionId));

    private async Task<AgentCwdChange> WaitChangeAsync(string sessionId, Func<AgentCwdChange, bool> match)
    {
        bool Matches((string Topic, string? Key, string Json) p) =>
            p.Topic == AgentCwdFeature.Topic && p.Key == sessionId
            && JsonSerializer.Deserialize(p.Json, AgentCwdJson.Default.AgentCwdChange) is { } dto
            && match(dto);
        await _topics.WaitFor(Matches);
        var published = _topics.Snapshot().Last(Matches);
        return JsonSerializer.Deserialize(published.Json, AgentCwdJson.Default.AgentCwdChange)!;
    }

    private static async Task FlushAsync()
    {
        for (var i = 0; i < 6; i++)
            await Task.Yield();
    }

    private sealed class CountingGit : IGit
    {
        private readonly GitCli _inner = new();
        private int _count;
        internal int Count => Volatile.Read(ref _count);
        internal void Reset() => Interlocked.Exchange(ref _count, 0);

        public Task<GitRun> RunAsync(string folder, IReadOnlyList<string> args, string? input, TimeSpan? limit, CancellationToken ct)
        {
            Interlocked.Increment(ref _count);
            return _inner.RunAsync(folder, args, input, limit, ct);
        }

        public IAsyncEnumerable<string> ReadAsync(string folder, IReadOnlyList<string> args, IReadOnlyList<string>? input, CancellationToken ct)
        {
            Interlocked.Increment(ref _count);
            return _inner.ReadAsync(folder, args, input, ct);
        }
    }
}
