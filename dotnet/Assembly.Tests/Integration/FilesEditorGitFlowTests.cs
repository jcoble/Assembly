using System.Text;
using System.Text.Json;
using Assembly.Desktop.Serve;
using Assembly.Infrastructure.Chat.Files;
using Assembly.Tests.Features.Chat.Sessions;

namespace Assembly.Tests.Integration;

/// <summary>
/// Kind 3 end-to-end flow: <c>files/list</c>, <c>files/listBatch</c>, <c>files/observe</c>/<c>unobserve</c>,
/// <c>files/search</c>/<c>releaseSearch</c>, <c>files/action</c>, <c>files/read</c> +
/// <c>beginSave</c>/<c>saveChunk</c>/<c>commitSave</c> conflict handling, and git status/diff/stage/commit/branch
/// over real <see cref="DesktopBackend"/> sockets.
/// </summary>
public sealed class FilesEditorGitFlowTests
{
    private const string Token = "integration-files-git-token";

    [Fact]
    public async Task Files_list_batch_observe_search_actions_save_conflicts_and_git_lifecycle_round_trip()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-int-files-git-");
        try
        {
            var home = Path.Combine(temp.FullName, "home");
            var repo = Path.Combine(temp.FullName, "repo");
            Directory.CreateDirectory(home);
            await IntegrationSocket.InitGitRepoAsync(repo);
            Directory.CreateDirectory(Path.Combine(repo, "src", "nested"));
            await File.WriteAllTextAsync(Path.Combine(repo, "src", "alpha.ts"), "export const token = 'needle-alpha';\n");
            await File.WriteAllTextAsync(Path.Combine(repo, "src", "nested", "beta.ts"), "export const token = 'needle-beta';\n");
            await IntegrationSocket.RunGitAsync(repo, ["add", "-A"]);
            await IntegrationSocket.RunGitAsync(repo, ["commit", "-m", "add src"]);

            await using var backend = await DesktopBackend.StartAsync(home, Token, port: 0, new FakeLauncher(), TextWriter.Null);
            using var control = await IntegrationSocket.ConnectAsync(backend.Address, "/socket", Token);
            using var bulk = await IntegrationSocket.ConnectAsync(backend.Address, "/socket/bulk", Token);

            var added = await IntegrationSocket.CallAsync(control, 1, "projects", "add", new { machine = "local", path = repo });
            var projectId = added.GetProperty("project").GetProperty("id").GetString()!;
            var created = await IntegrationSocket.CallAsync(control, 2, "sessions", "create", new
            {
                agent = "claude",
                clientId = "files-git-flow-1",
                projectId,
                title = "Files & Git Flow"
            });
            var sessionId = created.GetProperty("sessionId").GetString()!;

            // 1. files/list and files/listBatch (with dedup and missing dir reporting).
            var rootList = await IntegrationSocket.CallAsync(control, 3, "files", "list", new { session = sessionId, dir = "" });
            Assert.Contains(rootList.GetProperty("entries").EnumerateArray(), e => e.GetProperty("path").GetString() == "README.md");

            var batch = await IntegrationSocket.CallAsync(control, 4, "files", "listBatch", new
            {
                session = sessionId,
                dirs = new[] { "", "src", "src", "src/nested", "missing-dir" }
            });
            Assert.Equal(3, batch.GetProperty("directories").EnumerateObject().Count());
            Assert.Contains(batch.GetProperty("directories").GetProperty("src/nested").GetProperty("entries").EnumerateArray(),
                e => e.GetProperty("path").GetString() == "src/nested/beta.ts");
            Assert.Equal("missing-dir", batch.GetProperty("missingDirs")[0].GetString());

            // 2. files/observe + files/unobserve and files/search (name + content) + files/releaseSearch.
            var observed = await IntegrationSocket.CallAsync(control, 5, "files", "observe", new { session = sessionId });
            var lease = observed.GetProperty("lease").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(observed.GetProperty("generation").GetString()));
            Assert.True(DirectoryGeneration.Shared.IsWatching(repo));

            var nameSearch = await IntegrationSocket.CallAsync(control, 6, "files", "search", new
            {
                session = sessionId,
                query = "beta",
                mode = "name",
                pageSize = 10
            });
            Assert.Contains(nameSearch.GetProperty("names").EnumerateArray(), n => n.GetProperty("path").GetString() == "src/nested/beta.ts");

            var contentSearch = await IntegrationSocket.CallAsync(control, 7, "files", "search", new
            {
                session = sessionId,
                query = "needle-",
                mode = "content",
                pageSize = 1
            });
            var searchId = contentSearch.GetProperty("searchId").GetString()!;
            Assert.True(contentSearch.GetProperty("more").GetBoolean());
            var releasedSearch = await IntegrationSocket.CallAsync(control, 8, "files", "releaseSearch", new { searchId });
            Assert.True(releasedSearch.GetProperty("released").GetBoolean());

            var unobserved = await IntegrationSocket.CallAsync(control, 9, "files", "unobserve", new { lease });
            Assert.True(unobserved.GetProperty("released").GetBoolean());

            // 3. files/action mutations (createFolder -> createFile -> rename).
            var mkDir = await IntegrationSocket.CallAsync(control, 10, "files", "action", new
            {
                session = sessionId,
                kind = "createFolder",
                path = "notes"
            });
            Assert.Equal("applied", mkDir.GetProperty("state").GetString());

            var mkFile = await IntegrationSocket.CallAsync(control, 11, "files", "action", new
            {
                session = sessionId,
                kind = "createFile",
                path = "notes/draft.md"
            });
            Assert.Equal("applied", mkFile.GetProperty("state").GetString());

