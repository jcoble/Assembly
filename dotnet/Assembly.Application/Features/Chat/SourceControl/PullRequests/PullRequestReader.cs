using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Git;
using Assembly.Application.Common.GitHub;
using Assembly.Application.Features.Chat.Rows.Markdown;

namespace Assembly.Application.Features.Chat.SourceControl.PullRequests;

/// <summary>Git supplies origin identity; GitHub OAuth HTTP API supplies all hosted PR state.</summary>
public sealed partial class PullRequestReader(IGit git, IGitHubApi github, IGitTextPatch patches)
{
    private const int DetailBytes = 3_000_000;
    private const string SearchQuery = "query($query:String!,$first:Int!,$after:String){search(query:$query,type:ISSUE_ADVANCED,first:$first,after:$after){issueCount pageInfo{hasNextPage endCursor} nodes{... on PullRequest{number title url isDraft updatedAt state headRefName baseRefName repository{nameWithOwner} author{login}}}}}";
    private const string DetailQuery = "query($owner:String!,$name:String!,$number:Int!){repository(owner:$owner,name:$name){pullRequest(number:$number){number title body url author{login} headRefName baseRefName headRefOid baseRefOid state isDraft mergeable reviewDecision createdAt mergedAt mergedBy{login} closedAt commits(first:100){nodes{commit{oid messageHeadline committedDate authors(first:1){nodes{user{login} name}}}}} comments(first:100){nodes{id author{login} body createdAt}} reviews(first:100){nodes{author{login} body state submittedAt}} reviewRequests(first:100){nodes{requestedReviewer{... on User{login}... on Team{name}... on Mannequin{login}... on Bot{login}}}} latestCommit:commits(last:1){nodes{commit{statusCheckRollup{contexts(first:100){nodes{... on CheckRun{name status conclusion detailsUrl}... on StatusContext{context state targetUrl}}}}}}}}}}";

    public async Task<PullRequestPage> ListForRootAsync(string root, string state, string? search, string? cursor, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await ListAsync([await RepositoryAsync(root, ct)], state, search, cursor, ct);
    }

