using System.Text.Json.Serialization;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Git;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Chat.SourceControl.PullRequests;
using Assembly.Infrastructure.Git;

namespace Assembly.Infrastructure.Chat.SourceControl;

/// <summary>Fixed PR reads and origin/push helpers. Remote machines supply verified Git origin & push; Desktop runs GitHub API.</summary>
internal sealed class PullRequestsFeature(SessionStore sessions, PullRequestReader reader, SourceControlFeature routes, ProjectPullRequestReads projectReads, IGit? git = null, CheckoutWrites? writes = null, bool acceptForwardedGitHubToken = false) : IFeature
{
    public void Register(ICallRegistry calls)
    {
        calls.Read("git", "project_origin", ProjectPrJson.Default.OwnerOrigin, ProjectPrJson.Default.GitOriginInfo,
            projectReads.OwnerOriginAsync);

        var routed = routes.Route(calls);
        routed.Read("git", "origin", PullRequestCallsJson.Default.OriginArgs, PullRequestCallsJson.Default.GitOriginInfo, async (args, call) =>
        {
            Owner(call);
            var root = SessionPaths.RootOf(sessions, args.Session);
            return new GitOriginInfo(await reader.RepositoryAsync(root, call.Cancellation), root);
        });
        routed.Write("git", "prepareCreatePr", PullRequestCallsJson.Default.PrepareCreatePrArgs, PullRequestCallsJson.Default.PreparedPullRequest, async (args, call) =>
        {
            Owner(call);
            var forwardedToken = args.GitHubToken;
            if (forwardedToken is not null)
            {
                if (!acceptForwardedGitHubToken) throw new CallFailed("forbidden");
                if (!GitHubGitAuth.IsValidToken(forwardedToken)) throw new CallBadArguments("Invalid GitHub token.");
            }
            var root = SourceControlWrites.RequireRoot(sessions, args.Session, args.ExpectedCheckoutRoot, args.ExpectedSource is not null);
            var gitRunner = git ?? new GitCli();
            var lease = writes ?? new CheckoutWrites();
            var prepared = await lease.RunAsync(root, async () =>
            {
                call.Cancellation.ThrowIfCancellationRequested();
                routes.RequireViewWritable(args.Session, call.Cancellation);
                if (SourceControlWrites.RequireRoot(sessions, args.Session, args.ExpectedCheckoutRoot, args.ExpectedSource is not null) != root)
                    throw new CallFailed("The session's checkout changed. Refresh and try again.", "source_changed");
                using var _ = GitHubGitAuthScope.Use(forwardedToken);
                return await PullRequestWriter.PrepareBranchAsync(gitRunner, root, args.Base, call.Cancellation);
            });
            return _ => prepared;
        });

        calls.Read("git", "prs", PullRequestCallsJson.Default.ListArgs, PullRequestCallsJson.Default.PullRequestPage, async (args, call) =>
        {
            Owner(call);
            if (args.Session is not null && args.Repositories is not null)
                throw new CallBadArguments("Choose a session or project repositories, not both.");
            if (args.Session is not null)
            {
                if (routes.IsRemoteTarget(args.Session))
                {
                    using var scope = await routes.CaptureRemoteSessionAsync(args.Session, args.ExpectedSource, call, call.Cancellation);
                    call.SourceGuard = scope.Retain();
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(call.Cancellation, scope.Changed);
                    var origin = await routes.ForwardOriginAsync(scope, args.Session, stop.Token);
                    var page = await reader.ListAsync([origin.Repository], args.State, args.Search, args.Cursor, stop.Token);
                    scope.EnsureCurrent();
                    return page;
                }
                return await routes.RunLocalSessionReadAsync(args.Session, args.ExpectedSource, call,
                    root => reader.ListForRootAsync(root, args.State, args.Search, args.Cursor, call.Cancellation));
            }
            return await reader.ListAsync(args.Repositories ?? throw new CallBadArguments("Choose project repositories."), args.State, args.Search, args.Cursor, call.Cancellation);
        });

        calls.Read("git", "pr", PullRequestCallsJson.Default.DetailArgs, PullRequestCallsJson.Default.PullRequestDetail, async (args, call) =>
        {
            Owner(call);
            Target(args.Session, args.ProjectId);
            if (args.ProjectId is { } projectId)
                return await projectReads.DetailAsync(projectId, args.ExpectedSource ?? throw MissingSource(), args.Number, call);
            if (routes.IsRemoteTarget(args.Session!))
            {
                using var scope = await routes.CaptureRemoteSessionAsync(args.Session!, args.ExpectedSource, call, call.Cancellation);
                call.SourceGuard = scope.Retain();
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(call.Cancellation, scope.Changed);
                var origin = await routes.ForwardOriginAsync(scope, args.Session!, stop.Token);
                var detail = await reader.DetailForRepositoryAsync(origin.Root, origin.Repository, args.Number, stop.Token);
                scope.EnsureCurrent();
                return detail;
            }
            return await routes.RunLocalSessionReadAsync(args.Session!, args.ExpectedSource, call,
                root => reader.DetailAsync(root, args.Number, call.Cancellation));
        }, bulk: true);

        calls.Read("git", "prFile", PullRequestCallsJson.Default.FileArgs, PullRequestCallsJson.Default.PrFileContext, async (args, call) =>
        {
            Owner(call);
            Target(args.Session, args.ProjectId);
            if (args.ProjectId is { } projectId)
                return await projectReads.FileAsync(projectId, args.ExpectedSource ?? throw MissingSource(), args.Number, args.Path, args.BaseSha, args.HeadSha, call);
            if (routes.IsRemoteTarget(args.Session!))
            {
                using var scope = await routes.CaptureRemoteSessionAsync(args.Session!, args.ExpectedSource, call, call.Cancellation);
                call.SourceGuard = scope.Retain();
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(call.Cancellation, scope.Changed);
                var origin = await routes.ForwardOriginAsync(scope, args.Session!, stop.Token);
                var file = await reader.FileForRepositoryAsync(origin.Root, origin.Repository, args.Number, args.Path, args.BaseSha, args.HeadSha, stop.Token);
                scope.EnsureCurrent();
                return file;
            }
            return await routes.RunLocalSessionReadAsync(args.Session!, args.ExpectedSource, call,
                root => reader.FileAsync(root, args.Number, args.Path, args.BaseSha, args.HeadSha, call.Cancellation));
        }, bulk: true);
    }

