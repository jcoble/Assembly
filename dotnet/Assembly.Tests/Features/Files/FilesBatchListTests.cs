using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Chat;
using Assembly.Infrastructure.Chat.Files;
using Assembly.Tests.Draft.Files;

namespace Assembly.Tests.Features.Files;

public sealed class FilesBatchListTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("files-batch-list-");

    [Fact]
    public async Task Lists_multiple_directories_in_one_batch_and_deduplicates_inputs()
    {
        Directory.CreateDirectory(Path.Combine(_root.FullName, "src", "nested"));
        await File.WriteAllTextAsync(Path.Combine(_root.FullName, "README.md"), "hi");
        await File.WriteAllTextAsync(Path.Combine(_root.FullName, "src", "a.ts"), "a");
        await File.WriteAllTextAsync(Path.Combine(_root.FullName, "src", "z.ts"), "z");
        await File.WriteAllTextAsync(Path.Combine(_root.FullName, "src", "nested", "leaf.rs"), "leaf");

        var batch = await DirectoryListing.ListBatchAsync(
            _root.FullName,
            ["", "src", "src", "src/nested", ""],
            includeExcluded: false,
            CancellationToken.None,
            descending: true);

        Assert.Equal(3, batch.Directories.Count);
        Assert.Empty(batch.MissingDirs);
        Assert.Empty(batch.RemainingDirs);
        Assert.Contains(batch.Directories[""].Entries, e => e.Path == "src" && e.IsDirectory);
        Assert.Contains(batch.Directories[""].Entries, e => e.Path == "README.md" && !e.IsDirectory);
        Assert.Equal(["src/nested", "src/z.ts", "src/a.ts"], batch.Directories["src"].Entries.Select(e => e.Path).ToArray());
        Assert.Equal(["src/nested/leaf.rs"], batch.Directories["src/nested"].Entries.Select(e => e.Path).ToArray());
    }

    [Fact]
    public async Task Missing_directories_are_reported_without_failing_batch_while_traversal_is_refused()
    {
        Directory.CreateDirectory(Path.Combine(_root.FullName, "present"));
        await File.WriteAllTextAsync(Path.Combine(_root.FullName, "present", "ok.txt"), "ok");

        var batch = await DirectoryListing.ListBatchAsync(
            _root.FullName,
            ["", "deleted-folder", "present", "present/gone"],
            includeExcluded: false,
            CancellationToken.None);

        Assert.True(batch.Directories.ContainsKey(""));
        Assert.True(batch.Directories.ContainsKey("present"));
        Assert.Equal(["deleted-folder", "present/gone"], batch.MissingDirs);
        Assert.Empty(batch.RemainingDirs);

        await Assert.ThrowsAsync<CallFailed>(() => DirectoryListing.ListBatchAsync(
            _root.FullName,
            ["", "../outside"],
            includeExcluded: false,
            CancellationToken.None));
    }

    [Fact]
    public async Task Caps_directory_count_at_MaxBatchDirs_and_returns_overflow_in_RemainingDirs()
    {
        Assert.Equal(64, DirectoryListing.MaxBatchDirs);
        var dirs = new List<string>(70) { "" };
        for (var i = 0; i < 69; i++)
        {
            var name = $"d{i:D2}";
            Directory.CreateDirectory(Path.Combine(_root.FullName, name));
            await File.WriteAllTextAsync(Path.Combine(_root.FullName, name, "f.txt"), "x");
            dirs.Add(name);
        }

        var first = await DirectoryListing.ListBatchAsync(
            _root.FullName,
            dirs,
            includeExcluded: false,
            CancellationToken.None);

        Assert.Equal(DirectoryListing.MaxBatchDirs, first.Directories.Count);
        Assert.Equal(6, first.RemainingDirs.Count);
        Assert.Empty(first.MissingDirs);

        var second = await DirectoryListing.ListBatchAsync(
            _root.FullName,
            first.RemainingDirs,
            includeExcluded: false,
            CancellationToken.None);

        Assert.Equal(6, second.Directories.Count);
        Assert.Empty(second.RemainingDirs);
    }

    [Fact]
    public async Task Enforces_cumulative_byte_budget_and_moves_overflow_to_RemainingDirs()
    {
        Assert.Equal(2 * 1024 * 1024, DirectoryListing.MaxBatchBytes);
        for (var d = 0; d < 4; d++)
        {
            var dir = Directory.CreateDirectory(Path.Combine(_root.FullName, $"bucket-{d}"));
            for (var f = 0; f < 15; f++)
            {
                await File.WriteAllTextAsync(Path.Combine(dir.FullName, $"file-{d}-{f:D2}-padding-name.txt"), "x");
            }
        }

        // First bucket is ~1.6 KB serialized; a 2.5 KB budget fits bucket-0 and pushes buckets 1..3 into RemainingDirs.
        var first = await DirectoryListing.ListBatchAsync(
            _root.FullName,
            ["bucket-0", "bucket-1", "bucket-2", "bucket-3"],
            includeExcluded: false,
            CancellationToken.None,
            descending: false,
            maxDirs: DirectoryListing.MaxBatchDirs,
            maxBytes: 2500);

        Assert.Single(first.Directories);
        Assert.True(first.Directories.ContainsKey("bucket-0"));
        Assert.Equal(["bucket-1", "bucket-2", "bucket-3"], first.RemainingDirs);

        var serializedSize = JsonSerializer.SerializeToUtf8Bytes(first, FilesJson.Default.FileBatchListing).Length;
        Assert.True(serializedSize < 4 * 1024 * 1024);
    }

    [Fact]
    public async Task Honors_cancellation_token_across_batch_enumeration()
    {
        Directory.CreateDirectory(Path.Combine(_root.FullName, "a"));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DirectoryListing.ListBatchAsync(
            _root.FullName,
            ["", "a"],
            includeExcluded: false,
            cts.Token));
    }

    [Fact]
    public async Task Supports_folder_view_over_FilesFeature_and_remote_route_scoping()
    {
        Directory.CreateDirectory(Path.Combine(_root.FullName, "pkg"));
        await File.WriteAllTextAsync(Path.Combine(_root.FullName, "pkg", "index.ts"), "export {};");

        await using var rig = new FilesRig();
        var view = FolderView.Id("proj-1", _root.FullName);
        var result = await rig.CallAsync("listBatch", $$"""{"session":"{{view}}","dirs":["","pkg","gone"]}""");

        Assert.Equal("pkg", result.GetProperty("directories").GetProperty("").GetProperty("entries")[0].GetProperty("path").GetString());
        Assert.Equal("pkg/index.ts", result.GetProperty("directories").GetProperty("pkg").GetProperty("entries")[0].GetProperty("path").GetString());
        Assert.Equal("gone", result.GetProperty("missingDirs")[0].GetString());
        Assert.Equal(0, result.GetProperty("remainingDirs").GetArrayLength());

        var source = new ExpectedSource("remote-engine", 0, null);
        var scoped = FileRemoteRoutes.WithScope(
            new FilesFeature.ListBatchArgs("sess-remote", ["", "pkg"], IncludeExcluded: true, Descending: true),
            "scope-42",
            source);

        Assert.Equal("scope-42", scoped.RelayScope);
        Assert.Equal(source, scoped.ExpectedSource);
        Assert.Equal(["", "pkg"], scoped.Dirs);
        Assert.True(scoped.IncludeExcluded);
        Assert.True(scoped.Descending);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
