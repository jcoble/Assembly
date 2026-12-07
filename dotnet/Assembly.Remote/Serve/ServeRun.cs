using System.Text.Json;
using Assembly.Application.Features.Projects;
using Assembly.Application.Common.Database;
using Assembly.Infrastructure.Engine.Workflows;
using Microsoft.AspNetCore.Builder;
using Assembly.Engine.Mcp;
using Assembly.Engine.Mcp.Tools;
using Assembly.Infrastructure.Engine.Checkouts;
using Assembly.Infrastructure.Engine.Helpers;
using Assembly.Infrastructure.Engine.Needs;
using Assembly.Application.Common.Calls;
using CallFailed = Assembly.Application.Common.Calls.CallFailed;
using Assembly.Application.Features.Agents;
using Assembly.Infrastructure.Engine.Auth;
using Assembly.Infrastructure.Chat;
using Assembly.Infrastructure.Chat.Files;
using Assembly.Application.Features.Workflows;
using Assembly.Engine.Effects;
using Assembly.Engine.Sessions;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Engine.Titles;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Assembly.Infrastructure.Workflows;
using Assembly.Infrastructure.Persistence;
using Assembly.Application.Common;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Agents;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Agents.OpenAi;
using Assembly.Infrastructure.Security;
using Assembly.Infrastructure.Http;
using Assembly.Infrastructure.Mcp;
using Assembly.Application.Features.Chat.Attachments;
using Assembly.Infrastructure.Chat.Attachments;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Common.Machines;
using Assembly.Infrastructure.Machines;
using Assembly.Domain.Rows;
using Assembly.Application.Features.Chat.AgentCwd;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Chat;
using Assembly.Domain.Sessions;
using Assembly.Infrastructure.Chat.AgentCwd;
using Assembly.Infrastructure.Topics;
using Assembly.Application.Features.Preferences;
using Assembly.Application.Features.Terminal;
using Assembly.Application.Common.Terminals;
using Assembly.Infrastructure.Terminal;
using Assembly.Infrastructure.Git;
using Assembly.Infrastructure.Projects;
using Assembly.Infrastructure.Processes;
using Assembly.Infrastructure.Chat.SourceControl;
using Assembly.Infrastructure.Chat.Worktrees;
using Assembly.Application.Common.GitHub;
using Assembly.Application.Features.Chat.SourceControl.PullRequests;
using Assembly.Infrastructure.Updates;
using Assembly.Infrastructure.Updates.Providers;
using Assembly.Infrastructure.Phone;
using Assembly.Infrastructure.Assistance;
using Assembly.Infrastructure.Resources;
using Assembly.Infrastructure.SourceIntelligence;
using Assembly.Infrastructure.Usage;
using Assembly.Infrastructure.Remote.Forwarding;
using Assembly.Remote.Cli;

namespace Assembly.Remote.Serve;

/// <summary>
/// Runs the remote host: the row store and sessions list, the live hub, the sessions, and the API a desktop copies the
/// rows through, until Ctrl+C. Every session here runs here.
/// </summary>
public static class ServeRun
{
    public static async Task<int> MainAsync(IReadOnlyList<string> args)
    {
        if (ServeOptions.Parse(args) is not { } options)
        {
            Console.Error.WriteLine(ServeOptions.Usage);
            return 2;
        }

        return await RunAsync(options, null, null, null, default);
    }

