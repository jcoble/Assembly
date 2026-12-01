using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.GitHub;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.SourceControl.PullRequests;
using Assembly.Application.Features.Projects;
using Assembly.Infrastructure.Chat;
using Assembly.Infrastructure.Chat.SourceControl;
using Assembly.Infrastructure.Engine.Sessions;
using Assembly.Infrastructure.Git;
using Assembly.Infrastructure.Projects;
using Assembly.Tests.Draft.Base.Chat;
using Assembly.Tests.Infrastructure.Http;
using Assembly.Tests.Infrastructure.Remote;

using Assembly.Tests.Support;

namespace Assembly.Tests.Draft.SourceControl;

public sealed class PullRequestStateFilterTests
{
    [Theory]
    [InlineData("open", "is:pr repo:owner/repo is:open sort:updated-desc", "OPEN")]
    [InlineData("mine", "is:pr repo:owner/repo is:open author:@me sort:updated-desc", "OPEN")]
    [InlineData("review", "is:pr repo:owner/repo is:open review-requested:@me sort:updated-desc", "OPEN")]
    [InlineData("merged", "is:pr repo:owner/repo is:merged sort:updated-desc", "MERGED")]
    [InlineData("closed", "is:pr repo:owner/repo is:closed is:unmerged sort:updated-desc", "CLOSED")]
    [InlineData("all", "is:pr repo:owner/repo sort:updated-desc", "MERGED")]
    public async Task State_filters_build_exact_github_queries_and_parse_pages(string state, string expectedQuery, string returnedState)
    {
        using var repo = new GitHistoryTestRepository();
        await repo.InitializeAsync();
        string? observedQuery = null;
        var github = new FakeGitHub(body =>
        {
            observedQuery = body.GetProperty("variables").GetProperty("query").GetString();
            return """{"data":{"search":{"issueCount":1,"pageInfo":{"hasNextPage":false,"endCursor":null},"nodes":[{"number":42,"title":"Ship filter","url":"https://github.com/owner/repo/pull/42","isDraft":false,"updatedAt":"2026-11-29T10:00:00Z","state":"__STATE__","headRefName":"feat/filters","baseRefName":"main","repository":{"nameWithOwner":"owner/repo"},"author":{"login":"jesse"}}]}}}""".Replace("__STATE__", returnedState);
        });

        var page = await new PullRequestReader(repo.Git, github, new GitTextPatch(repo.Git))
            .ListAsync(["owner/repo"], state, "sort:updated-desc", null, default);

        Assert.Equal(expectedQuery, observedQuery);
        var item = Assert.Single(page.Items);
        Assert.Equal(42, item.Number);
        Assert.Equal(returnedState, item.State);
        Assert.Equal("feat/filters", item.HeadBranch);
        Assert.Equal("main", item.BaseBranch);
        Assert.Equal("jesse", item.Author);
        Assert.Equal(1, page.Total);
        Assert.Null(page.Cursor);
    }

    [Fact]
    public async Task All_state_with_multiple_repositories_and_no_search_avoids_extra_whitespace()
    {
        using var repo = new GitHistoryTestRepository();
        await repo.InitializeAsync();
        string? observedQuery = null;
        var github = new FakeGitHub(body =>
        {
            observedQuery = body.GetProperty("variables").GetProperty("query").GetString();
            return """{"data":{"search":{"issueCount":0,"pageInfo":{"hasNextPage":false,"endCursor":null},"nodes":[]}}}""";
        });

        var page = await new PullRequestReader(repo.Git, github, new GitTextPatch(repo.Git))
            .ListAsync(["owner/one", "owner/two"], "all", null, null, default);

        Assert.Equal("is:pr (repo:owner/one OR repo:owner/two)", observedQuery);
        Assert.Empty(page.Items);
    }

