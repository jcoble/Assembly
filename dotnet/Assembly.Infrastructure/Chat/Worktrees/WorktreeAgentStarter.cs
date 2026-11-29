using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Projects;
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
    Func<string, string?>? projectOfSession = null)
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

        var provider = SelectProvider(args.Agent);
        var sessionId = Guid.NewGuid().ToString();
        var clientId = Guid.NewGuid().ToString("N");
        var messageId = OwnerPromptIdentity.MessageId(sessionId, clientId);
        var promptCommandId = OwnerPromptIdentity.CommandId(engine.Machine, sessionId, clientId);

        string? resolvedProjectId = null;
        var candidateProjectId = !string.IsNullOrWhiteSpace(args.ProjectId)
            ? args.ProjectId
            : !string.IsNullOrWhiteSpace(args.Session) ? projectOfSession?.Invoke(args.Session) : null;
        if (!string.IsNullOrWhiteSpace(candidateProjectId) && projects?.Find(candidateProjectId) is { Removed: false, Machine: "local" } localProject)
            resolvedProjectId = localProject.Id;

        var startCommand = new StartSession(provider, null, canonicalCwd, title, null, null, null,
            ManagedCheckout: false, ProjectId: resolvedProjectId);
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
            var started = engine.Commands.ApplyPreparedSessionTitle(scope, startContext, preparedTitle);
            if (!started.Applied)
                throw new CallFailed($"Could not start worktree session: {started.Error}.");

            var promptContext = new CommandContext(promptCommandId, engine.Machine, actor, messageId, 0, 0, now, origin);
            var sent = engine.Commands.ApplyOwnerPrompt(scope, promptContext, preparedPrompt);
            if (!sent.Applied)
                throw new CallFailed($"Could not queue worktree prompt: {sent.Error}.");

            return new WorktreesFeature.StartAgentSessionResult(sessionId, messageId, provider);
        };
    }

    private string SelectProvider(string? requested)
    {
        var configured = launcher.Agents.Where(agent => agent.Invalid() is null).ToArray();
        if (configured.Length == 0)
            throw new CallFailed("No coding agent provider is configured on this machine.", "configuration_unavailable");
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var match = configured.FirstOrDefault(agent => string.Equals(agent.Id, requested.Trim(), StringComparison.Ordinal));
            return match is not null ? match.Id : throw new CallBadArguments("The requested agent provider is not configured on this machine.");
        }
        var preferred = readDefaultAgent?.Invoke();
        if (!string.IsNullOrWhiteSpace(preferred) &&
            configured.FirstOrDefault(agent => string.Equals(agent.Id, preferred, StringComparison.Ordinal)) is { } chosen)
            return chosen.Id;
        return configured[0].Id;
    }
}
