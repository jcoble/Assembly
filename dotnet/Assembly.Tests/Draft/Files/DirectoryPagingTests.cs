using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Chat.Files;

using Assembly.Tests.Support;

namespace Assembly.Tests.Draft.Files;

public sealed class DirectoryPagingTests
{
    [Fact]
    public async Task Every_sibling_is_reachable_once_in_sorted_bounded_pages()
    {
        using var folder = new GitFolder();
        for (var i = 0; i < 2501; i++) await File.WriteAllTextAsync(Path.Combine(folder.Root, $"file-{i:D4}"), "x");
        using var lease = DirectoryGeneration.Shared.Observe(folder.Root);
        PageCursor? cursor = null;
        var names = new List<string>();
        do
        {
            var page = await DirectoryListing.ListAsync(folder.Root, "", false, CancellationToken.None, cursor: cursor);
            Assert.InRange(page.Entries.Count, 1, 500);
            names.AddRange(page.Entries.Select(entry => entry.Name));
            cursor = page.NextCursor;
        } while (cursor is not null);
        Assert.Equal(2501, names.Count);
        Assert.Equal(names.Count, names.Distinct().Count());
        Assert.Equal(names.Order(StringComparer.Ordinal), names);
    }

    [Fact]
    public async Task A_changed_generation_refuses_the_old_continuation()
    {
        using var folder = new GitFolder();
        for (var i = 0; i < 501; i++) File.WriteAllText(Path.Combine(folder.Root, $"file-{i:D4}"), "x");
        using var lease = DirectoryGeneration.Shared.Observe(folder.Root);
        var first = await DirectoryListing.ListAsync(folder.Root, "", false, CancellationToken.None);
        var changed = lease.ChangedAsync(first.NextCursor!.Generation, CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(folder.Root, "new-file"), "new");
        await changed.WaitAsync(TimeSpan.FromSeconds(10));
        var failed = await Assert.ThrowsAsync<CallFailed>(() => DirectoryListing.ListAsync(folder.Root, "", false,
            CancellationToken.None, cursor: first.NextCursor));
        Assert.Contains("cursor_changed", failed.Message);
    }

    [Fact]
    public async Task Git_internal_maintenance_files_do_not_invalidate_directory_generation()
    {
        Assert.True(DirectoryGeneration.IsGitInternalPath(".git/objects/maintenance.lock"));
        Assert.True(DirectoryGeneration.IsGitInternalPath("sub/.git/index.lock"));
        Assert.True(DirectoryGeneration.IsGitInternalPath(".git", includeGitDirectory: true));
        Assert.False(DirectoryGeneration.IsGitInternalPath(".git", includeGitDirectory: false));
        Assert.False(DirectoryGeneration.IsGitInternalPath(".gitignore", includeGitDirectory: true));
        Assert.False(DirectoryGeneration.IsGitInternalPath("docs/PROGRAM.md", includeGitDirectory: true));

        using var folder = new GitFolder("src/a.txt");
        using var lease = DirectoryGeneration.Shared.Observe(folder.Root);
        var before = lease.Generation;
        var lockFile = Path.Combine(folder.Root, ".git", "objects", "maintenance.lock");
        await File.WriteAllTextAsync(lockFile, "lock");
        File.Delete(lockFile);

        var listing = await DirectoryListing.ListAsync(folder.Root, "", false, CancellationToken.None);
        Assert.Single(listing.Entries, entry => entry.Name == "src");
        Assert.Equal(before, lease.Generation);

        var changed = lease.ChangedAsync(before, CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(folder.Root, "working-file.txt"), "real");
        await changed.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotEqual(before, lease.Generation);
    }
}
