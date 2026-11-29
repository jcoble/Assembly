using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Projects;
using Assembly.Application.Features.Terminal;
using Assembly.Engine;
using Assembly.Engine.Contracts;
using Assembly.Engine.Sessions;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Engine.Sessions;
using Assembly.Infrastructure.Remote;

namespace Assembly.Infrastructure.Processes;

/// <summary>
/// Owner-only runtime process inspection (<c>processes/listRuntimeContexts</c>), safe single-PID termination
/// (<c>processes/kill</c>), and standalone Run session creation (<c>sessions/createRunSession</c>) across local and
/// connected remote machines with <see cref="ExpectedSource"/> guards.
/// </summary>
internal sealed class ProcessesFeature(
    IAppDatabase db,
    EngineRuntime engine,
    SessionStore sessions,
    ProjectStore projects,
    TerminalHost localTerminals,
    TimeProvider time,
    IProcessRuntime? runtime = null,
    MachineForward? forward = null,
    RemoteConnections? connections = null,
    bool trustedRemoteHost = false) : IFeature
{
    private const string RunAgentId = "run";
    private const int MaxRunSessionTitleLength = 200;

    private readonly IProcessRuntime _runtime = runtime ?? new UnixProcessRuntime(
        time: time,
        trustDiscoveredForKill: trustedRemoteHost);

    public void Register(ICallRegistry calls)
    {
        calls.Read("processes", "listRuntimeContexts",
            ProcessesJson.Default.ListRuntimeContextsArgs,
            ProcessesJson.Default.IReadOnlyListRuntimeContext,
            ListRuntimeContextsAsync);
        calls.Write("processes", "kill",
            ProcessesJson.Default.KillProcessArgs,
            ProcessesJson.Default.ProcessKillResult,
            KillProcessAsync);
        calls.Write("sessions", "createRunSession",
            ProcessesJson.Default.CreateRunSessionArgs,
            ProcessesJson.Default.CreateRunSessionResult,
            CreateRunSessionAsync);
    }

    private async Task<IReadOnlyList<RuntimeContext>> ListRuntimeContextsAsync(
        ListRuntimeContextsArgs args,
        CallContext call)
    {
        RequireOwner(call);
        var expected = ResolveExpectedSource(args.ExpectedSource, call);
        var route = await ResolveRouteAsync(args.Machine, args.Session, call.Cancellation);

        if (route.RemoteMachine is { } remoteName)
        {
            var target = await CaptureRemoteAsync(remoteName, route.SessionId, expected, call);
            var authorizedRemoteRoots = AuthorizedRemoteWorkspaceRoots(remoteName, target.Owner.Engine, call.Cancellation);
            var allowedProjects = FilterAuthorizedProjects(args.Projects, authorizedRemoteRoots);
            if (allowedProjects.Count == 0)
            {
                target.EnsureCurrent();
                return [];
            }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(
                call.Cancellation, call.SourceGuard?.Changed ?? CancellationToken.None);
            var forwarded = args with
            {
                Projects = allowedProjects,
                Machine = null,
                Session = null,
                ExpectedSource = new ExpectedSource(target.Owner.Engine, 0, null)
            };
            var answer = await ForwardCallAsync(
                target,
                "processes",
                "listRuntimeContexts",
                JsonSerializer.SerializeToElement(forwarded, ProcessesJson.Default.ListRuntimeContextsArgs),
                isWrite: false,
                call,
                stop.Token);
            var contexts = answer.Deserialize(ProcessesJson.Default.IReadOnlyListRuntimeContext)
                ?? throw new CallFailed("The owning machine returned an invalid process list.");
            target.EnsureCurrent();
            return contexts;
        }

        BindLocalGuard(route.SessionId, expected, call);
        var scanTargets = trustedRemoteHost
            ? FilterValidScanProjects(args.Projects)
            : FilterAuthorizedProjects(args.Projects, AuthorizedLocalWorkspaceRoots(call.Cancellation));
        if (scanTargets.Count == 0) return [];
        var result = await _runtime.ListRuntimeContextsAsync(scanTargets, call.Cancellation);
        call.SourceGuard?.EnsureCurrent();
        return result;
    }

    private async Task<Func<IWriteScope, ProcessKillResult>> KillProcessAsync(
        KillProcessArgs args,
        CallContext call)
    {
        RequireOwner(call);
        var expected = ResolveExpectedSource(args.ExpectedSource, call);
        var route = await ResolveRouteAsync(args.Machine, args.Session, call.Cancellation);

        if (route.RemoteMachine is { } remoteName)
        {
            var target = await CaptureRemoteAsync(remoteName, route.SessionId, expected, call);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(
                call.Cancellation, call.SourceGuard?.Changed ?? CancellationToken.None);
            var forwarded = args with
            {
                Machine = null,
                Session = null,
                ExpectedSource = new ExpectedSource(target.Owner.Engine, 0, null)
            };
            var answer = await ForwardCallAsync(
                target,
                "processes",
                "kill",
                JsonSerializer.SerializeToElement(forwarded, ProcessesJson.Default.KillProcessArgs),
                isWrite: true,
                call,
                stop.Token);
            var remoteResult = answer.Deserialize(ProcessesJson.Default.ProcessKillResult)
                ?? throw new CallFailed("The owning machine returned an invalid process termination reply.");
            try { target.EnsureCurrent(); }
            catch (Exception) { throw new CallUncertain(target.Owner.Engine); }
            return _ => remoteResult;
        }

        BindLocalGuard(route.SessionId, expected, call);
        var localResult = await _runtime.KillProcessAsync(
            args.Pid,
            args.ExpectedCommand,
            () => AuthorizedLocalWorkspaceRoots(call.Cancellation),
            LocalTerminalPids,
            call.Cancellation);
        call.SourceGuard?.EnsureCurrent();
        return _ => localResult;
    }

    private async Task<Func<IWriteScope, CreateRunSessionResult>> CreateRunSessionAsync(
        CreateRunSessionArgs args,
        CallContext call)
    {
        RequireOwner(call);
        var expected = ResolveExpectedSource(args.ExpectedSource, call);
        var route = await ResolveRouteAsync(args.Machine, args.Session, call.Cancellation);

        var rawCwd = args.Cwd?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(rawCwd) ||
            rawCwd.Contains('\0') ||
            !Path.IsPathFullyQualified(rawCwd) ||
            HasParentTraversalSegment(rawCwd))
            throw new CallBadArguments("A full working folder path without '..' segments is required to create a run session.");
        var rawTitle = args.Title ?? "";
        if (rawTitle.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new CallBadArguments("A run session title must be a single line.");
        var title = rawTitle.Trim();
        if (title.Length > MaxRunSessionTitleLength)
            throw new CallBadArguments($"A run session title must be {MaxRunSessionTitleLength} characters or fewer.");
        if (title.Length == 0) title = "Run";
        var stackId = string.IsNullOrWhiteSpace(args.StackId) ? null : args.StackId.Trim();

        if (route.RemoteMachine is { } remoteName)
        {
            var target = await CaptureRemoteAsync(remoteName, route.SessionId, expected, call);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(
                call.Cancellation, call.SourceGuard?.Changed ?? CancellationToken.None);
            string? remoteProjectId = null;
            if (!string.IsNullOrWhiteSpace(args.ProjectId))
            {
                var savedProject = projects.Get(args.ProjectId.Trim());
                if (savedProject is { RemovedAt: null } &&
                    savedProject.Machine == remoteName &&
                    IsPathAuthorizedByRoots(ProcessListenersParser.NormalizePath(rawCwd), [savedProject.RootPath]))
                    remoteProjectId = savedProject.Id;
            }
            var forwarded = args with
            {
                Cwd = rawCwd,
                Title = title,
                StackId = stackId,
                Machine = null,
                Session = null,
                ProjectId = remoteProjectId,
                ExpectedSource = new ExpectedSource(target.Owner.Engine, 0, null)
            };
            var answer = await ForwardCallAsync(
                target,
                "sessions",
                "createRunSession",
                JsonSerializer.SerializeToElement(forwarded, ProcessesJson.Default.CreateRunSessionArgs),
                isWrite: true,
                call,
                stop.Token);
            var remoteCreated = answer.Deserialize(ProcessesJson.Default.CreateRunSessionResult)
                ?? throw new CallFailed("The owning machine returned an invalid run session reply.");
            if (string.IsNullOrWhiteSpace(remoteCreated.SessionId) || remoteCreated.Facts is not { } facts)
                throw new CallFailed("The owning machine did not certify the created run session.", "configuration_unavailable");

            // Record the remote facade immediately on Desktop so RoutedTerminals and the rail see it at once.
            await target.Owner.Machine.AcceptCreatedRunSessionAsync(
                remoteCreated.SessionId,
                facts,
                remoteCreated.ProjectId ?? remoteProjectId,
                target.Owner.Binding,
                target.Owner.Socket,
                target.Live,
                stop.Token);

            try { target.EnsureCurrent(); }
            catch (Exception) { throw new CallUncertain(target.Owner.Engine); }

            var publicRemote = new CreateRunSessionResult(
                remoteCreated.SessionId,
                remoteName,
                remoteCreated.Folder,
                remoteCreated.Title,
                remoteCreated.StackId);
            return _ => publicRemote;
        }

        BindLocalGuard(route.SessionId, expected, call);
        var canonicalCwd = ProcessListenersParser.NormalizePath(Path.GetFullPath(rawCwd));
        if (!Directory.Exists(canonicalCwd))
            throw new CallFailed($"This run session's folder does not exist: {canonicalCwd}");

        string? matchedProjectId = null;
        if (!string.IsNullOrWhiteSpace(args.ProjectId))
        {
            var project = projects.Get(args.ProjectId.Trim());
            if (project is { RemovedAt: null, Machine: "local" } &&
                IsPathAuthorizedByRoots(canonicalCwd, [project.RootPath]))
            {
                matchedProjectId = project.Id;
            }
        }

        var sessionId = Guid.NewGuid().ToString("D");
        var start = new StartSession(
            RunAgentId,
            null,
            canonicalCwd,
            title,
            null,
            null,
            null,
            null,
            ManagedCheckout: false,
            ProjectId: matchedProjectId,
            Checkout: null);
        var preparedTitle = EngineCommands.PrepareSessionTitle(start);
        var localFacts = new SessionsFeature.CreatedSessionFacts(
            engine.Machine,
            RunAgentId,
            null,
            canonicalCwd,
            ManagedCheckout: false,
            RepoUrl: canonicalCwd,
            IsBare: false);
        var created = new CreateRunSessionResult(
            sessionId,
            Machine: null,
            Folder: canonicalCwd,
            Title: title,
            StackId: stackId,
            ProjectId: matchedProjectId,
            Facts: localFacts);

        // Commit the run session, settle it to idle (compatible with EffectTransitions.Confirm when the start
        // effect completes), and record checkout_root in the single calls.Write AtomicWriter transaction so
        // TerminalHost/RoutedTerminals see Location.Ready immediately after commit.
        return scope =>
        {
            call.Cancellation.ThrowIfCancellationRequested();
            call.SourceGuard?.EnsureCurrent();
            var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
            var startContext = new CommandContext(
                Guid.NewGuid(),
                engine.Machine,
                new EngineActor(ActorKind.Window, "owner"),
                sessionId,
                0,
                0,
                nowMs,
                new CommandOrigin("desktop", null, null));
            var applied = engine.Commands.ApplyPreparedSessionTitle(scope, startContext, preparedTitle);
            if (!applied.Applied)
                throw new CallFailed($"Could not create run session: {applied.Error ?? "refused"}");
            var idleContext = new CommandContext(
                Guid.NewGuid(),
                engine.Machine,
                new EngineActor(ActorKind.System, "run_session"),
                sessionId,
                applied.Version,
                applied.Epoch,
                nowMs,
                new CommandOrigin("desktop", null, null));
            var settled = engine.Commands.Apply(scope, idleContext, new SetSessionState("idle", null, null));
            if (!settled.Applied)
                throw new CallFailed($"Could not ready run session: {settled.Error ?? "refused"}");
            sessions.SetCheckout(scope, sessionId, canonicalCwd, null);
            return created;
        };
    }

    private IReadOnlyList<string> AuthorizedLocalWorkspaceRoots(CancellationToken ct)
    {
        var roots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in db.Query(
            "SELECT root_path FROM projects WHERE machine='local' AND removed_at IS NULL",
            row => row.Text(0),
            ct))
        {
            var normalized = ProcessListenersParser.NormalizePath(path);
            if (normalized.Length > 0) roots.Add(normalized);
        }
        foreach (var path in db.Query(
            "SELECT folder FROM engine_session WHERE machine=$machine AND holder='local' AND state<>'foreign'",
            row => row.Text(0),
            ct,
            new SqlArg("$machine", engine.Machine)))
        {
            var normalized = ProcessListenersParser.NormalizePath(path);
            if (normalized.Length > 0) roots.Add(normalized);
        }
        foreach (var terminal in localTerminals.List())
        {
            var normalized = ProcessListenersParser.NormalizePath(terminal.Cwd);
            if (normalized.Length > 0) roots.Add(normalized);
        }
        return [.. roots];
    }

    private IReadOnlyList<string> AuthorizedRemoteWorkspaceRoots(
        string remoteName,
        string remoteEngine,
        CancellationToken ct)
    {
        var roots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in db.Query(
            "SELECT root_path FROM projects WHERE machine=$machine AND removed_at IS NULL",
            row => row.Text(0),
            ct,
            new SqlArg("$machine", remoteName)))
        {
            var normalized = ProcessListenersParser.NormalizePath(path);
            if (normalized.Length > 0) roots.Add(normalized);
        }
        foreach (var path in db.Query("""
            SELECT json_extract(r.row_json,'$.folder') FROM engine_mirror_row r JOIN engine_mirror m
              ON m.machine=r.machine AND m.generation=r.generation
            WHERE r.machine=$engine AND r.entity_kind='session' AND m.state='live'
              AND json_extract(r.row_json,'$.holder')='local' AND json_extract(r.row_json,'$.state')<>'foreign'
            """,
            row => row.IsNull(0) ? null : row.Text(0),
            ct,
            new SqlArg("$engine", remoteEngine)))
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            var normalized = ProcessListenersParser.NormalizePath(path);
            if (normalized.Length > 0) roots.Add(normalized);
        }
        return [.. roots];
    }

    private static IReadOnlyList<RuntimeContextProject> FilterValidScanProjects(
        IReadOnlyList<RuntimeContextProject>? supplied)
    {
        if (supplied is not { Count: > 0 }) return [];
        var valid = new List<RuntimeContextProject>(supplied.Count);
        foreach (var project in supplied)
        {
            var rawPath = project.Path?.Trim() ?? "";
            if (rawPath.Length == 0 || rawPath.Contains('\0') || HasParentTraversalSegment(rawPath)) continue;
            valid.Add(project);
        }
        return valid;
    }

    private static IReadOnlyList<RuntimeContextProject> FilterAuthorizedProjects(
        IReadOnlyList<RuntimeContextProject>? supplied,
        IReadOnlyList<string> authorizedRoots)
    {
        if (supplied is not { Count: > 0 } || authorizedRoots.Count == 0) return [];
        var filtered = new List<RuntimeContextProject>(supplied.Count);
        foreach (var project in supplied)
        {
            var rawPath = project.Path?.Trim() ?? "";
            if (rawPath.Length == 0 || rawPath.Contains('\0') || HasParentTraversalSegment(rawPath)) continue;
            var normalized = ProcessListenersParser.NormalizePath(rawPath);
            if (IsPathAuthorizedByRoots(normalized, authorizedRoots))
                filtered.Add(project);
        }
        return filtered;
    }

    private static bool IsPathAuthorizedByRoots(string normalizedPath, IReadOnlyList<string> authorizedRoots)
    {
        if (string.IsNullOrWhiteSpace(normalizedPath) || normalizedPath == "/") return false;
        foreach (var root in authorizedRoots)
        {
            var normalizedRoot = ProcessListenersParser.NormalizePath(root);
            if (string.IsNullOrWhiteSpace(normalizedRoot) || normalizedRoot == "/") continue;
            if (ProcessListenersParser.IsPathWithin(normalizedPath, normalizedRoot)) return true;
            var worktreeMatch = ProcessListenersParser.MatchProjectForCwd(
                normalizedPath,
                [new RuntimeContextProject(normalizedRoot, Path.GetFileName(normalizedRoot), normalizedRoot)]);
            if (worktreeMatch is not null) return true;
        }
        return false;
    }

    private static bool HasParentTraversalSegment(string path) =>
        path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => segment == "..");

    private IReadOnlyList<int> LocalTerminalPids() =>
        localTerminals.List().Where(info => info.ExitCode is null && info.Pid > 1).Select(info => info.Pid).ToArray();

    private static void RequireOwner(CallContext call)
    {
        if (call.Peer is not OwnerPeer) throw new CallFailed("Forbidden.", "forbidden");
        call.Cancellation.ThrowIfCancellationRequested();
        call.Closed.ThrowIfCancellationRequested();
    }

    private static ExpectedSource? ResolveExpectedSource(ExpectedSource? argsSource, CallContext call)
    {
        if (argsSource is not null && call.ExpectedSource is not null && argsSource != call.ExpectedSource)
            throw new CallBadArguments("The process source arguments contradict the frame.");
        return argsSource ?? call.ExpectedSource;
    }

    private sealed record RouteTarget(string? RemoteMachine, string? SessionId);

    private async Task<RouteTarget> ResolveRouteAsync(string? machineArg, string? sessionArg, CancellationToken ct)
    {
        var explicitMachine = string.IsNullOrWhiteSpace(machineArg) ||
            string.Equals(machineArg.Trim(), "local", StringComparison.OrdinalIgnoreCase)
            ? null
            : machineArg.Trim();
        var sessionId = string.IsNullOrWhiteSpace(sessionArg) ? null : sessionArg.Trim();

        if (sessionId is null)
            return new RouteTarget(explicitMachine, null);

        var session = sessions.Get(sessionId);
        if (session is null && connections is not null)
        {
            try { await connections.RecordFirstUseAsync(db, sessions, sessionId, ct); }
            catch (CallFailed error) when (error.Reason == "source_changed") { }
            session = sessions.Get(sessionId);
        }
        if (session is null)
            throw new CallFailed("unknown session", "not_found");

        var sessionMachine = string.IsNullOrWhiteSpace(session.Machine) ? null : session.Machine;
        if (explicitMachine is not null && !string.Equals(explicitMachine, sessionMachine, StringComparison.Ordinal))
            throw new CallBadArguments("The selected machine contradicts the session's owning machine.");

        return new RouteTarget(sessionMachine, sessionId);
    }

    private void BindLocalGuard(string? sessionId, ExpectedSource? expected, CallContext call)
    {
        if (expected is not null &&
            (expected.Machine != engine.Machine || expected.Generation != 0 || expected.RouteMachine is not null))
            throw SourceChanged();

        void EnsureLocal()
        {
            if (db.QueryFirst("SELECT machine_id FROM engine_meta WHERE singleton=1", row => row.Text(0), default) != engine.Machine)
                throw SourceChanged();
            if (sessionId is not null)
            {
                if (sessions.Get(sessionId) is not { Machine: null })
                    throw SourceChanged();
                if (db.QueryFirst("SELECT machine FROM engine_session WHERE id=$id", row => row.Text(0), default,
                        new SqlArg("$id", sessionId)) is { } owner && owner != engine.Machine)
                    throw SourceChanged();
            }
        }

        call.SourceGuard = new LocalSourceGuard(EnsureLocal);
        EnsureLocal();
    }

    private sealed record RemoteTarget(
        RemoteConnections.ProjectOwner Owner,
        EngineMirror.LiveMirrorBinding Live,
        Action EnsureCurrent);

    private async Task<RemoteTarget> CaptureRemoteAsync(
        string routeName,
        string? sessionId,
        ExpectedSource? expected,
        CallContext call)
    {
        if (expected is not null && expected.RouteMachine != routeName)
            throw SourceChanged();
        if (forward is null || connections is null)
            throw new CallFailed("This host does not own that machine.", "wrong_machine");

        var matches = db.Query(
            "SELECT machine,generation FROM engine_mirror WHERE name=$name AND state='live' LIMIT 2",
            row => new ExpectedSource(row.Text(0), row.Long(1), routeName),
            call.Cancellation,
            new SqlArg("$name", routeName));
        if (matches.Count != 1 || (expected is not null && matches[0] != expected))
            throw SourceChanged();

        var source = await connections.CaptureSessionOpenSourceAsync(db, matches[0], call.Cancellation);
        var owner = await connections.CaptureProjectOwnerAsync(routeName, call.Cancellation);
        if (owner.Engine != matches[0].Machine ||
            !ReferenceEquals(owner.Machine, source.Machine) ||
            !ReferenceEquals(owner.Binding, source.Live.OwnerBinding))
            throw SourceChanged();

        void EnsureCurrent()
        {
            connections.RequireProjectOwner(owner, call.Cancellation);
            source.EnsureCurrent();
            if (sessionId is not null && sessions.Get(sessionId)?.Machine != routeName)
                throw SourceChanged();
        }

        EnsureCurrent();
        call.SourceGuard = SessionRowSources.CapturedRemote(
            sessionId ?? $"processes:{routeName}",
            owner.Machine,
            source.Live,
            EnsureCurrent);
        return new RemoteTarget(owner, source.Live, EnsureCurrent);
    }

    private async Task<JsonElement> ForwardCallAsync(
        RemoteTarget target,
        string feature,
        string method,
        JsonElement args,
        bool isWrite,
        CallContext call,
        CancellationToken ct)
    {
        target.EnsureCurrent();
        try
        {
            return await forward!.CallAsync(
                target.Owner.Engine,
                feature,
                method,
                args,
                bulk: false,
                ct,
                target.Owner.Socket,
                target.Owner.Binding,
                target.Live);
        }
        catch (OperationCanceledException) when (!call.Cancellation.IsCancellationRequested &&
            call.SourceGuard?.Changed.IsCancellationRequested == true)
        {
            throw SourceChanged();
        }
        catch (MachineUnreachable error) when (isWrite && error.MayHaveBeenSent)
        {
            throw new CallUncertain(target.Owner.Engine);
        }
    }

    private static CallFailed SourceChanged() => new("The selected machine source changed.", "source_changed");

    private sealed class LocalSourceGuard(Action ensureCurrent) : IExpectedSourceGuard
    {
        public CancellationToken Changed => CancellationToken.None;
        public void EnsureCurrent() => ensureCurrent();
        public void Dispose() { }
    }
}
