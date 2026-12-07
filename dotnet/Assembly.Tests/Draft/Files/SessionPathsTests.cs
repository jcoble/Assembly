using Assembly.Application.Common.Calls;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Infrastructure.Chat;
using Assembly.Infrastructure.Chat.Files;
using Assembly.Infrastructure.Persistence;
using Assembly.Tests.Support;

namespace Assembly.Tests.Draft.Files;

public sealed class SessionPathsTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("session-paths-");

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void RootOf_and_FileOwner_report_checkout_unavailable_for_deleted_materialized_worktree_and_keep_unmaterialized_message()
    {
        using var file = new TempDatabase();
        using var db = AppDatabase.Open(file.Path, TimeProvider.System, new RecordingTopics());
        RowStore.Open(db);
        global::Assembly.Engine.Persistence.EngineSchema.Open(db, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var checkouts = Path.Combine(_root.FullName, "checkouts");
        var sessions = SessionStore.Open(db, TimeProvider.System, checkouts);
        var owners = new FileOwner(sessions, db);

        // 1. Unmaterialized legacy managed checkout still throws "made on its first message".
        var unmaterialized = sessions.Create("claude", "https://github.com/o/r");
        var waitingRootErr = Assert.Throws<CallFailed>(() => SessionPaths.RootOf(sessions, unmaterialized.SessionId));
        Assert.Contains("made on its first message", waitingRootErr.Message);
        Assert.Null(waitingRootErr.Reason);
        var waitingFileErr = Assert.Throws<CallFailed>(() => owners.Resolve(unmaterialized.SessionId, default));
        Assert.Contains("made on its first message", waitingFileErr.Message);

        // 2. Materialized session whose active worktree folder was deleted externally throws checkout_unavailable.
        var deletedWorktree = Directory.CreateDirectory(Path.Combine(_root.FullName, "deleted-wt")).FullName;
        var materialized = sessions.Create("claude", deletedWorktree, workingFolder: deletedWorktree);
        Directory.Delete(deletedWorktree, recursive: true);

        var rootErr = Assert.Throws<CallFailed>(() => SessionPaths.RootOf(sessions, materialized.SessionId));
        Assert.Equal("checkout_unavailable", rootErr.Reason);
        Assert.Contains("missing on disk", rootErr.Message);

        var fileErr = Assert.Throws<CallFailed>(() => owners.Resolve(materialized.SessionId, default));
        Assert.Equal("checkout_unavailable", fileErr.Reason);
        Assert.Contains("missing on disk", fileErr.Message);

        // 3. Engine-projected / worktree sessions (WorkingFolder == null, CheckoutRoot != null) report
        //    "made on its first message" while starting (Ready == false) and checkout_unavailable once Ready == true.
        var projected = new Assembly.Domain.Sessions.SessionInfo(
            "projected-1", "stub", "/tmp/repo", null, null, 0, CheckoutRoot: "/tmp/repo");
        var startingLocation = new Assembly.Application.Common.Engine.SessionLocation("/tmp/repo", ManagedCheckout: false, Ready: false);
        var startingErr = SessionPaths.MissingFolderError(projected, startingLocation, "/tmp/repo");
        Assert.Contains("made on its first message", startingErr.Message);
        Assert.Null(startingErr.Reason);

        var readyLocation = new Assembly.Application.Common.Engine.SessionLocation("/tmp/repo", ManagedCheckout: false, Ready: true);
        var readyErr = SessionPaths.MissingFolderError(projected, readyLocation, "/tmp/repo");
        Assert.Equal("checkout_unavailable", readyErr.Reason);
        Assert.Contains("missing on disk", readyErr.Message);
    }

    // Pins: files#10
    [Theory]
    [InlineData("..")]
    [InlineData("../other")]
    [InlineData("src/../../other")]
    [InlineData("/etc")]
    public void A_path_that_leaves_the_root_is_refused(string relative)
    {
        Assert.Throws<CallFailed>(() => SessionPaths.Resolve(_root.FullName, relative));
    }

    // Pins: files#10
    [Fact]
    public void A_sibling_folder_that_shares_the_root_s_name_as_a_prefix_is_refused()
    {
        var name = Path.GetFileName(_root.FullName);
        Assert.Throws<CallFailed>(() => SessionPaths.Resolve(_root.FullName, $"../{name}-other"));
    }

    // Pins: files#10
    [Fact]
    public void A_path_through_a_link_is_refused_even_when_it_points_inside()
    {
        var outside = Directory.CreateTempSubdirectory("session-paths-outside-");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_root.FullName, "out"), outside.FullName);
            Directory.CreateDirectory(Path.Combine(_root.FullName, "in"));
            Directory.CreateSymbolicLink(Path.Combine(_root.FullName, "loop"), Path.Combine(_root.FullName, "in"));
            Assert.Throws<CallFailed>(() => SessionPaths.Resolve(_root.FullName, "out"));
            Assert.Throws<CallFailed>(() => SessionPaths.Resolve(_root.FullName, "out/x"));
            Assert.Throws<CallFailed>(() => SessionPaths.Resolve(_root.FullName, "loop"));
        }
        finally
        {
            outside.Delete(recursive: true);
        }
    }
}
