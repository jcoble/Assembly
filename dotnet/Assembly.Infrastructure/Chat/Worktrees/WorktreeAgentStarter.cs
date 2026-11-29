using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Projects;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Engine;
using Assembly.Engine.Contracts;
using Assembly.Engine.Messages;
using Assembly.Engine.Sessions;
using Assembly.Infrastructure.Engine;

namespace Assembly.Infrastructure.Chat.Worktrees;

/// <summary>
/// Starts a new coding agent session anchored directly to a chosen worktree checkout folder and atomically queues its
/// initial prompt via Engine commands, selecting only among the user's configured providers on the owning machine.
/// </summary>
internal sealed class WorktreeAgentStarter(
    EngineRuntime engine,
    IAgentLauncher launcher,
    IProjectRoots? projects,
    TimeProvider time,
    Func<string?>? readDefaultAgent = null,
    Func<string, string?>? projectOfSession = null,
    Func<string, string?>? agentOfSession = null,
    SessionCutover? cutover = null,
    IAppDatabase? db = null)
{
    public Func<IWriteScope, WorktreesFeature.StartAgentSessionResult> PrepareStart(
        WorktreesFeature.StartAgentSessionArgs args, CallContext call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var title = (args.Title ?? "").Trim();
        if (title.Length is 0 or > 120 || title.IndexOfAny(['\r', '\n', '\0', '\u0085', '\u2028', '\u2029']) >= 0)
            throw new CallBadArguments("Session title must be one line of 1 to 120 characters.");

        var prompt = (args.Prompt ?? "").Trim();
        if (prompt.Length is 0 or > 16000)
            throw new CallBadArguments("Initial prompt must contain 1 to 16000 characters.");

        if (string.IsNullOrWhiteSpace(args.Cwd) || !Path.IsPathFullyQualified(args.Cwd) ||
            args.Cwd.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]).Any(part => part is "." or ".."))
            throw new CallBadArguments("Worktree checkout folder must be an absolute path.");

        var canonicalCwd = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args.Cwd));
        if (!Directory.Exists(canonicalCwd))
            throw new CallFailed("The worktree folder no longer exists on disk.");
        launcher.ValidateFolder(canonicalCwd);

        var sessionAgent = !string.IsNullOrWhiteSpace(args.Session) ? agentOfSession?.Invoke(args.Session) : null;
        var provider = SelectProvider(args.Agent, sessionAgent, allowRequestedFallback: !string.IsNullOrWhiteSpace(args.FromMachine));
        var sessionId = Guid.NewGuid().ToString();
        var clientId = Guid.NewGuid().ToString("N");
        var messageId = OwnerPromptIdentity.MessageId(sessionId, clientId);
        var promptCommandId = OwnerPromptIdentity.CommandId(engine.Machine, sessionId, clientId);

        string? resolvedProjectId = null;
        string? resolvedRepoUrl = null;
        Action<IWriteScope, CommandContext, StartSession>? projectStart = null;
        var candidateProjectId = !string.IsNullOrWhiteSpace(args.ProjectId)
            ? args.ProjectId.Trim()
            : !string.IsNullOrWhiteSpace(args.Session) ? projectOfSession?.Invoke(args.Session) : null;
        if (!string.IsNullOrWhiteSpace(candidateProjectId))
        {
            if (projects is not null)
            {
                if (projects.Find(candidateProjectId) is { Removed: false, Machine: "local" } localProject)
                {
                    resolvedProjectId = localProject.Id;
                    resolvedRepoUrl = localProject.RootPath;
                }
            }
            else if (!string.IsNullOrWhiteSpace(args.FromMachine) && cutover is not null)
            {
                resolvedProjectId = candidateProjectId;
                resolvedRepoUrl = !string.IsNullOrWhiteSpace(args.ProjectPath) && Path.IsPathFullyQualified(args.ProjectPath)
                    ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(args.ProjectPath))
                    : null;
                var fromMachine = args.FromMachine;
                var remoteProjectId = resolvedProjectId;
                projectStart = (scope, startContext, start) =>
                    cutover.ProjectRemoteWorktreeStart(scope, startContext, start, fromMachine, remoteProjectId, canonicalCwd);
            }
        }

        var startCommand = new StartSession(provider, null, canonicalCwd, title, null, null, null,
            RepoUrl: resolvedRepoUrl, ManagedCheckout: false, ProjectId: resolvedProjectId);
        var preparedTitle = EngineCommands.PrepareSessionTitle(startCommand);
        var preparedPrompt = OwnerPromptFingerprint.Prepare(engine.Machine,
            new SendOwnerPrompt(sessionId, prompt, clientId, [], 0), call.Cancellation);

        return scope =>
        {
            call.Cancellation.ThrowIfCancellationRequested();
            call.SourceGuard?.EnsureCurrent();
            var now = time.GetUtcNow().ToUnixTimeMilliseconds();
            var actor = new EngineActor(ActorKind.Window, "owner");
            var origin = new CommandOrigin("desktop", null, "worktrees");

            var startContext = new CommandContext(Guid.NewGuid(), engine.Machine, actor, sessionId, 0, 0, now, origin);
            var started = engine.Commands.ApplyPreparedSessionTitle(scope, startContext, preparedTitle, projectStart: projectStart);
            if (!started.Applied)
                throw new CallFailed($"Could not start worktree session: {started.Error}.");

            var promptContext = new CommandContext(promptCommandId, engine.Machine, actor, messageId, 0, 0, now, origin);
            var sent = engine.Commands.ApplyOwnerPrompt(scope, promptContext, preparedPrompt);
            if (!sent.Applied)
                throw new CallFailed($"Could not queue worktree prompt: {sent.Error}.");

            scope.Publish(SessionsFeature.RailTopic, sessionId,
                new SessionsFeature.RailChange(sessionId), SessionsJson.Default.RailChange);
            return new WorktreesFeature.StartAgentSessionResult(sessionId, messageId, provider);
        };
    }

    private string SelectProvider(string? requested, string? sessionAgent, bool allowRequestedFallback)
    {
        var configured = launcher.Agents.Where(agent => agent.Invalid() is null).ToArray();
        if (configured.Length == 0)
            throw new CallFailed("No coding agent provider is configured on this machine.", "configuration_unavailable");
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var match = configured.FirstOrDefault(agent => string.Equals(agent.Id, requested.Trim(), StringComparison.Ordinal));
            if (match is not null) return match.Id;
            if (!allowRequestedFallback)
                throw new CallBadArguments("The requested agent provider is not configured on this machine.");
        }
        if (!string.IsNullOrWhiteSpace(sessionAgent) &&
            configured.FirstOrDefault(agent => string.Equals(agent.Id, sessionAgent.Trim(), StringComparison.Ordinal)) is { } fromSession)
            return fromSession.Id;
        var preferred = readDefaultAgent?.Invoke();
        if (!string.IsNullOrWhiteSpace(preferred) &&
            configured.FirstOrDefault(agent => string.Equals(agent.Id, preferred.Trim(), StringComparison.Ordinal)) is { } chosen)
            return chosen.Id;
        if (db is not null &&
            db.QueryFirst("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='engine_provider'", row => row.Long(0), CancellationToken.None) > 0)
        {
            var signedIn = db.Query("""
                SELECT provider FROM engine_provider
                WHERE machine=$machine AND auth_state='signed_in' AND installation<>'missing'
                ORDER BY updated_ms DESC, provider
                """, row => row.Text(0), CancellationToken.None, new SqlArg("$machine", engine.Machine));
            foreach (var id in signedIn)
                if (configured.FirstOrDefault(agent => string.Equals(agent.Id, id, StringComparison.Ordinal)) is { } ready)
                    return ready.Id;
        }
        return configured[0].Id;
    }
}
