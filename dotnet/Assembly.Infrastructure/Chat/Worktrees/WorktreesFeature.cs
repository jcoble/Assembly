using System.Text;
using System.Text.Json.Serialization;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Git;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Infrastructure.Chat.SourceControl;
using Assembly.Infrastructure.Git;

namespace Assembly.Infrastructure.Chat.Worktrees;

/// <summary>
/// Lists, removes/prunes, archives, inspects via utility helper, and starts worktree agent sessions across local
/// and remote repositories.
/// </summary>
internal sealed class WorktreesFeature(
    SessionStore sessions,
    IGit? git = null,
    CheckoutWrites? writes = null,
    SourceControlFeature? routes = null,
    IUtilityModel? utility = null,
    WorktreeAgentStarter? agentStarter = null,
    TimeProvider? time = null,
    Func<string?>? readDefaultAgent = null,
    IAppDatabase? db = null,
    Func<string, CancellationToken, ValueTask>? closeViewTerminals = null,
    Action<string>? onWorktreeRemoved = null,
    string? defaultWorktreeRoot = null) : IFeature
{
    private const int MaxInspectFactsBytes = 32 * 1024;

    private const string InspectPromptPrefix =
        "You are helping a developer decide what to do with one git worktree. Answer in 2 to 4 plain sentences based strictly on the facts below: state whether it looks safe to remove, whether it should be archived or reviewed first, and the single clearest next step. Do not invent facts.\n\n";

    private readonly IGit _git = git ?? new GitCli();
    private readonly CheckoutWrites _writes = writes ?? new CheckoutWrites();
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public void Register(ICallRegistry calls)
    {
        calls.Read("worktrees", "list", WorktreesJson.Default.Args, WorktreesJson.Default.WorktreeList, async (args, call) =>
        {
            if (routes is not null)
                return await routes.RouteWorktreeAsync("list", WorktreesJson.Default.Args, WorktreesJson.Default.WorktreeList,
                    args, args.Session, null, null, args.ExpectedSource, call, isWrite: false,
                    async root => new WorktreeList((await new WorktreeReader(_git).ReadAsync(root, call.Cancellation)).ToArray()));
            return new WorktreeList((await new WorktreeReader(_git).ReadAsync(SessionPaths.RootOf(sessions, args.Session), call.Cancellation)).ToArray());
        });

        calls.Write("worktrees", "create", WorktreesJson.Default.CreateArgs, WorktreesJson.Default.WorktreeCreateResult,
            async (args, call) =>
            {
                var ops = CreateOperations();
                var result = routes is not null
                    ? await routes.RouteWorktreeAsync("create", WorktreesJson.Default.CreateArgs, WorktreesJson.Default.WorktreeCreateResult,
                        args, args.Session, args.ProjectId, args.Root, args.ExpectedSource, call, isWrite: true,
                        root => _writes.RunAsync(root, () => ops.CreateAsync(root, args.Branch, args.Base, args.CreateBranch, args.Path, call.Cancellation)))
                    : await RunLocalAsync(args.Session, args.Root, call,
                        root => _writes.RunAsync(root, () => ops.CreateAsync(root, args.Branch, args.Base, args.CreateBranch, args.Path, call.Cancellation)));
                return _ => result;
            }, args => OrderKey(args.Session, args.ProjectId, args.Root, args.Path ?? args.Branch));

        calls.Write("worktrees", "remove", WorktreesJson.Default.RemoveArgs, WorktreesJson.Default.WorktreeActionResult,
            async (args, call) =>
            {
                var ops = CreateOperations();
                var result = routes is not null
                    ? await routes.RouteWorktreeAsync("remove", WorktreesJson.Default.RemoveArgs, WorktreesJson.Default.WorktreeActionResult,
                        args, args.Session, args.ProjectId, args.Root, args.ExpectedSource, call, isWrite: true,
                        root => _writes.RunAsync(root, () => ops.RemoveAsync(root, args.Path, args.Force, call.Cancellation)))
                    : await RunLocalAsync(args.Session, args.Root, call,
                        root => _writes.RunAsync(root, () => ops.RemoveAsync(root, args.Path, args.Force, call.Cancellation)));
                return _ => result;
            }, args => OrderKey(args.Session, args.ProjectId, args.Root, args.Path));

        calls.Write("worktrees", "archive", WorktreesJson.Default.ArchiveArgs, WorktreesJson.Default.WorktreeArchiveResult,
            async (args, call) =>
            {
                var ops = CreateOperations();
                var result = routes is not null
                    ? await routes.RouteWorktreeAsync("archive", WorktreesJson.Default.ArchiveArgs, WorktreesJson.Default.WorktreeArchiveResult,
                        args, args.Session, args.ProjectId, args.Root, args.ExpectedSource, call, isWrite: true,
                        root => _writes.RunAsync(root, () => ops.ArchiveAsync(root, args.Path, call.Cancellation)))
                    : await RunLocalAsync(args.Session, args.Root, call,
                        root => _writes.RunAsync(root, () => ops.ArchiveAsync(root, args.Path, call.Cancellation)));
                return _ => result;
            }, args => OrderKey(args.Session, args.ProjectId, args.Root, args.Path));

        calls.Read("worktrees", "inspectHelper", WorktreesJson.Default.InspectHelperArgs, WorktreesJson.Default.WorktreeInspectResult,
            async (args, call) =>
            {
                if (call.Peer is not OwnerPeer) throw new CallFailed("Forbidden.", "forbidden");
                call.Cancellation.ThrowIfCancellationRequested();
                var facts = (args.Facts ?? "").Trim();
                if (facts.Length == 0) throw new CallBadArguments("Worktree facts are required.");
                if (Encoding.UTF8.GetByteCount(facts) > MaxInspectFactsBytes)
                    throw new CallBadArguments("Worktree facts exceed the maximum allowed size.");
                if (utility is null)
                    throw new CallFailed("Helper is unavailable. Check the configured helper provider.", "utility_unavailable");
                var outcome = await utility.CompleteAsync(InspectPromptPrefix + facts, call.Cancellation);
                if (outcome.Status == UtilityStatus.Unavailable)
                {
                    var message = outcome.Reason == "utility_off"
                        ? "Utility model is off. Choose a provider in Settings → Utility model."
                        : "Helper is unavailable. Check the configured helper provider.";
                    throw new CallFailed(message, "utility_unavailable");
                }
                if (outcome.Status != UtilityStatus.Succeeded || string.IsNullOrWhiteSpace(outcome.Text))
                    throw new CallFailed("Helper could not inspect this worktree. Try again when the provider is ready.");
                return new WorktreeInspectResult(outcome.Text.Trim());
            });

        calls.Write("worktrees", "startAgentSession", WorktreesJson.Default.StartAgentSessionArgs, WorktreesJson.Default.StartAgentSessionResult,
            async (args, call) =>
            {
                if (call.Peer is not OwnerPeer) throw new CallFailed("Forbidden.", "forbidden");
                if (routes is not null && await routes.IsRemoteWorktreeTargetAsync(args.Session, args.ProjectId, call.Cancellation))
                {
                    var prepared = routes.PrepareRemoteStartAgentArgs(args, readDefaultAgent, call.Cancellation);
                    var forwarded = await routes.RouteWorktreeAsync("startAgentSession",
                        WorktreesJson.Default.StartAgentSessionArgs, WorktreesJson.Default.StartAgentSessionResult,
                        prepared, prepared.Session, prepared.ProjectId, prepared.ProjectPath ?? prepared.Cwd, prepared.ExpectedSource, call, isWrite: true,
                        _ => throw new InvalidOperationException("Remote startAgentSession must forward."),
                        preserveProjectId: true);
                    return scope =>
                    {
                        scope.Publish(SessionsFeature.RailTopic, forwarded.SessionId,
                            new SessionsFeature.RailChange(forwarded.SessionId), SessionsJson.Default.RailChange);
                        return forwarded;
                    };
                }
                if (agentStarter is null)
                    throw new CallFailed("Starting a worktree agent session is unavailable.", "configuration_unavailable");

                Func<IWriteScope, StartAgentSessionResult>? apply = null;
                if (routes is not null)
                {
                    var routeProjectId = routes.HasProjectRegistry ? args.ProjectId : null;
                    await routes.RouteWorktreeAsync("startAgentSession",
                        WorktreesJson.Default.StartAgentSessionArgs, WorktreesJson.Default.StartAgentSessionResult,
                        args, args.Session, routeProjectId, args.ProjectPath ?? args.Cwd, args.ExpectedSource, call, isWrite: true,
                        _ =>
                        {
                            apply = agentStarter.PrepareStart(args, call);
                            return Task.FromResult(new StartAgentSessionResult("", "", ""));
                        });
                    return apply ?? throw new CallFailed("Could not prepare worktree agent session.");
                }
                return agentStarter.PrepareStart(args, call);
            }, args => OrderKey(args.Session, args.ProjectId, args.ProjectPath, args.Cwd));
    }

    private async Task<T> RunLocalAsync<T>(string? session, string? root, CallContext call, Func<string, Task<T>> execute)
    {
        if (call.Peer is not OwnerPeer) throw new CallFailed("Forbidden.", "forbidden");
        call.Cancellation.ThrowIfCancellationRequested();
        var resolvedRoot = !string.IsNullOrWhiteSpace(session)
            ? SessionPaths.RootOf(sessions, session)
            : !string.IsNullOrWhiteSpace(root) ? root
            : throw new CallBadArguments("A session or root folder is required.");
        return await execute(resolvedRoot);
    }

    private WorktreeOperations CreateOperations() =>
        new(_git, _time, db, closeViewTerminals, onWorktreeRemoved, defaultWorktreeRoot);

    private static string OrderKey(string? session, string? projectId, string? root, string path) =>
        "worktree:" + (session ?? projectId ?? root ?? path);

    internal sealed record Args([property: JsonRequired] string Session,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExpectedSource? ExpectedSource = null);

    internal sealed record CreateArgs(
        [property: JsonRequired] string Branch,
        string? Base = null,
        bool CreateBranch = true,
        string? Path = null,
        string? Root = null,
        string? Session = null,
        string? ProjectId = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExpectedSource? ExpectedSource = null);

    internal sealed record RemoveArgs([property: JsonRequired] string Path, bool Force = false,
        string? Root = null, string? Session = null, string? ProjectId = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExpectedSource? ExpectedSource = null);

    internal sealed record ArchiveArgs([property: JsonRequired] string Path,
        string? Root = null, string? Session = null, string? ProjectId = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExpectedSource? ExpectedSource = null);

    internal sealed record InspectHelperArgs([property: JsonRequired] string Facts,
        string? Session = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExpectedSource? ExpectedSource = null);

    internal sealed record StartAgentSessionArgs(
        [property: JsonRequired] string Title,
        [property: JsonRequired] string Prompt,
        [property: JsonRequired] string Cwd,
        string? ProjectPath = null,
        string? Session = null,
        string? ProjectId = null,
        string? Agent = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExpectedSource? ExpectedSource = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FromMachine = null);

    internal sealed record WorktreeList(Worktree[] Worktrees);
    internal sealed record WorktreeCreateResult(string Message, Worktree Worktree, Worktree[] Worktrees);
    internal sealed record WorktreeActionResult(string Message, Worktree[] Worktrees);
    internal sealed record WorktreeArchiveResult(string Message, string ArchivePath, Worktree[] Worktrees);
    internal sealed record WorktreeInspectResult(string Answer);
    internal sealed record StartAgentSessionResult(string SessionId, string MessageId, string Agent);
}

/// <summary>The arguments and answers for the worktrees socket feature.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(WorktreesFeature.Args))]
[JsonSerializable(typeof(WorktreesFeature.CreateArgs))]
[JsonSerializable(typeof(WorktreesFeature.RemoveArgs))]
[JsonSerializable(typeof(WorktreesFeature.ArchiveArgs))]
[JsonSerializable(typeof(WorktreesFeature.InspectHelperArgs))]
[JsonSerializable(typeof(WorktreesFeature.StartAgentSessionArgs))]
[JsonSerializable(typeof(WorktreesFeature.WorktreeList))]
[JsonSerializable(typeof(WorktreesFeature.WorktreeCreateResult))]
[JsonSerializable(typeof(WorktreesFeature.WorktreeActionResult))]
[JsonSerializable(typeof(WorktreesFeature.WorktreeArchiveResult))]
[JsonSerializable(typeof(WorktreesFeature.WorktreeInspectResult))]
[JsonSerializable(typeof(WorktreesFeature.StartAgentSessionResult))]
internal sealed partial class WorktreesJson : JsonSerializerContext;