            var renamed = await IntegrationSocket.CallAsync(control, 12, "files", "action", new
            {
                session = sessionId,
                kind = "rename",
                path = "notes/draft.md",
                destination = "notes/final.md"
            });
            Assert.Equal("applied", renamed.GetProperty("state").GetString());
            Assert.True(File.Exists(Path.Combine(repo, "notes", "final.md")));

            // 4. files/read + beginSave/saveChunk/commitSave + stale-revision conflict on /socket/bulk.
            var read = await IntegrationSocket.CallAsync(bulk, 13, "files", "read", new
            {
                session = sessionId,
                path = "README.md",
                offset = 0
            });
            var originalRevision = read.GetProperty("revision").GetString()!;
            Assert.Contains("Integration Repo", read.GetProperty("content").GetString());
            await IntegrationSocket.CallAsync(bulk, 14, "files", "release", new
            {
                session = sessionId,
                path = "README.md",
                revision = originalRevision
            });

            var updatedBytes = Encoding.UTF8.GetBytes("# Integration Repo\nUpdated via socket save.\n");
            var begun = await IntegrationSocket.CallAsync(bulk, 15, "files", "beginSave", new
            {
                session = sessionId,
                path = "README.md",
                expectedRevision = originalRevision,
                size = updatedBytes.Length
            });
            var upload = begun.GetProperty("upload").GetString()!;
            await IntegrationSocket.CallAsync(bulk, 16, "files", "saveChunk", new
            {
                upload,
                offset = 0,
                data = Convert.ToBase64String(updatedBytes)
            });
            var saved = await IntegrationSocket.CallAsync(bulk, 17, "files", "commitSave", new { upload });
            Assert.Equal("saved", saved.GetProperty("state").GetString());
            var newRevision = saved.GetProperty("revision").GetString()!;
            Assert.NotEqual(originalRevision, newRevision);

            // Stale revision save detects conflict without overwriting disk.
            var staleBytes = Encoding.UTF8.GetBytes("# Stale Overwrite\n");
            var staleBegun = await IntegrationSocket.CallAsync(bulk, 18, "files", "beginSave", new
            {
                session = sessionId,
                path = "README.md",
                expectedRevision = originalRevision,
                size = staleBytes.Length
            });
            var staleUpload = staleBegun.GetProperty("upload").GetString()!;
            await IntegrationSocket.CallAsync(bulk, 19, "files", "saveChunk", new
            {
                upload = staleUpload,
                offset = 0,
                data = Convert.ToBase64String(staleBytes)
            });
            var conflict = await IntegrationSocket.CallAsync(bulk, 20, "files", "commitSave", new { upload = staleUpload });
            Assert.Equal("conflict", conflict.GetProperty("state").GetString());
            Assert.Contains("Updated via socket save.", await File.ReadAllTextAsync(Path.Combine(repo, "README.md")));

            // 5. Git status -> diff -> stage -> commit -> branches -> createBranch -> history.
            var status = await IntegrationSocket.CallAsync(control, 21, "git", "status", new { session = sessionId });
            Assert.Equal("main", status.GetProperty("branch").GetString());
            Assert.Contains(status.GetProperty("files").EnumerateArray(), f => f.GetProperty("path").GetString() == "README.md");

            var diff = await IntegrationSocket.CallAsync(control, 22, "git", "diff", new
            {
                session = sessionId,
                path = "README.md",
                originalPath = (string?)null
            });
            Assert.Contains("Updated via socket save.", diff.GetRawText());

            var staged = await IntegrationSocket.CallAsync(control, 23, "git", "stage", new
            {
                session = sessionId,
                paths = new[] { "README.md", "notes/final.md" }
            });
            var headBeforeCommit = staged.GetProperty("status").GetProperty("head").GetString();
            Assert.Equal("main", staged.GetProperty("status").GetProperty("branch").GetString());

            var committed = await IntegrationSocket.CallAsync(control, 24, "git", "commit", new
            {
                session = sessionId,
                message = "socket editor commit",
                amend = false,
                expectedHead = headBeforeCommit
            });
            Assert.Empty(committed.GetProperty("status").GetProperty("files").EnumerateArray());
            var headAfterCommit = committed.GetProperty("status").GetProperty("head").GetString();

            var branchesBefore = await IntegrationSocket.CallAsync(control, 25, "git", "branches", new { session = sessionId });
            Assert.Contains(branchesBefore.GetProperty("branches").EnumerateArray(),
                b => b.GetProperty("name").GetString() == "main" && b.GetProperty("current").GetBoolean());

            var createdBranch = await IntegrationSocket.CallAsync(control, 26, "git", "createBranch", new
            {
                session = sessionId,
                name = "feat/integration-flow",
                expectedHead = headAfterCommit
            });
            Assert.False(string.IsNullOrWhiteSpace(createdBranch.GetProperty("message").GetString()));

            var branchesAfter = await IntegrationSocket.CallAsync(control, 27, "git", "branches", new { session = sessionId });
            Assert.Contains(branchesAfter.GetProperty("branches").EnumerateArray(),
                b => b.GetProperty("name").GetString() == "feat/integration-flow");

            var history = await IntegrationSocket.CallAsync(control, 28, "git", "history", new
            {
                session = sessionId,
                cursor = (string?)null,
                path = (string?)null
            });
            Assert.Equal("socket editor commit", history.GetProperty("commits")[0].GetProperty("subject").GetString());
        }
        finally
        {
            Directory.Delete(temp.FullName, recursive: true);
        }
    }
}