    public async Task<PullRequestPage> ListAsync(IReadOnlyList<string> repositories, string state, string? search, string? cursor, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (repositories.Count > 32) throw new CallBadArguments("Choose at most 32 repositories.");
        var terms = state switch
        {
            "open" => "is:open",
            "mine" => "is:open author:@me",
            "review" => "is:open review-requested:@me",
            "merged" => "is:merged",
            "closed" => "is:closed is:unmerged",
            "all" => "",
            _ => throw new CallBadArguments("Choose Open, Merged, Closed, All, Mine or Needs review.")
        };
        if (search is not null && search.IndexOfAny(['\0', '\r', '\n']) >= 0)
            throw new CallBadArguments("Pull request search must be one line.");
        var scopes = repositories.Select(GitHubRepository.Parse).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (scopes.Length == 0) return new([], null, 0);
        var repoFilter = scopes.Length > 1
            ? "(" + string.Join(" OR ", scopes.Select(repo => "repo:" + repo)) + ")"
            : "repo:" + scopes[0];
        var query = "is:pr " + repoFilter;
        if (terms.Length > 0) query += " " + terms;
        if (!string.IsNullOrWhiteSpace(search)) query += " " + search.Trim();
        var request = ParseObject(new JsonObject { ["query"] = SearchQuery, ["variables"] = new JsonObject { ["query"] = query, ["first"] = 30, ["after"] = cursor } });
        var result = await github.PostGraphQlAsync(request, ct);
        if (result.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            throw new CallFailed("GitHub search failed: " + Text(errors[0], "message"));
        var found = Required(result, "data", "search");
        var allowed = scopes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<PullRequestSummary> items = [];
        foreach (var row in Array(found, "nodes"))
        {
            var repository = Text(row, "repository", "nameWithOwner");
            if (!allowed.Contains(repository)) continue;
            items.Add(new(repository, null, Number(row, "number"), Text(row, "title"), Text(row, "url"), Bool(row, "isDraft"), Text(row, "updatedAt"), Text(row, "state"), Text(row, "author", "login"), Text(row, "headRefName"), Text(row, "baseRefName")));
        }
        var info = Required(found, "pageInfo");
        return new(items, Bool(info, "hasNextPage") ? Text(info, "endCursor") : null, Number(found, "issueCount"));
    }

    public async Task<PullRequestDetail> DetailAsync(string root, int number, CancellationToken ct) =>
        await DetailForRepositoryAsync(root, await RepositoryAsync(root, ct), number, ct);

    public async Task<PullRequestDetail> ProjectDetailAsync(string root, string repository, int number, CancellationToken ct)
    {
        var expected = GitHubRepository.Parse(repository);
        var actual = await RepositoryAsync(root, ct);
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            throw new CallFailed("The project repository changed. Refresh and try again.", "source_changed");
        return await DetailForRepositoryAsync(root, actual, number, ct);
    }

    public async Task<PullRequestDetail> DetailForRepositoryAsync(string localRoot, string repository, int number, CancellationToken ct)
    {
        if (number <= 0) throw new CallBadArguments("Pull request number must be positive.");
        repository = GitHubRepository.Parse(repository);
        var slash = repository.IndexOf('/');
        var request = ParseObject(new JsonObject
        {
            ["query"] = DetailQuery,
            ["variables"] = new JsonObject
            {
                ["owner"] = repository[..slash],
                ["name"] = repository[(slash + 1)..],
                ["number"] = number
            }
        });
        var graph = await github.PostGraphQlAsync(request, ct);
        if (graph.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            throw new CallFailed("GitHub couldn't complete this request.\n\n" + Text(errors[0], "message"));
        var view = Required(graph, "data", "repository", "pullRequest");
        if (view.ValueKind != JsonValueKind.Object) throw new CallFailed("Pull request not found.");
        if (Number(view, "number") != number) throw new CallFailed("GitHub returned the wrong pull request.");
        var changed = await github.GetJsonAsync($"/repos/{repository}/pulls/{number}/files?per_page=100&page=1", ct);
        var inline = await github.GetJsonAsync($"/repos/{repository}/pulls/{number}/comments?per_page=100&page=1", ct);
        if (changed.ValueKind != JsonValueKind.Array || inline.ValueKind != JsonValueKind.Array)
            throw new CallFailed("GitHub returned invalid pull request files or comments.");
        var files = changed.EnumerateArray().Select(row => new PullRequestFile(
            Text(row, "filename"), Optional(row, "previous_filename"), Text(row, "status"),
            Number(row, "additions"), Number(row, "deletions"), Optional(row, "patch"))).ToArray();
        var comments = Nodes(view, "comments").Select(row => new PullRequestComment(
            Text(row, "id"), Text(row, "author", "login"), Text(row, "body"), Text(row, "createdAt"),
            null, null, null, null)
        { BodyBlocks = SafeMarkdown.Parse(Text(row, "body")) })
            .Concat(inline.EnumerateArray().Select(row => new PullRequestComment(
                Required(row, "id").ToString(), Text(row, "user", "login"), Text(row, "body"), Text(row, "created_at"),
                Optional(row, "path"), NullableInt(row, "line"), Optional(row, "side"), NullableLong(row, "in_reply_to_id"))
            { BodyBlocks = SafeMarkdown.Parse(Text(row, "body")) })).ToArray();
        var reviews = Nodes(view, "reviews").Select(row => new PullRequestReview(
            Text(row, "author", "login"), Text(row, "body"), Text(row, "state"), Text(row, "submittedAt"))
        { BodyBlocks = SafeMarkdown.Parse(Text(row, "body")) }).ToArray();
        var commits = Nodes(view, "commits").Select(ParseCommit).ToArray();
        var reviewers = Nodes(view, "reviewRequests")
            .Select(row => row.TryGetProperty("requestedReviewer", out var reviewer) && reviewer.ValueKind == JsonValueKind.Object
                ? Optional(reviewer, "login") ?? Optional(reviewer, "name") ?? ""
                : "")
            .Where(name => !string.IsNullOrEmpty(name))
            .ToArray();
        var checks = ParseChecks(view);
        var timeline = comments.Select(comment => new PullRequestTimeline("comment", comment.Author, comment.Body, comment.CreatedAt, CommentId: comment.Id))
            .Concat(reviews.Select(review => new PullRequestTimeline("review", review.Author, review.Body, review.SubmittedAt)))
            .Concat(commits.Select(commit => new PullRequestTimeline("commit", commit.Author, commit.Headline, commit.CommittedAt, commit.Oid)))
            .OrderBy(item => DateTimeOffset.TryParse(item.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : DateTimeOffset.MinValue).ToArray();
        var detail = new PullRequestDetail(
            repository, localRoot, number, Text(view, "title"), Text(view, "body"), Text(view, "url"),
            Text(view, "author", "login"), Text(view, "headRefName"), Text(view, "baseRefName"),
            Text(view, "headRefOid"), Text(view, "baseRefOid"), Text(view, "state"), Bool(view, "isDraft"),
            Text(view, "mergeable"), Text(view, "reviewDecision"), Text(view, "createdAt"),
            Text(view, "mergedAt"), Text(view, "mergedBy", "login"), Text(view, "closedAt"),
            commits, comments, reviews, reviewers, checks, files, files.Length == 100, timeline)
        { BodyBlocks = SafeMarkdown.Parse(Text(view, "body")) };
        if (Size(detail) <= DetailBytes) return detail;
        foreach (var index in Enumerable.Range(0, files.Length).OrderByDescending(index => files[index].Patch?.Length ?? 0))
        {
            if (files[index].Patch is null) continue;
            files[index] = files[index] with { Patch = null, PatchOmitted = true };
            if (Size(detail) <= DetailBytes) return detail;
        }
        throw new CallFailed("This pull request detail is too large. Open it on GitHub.");
    }

    public async Task<string> RepositoryAsync(string root, CancellationToken ct)
    {
        var origin = await git.RunAsync(root, ["remote", "get-url", "origin"], null, null, ct);
        if (origin.ExitCode != 0) throw new CallFailed("No origin remote.");
        return GitHubRepository.FromRemoteUrl(origin.Output.Trim()) ?? throw new CallFailed("Origin is not on github.com.");
    }

    private static PullRequestCommit ParseCommit(JsonElement node)
    {
        var commit = node.TryGetProperty("commit", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : node;
        var author = Nodes(commit, "authors")
            .Select(a =>
            {
                var login = Text(a, "user", "login");
                return !string.IsNullOrEmpty(login) ? login : Text(a, "name");
            })
            .FirstOrDefault(name => !string.IsNullOrEmpty(name)) ?? "";
        return new(Text(commit, "oid"), Text(commit, "messageHeadline"), author, Text(commit, "committedDate"));
    }

    private static PullRequestCheck[] ParseChecks(JsonElement view)
    {
        var latest = Nodes(view, "latestCommit").FirstOrDefault();
        if (latest.ValueKind != JsonValueKind.Object
            || !latest.TryGetProperty("commit", out var commit) || commit.ValueKind != JsonValueKind.Object
            || !commit.TryGetProperty("statusCheckRollup", out var rollup) || rollup.ValueKind != JsonValueKind.Object)
            return [];
        return Nodes(rollup, "contexts").Select(row => new PullRequestCheck(
            Optional(row, "name") ?? Text(row, "context"),
            Optional(row, "status") ?? Text(row, "state"),
            Text(row, "conclusion"),
            Optional(row, "detailsUrl") ?? Text(row, "targetUrl"))).ToArray();
    }

    private static JsonElement ParseObject(JsonObject node)
    {
        using var doc = JsonDocument.Parse(node.ToJsonString());
        return doc.RootElement.Clone();
    }

    private static int Size(PullRequestDetail detail) => JsonSerializer.SerializeToUtf8Bytes(detail, PullRequestsJson.Default.PullRequestDetail).Length;
    private static JsonElement Required(JsonElement row, params string[] path)
    {
        foreach (var key in path) if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty(key, out row)) throw new CallFailed("GitHub returned incomplete pull request data.");
        return row;
    }
    private static string Text(JsonElement row, params string[] path)
    {
        foreach (var key in path) if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty(key, out row)) return "";
        return row.ValueKind == JsonValueKind.String ? row.GetString()! : "";
    }
    private static string? Optional(JsonElement row, string key) => row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool Bool(JsonElement row, string key) => row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
    private static int Number(JsonElement row, string key) => row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : 0;
    private static int? NullableInt(JsonElement row, string key) => row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;
    private static long? NullableLong(JsonElement row, string key) => row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : null;
    private static IEnumerable<JsonElement> Array(JsonElement row, string key) => row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];
    private static IEnumerable<JsonElement> Nodes(JsonElement row, string key)
    {
        if (!row.TryGetProperty(key, out var connection) || connection.ValueKind != JsonValueKind.Object) return [];
        return Array(connection, "nodes").Where(node => node.ValueKind == JsonValueKind.Object);
    }
}