    internal static async Task<int> RunAsync(ServeOptions options, IAgentLauncher? launcher,
        IEngineEffects? engineEffects, Action<Uri, EngineRuntime>? started, CancellationToken cancellationToken,
        Func<CancellationToken, Task<(string? Path, string? Error)>>? loginShell = null,
        Action<IProgramTerminals>? programTerminals = null)
    {
        Directory.CreateDirectory(options.Home);
        var agents = launcher is null ? AgentsFile.OpenOrSay(options.AgentsFile, Console.Error) : null;
        if (launcher is null && agents is null) return 1;
        // Before the database opens, so a second host on this home writes nothing into the live one's; disposed last.
        using var homeLock = HomeLock.Take(options.Home);
        var token = TokenFile.ReadOrCreate(options.TokenFile);
        var topics = new Topics();
        using var db = AppDatabase.Open(options.Database, TimeProvider.System, topics);
        WorkflowSchema.Open(db);
        var boardOwnerStore = BoardOwnerStore.Open(db, TimeProvider.System);
        var boardQueries = new WorkflowQueries(db);
        var boardTransitions = new WorkflowTransitions(db, TimeProvider.System);
        boardTransitions.Recover();
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessionStore = SessionStore.Open(db, TimeProvider.System, options.Checkouts, summaries);
        var projectStore = new ProjectStore(db, TimeProvider.System);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries, summaryChanged: sessionStore.PublishSummary);
        var closed = RunRecovery.CloseUnfinished(store, hub, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), runsHere: _ => true);
        AdapterLauncher.MoveOldCheckouts(options.Home, options.Checkouts, Console.Out);
        var proxyRegistry = new RuntimeProxyRegistry();
        launcher ??= new AdapterLauncher(agents!, options.Checkouts, new UnclaimedPermissions(), proxyRegistry, isRemoteHost: true);
        using var providerSecrets = new OsSecretStore(
            Path.Combine(options.Home, "secrets", "provider-keys.json"),
            TimeProvider.System,
            OsSecretStore.ShouldUseOsKeyring(options.Home));
        using var providerHttp = OpenAiEndpointClient.CreateSafeHttpClient();
        var openAiSessions = new OpenAiSessionStore(options.Home);
        var boundLauncher = launcher as AdapterLauncher;
        boundLauncher?.BindOpenAiRuntime(providerSecrets, options.Home, providerHttp, TimeProvider.System);
        Func<AgentDescriptor, string, IPermissionPolicy, IAgentLink> startUtility = boundLauncher is not null
            ? (descriptor, temp, policy) => boundLauncher.CreateLink(descriptor, temp, policy)
            : (descriptor, temp, policy) => AgentConnection.Start(descriptor.ToCommand(temp), policy, TranscriptLog.Discard());
        var preferences = new PreferenceStore(db);
        var utility = new AcpUtilityModel(agents is not null ? agents : launcher.Agents, () => preferences.Read("utilityModel"), TimeProvider.System, Console.Out, startUtility);
        await using var work = new BackgroundWork(TimeProvider.System, Console.Out);
        var accountShell = await (loginShell is null ? AccountLoginShell.ReadAsync(cancellationToken) : loginShell(cancellationToken));
        var loginEnv = new LoginEnvironmentSnapshot(accountShell.Path, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), options.Home);
        await loginEnv.RefreshAsync(cancellationToken);
        ConfigTargetIdentity.BindAmbientEnvironment(loginEnv.EnvironmentOverlay);
        if (agents is not null) agents.Reloaded += _ => loginEnv.Invalidate();
        await using var terminals = new TerminalHost(new UnixPtyStarter(), topics, TimeProvider.System, accountShell,
            SessionTerminalFolders.ExistingFolder(options.Checkouts, sessionStore));
        programTerminals?.Invoke(terminals);
        using var hostStop = new CancellationTokenSource();
        var tokens = new McpTokens();
        var endpoint = new McpEndpointReady(tokens);
        var helperCards = new EngineHelperCards(db, TimeProvider.System, Console.Out, sessionStore);
        SessionRegistry? sessions = null;
        WorkflowReceiptServices? workflowReceipts = null;
        EngineRuntime? engine = null;
        GitOperations? gitOperations = null;
        NeedAnswers? answers = null;
        BoardTools? board = null;
        MachinesFeature? machinesFeature = null;
        MachineCalls? ownerMachineCalls = null;
        SessionBranches? branches = null;
        PhoneHost? phone = null;
        SourceIntelligenceFeature? sourceIntelligence = null;
        AgentCwdTracker? agentCwd = null;
        WebApplication? app = null;
        var stopGate = new object();
        Task? stopped = null;
        Task BeginStop()
        {
            lock (stopGate)
            {
                if (stopped is not null) return stopped;
                var waits = answers?.StopWaiting() ?? Task.CompletedTask;
                var runtime = engine?.DisposeAsync().AsTask() ?? Task.CompletedTask;
                endpoint.Stop();
                hostStop.Cancel();
                return stopped = Task.WhenAll(waits, runtime);
            }
        }
        try
        {
            var sessionLimits = new SessionLimits(
                () => SessionLimitPreferences.Depth(preferences.Read("sessions.depthLimit")),
                () => SessionLimitPreferences.Children(preferences.Read("sessions.childLimit")));
            var probeFolder = Path.Combine(options.Home, "probe");
            Directory.CreateDirectory(probeFolder);
            var challenges = new ChallengeBoard();
            bool IsConfiguredProvider(string provider, string account)
            {
                try
                {
                    var capture = ConfigTargetIdentity.Capture(launcher, provider);
                    var current = ConfigTargetIdentity.RequireSameConfiguration(launcher, capture.Descriptor, capture.Environment);
                    return AccountContext.Of(current, key => capture.Environment.GetValueOrDefault(key)) == account;
                }
                catch (CallFailed) { return false; }
            }
            var owningHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var projectRoots = new ProjectRoots(projectStore);
            var cutover = new SessionCutover(db, sessionStore, launcher, options.Checkouts, TimeProvider.System, helperCards: helperCards,
                projectRoots: projectRoots, projectUse: projectRoots, owningHome: owningHome);
            var checkoutWrites = new CheckoutWrites();
            var attachments = new AttachmentStore(options.Attachments);
            var git = new GitCli();
            agentCwd = new AgentCwdTracker(topics, new DiskAgentCwdProbe(git), TimeProvider.System);
            sessionStore.BindCheckoutChanged(agentCwd.OnSessionFolderChanged);
            engine = EngineRuntime.Start(db, topics, TimeProvider.System, sessionLimits,
                cutover: cutover,
                effectsFactory: runtime =>
                {
                    agents?.BindOwner(runtime.Machine, topics);
                    sessions = new SessionRegistry(hub, sessionStore, launcher, TimeProvider.System, Console.Out, work,
                        titler: agents is null ? null : new SessionTitler(sessionStore, store, utility),
                        feed: new EngineFeed(runtime, Console.Out, TimeProvider.System, helperCards, agentCwd),
                        mcp: McpSessionCallbacks.Create(runtime, endpoint, tokens),
                        images: attachments);
                    sessions.BindHelperWorking(helperCards.Working, helperCards.Refresh);
                    sessions.BindNativeSessions(new Assembly.Infrastructure.Engine.Handoff.NativeSessionProducer(db, sessionStore));
                    workflowReceipts = WorkflowReceipts.Create(db, runtime.Machine, sessions);
                    if (engineEffects is not null) return engineEffects;
                    var catalogue = new AgentCatalogue(sessions, probeFolder, TimeProvider.System);
                    var runner = new SignInRunner(challenges, terminals, launcher, probeFolder, TimeProvider.System, Console.Out, preferDeviceMethod: true);
                    var signIn = new SignInEffects(db, runner, launcher, sessions, challenges, runtime, TimeProvider.System);
                    var proofRoot = Path.Combine(options.Home, "workflow-proof");
                    var workspace = new WorkspaceEffects(db, runtime.Commands, runtime.Machine, proofRoot,
                        new WorkflowWorkspace(proofRoot), TimeProvider.System);
                    var commands = new CommandStepEffects(db, runtime.Commands, runtime.Machine, proofRoot, TimeProvider.System,
                        async (folder, ct) => (await new ReceiptCheckout().Capture(folder, ct)).Fingerprint);
                    return new EffectRouter(new AdapterEffects(db, sessions, sessionStore, store))
                        .Add("checkout", new Assembly.Infrastructure.Engine.Checkouts.CheckoutEffects(db, new GitCli(), checkoutWrites, sessions,
                            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "dev", "work", "worktrees")))
                        .Add("probe_provider", new ProviderEffects(db, catalogue, launcher, runtime, TimeProvider.System))
                        .Add("begin_sign_in", signIn)
                        .Add("cancel_sign_in", signIn)
                        .Add("workflow_setup", workspace)
                        .Add("workflow_workspace", workspace)
                        .Add("workflow_command", commands)
                        .Add("workflow_receipt", workflowReceipts.Effects);
                },
                readExpiryMinutes: MessageExpiryPreferences.ReadMinutes, effectsReady: endpoint.Ready,
                isConfiguredProvider: IsConfiguredProvider,
                workflowDispatchFactory: runtime => new WorkflowDispatchPreparation(db, runtime.Commands, runtime.Machine,
                    TimeProvider.System, Path.Combine(options.Home, "workflow-proof")).PrepareAsync,
                effectCompleted: (scope, effectId) =>
                {
                    var childId = scope.QueryFirst("SELECT session_id FROM engine_outbox WHERE id=$id",
                        row => row.IsNull(0) ? null : row.Text(0), new SqlArg("$id", effectId));
                    if (childId is not null) helperCards.Observe(scope, childId);
                });
            var registry = sessions!;
            helperCards.Start(registry.Helpers.Row);
            var gate = new McpGate(engine, sessionLimits, TimeProvider.System);
            answers = new NeedAnswers(gate, engine, registry, TimeProvider.System);
            var localMachine = new LocalMachine(hub, sessionStore, registry, attachments);
            var machines = new MachineSet(localMachine);
            board = new BoardTools(sessionStore, registry, boardTransitions, boardQueries, hostStop.Token);
            var workflowCalls = new Assembly.Infrastructure.Workflows.WorkflowCalls(boardQueries, board.AnswerAsync, mirror: null, ownerStore: boardOwnerStore, connections: null, engine: engine, time: TimeProvider.System);
            machinesFeature = new MachinesFeature(machines, new MachineStatus(topics, []), () => { }, TimeProvider.System);
            ownerMachineCalls = new MachineCalls(engine, TimeProvider.System, launcher, options.Checkouts, answers,
                new Assembly.Infrastructure.Engine.Handoff.NativeHandoffProducer(launcher, sessionStore));
            var mcp = new McpServerHost(tokens, new McpRecorder(engine, gate, TimeProvider.System),
                [new StartSessionTool(gate, () => launcher.Agents.Select(agent => agent.Id).ToArray(), Directory.Exists),
                    new ListSessionsTool(gate), new SendMessageTool(gate), new MessageStatusTool(gate),
                    new AskOwnerTool(gate, answers), new AnswerNeedTool(gate, answers), new ReportTool(gate, workflowReceipts!.Capture),
                    new WorkflowFormatTool(gate), new CheckWorkflowTool(gate, WorkflowLoader.Load), new StartWorkflowTool(gate, WorkflowLoader.Load),
                    new LinkTaskTool(gate), new GetSessionTitleTool(gate), new BoardUpdateTool(gate, board)]);
            var sessionSources = new Assembly.Infrastructure.Engine.Sessions.SessionRowSources(db, sessionStore, machines);
            var door = new EngineDoor(engine, sessionStore, machines, attachments, TimeProvider.System, answers, hub, sessionSources);
            branches = new SessionBranches(cutover, git, Console.Out);
            hub.Committed += branches.RowsCommitted;
            gitOperations = new GitOperations(work, topics, TimeProvider.System, engine.Machine);
            var patches = new GitTextPatch(git);
            var prReader = new PullRequestReader(git, UnavailableGitHubApi.Instance, patches);
            var prWriter = new PullRequestWriter(git, UnavailableGitHubApi.Instance, prReader);
            var sessionGit = new GitSessionOperations(sessionStore, git, prWriter, checkoutWrites, gitOperations, new(git, utility), prReader, db);
            var localFolders = new LocalProjectFolders(git);
            var projectFolders = new ProjectFolderCreation(localFolders, new GitWriter(git), checkoutWrites, gitOperations);
            var gitRoutes = new SourceControlFeature(sessionStore, db, gitOperations, null, null, git, acceptForwardedGitHubToken: true);
            var projectPrReads = new ProjectPullRequestReads(db, projectRoots, sessionSources, engine.Machine, prReader, null, null);
            var projectPrActions = new ProjectPullRequestActions(projectPrReads, gitOperations, sessionGit, null);
            var railEngine = new Assembly.Infrastructure.Engine.Sessions.SessionRailEngineBridge(engine, cutover, db, TimeProvider.System);
            var railMutations = new Assembly.Application.Features.Chat.Sessions.Rail.SessionRailMutations(sessionStore, db, TimeProvider.System,
                projects: null, projectUse: null, railEngine: railEngine, remote: null, recordFirstUse: null,
                stopLocalRuns: registry.CloseSessionsForDeleteAsync, configuredAgents: () => launcher.Agents, owningMachine: engine.Machine);
            var worktreeStarter = new WorktreeAgentStarter(engine, launcher, projects: null, TimeProvider.System,
                () => ReadPreferenceString(preferences, "defaultAgent"),
                sessionId => sessionStore.Get(sessionId)?.ProjectId,
                sessionId => sessionStore.Get(sessionId)?.Agent,
                cutover, db);
            RemoteCliCapturePublisher? capturePublisher = null;
            try
            {
                var installationId = await RemoteCliOwnerIdentity.ReadOrCreateAsync(options.Home, cancellationToken);
                var captureFile = Path.Combine(options.Home, "cli-capture.json");
                var helperCommand = RemoteCliCaptureFactory.Invocation(Environment.ProcessPath, Environment.GetCommandLineArgs()[0], options.Home);
                capturePublisher = new RemoteCliCapturePublisher(launcher, agents, engine.Machine, installationId,
                    options.Home, options.AgentsFile, captureFile, helperCommand, work, loginEnv, Console.Error);
                if (File.Exists(options.AgentsFile))
                    await capturePublisher.PublishAsync(cancellationToken);
            }
            catch (CallFailed error)
            {
                Console.Error.WriteLine($"CLI locator publication unavailable: {error.Reason ?? error.Message}");
            }
            var workflowRecovery = new WorkflowCommandRecovery(db, Path.Combine(options.Home, "workflow-proof"));
            sourceIntelligence = new SourceIntelligenceFeature(db, topics: topics, sessions: sessionStore, log: Console.Out);
            using var usageHttp = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
            using var resourcesFeature = new ResourcesFeature(db, terminals, registry, work, TimeProvider.System, options.Home);
            using var usageFeature = new UsageFeature(db, usageHttp, () => agents is not null ? agents : launcher.Agents, TimeProvider.System);
            var assistanceFeature = new AssistanceFeature(db, utility, TimeProvider.System, hostStop.Token);
            phone = await PhoneHost.StartAsync(PhoneConfig.Load(), db, engine, door, answers, hub, store, sessionStore, summaries,
                attachments, localMachine, terminals, git, checkoutWrites, prReader, topics, TimeProvider.System, Console.Out,
                branches, workflowRecovery, ct: cancellationToken);
            using var capturePublisherHandle = capturePublisher;
            using var providerOpsStore = new ProviderOpsStore(topics, TimeProvider.System);
            var providerSafety = new ProviderSafetyService(db, sessionStore, summaries, registry, terminals, null, null, providerOpsStore.ActiveOpsFor);
            var providerRemoteOps = agents is null ? null : new ProviderRemoteOpsFeature(
                loginEnv, agents, launcher, providerOpsStore, providerSafety, work, options.Home, owningHome, usageHttp, TimeProvider.System,
                registry.PinnedAdapterPaths, capturePublisher is null ? null : () => capturePublisher.ReloadAndPublishAsync(CancellationToken.None),
                closeSessionsAsync: registry.CloseSessionsForDeleteAsync,
                retireProviderAsync: registry.RetireProviderIfIdleAsync);
            using var agentsTranscript = new Assembly.Infrastructure.Transcript.AgentsTranscriptFeature(db, engine, sessionStore, launcher, connections: null, topics: topics, hub: hub);
            app = ApiServer.Build(new ApiServices(hub, sessionStore, machines, attachments, token, mcp, db.Writer, topics,
                [new Assembly.Infrastructure.Engine.Messages.MessagesCalls(engine, db), new EngineCalls(engine, TimeProvider.System, answers, door, workflowRecovery), new Assembly.Infrastructure.Engine.Workflows.WorkflowCalls(engine, resolveProject: project => Assembly.Infrastructure.Engine.Workflows.WorkflowCalls.DefinitionRoot(new ProjectRoots(projectStore), project), projects: projectStore, db: db, time: TimeProvider.System, proofRoot: Path.Combine(options.Home, "workflow-proof")), new SessionTitleCalls(engine, sessionStore), new Assembly.Infrastructure.Engine.Sessions.SessionOpenCalls(db, engine, sessionStore, machines), agentsTranscript, new Assembly.Infrastructure.Transcript.ProviderImportFeature(db, engine, sessionStore, launcher, TimeProvider.System), new Assembly.Infrastructure.Transcript.ProviderConversationDiscoveryFeature(db, engine, launcher), new Assembly.Infrastructure.SessionContext.SessionContextFeature(db, engine, store, sessionStore, attachments, new DiskPathProbe(), owningHome, options.Attachments), ownerMachineCalls,
                    sourceIntelligence, phone.AdminCalls, resourcesFeature, usageFeature, assistanceFeature, new ProvidersFeature(challenges, localEngineMachine: engine.Machine, signOut: new ProviderSignOutService(launcher, registry, engine, TimeProvider.System)), new ProviderRuntimeCalls(engine.Machine, agents, secrets: providerSecrets, adapters: registry, openAiSessions: openAiSessions, openAiHttp: providerHttp, probeFolder: probeFolder, time: TimeProvider.System), new ProviderProxyCalls(registry: proxyRegistry), new InstalledCalls(launcher, TimeProvider.System), new RemoteCliLocatorCalls(() => capturePublisher?.Current!), .. (capturePublisher is null ? Array.Empty<IFeature>() : [capturePublisher]), .. (providerRemoteOps is null ? Array.Empty<IFeature>() : [providerRemoteOps]), new TerminalFeature(terminals), new ProcessesFeature(db, engine, sessionStore, projectStore, terminals, TimeProvider.System, trustedRemoteHost: true), workflowCalls,
                    new RowsFeature(hub, store, sessionStore, machines, new DiskPathProbe(), owningHome, sessionSources), new SessionsFeature(sessionStore, machines, sessionSources, projectRoots, engine.Machine, owningHome, remoteFolders: localFolders, mutations: railMutations),
                    new SendFeature(sessionStore, machines, hub, door), new Assembly.Application.Features.Chat.Sessions.Drafts.DraftsFeature(door), new ConfigFeature(sessionStore, machines, door), machinesFeature,
                    new AttachmentsFeature(sessionStore, machines, Path.Combine(options.Home, "staging", "attachments"), sessionSources),
                    new FilesFeature(sessionStore, new FileOwner(sessionStore, db), work, sources: sessionSources),
                    new WorktreesFeature(sessionStore, git, checkoutWrites, gitRoutes, utility, worktreeStarter, TimeProvider.System,
                        () => ReadPreferenceString(preferences, "defaultAgent"), db,
                        (folder, ct) => CloseViewTerminalsInFolderAsync(terminals, folder, ct), agentCwd.OnFolderDeleted,
                        Path.Combine(owningHome, "dev", "work", "worktrees")),
                    new AgentCwdFeature(agentCwd),
                    gitRoutes, new SourceControlWrites(sessionStore, git, checkoutWrites, TimeProvider.System, gitRoutes, branches),
                    new PullRequestsFeature(sessionStore, prReader, gitRoutes, projectPrReads, git, checkoutWrites, acceptForwardedGitHubToken: true), new FoldersFeature(localFolders),
                    new GitProjectOperations(gitOperations, projectFolders, sessionGit, gitRoutes, projectPrActions, acceptForwardedGitHubToken: true)],
                board, Engine: engine), options.Port, out _);
            using var stopping = app.Lifetime.ApplicationStopping.Register(() => { _ = BeginStop(); });
            await app.StartAsync(cancellationToken);
            var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            endpoint.Listening(address);
            Console.WriteLine($"listening on {address}");
            Console.WriteLine($"home:  {options.Home}");
            Console.WriteLine($"token: in {options.TokenFile}");
            if (closed > 0) Console.WriteLine($"closed {closed} turn(s) the last run left unfinished");
            started?.Invoke(address, engine);
            await app.WaitForShutdownAsync(cancellationToken);
            return 0;
        }
        finally
        {
            var stopping = BeginStop();
            if (phone is not null) await phone.DisposeAsync();
            if (sourceIntelligence is not null) await sourceIntelligence.DisposeAsync();
            if (app is not null)
            {
                await app.StopAsync(CancellationToken.None);
                await app.DisposeAsync();
            }
            if (answers is not null) await answers.DisposeAsync();
            if (ownerMachineCalls is not null) await ownerMachineCalls.DisposeAsync();
            await stopping;
            if (board is not null) await board.DisposeAsync();
            if (gitOperations is not null) await gitOperations.DisposeAsync();
            if (machinesFeature is not null) await machinesFeature.DisposeAsync();
            await helperCards.DisposeAsync();
            if (sessions is not null) await sessions.DisposeAsync();
            if (agentCwd is not null) await agentCwd.DisposeAsync();
            if (branches is not null) await branches.DisposeAsync();
        }
    }

    private static ValueTask CloseViewTerminalsInFolderAsync(TerminalHost terminals, string folder, CancellationToken ct)
    {
        var resolvedFolder = FolderViews.Resolved(folder);
        return terminals.CloseMatchingOwnersAsync(info =>
        {
            if (info.Command is not null || !FolderView.IsView(info.Owner)) return false;
            var resolvedCwd = FolderViews.Resolved(info.Cwd);
            if (FolderViews.Overlap(resolvedCwd, resolvedFolder, FolderViews.DefaultPathComparison)) return true;
            var viewFolder = FolderViews.Resolved(FolderView.Parse(info.Owner!).Folder);
            return FolderViews.Overlap(viewFolder, resolvedFolder, FolderViews.DefaultPathComparison);
        }, ct);
    }

    private static string? ReadPreferenceString(PreferenceStore preferences, string key)
    {
        if (preferences.Read(key) is not { } raw) return null;
        try { using var doc = JsonDocument.Parse(raw); return doc.RootElement.ValueKind == JsonValueKind.String ? doc.RootElement.GetString() : null; }
        catch (JsonException) { return null; }
    }
}