    [Theory]
    [InlineData("")]
    [InlineData("OPEN")]
    [InlineData("draft")]
    [InlineData("merged ")]
    [InlineData("unmerged")]
    public async Task Invalid_state_is_refused_before_invoking_gh(string invalidState)
    {
        using var repo = new GitHistoryTestRepository();
        await repo.InitializeAsync();
        var calls = 0;
        var github = new FakeGitHub(_ => { calls++; return "{}"; });
        var reader = new PullRequestReader(repo.Git, github, new GitTextPatch(repo.Git));

        await Assert.ThrowsAsync<CallBadArguments>(() => reader.ListAsync(["owner/repo"], invalidState, null, null, default));
        await Assert.ThrowsAsync<CallBadArguments>(() => reader.ListAsync([], invalidState, null, null, default));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Multiline_search_and_cancellation_are_refused_before_invoking_gh()
    {
        using var repo = new GitHistoryTestRepository();
        await repo.InitializeAsync();
        var calls = 0;
        var github = new FakeGitHub(_ => { calls++; return "{}"; });
        var reader = new PullRequestReader(repo.Git, github, new GitTextPatch(repo.Git));

        await Assert.ThrowsAsync<CallBadArguments>(() => reader.ListAsync(["owner/repo"], "merged", "line1\nline2", null, default));
        await Assert.ThrowsAsync<CallBadArguments>(() => reader.ListAsync(["owner/repo"], "closed", "bad\0query", null, default));

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ListAsync(["owner/repo"], "all", null, null, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ListForRootAsync(repo.Root, "all", null, null, cancelled.Token));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Remote_session_and_folder_view_prs_forward_state_filters_and_enforce_source_and_args()
    {
        await using var hosts = new TwoHosts(forwardCommands: true);
        await using var remoteWork = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        await using var localWork = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        await using var remoteOperations = new GitOperations(remoteWork, hosts.Remote.Topics, TimeProvider.System, hosts.Remote.Fixture.Machine);
        await using var localOperations = new GitOperations(localWork, hosts.Mac.Topics, TimeProvider.System, hosts.Mac.Fixture.Machine);
        using var repo = new GitHistoryTestRepository();
        await repo.InitializeAsync();
        await repo.Run("remote", "add", "origin", "https://github.com/owner/repo");

        var desktopQueries = new List<string>();
        var remoteCalls = 0;
        var remoteGitHub = new FakeGitHub(_ => { remoteCalls++; return "{}"; });
        var desktopGitHub = new FakeGitHub(body =>
        {
            var q = body.GetProperty("variables").GetProperty("query").GetString()!;
            desktopQueries.Add(q);
            return """{"data":{"search":{"issueCount":1,"pageInfo":{"hasNextPage":false,"endCursor":null},"nodes":[{"number":99,"title":"Remote PR","url":"https://github.com/owner/repo/pull/99","isDraft":false,"updatedAt":"2026-11-29T12:00:00Z","state":"MERGED","headRefName":"remote-branch","baseRefName":"main","repository":{"nameWithOwner":"owner/repo"},"author":{"login":"jesse"}}]}}}""";
        });

        ICallRegistry? desktopCalls = null;
        hosts.Mac.AdditionalFeatures = calls => desktopCalls = calls;
        hosts.Remote.AdditionalFeatures = calls =>
        {
            var reader = new PullRequestReader(repo.Git, remoteGitHub, new GitTextPatch(repo.Git));
            var sources = new SessionRowSources(hosts.Remote.Fixture.Db, hosts.Remote.Sessions,
                new MachineSet(new FakeMachine(null, hosts.Remote.Sessions)));
            var roots = new ProjectRoots(new ProjectStore(hosts.Remote.Fixture.Db, TimeProvider.System));
            var gitRoutes = new SourceControlFeature(hosts.Remote.Sessions, hosts.Remote.Fixture.Db, remoteOperations, null, null, repo.Git, roots);
            new PullRequestsFeature(hosts.Remote.Sessions, reader, gitRoutes,
                new(hosts.Remote.Fixture.Db, roots, sources, hosts.Remote.Fixture.Machine, reader, null, null), repo.Git).Register(calls);
        };

        await hosts.Start();
        await hosts.StartMirror();

        var projectStore = new ProjectStore(hosts.Mac.Fixture.Db, TimeProvider.System);
        var project = hosts.Mac.Fixture.Db.Writer.Write("fixture.project", scope => projectStore.AddOrRestore(scope,
            "workbox-test", repo.Root, "Remote project", "github.com/owner/repo").Project);
        var remoteSession = hosts.Remote.Sessions.Create("claude", "", workingFolder: repo.Root);
        hosts.Mac.Sessions.Add(remoteSession.SessionId, "claude", "", "workbox-test", workingFolder: "/untrusted-desktop-copy");

        var readerLocal = new PullRequestReader(repo.Git, desktopGitHub, new GitTextPatch(repo.Git));
        var sourcesLocal = new SessionRowSources(hosts.Mac.Fixture.Db, hosts.Mac.Sessions,
            new MachineSet(new FakeMachine(null, hosts.Mac.Sessions)), hosts.Connections);
        var localRoots = new ProjectRoots(projectStore);
        var localRoutes = new SourceControlFeature(hosts.Mac.Sessions, hosts.Mac.Fixture.Db, localOperations, hosts.Mac.Forwarder, hosts.Connections, repo.Git, localRoots);
        var projectReads = new ProjectPullRequestReads(hosts.Mac.Fixture.Db, localRoots, sourcesLocal,
            hosts.Mac.Fixture.Machine, readerLocal, hosts.Mac.Forwarder, hosts.Connections);
        new PullRequestsFeature(hosts.Mac.Sessions, readerLocal, localRoutes, projectReads, repo.Git).Register(desktopCalls!);

        var source = hosts.Mac.Fixture.Db.QueryFirst(
            "SELECT machine,generation,name FROM engine_mirror WHERE state='live' AND name='workbox-test'",
            row => new ExpectedSource(row.Text(0), row.Long(1), row.Text(2)), default)!;

        using var socket = await ApiTests.OpenOwnerSocketAsync(hosts.Mac.Address, "isolated-token");

        // Remote session resolves origin on remote host and queries GitHub via Desktop's OAuth client.
        foreach (var (state, expectedFragment) in new[] { ("merged", "is:merged"), ("closed", "is:closed is:unmerged"), ("all", "is:pr repo:owner/repo sort:updated-desc") })
        {
            var args = new PullRequestsFeature.ListArgs(remoteSession.SessionId, null, state, "sort:updated-desc", null, source);
            var reply = ApiTests.Result(await ApiTests.SocketRequestAsync(socket, 1, "git", "prs",
                JsonSerializer.Serialize(args, PullRequestCallsJson.Default.ListArgs)));
            Assert.Equal(99, reply.GetProperty("items")[0].GetProperty("number").GetInt32());
            Assert.Contains(expectedFragment, desktopQueries[^1]);
        }

        // Stale ExpectedSource on remote session is refused without touching GitHub.
        var countBeforeStale = desktopQueries.Count;
        var stale = await ApiTests.SocketRequestAsync(socket, 2, "git", "prs",
            JsonSerializer.Serialize(new PullRequestsFeature.ListArgs(remoteSession.SessionId, null, "merged", null, null, source with { Generation = source.Generation + 1 }),
                PullRequestCallsJson.Default.ListArgs));
        Assert.Equal("source_changed", stale.GetProperty("code").GetString());
        Assert.Equal(countBeforeStale, desktopQueries.Count);

        // Remote FolderView resolves origin on remote host and executes GitHub query on Desktop.
        var viewId = FolderView.Id(project.Id, repo.Root);
        var viewReply = ApiTests.Result(await ApiTests.SocketRequestAsync(socket, 3, "git", "prs",
            JsonSerializer.Serialize(new PullRequestsFeature.ListArgs(viewId, null, "closed", null, null, null),
                PullRequestCallsJson.Default.ListArgs)));
        Assert.Equal(99, viewReply.GetProperty("items")[0].GetProperty("number").GetInt32());
        Assert.Contains("is:closed is:unmerged", desktopQueries[^1]);

        // Passing both session and repositories is refused.
        var both = await ApiTests.SocketRequestAsync(socket, 4, "git", "prs",
            JsonSerializer.Serialize(new PullRequestsFeature.ListArgs(remoteSession.SessionId, ["owner/repo"], "open", null, null, source),
                PullRequestCallsJson.Default.ListArgs));
        Assert.Equal("bad_args", both.GetProperty("code").GetString());

        // Unknown state over the socket returns bad_args.
        var invalid = await ApiTests.SocketRequestAsync(socket, 5, "git", "prs",
            JsonSerializer.Serialize(new PullRequestsFeature.ListArgs(null, ["owner/repo"], "invalid", null, null, null),
                PullRequestCallsJson.Default.ListArgs));
        Assert.Equal("bad_args", invalid.GetProperty("code").GetString());

        // Per TSK-1743, Desktop executes all GitHub API requests using the user's local OAuth token while remote
        // machines only resolve the verified origin/repo slug and make zero GitHub API calls.
        Assert.Equal(0, remoteCalls);
    }

    private sealed class FakeGitHub(Func<JsonElement, string> answer) : IGitHubApi
    {
        public void RequireSignedIn() { }
        public Task<JsonElement> PostGraphQlAsync(JsonElement body, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            using var doc = JsonDocument.Parse(answer(body));
            return Task.FromResult(doc.RootElement.Clone());
        }
        public Task<JsonElement> GetJsonAsync(string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReadOnlyMemory<byte>> ReadRawAsync(string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<JsonElement> SendWriteAsync(HttpMethod method, string path, JsonElement body, CancellationToken ct) => throw new NotSupportedException();
    }
}
