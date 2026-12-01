using Assembly.Infrastructure.Git;
using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.GitHub;
using Assembly.Application.Features.Chat.SourceControl.PullRequests;

using Assembly.Tests.Support;

namespace Assembly.Tests.Draft.SourceControl;

public sealed partial class PullRequestReaderTests
{
    // Pins: g9#12, g9#19
    [Fact]
    public async Task Search_keeps_project_scope_state_terms_and_cursor_and_drops_outside_repositories()
    {
        using var repo = new GitHistoryTestRepository(); await repo.InitializeAsync();
        var github = new FakeGitHub((method, path, body) =>
        {
            Assert.Equal("/graphql", path);
            var variables = body!.Value.GetProperty("variables");
            Assert.Contains("repo:owner/repo", variables.GetProperty("query").GetString());
            Assert.Contains("review-requested:@me", variables.GetProperty("query").GetString());
            Assert.Contains("head:feature", variables.GetProperty("query").GetString());
            Assert.Equal("cursor1", variables.GetProperty("after").GetString());
            return """{"data":{"search":{"issueCount":2,"pageInfo":{"hasNextPage":true,"endCursor":"cursor2"},"nodes":[{"number":1,"title":"Known","url":"https://github.com/owner/repo/pull/1","repository":{"nameWithOwner":"owner/repo"}},{"number":2,"title":"Outside","url":"https://github.com/other/repo/pull/2","repository":{"nameWithOwner":"other/repo"}}]}}}""";
        });
        var page = await new PullRequestReader(repo.Git, github, new GitTextPatch(repo.Git)).ListAsync(["owner/repo"], "review", "head:feature", "cursor1", default);
        Assert.Equal("Known", Assert.Single(page.Items).Title); Assert.Equal("cursor2", page.Cursor); Assert.Equal(2, page.Total);
    }

    // Pins: g9#20
    [Fact]
    public async Task Detail_reads_files_inline_comments_checks_and_orders_actual_timeline_events()
    {
        using var repo = new GitHistoryTestRepository(); await repo.InitializeAsync(); await repo.Run("remote", "add", "origin", "https://github.com/owner/repo.git");
        var github = new FakeGitHub((_, path, _) => path == "/graphql" ? View : path.Contains("/files?")
            ? """[{"filename":"new name.rs","previous_filename":"old.rs","status":"renamed","additions":1,"deletions":1,"patch":"@@ -1 +1 @@\n-a\n+b"}]"""
            : """[{"id":4,"user":{"login":"reviewer"},"body":"Line comment","created_at":"2026-11-03T11:00:00Z","path":"new name.rs","line":1,"side":"RIGHT"}]""");
        var detail = await new PullRequestReader(repo.Git, github, new GitTextPatch(repo.Git)).DetailAsync(repo.Root, 7, default);
        Assert.Equal("owner/repo", detail.Repository); Assert.Equal("old.rs", Assert.Single(detail.Files).PreviousPath);
        Assert.Contains(detail.Comments, comment => comment.Id == "4" && comment.Path == "new name.rs" && comment.Line == 1);
        Assert.Equal("build", Assert.Single(detail.Checks).Name);
        Assert.Equal("Description", detail.Body); Assert.NotEmpty(detail.BodyBlocks);
        Assert.All(detail.Comments, comment => Assert.NotEmpty(comment.BodyBlocks));
        Assert.All(detail.Reviews, review => Assert.NotEmpty(review.BodyBlocks));
        Assert.Equal(new[] { "commit", "comment", "comment", "review" }, detail.Timeline.Select(item => item.Kind));
    }

    private const string View = """
    {"data":{"repository":{"pullRequest":{"number":7,"title":"PR","body":"Description","url":"https://github.com/owner/repo/pull/7","author":{"login":"author"},"headRefName":"feature","baseRefName":"main","headRefOid":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","baseRefOid":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","state":"OPEN","isDraft":false,"createdAt":"2026-11-03T09:00:00Z","commits":{"nodes":[{"commit":{"oid":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","messageHeadline":"Commit","authors":{"nodes":[{"user":{"login":"author"}}]},"committedDate":"2026-11-03T09:30:00Z"}}]},"comments":{"nodes":[{"id":"C1","author":{"login":"author"},"body":"Discussion","createdAt":"2026-11-03T10:00:00Z"}]},"reviews":{"nodes":[{"author":{"login":"reviewer"},"body":"Review","state":"COMMENTED","submittedAt":"2026-11-03T12:00:00Z"}]},"reviewRequests":{"nodes":[]},"latestCommit":{"nodes":[{"commit":{"statusCheckRollup":{"contexts":{"nodes":[{"name":"build","status":"COMPLETED","conclusion":"SUCCESS","detailsUrl":"https://github.com/owner/repo/actions/runs/1"}]}}}}]}}}}}
    """;

    private sealed class FakeGitHub(Func<HttpMethod, string, JsonElement?, string> answer) : IGitHubApi
    {
        public void RequireSignedIn() { }
        public Task<JsonElement> PostGraphQlAsync(JsonElement body, CancellationToken ct) => Parse(answer(HttpMethod.Post, "/graphql", body));
        public Task<JsonElement> GetJsonAsync(string path, CancellationToken ct) => Parse(answer(HttpMethod.Get, path, null));
        public Task<ReadOnlyMemory<byte>> ReadRawAsync(string path, CancellationToken ct) => Task.FromResult<ReadOnlyMemory<byte>>(System.Text.Encoding.UTF8.GetBytes(answer(HttpMethod.Get, path, null)));
        public Task<JsonElement> SendWriteAsync(HttpMethod method, string path, JsonElement body, CancellationToken ct) => Parse(answer(method, path, body));
        private static Task<JsonElement> Parse(string json) { using var doc = JsonDocument.Parse(json); return Task.FromResult(doc.RootElement.Clone()); }
    }
}
