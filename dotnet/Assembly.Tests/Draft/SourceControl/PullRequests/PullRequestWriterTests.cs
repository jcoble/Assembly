using Assembly.Infrastructure.Git;
using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Git;
using Assembly.Application.Common.GitHub;
using Assembly.Application.Features.Chat.SourceControl.PullRequests;

using Assembly.Tests.Support;

namespace Assembly.Tests.Draft.SourceControl;

public sealed class PullRequestWriterTests
{
    private const string Head = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Base = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    // Pins: g9#13, g9#14
    [Fact]
    public async Task Create_pushes_then_creates_with_exact_body_and_returns_the_number()
    {
        using var f = await Fixture.Create();
        f.GitHub.Create = (path, body) =>
        {
            Assert.Equal(1, f.Git.Pushes);
            Assert.Equal("/repos/owner/repo/pulls", path);
            Assert.True(body.GetProperty("draft").GetBoolean());
            Assert.Equal("description\nsecond line", body.GetProperty("body").GetString());
            return """{"number":7,"html_url":"https://github.com/owner/repo/pull/7"}""";
        };
        var created = await f.Writer.CreateAsync(f.Repo.Root, "main", "Title", "description\nsecond line", true, default);
        Assert.Equal(7, created.Number); Assert.Equal("main", created.Head);
        Assert.Equal(1, f.GitHub.Writes);
    }

    [Fact]
    public async Task A_failed_push_creates_nothing()
    {
        using var f = await Fixture.Create(); f.Git.PushFails = true;
        await Assert.ThrowsAsync<CallFailed>(() => f.Writer.CreateAsync(f.Repo.Root, "main", "Title", "Body", false, default));
        Assert.Equal(0, f.GitHub.Writes);
    }

    // Pins: g9#21, g9#23
    [Fact]
    public async Task A_moved_head_refuses_review_before_posting()
    {
        using var f = await Fixture.Create();
        await Assert.ThrowsAsync<CallFailed>(() => f.Writer.ReviewAsync(f.Repo.Root, 7, Base, "Review", [], default));
        Assert.Equal(0, f.GitHub.Writes);
    }

    // Pins: g9#24
    [Theory]
    [InlineData(true, "MERGEABLE", Base)]
    [InlineData(false, "CONFLICTING", Base)]
    [InlineData(false, "MERGEABLE", Head)]
    public async Task Merge_refuses_draft_unmergeable_or_moved_base(bool draft, string mergeable, string expectedBase)
    {
        using var f = await Fixture.Create(); f.GitHub.Draft = draft; f.GitHub.Mergeable = mergeable;
        await Assert.ThrowsAsync<CallFailed>(() => f.Writer.MergeAsync(f.Repo.Root, 7, "squash", Head, expectedBase, default));
        Assert.Equal(0, f.GitHub.Writes);
    }

    [Fact]
    public async Task Merge_requires_a_positive_merged_response()
    {
        using var f = await Fixture.Create(); f.GitHub.WriteResult = """{"merged":false}""";
        await Assert.ThrowsAsync<CallFailed>(() => f.Writer.MergeAsync(f.Repo.Root, 7, "squash", Head, Base, default));
        Assert.Equal(1, f.GitHub.Writes);
    }

    [Fact]
    public async Task A_lost_write_is_propagated_once_and_a_nonzero_exit_is_a_failure()
    {
        using var f = await Fixture.Create(); f.GitHub.Lost = true;
        await Assert.ThrowsAsync<GitHubApiInterrupted>(() => f.Writer.CommentAsync(f.Repo.Root, 7, Head, "Body", default));
        Assert.Equal(1, f.GitHub.Writes);
        f.GitHub.Lost = false; f.GitHub.WriteError = "Refused";
        var failure = await Assert.ThrowsAsync<CallFailed>(() => f.Writer.CommentAsync(f.Repo.Root, 7, Head, "Body", default));
        Assert.Contains("Refused", failure.Message); Assert.Equal(2, f.GitHub.Writes);
    }