    private static void Target(string? session, string? project)
    {
        if ((string.IsNullOrWhiteSpace(session) && string.IsNullOrWhiteSpace(project)) ||
            (session is not null && project is not null)) throw new CallBadArguments("Choose exactly one session or project.");
    }
    private static CallFailed MissingSource() => new("The selected project source is missing. Refresh and try again.", "source_changed");
    private static void Owner(CallContext call) { if (call.Peer is not OwnerPeer) throw new CallFailed("forbidden"); }

    internal sealed record OriginArgs([property: JsonRequired] string Session, ExpectedSource? ExpectedSource = null);
    internal sealed record GitOriginInfo(string Repository, string Root);
    internal sealed record PrepareCreatePrArgs([property: JsonRequired] string Session, [property: JsonRequired] string Base, ExpectedSource? ExpectedSource = null, string? ExpectedCheckoutRoot = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? GitHubToken = null);
    internal sealed record ListArgs(string? Session, IReadOnlyList<string>? Repositories, [property: JsonRequired] string State, string? Search, string? Cursor, ExpectedSource? ExpectedSource = null);
    internal sealed record DetailArgs(string? Session, [property: JsonRequired] int Number, ExpectedSource? ExpectedSource = null, string? ProjectId = null);
    internal sealed record FileArgs(string? Session, [property: JsonRequired] int Number, [property: JsonRequired] string Path, [property: JsonRequired] string BaseSha, [property: JsonRequired] string HeadSha, ExpectedSource? ExpectedSource = null, string? ProjectId = null);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PullRequestsFeature.OriginArgs))]
[JsonSerializable(typeof(PullRequestsFeature.GitOriginInfo))]
[JsonSerializable(typeof(PullRequestsFeature.PrepareCreatePrArgs))]
[JsonSerializable(typeof(PreparedPullRequest))]
[JsonSerializable(typeof(PullRequestsFeature.ListArgs))]
[JsonSerializable(typeof(PullRequestsFeature.DetailArgs))]
[JsonSerializable(typeof(PullRequestsFeature.FileArgs))]
[JsonSerializable(typeof(PullRequestPage))]
[JsonSerializable(typeof(PullRequestDetail))]
[JsonSerializable(typeof(PrFileContext))]
internal sealed partial class PullRequestCallsJson : JsonSerializerContext;
