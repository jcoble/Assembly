using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.Projects;
using Assembly.Application.Features.Terminal;
using Assembly.Infrastructure.Chat;
using Assembly.Infrastructure.Chat.Worktrees;
using Assembly.Infrastructure.Git;
using Assembly.Tests.Engine;
using Assembly.Tests.Support;

namespace Assembly.Tests.Draft.Worktrees;

public sealed class WorktreeOperationsTests : IAsyncDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("worktree-ops-").FullName;
    private readonly GitCli _git = new();
    private readonly EngineFixture _engine = new();
    private readonly ProjectStore _projects;
    private readonly FakePtyStarter _pty = new();
    private readonly RecordingTopics _topics = new();
    private readonly TerminalHost _terminals;
    private readonly string _repo;

    public WorktreeOperationsTests()
    {
        _projects = new ProjectStore(_engine.Db, _engine.Time);
        _terminals = new TerminalHost(_pty, _topics, _engine.Time, ("/bin/sh", null), owner =>
            FolderView.IsView(owner) ? FolderView.Parse(owner).LocalFolder() : null);
        _repo = Directory.CreateDirectory(Path.Combine(_temp, "harbor")).FullName;
        GitFolder.Run(_repo, "init", "-b", "main");
        File.WriteAllText(Path.Combine(_repo, "README.md"), "baseline\n");
        GitFolder.Commit(_repo);
        GitFolder.Run(_repo, "update-ref", "refs/remotes/origin/main", "HEAD");
    }

    public async ValueTask DisposeAsync()
    {
        await _terminals.DisposeAsync();
        _engine.Dispose();
        if (Directory.Exists(_temp)) Directory.Delete(_temp, true);
    }

    private WorktreeOperations CreateOps(Action<string>? onRemoved = null) =>
        new(_git, _engine.Time, _engine.Db, CloseViewTerminalsAsync, onRemoved);

    private ValueTask CloseViewTerminalsAsync(string folder, CancellationToken ct)
    {
        var resolvedFolder = FolderViews.Resolved(folder);
        return _terminals.CloseMatchingOwnersAsync(info =>
            info.Command is null && FolderView.IsView(info.Owner)
            && FolderViews.Overlap(FolderViews.Resolved(info.Cwd), resolvedFolder, FolderViews.DefaultPathComparison), ct);
    }

    [Fact]
    public async Task Create_validates_branch_symlinks_and_collisions_and_preserves_projects_on_remove()
    {
        var project = _engine.Db.Writer.Write("test.add-project",
            s => _projects.AddOrRestore(s, "local", _repo, "Harbor Custom", null, explicitTitle: true).Project);
        var ops = CreateOps();

        // Invalid branch refused before git.
        await Assert.ThrowsAsync<CallBadArguments>(() => ops.CreateAsync(_repo, "-bad", null, true, null, default));

        // Symlink ancestor refused via HandoffGit.NoLinks.
        var realDir = Directory.CreateDirectory(Path.Combine(_temp, "real-parent")).FullName;
        var linkParent = Path.Combine(_temp, "link-parent");
        Directory.CreateSymbolicLink(linkParent, realDir);
        var linkErr = await Assert.ThrowsAsync<CallFailed>(() =>
            ops.CreateAsync(_repo, "feat/link", null, true, Path.Combine(linkParent, "wt"), default));
        Assert.Equal("invalid_path", linkErr.Reason);

        // Non-empty target directory collision refused.
        var occupied = Directory.CreateDirectory(Path.Combine(_temp, "occupied")).FullName;
        File.WriteAllText(Path.Combine(occupied, "keep.txt"), "data");
        var collisionErr = await Assert.ThrowsAsync<CallFailed>(() =>
            ops.CreateAsync(_repo, "feat/collision", null, true, occupied, default));
        Assert.Equal("worktree_collision", collisionErr.Reason);

        // Clean create with default path succeeds and returns refreshed worktrees + created Worktree.
        var created = await ops.CreateAsync(_repo, "feat/alpha", "main", createBranch: true, explicitPath: null, default);
        Assert.Equal("feat/alpha", created.Worktree.Branch);
        Assert.True(Directory.Exists(created.Worktree.Path));
        Assert.Contains(created.Worktrees, w => w.Path == created.Worktree.Path);

        // Remove cleanly while keeping `projects` row untouched.
        await ops.RemoveAsync(_repo, created.Worktree.Path, force: false, default);
        Assert.False(Directory.Exists(created.Worktree.Path));
        var stored = _projects.Get(project.Id);
        Assert.NotNull(stored);
        Assert.Equal("Harbor Custom", stored!.Title);
        Assert.Equal(_repo, stored.RootPath);

        // Attach existing branch (`createBranch: false`) works too.
        var attachedPath = Path.Combine(_temp, "reattached");
        var attached = await ops.CreateAsync(_repo, "feat/alpha", null, createBranch: false, explicitPath: attachedPath, default);
        Assert.Equal(attachedPath, attached.Worktree.Path);
        Assert.Equal("feat/alpha", attached.Worktree.Branch);
    }

    [Fact]
    public async Task Remove_refuses_active_sessions_closes_view_terminals_and_serializes_writes()
    {
        var writes = new CheckoutWrites();
        string? removedNotified = null;
        var ops = CreateOps(path => removedNotified = path);

        var created = await ops.CreateAsync(_repo, "feat/guarded", null, true, Path.Combine(_temp, "wt-guarded"), default);
        var wtPath = created.Worktree.Path;

        // Open a `view:...` terminal in that worktree AND an unrelated one in the main repo.
        var wtView = FolderView.Id("proj-1", wtPath);
        var mainView = FolderView.Id("proj-1", _repo);
        var wtTerm = await _terminals.StartAsync(new StartArgs(Owner: wtView));
        var mainTerm = await _terminals.StartAsync(new StartArgs(Owner: mainView));
        Assert.Equal(2, _terminals.List().Count);

        // Seed an actively running local session in wtPath -> both careful AND forced removal must be refused!
        _engine.SeedSession("busy-sess", "running");
        _engine.Db.Writer.Write("test.set-folder", s =>
            s.Execute("UPDATE engine_session SET folder=$f, activity_state='running' WHERE id='busy-sess'", new SqlArg("$f", wtPath)));

        var blocked = await Assert.ThrowsAsync<CallFailed>(() => ops.RemoveAsync(_repo, wtPath, force: false, default));
        Assert.Equal("worktree_in_use", blocked.Reason);
        var blockedForce = await Assert.ThrowsAsync<CallFailed>(() => ops.RemoveAsync(_repo, wtPath, force: true, default));
        Assert.Equal("worktree_in_use", blockedForce.Reason);
        Assert.True(Directory.Exists(wtPath));
        Assert.Contains(_terminals.List(), t => t.Id == wtTerm.Id); // Refused removal must NOT close the user's terminal!

        // Checkout pending state also blocks removal.
        _engine.Db.Writer.Write("test.pending-checkout", s =>
            s.Execute("UPDATE engine_session SET state='idle', activity_state='idle', checkout_state='pending' WHERE id='busy-sess'"));
        var blockedPending = await Assert.ThrowsAsync<CallFailed>(() => ops.RemoveAsync(_repo, wtPath, force: false, default));
        Assert.Equal("worktree_in_use", blockedPending.Reason);

        // Once session becomes idle and checkout ready, removal succeeds, closes wtView terminal, preserves mainView terminal, and notifies!
        _engine.Db.Writer.Write("test.idle-checkout", s =>
            s.Execute("UPDATE engine_session SET state='idle', activity_state='idle', checkout_state='ready' WHERE id='busy-sess'"));

        // Verify serialization with CheckoutWrites: a held lock delays removal until released.
        var releaseLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = writes.RunAsync(_repo, async () =>
        {
            enteredLock.TrySetResult();
            await releaseLock.Task;
            return 0;
        });
        await enteredLock.Task;
        var removalTask = writes.RunAsync(_repo, () => ops.RemoveAsync(_repo, wtPath, force: false, default));
        Assert.False(removalTask.IsCompleted);
        releaseLock.TrySetResult();
        await holder;
        await removalTask;

        Assert.False(Directory.Exists(wtPath));
        Assert.Equal(wtPath, removedNotified);
        Assert.DoesNotContain(_terminals.List(), t => t.Id == wtTerm.Id);
        Assert.Contains(_terminals.List(), t => t.Id == mainTerm.Id);
    }
}