    [Fact]
    public async Task A_successful_exit_without_a_write_confirmation_is_unconfirmed_not_cancelled()
    {
        using var f = await Fixture.Create(); f.GitHub.UnconfirmedWrite = true;
        await Assert.ThrowsAsync<GitHubApiUnconfirmed>(() => f.Writer.CommentAsync(f.Repo.Root, 7, Head, "Body", default));
        Assert.Equal(1, f.GitHub.Writes);
    }

    private sealed class Fixture : IDisposable
    {
        public GitHistoryTestRepository Repo { get; } = new();
        public FakeGitHub GitHub { get; } = new();
        public RecordingGit Git { get; private set; } = null!;
        public PullRequestWriter Writer { get; private set; } = null!;
        public static async Task<Fixture> Create()
        {
            var f = new Fixture(); await f.Repo.InitializeAsync(); await f.Repo.Commit("Initial");
            await f.Repo.Run("remote", "add", "origin", "https://github.com/owner/repo.git");
            f.Git = new(f.Repo.Git);
            f.Writer = new(f.Git, f.GitHub, new(f.Git, f.GitHub, new GitTextPatch(f.Git))); return f;
        }
        public void Dispose() => Repo.Dispose();
    }

    private sealed class RecordingGit(IGit inner) : IGit
    {
        public int Pushes; public bool PushFails;
        public Task<GitRun> RunAsync(string root, IReadOnlyList<string> args, string? input, TimeSpan? limit, CancellationToken ct)
        {
            if (args[0] != "push") return inner.RunAsync(root, args, input, limit, ct);
            Pushes++; return Task.FromResult(PushFails ? new GitRun(1, "", "push refused") : new GitRun(0, "", ""));
        }
        public IAsyncEnumerable<string> ReadAsync(string root, IReadOnlyList<string> args, IReadOnlyList<string>? input, CancellationToken ct) => inner.ReadAsync(root, args, input, ct);
    }

    private sealed class FakeGitHub : IGitHubApi
    {
        public int Writes; public bool Draft; public string Mergeable = "MERGEABLE"; public bool Lost; public bool UnconfirmedWrite; public string? WriteError;
        public Func<string, JsonElement, string>? Create;
        public string WriteResult = """{"html_url":"https://github.com/owner/repo/pull/7#issuecomment-1","merged":true}""";

        public void RequireSignedIn() { }

        public Task<JsonElement> PostGraphQlAsync(JsonElement body, CancellationToken ct)
        {
            var text = JsonSerializer.Serialize(new
            {
                data = new
                {
                    repository = new
                    {
                        pullRequest = new
                        {
                            number = 7,
                            state = "OPEN",
                            isDraft = Draft,
                            mergeable = Mergeable,
                            headRefOid = Head,
                            baseRefOid = Base,
                            url = "https://github.com/owner/repo/pull/7"
                        }
                    }
                }
            });
            return Parse(text);
        }

        public Task<JsonElement> GetJsonAsync(string path, CancellationToken ct) =>
            Parse(path.Contains("/files?") ? """[{"filename":"code.cs","patch":"@@ -0,0 +1 @@\n+added"}]""" : "[]");

        public Task<ReadOnlyMemory<byte>> ReadRawAsync(string path, CancellationToken ct) =>
            Task.FromResult<ReadOnlyMemory<byte>>(Array.Empty<byte>());

        public Task<JsonElement> SendWriteAsync(HttpMethod method, string path, JsonElement body, CancellationToken ct)
        {
            Writes++;
            if (Lost) throw new GitHubApiInterrupted("lost", new IOException("fixture"), ct);
            if (UnconfirmedWrite) throw new GitHubApiUnconfirmed("unconfirmed");
            if (WriteError is not null) throw new CallFailed("GitHub refused the write: " + WriteError);
            return Parse(Create is null ? WriteResult : Create(path, body));
        }

        private static Task<JsonElement> Parse(string json) { using var doc = JsonDocument.Parse(json); return Task.FromResult(doc.RootElement.Clone()); }
    }
}
