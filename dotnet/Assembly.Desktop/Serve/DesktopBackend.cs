using Assembly.Application.Features.Projects;
using Assembly.Application.Common.Database;
using Assembly.Infrastructure.Engine.Workflows;
using Assembly.Engine.Mcp;
using Assembly.Engine.Mcp.Tools;
using Assembly.Infrastructure.Engine.Checkouts;
using Assembly.Infrastructure.Engine.Helpers;
using Assembly.Infrastructure.Engine.Needs;
using Assembly.Infrastructure.Engine.Relays;
using Assembly.Application.Common.Calls;
using CallFailed = Assembly.Application.Common.Calls.CallFailed;
using Assembly.Application.Features.Agents;
using Assembly.Infrastructure.Engine.Auth;
using Assembly.Infrastructure.Chat;
using System.Text.Json;
using Assembly.Engine.Effects;
using Assembly.Engine.Sessions;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Engine.Titles;
using Assembly.Application.Features.Workflows;
using Assembly.Infrastructure.Workflows;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Assembly.Infrastructure.Persistence;
using Assembly.Application.Common;
using Assembly.Application.Common.Agents;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Http;
using Assembly.Infrastructure.Mcp;
using Assembly.Application.Features.Chat.Attachments;
using Assembly.Infrastructure.Browser;
using Assembly.Infrastructure.Chat.Attachments;
using Assembly.Infrastructure.Chat.Files;
using Assembly.Infrastructure.Chat.Worktrees;
using Assembly.Infrastructure.Chat.SourceControl;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Common.Machines;
using Assembly.Infrastructure.Machines;
using Assembly.Domain.Rows;
using Assembly.Application.Features.Chat.AgentCwd;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Chat;
using Assembly.Domain.Sessions;
using Assembly.Infrastructure.Chat.AgentCwd;
using Assembly.Infrastructure.Diagnostics;
using Assembly.Infrastructure.Remote;
using Assembly.Infrastructure.Remote.Install;
using Assembly.Infrastructure.Topics;
using Assembly.Application.Features.Preferences;
using Assembly.Infrastructure.Clock;
using Assembly.Application.Features.Terminal;
using Assembly.Application.Common.Terminals;
using Assembly.Infrastructure.Terminal;
using Assembly.Infrastructure.Updates;
using Assembly.Infrastructure.Updates.Providers;
using Assembly.Infrastructure.Git;
using Assembly.Infrastructure.Native;
using Assembly.Infrastructure.Projects;
using Assembly.Infrastructure.Processes;
using Assembly.Infrastructure.Phone;
using Assembly.Application.Features.Chat.SourceControl.PullRequests;

namespace Assembly.Desktop.Serve;

/// <summary>
/// The desktop backend, running: the row store and sessions list in <c>home/assembly.db</c>, the live hub, the local
/// sessions and the API. Port 0 picks a free port (for tests).
/// </summary>
public sealed partial class DesktopBackend : IAsyncDisposable
{
    private readonly Func<Task> _beginStop;
    private readonly Assembly.Infrastructure.Notion.NotionCalls _notion;
    private readonly NeedAnswers _answers;
    private readonly EngineHelperCards _helperCards;
    private readonly MachineCalls _ownerMachineCalls;
    private readonly MachineRelay _relay;
    private readonly SignInRelay _signInRelay;
    private readonly AppDatabase _db;
    private readonly BoardTools _board;
    private readonly CancellationTokenSource _hostStop;
    private readonly RemoteWorkflowMirror? _boardMirror;
    private readonly Topics _topics;
    private readonly Topics.Subscription? _boardMachines;
    private readonly LiveHub _hub;
    private readonly SessionRegistry _sessions;
    private readonly BackgroundWork _work;
    private readonly RemoteConnections _connections;
    private readonly WebApplication _app;
    private System.Runtime.CompilerServices.StrongBox<bool> _windowGone = new();
    private readonly FileStream _homeLock;
    private readonly TurnActivity _activity;
    private readonly MachinesFeature _machinesFeature;
    private readonly TerminalHost _terminals;
    private readonly RoutedTerminals _routedTerminals;
    private readonly HttpClient _cliHttp;
    private readonly GitOperations _gitOperations;
    private readonly ProviderRuntimeSubscriptions _providerRuntimeSubscriptions;
    private readonly RemoteReleaseJobs _remoteReleases;
    private readonly HttpClient _releaseHttp;
    private readonly DesktopSettingsFeatures _settingsFeatures;
    private readonly DesktopGitHub _github;
    private readonly PhoneHost _phone;

    private DesktopBackend(FileStream homeLock, AppDatabase db, LiveHub hub, SessionRegistry sessions, BackgroundWork work, RemoteConnections connections,
        WebApplication app, TurnActivity activity, MachinesFeature machinesFeature, TerminalHost terminals, RoutedTerminals routedTerminals, BoardTools board, RemoteWorkflowMirror? boardMirror, Topics topics, Topics.Subscription? boardMachines, CancellationTokenSource hostStop, Func<Task> beginStop, NeedAnswers answers, EngineHelperCards helperCards, MachineCalls ownerMachineCalls, MachineRelay relay, HttpClient cliHttp, GitOperations gitOperations, ProviderRuntimeSubscriptions providerRuntimeSubscriptions, RemoteReleaseJobs remoteReleases, HttpClient releaseHttp, SignInRelay signInRelay, Assembly.Infrastructure.Notion.NotionCalls notion, DesktopSettingsFeatures settingsFeatures, DesktopGitHub github, PhoneHost phone)
    {
        _phone = phone;
        _notion = notion;
        _settingsFeatures = settingsFeatures;
        _github = github;
        _cliHttp = cliHttp;
        _gitOperations = gitOperations;
        _providerRuntimeSubscriptions = providerRuntimeSubscriptions;
        _remoteReleases = remoteReleases;
        _releaseHttp = releaseHttp;
        _beginStop = beginStop;
        _answers = answers;
        _helperCards = helperCards;
        _ownerMachineCalls = ownerMachineCalls;
        _relay = relay;
        _signInRelay = signInRelay;
        _homeLock = homeLock;
        _terminals = terminals;
        _routedTerminals = routedTerminals;
        _board = board;
        _hostStop = hostStop;
        _boardMirror = boardMirror;
        _topics = topics;
        _boardMachines = boardMachines;
        _machinesFeature = machinesFeature;
        _connections = connections;
        _db = db;
        _hub = hub;
        _sessions = sessions;
        _work = work;
        _app = app;
        _activity = activity;
        Address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
    }

    /// <summary>Where the API listens, as <c>http://127.0.0.1:port</c>.</summary>
    public Uri Address { get; }
    internal Uri? PhoneAddress => _phone.Address;

    /// <summary>Whether App Nap is held, while any turn runs.</summary>
    internal bool ActivityHeld => _activity.Held;

    /// <summary>How many of its background works are still running.</summary>
    internal int BackgroundRunning => _work.Running;
    internal RemoteConnections Connections => _connections;

    /// <summary>
    /// Starts local serving independently of saved connection attempts. A supplied remote is a direct test endpoint;
    /// production startup imports SSH settings with savedRemote. Utility CLIs name new sessions.
    /// </summary>
    public static async Task<DesktopBackend> StartAsync(string home, string token, int port, IAgentLauncher launcher, TextWriter log, RemoteConfig? remote = null,
        RemoteTunnel? tunnel = null, (string Claude, string Codex)? utilityClis = null, SavedMachine? savedRemote = null,
        IEngineEffects? engineEffects = null, Action<EngineRuntime>? engineStarted = null, AgentsFile? agentsFile = null,
        Func<CancellationToken, Task<(string? Path, string? Error)>>? loginShell = null,
        Action<IProgramTerminals>? programTerminals = null)
    {
        Directory.CreateDirectory(home);
        // Before the database opens, so a second backend on this home writes nothing into the live one's; released if
        // the start fails, so the home isn't left locked.
        var homeLock = HomeLock.Take(home);
        try
        {
            return await StartAsync(homeLock, home, token, port, launcher, log, remote, tunnel, utilityClis, savedRemote, engineEffects, engineStarted, agentsFile, loginShell, programTerminals);
        }
        catch
        {
            homeLock.Dispose();
            throw;
        }
    }

    internal static async Task<DesktopBackend> StartAsync(FileStream homeLock, string home, string token, int port, IAgentLauncher launcher, TextWriter log,
        RemoteConfig? remote, RemoteTunnel? tunnel, (string Claude, string Codex)? utilityClis, SavedMachine? savedRemote,
        IEngineEffects? engineEffects, Action<EngineRuntime>? engineStarted, AgentsFile? agentsFile,
        Func<CancellationToken, Task<(string? Path, string? Error)>>? loginShell, Action<IProgramTerminals>? programTerminals, IAppInstall? givenInstall = null)
    {
        var database = Path.Combine(home, "assembly.db");
        var topics = new Topics();
        var db = AppDatabase.Open(database, TimeProvider.System, topics);
        EngineRuntime? engine = null;
        WebApplication? app = null;
        SessionRegistry? sessions = null;
        WorkflowReceiptServices? workflowReceipts = null;
        BackgroundWork? work = null;
        LiveHub? hub = null;
        SessionBranches? branches = null;
        RemoteConnections? connections = null;
        SignInRelay? signInRelay = null;
        MachinesFeature? machinesFeature = null;
        TerminalHost? terminals = null;
        RoutedTerminals? routedTerminals = null;
        BoardTools? board = null;
        RemoteWorkflowMirror? boardMirror = null;
        Topics.Subscription? boardMachines = null;
        CancellationTokenSource? hostStop = null;
        NeedAnswers? answers = null;
        EngineHelperCards? helperCards = null;
        MachineCalls? ownerMachineCalls = null;
        MachineRelay? relay = null;
        HttpClient? cliHttp = null;
        GitOperations? gitOperations = null;
        ProviderRuntimeSubscriptions? providerRuntimeSubscriptions = null;
        RemoteReleaseJobs? remoteReleases = null;
        HttpClient? releaseHttp = null;
        Assembly.Infrastructure.Notion.NotionCalls? notion = null;
        DesktopSettingsFeatures? settingsFeatures = null;
        DesktopGitHub? github = null;
        IDisposable? handoffGit = null;
        PhoneHost? phone = null;
        IDisposable? agentsTranscript = null;
        ProviderOpsStore? providerOpsStore = null;
        Topics.Subscription? terminalActivitySub = null;
        Action? notifyActivityChanged = null;
        Action<string>? notifyRemoteCaughtUp = null;
        var applyBarrier = new ApplyBarrier();
        Assembly.Infrastructure.Remote.Forwarding.UsProxyCoordinator? usProxy = null;
        AgentCwdTracker? agentCwd = null;
        AgentCwdRemoteBridge? agentCwdBridge = null;
        var activity = new TurnActivity();
        var tokens = new McpTokens();
        var endpoint = new McpEndpointReady(tokens);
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
                hostStop?.Cancel();
                return stopped = Task.WhenAll(waits, runtime);
            }
        }
        try
        {
            WorkflowSchema.Open(db);
            var boardOwnerStore = BoardOwnerStore.Open(db, TimeProvider.System);
            var preferences = new PreferenceStore(db);
            hostStop = new CancellationTokenSource();
            cliHttp = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
            settingsFeatures = new DesktopSettingsFeatures(home, db, launcher, agentsFile, cliHttp, hostStop.Token, log);
            var utility = settingsFeatures.UtilityModel;
            var sessionLimits = new SessionLimits(
                () => SessionLimitPreferences.Depth(preferences.Read("sessions.depthLimit")),
                () => SessionLimitPreferences.Children(preferences.Read("sessions.childLimit")));
            var boardQueries = new WorkflowQueries(db, remote?.Name);
            var boardTransitions = new WorkflowTransitions(db, TimeProvider.System);
            boardTransitions.Recover();
            // After the database opens, so a database the rename can't copy first stops with the checkouts left alone, and
            // before the API starts, so no session makes a checkout in sessions/ first.
            var checkouts = Path.Combine(home, "sessions");
            AdapterLauncher.MoveOldCheckouts(home, checkouts, log);
            var store = RowStore.Open(db);
            // Filled before recovery, whose closing rows go through the hub and so update it.
            var summaries = SessionSummaries.Load(store);
            var sessionStore = SessionStore.Open(db, TimeProvider.System, checkouts, summaries);
            var projectStore = new ProjectStore(db, TimeProvider.System);
            var projectRoots = new ProjectRoots(projectStore);
            sessionStore.BindProjects(projectRoots);
            projectStore.BindChanged(sessionStore.ProjectChanged);
            // App Nap is held while any session has a run open; HasLocalRunOpen isolates local tool/count queries.
            bool HasLocalRunOpen() => summaries.AnyRunOpenWhere(id => sessionStore.Get(id) is not { Machine: not null });
            hub = new LiveHub(store, topics: topics, summaries: summaries, summaryChanged: session =>
            {
                sessionStore.PublishSummary(session);
                activity.Hold(summaries.AnyRunOpen);
                notifyActivityChanged?.Invoke();
            });
            var closed = RunRecovery.CloseUnfinished(store, hub, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                runsHere: session => sessionStore.Get(session) is not { Machine: not null });
            if (closed > 0)
                log.WriteLine($"closed {closed} turn(s) the last run left unfinished");
            // Loading the summaries tells nobody; existing open runs still hold App Nap.
            activity.Hold(summaries.AnyRunOpen);
            work = new BackgroundWork(TimeProvider.System, log);
            var attachments = new AttachmentStore(Path.Combine(home, "attachments"));
            var profiles = new MachineStore(db);
            var status = new MachineStatus(topics, []);

            var clock = new BackendClock(topics, TimeProvider.System, work);
            var accountShell = await (loginShell is null ? AccountLoginShell.ReadAsync(default) : loginShell(default));
            var loginEnv = new LoginEnvironmentSnapshot(accountShell.Path, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), home);
            await loginEnv.RefreshAsync(hostStop.Token);
            ConfigTargetIdentity.BindAmbientEnvironment(loginEnv.EnvironmentOverlay);
            if (agentsFile is not null) agentsFile.Reloaded += _ => loginEnv.Invalidate();
            terminals = new TerminalHost(new UnixPtyStarter(), topics, TimeProvider.System, accountShell, SessionTerminalFolders.ExistingFolder(checkouts, sessionStore, projectRoots));
            programTerminals?.Invoke(terminals);
            var probeFolder = Path.Combine(home, "probe");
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
            helperCards = new EngineHelperCards(db, TimeProvider.System, log, sessionStore);
            var owningHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var cutover = new SessionCutover(db, sessionStore, launcher, checkouts, TimeProvider.System, helperCards: helperCards,
                projectRoots: projectRoots, projectUse: projectRoots, owningHome: owningHome);
            var checkoutWrites = new CheckoutWrites();
            github = new DesktopGitHub(home, db, cliHttp);
            var git = new GitCli(tokenProvider: github.GitTokenProvider);
            agentCwd = new AgentCwdTracker(topics, new DiskAgentCwdProbe(git), TimeProvider.System);
            sessionStore.BindCheckoutChanged(agentCwd.OnSessionFolderChanged);
            handoffGit = Assembly.Infrastructure.Engine.Handoff.HandoffGit.Bind(git);
            engine = EngineRuntime.Start(db, topics, TimeProvider.System, sessionLimits,
                cutover: cutover,
                effectsFactory: runtime =>
                {
                    agentsFile?.BindOwner(runtime.Machine, topics);
                    sessions = new SessionRegistry(hub, sessionStore, launcher, TimeProvider.System, log, work,
                        titler: utilityClis is not null
                            ? new SessionTitler(sessionStore, store, utility)
                            : null,
                        feed: new EngineFeed(runtime, log, TimeProvider.System, helperCards, agentCwd),
                        mcp: McpSessionCallbacks.Create(runtime, endpoint, tokens),
                        images: attachments);
                    sessions.BindHelperWorking(helperCards.Working, helperCards.Refresh);
                    sessions.BindNativeSessions(new Assembly.Infrastructure.Engine.Handoff.NativeSessionProducer(db, sessionStore));
                    workflowReceipts = WorkflowReceipts.Create(db, runtime.Machine, sessions);
                    if (engineEffects is not null) return engineEffects;
                    var catalogue = new AgentCatalogue(sessions, probeFolder, TimeProvider.System);
                    var runner = new SignInRunner(challenges, terminals, launcher, probeFolder, TimeProvider.System, log);
                    var signIn = new SignInEffects(db, runner, launcher, sessions, challenges, runtime, TimeProvider.System);
                    var proofRoot = Path.Combine(home, "workflow-proof");
                    var workspace = new WorkspaceEffects(db, runtime.Commands, runtime.Machine, proofRoot,
                        new WorkflowWorkspace(proofRoot, git), TimeProvider.System, git);
                    var commands = new CommandStepEffects(db, runtime.Commands, runtime.Machine, proofRoot, TimeProvider.System,
                        async (folder, ct) => (await new ReceiptCheckout(git).Capture(folder, ct)).Fingerprint);
                    return new EffectRouter(new AdapterEffects(db, sessions, sessionStore, store))
                        .Add("checkout", new Assembly.Infrastructure.Engine.Checkouts.CheckoutEffects(db, git, checkoutWrites, sessions,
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
                    TimeProvider.System, Path.Combine(home, "workflow-proof")).PrepareAsync,
                effectCompleted: (scope, effectId) =>
                {
                    var childId = scope.QueryFirst("SELECT session_id FROM engine_outbox WHERE id=$id",
                        row => row.IsNull(0) ? null : row.Text(0), new SqlArg("$id", effectId));
                    if (childId is not null) helperCards.Observe(scope, childId);
                    notifyActivityChanged?.Invoke();
                });
            var registry = sessions!;
            helperCards.Start(registry.Helpers.Row);
            var gate = new McpGate(engine, sessionLimits, TimeProvider.System);
            answers = new NeedAnswers(gate, engine, registry, TimeProvider.System);
            var localMachine = new LocalMachine(hub, sessionStore, registry, attachments);
            var machines = new MachineSet(localMachine);
            machinesFeature = new MachinesFeature(machines, status, clock.Start, TimeProvider.System, store: profiles,
                connection: (name, connect, cancel) => connections!.ConnectionAsync(name, connect, cancel));
            engineStarted?.Invoke(engine);
            var remoteHistoryStore = new Assembly.Application.Features.Chat.Rows.History.RemoteHistoryStore(db);
            var remoteHistorySync = new RemoteHistorySync(remoteHistoryStore, topics, TimeProvider.System, log);
            connections = new RemoteConnections(profiles, db.Writer, machines, status, hub, sessionStore, topics, log,
                machinesFeature, helperCards.Refresh,
                open: remote is null ? null : (profile, cancel) =>
                {
                    cancel.ThrowIfCancellationRequested();
                    return Task.FromResult<(RemoteConfig, IAsyncDisposable?)>((remote, tunnel));
                }, mirrored: (scope, machine) =>
                {
                    helperCards.Mirrored(scope, machine);
                    scope.Publish(SessionsFeature.RailTopic, $"machine:{machine}",
                        new SessionsFeature.RailChange($"machine:{machine}"), SessionsJson.Default.RailChange);
                }, acceptanceEngine: engine, historySync: remoteHistorySync);
            connections.RemoteCaughtUp = machine => notifyRemoteCaughtUp?.Invoke(machine);
            var providerPolicies = new ProviderPolicyStore(preferences, db.Writer);
            if (agentsFile is not null)
                providerPolicies.MigrateFromAgentsIfNeeded(agentsFile.ToArray());
            // Follows GitHub's redirect to the release asset, which the shared client deliberately doesn't.
            releaseHttp = new HttpClient(new SocketsHttpHandler { UseCookies = false });
            var releaseFeed = new RemoteReleaseFeed(releaseHttp);
            var remoteShell = new RemoteReleaseShell();
            var updateProgress = new UpdateProgress(status);
            var remoteReleaseInstall = new RemoteReleaseInstall(releaseFeed, remoteShell, TimeProvider.System, Assembly.Infrastructure.Socket.BackendBuild.Version,
                UpdateSources.Checkout is { } checkout ? new CheckoutPackages(remoteShell, CheckoutBuild.For(checkout, home)) : null, updateProgress);
            var localReleaseTools = agentsFile is null ? null : new LocalReleaseTools(releaseFeed, new ThisMachineShell(), agentsFile.Path, Path.Combine(home, "adapters"),
                () => HasLocalRunOpen(), updateProgress: updateProgress, pinnedBundles: registry.PinnedAdapterPaths, wantProviders: () => string.Join(',', providerPolicies.ReadProvisioned()));
            remoteReleases = new RemoteReleaseJobs(remoteReleaseInstall,
                connections.SavedProfile, (name, ct) => connections.ConnectionAsync(name, true, ct), releaseFeed, localReleaseTools);
            connections.Start(savedRemote ?? (remote is null ? null : new SavedMachine(remote.Name, remote.Name)));
            // Direct test endpoints use the same owner; their callers historically expect routing ready on return.
            var startupName = savedRemote?.Name ?? remote?.Name;
            if (startupName is not null) await connections.ReadyAsync(startupName);
            var startup = connections.StartupSnapshot(startupName);
            board = new BoardTools(sessionStore, registry, boardTransitions, boardQueries, hostStop.Token);
            boardMirror = startup is { } connected ? new RemoteWorkflowMirror(startupName!, () => connections.StartupSnapshot(startupName)?.Config,
                boardQueries, boardTransitions, connected.Unreachable) : null;
            if (boardMirror is not null)
                boardMirror.AnswerDelivered += (sessionId, runId) =>
                    connections.StartupSnapshot(boardMirror.Name)?.Machine.WatchRun(sessionId, runId);
            var workflowCalls = new Assembly.Infrastructure.Workflows.WorkflowCalls(boardQueries, board.AnswerAsync, boardMirror, boardOwnerStore, connections, engine, TimeProvider.System);
            clock.Ticked += machinesFeature.Tick;
            boardMachines = boardMirror is null ? null : topics.Subscribe("machines", null, _ =>
            {
                foreach (var item in status.Items)
                    if (item.Name == boardMirror.Name && item.Reachable) boardMirror.Reconnect();
                clock.Start();
            }, (_, json) =>
            {
                // A removed machine is published as null; the mirror only follows its own machine's reachability.
                var item = JsonSerializer.Deserialize(json, SessionsJson.Default.MachineItem);
                if (item is not null && item.Name == boardMirror.Name && item.Reachable) boardMirror.Reconnect();
            });
            boardMirror?.Reconnect();
            var machineForward = new MachineForward(machine => connections.ByEngineMachine(db, machine));
            signInRelay = new SignInRelay(machineForward, connections, engine, db);
            var starts = new MachineStarts(engine, machineForward, connections, sessionLimits, TimeProvider.System);
            var foreignStubs = new ForeignStubs(engine, connections, machineForward, TimeProvider.System);
            relay = new MachineRelay(engine, machineForward, connections, topics, TimeProvider.System, log, answers);
            ownerMachineCalls = new MachineCalls(engine, TimeProvider.System, launcher, checkouts, answers,
                new Assembly.Infrastructure.Engine.Handoff.NativeHandoffProducer(launcher, sessionStore));
            var mcp = new McpServerHost(tokens, new McpRecorder(engine, gate, TimeProvider.System),
                [new StartSessionTool(gate, () => launcher.Agents.Select(agent => agent.Id).ToArray(), Directory.Exists, new McpMachineStarts(starts)),
                    new ListSessionsTool(gate), new SendMessageTool(gate, foreignStubs.EnsureAsync), new MessageStatusTool(gate),
                    new AskOwnerTool(gate, answers), new AnswerNeedTool(gate, answers), new ReportTool(gate, workflowReceipts!.Capture),
                    new WorkflowFormatTool(gate), new CheckWorkflowTool(gate, WorkflowLoader.Load), new StartWorkflowTool(gate, WorkflowLoader.Load),
                    new LinkTaskTool(gate), new GetSessionTitleTool(gate), new BoardUpdateTool(gate, board)]);
            var sessionSources = new Assembly.Infrastructure.Engine.Sessions.SessionRowSources(db, sessionStore, machines, connections, remoteHistorySync);
            var door = new EngineDoor(engine, sessionStore, machines, attachments, TimeProvider.System, answers, hub, sessionSources);
            var notionHttp = new Assembly.Infrastructure.Notion.NotionHttp(cliHttp);
            var notionSettings = new Assembly.Application.Features.Notion.NotionSettings(db, new Assembly.Infrastructure.Security.MacKeychain(), notionHttp, TimeProvider.System);
            notionHttp.Bind(notionSettings);
            var notionCache = new Assembly.Application.Features.Notion.NotionCache(db, notionSettings);
            var notionEdits = new Assembly.Application.Features.Notion.NotionEdits(db, notionSettings, notionHttp);
            notion = new Assembly.Infrastructure.Notion.NotionCalls(notionSettings, new Assembly.Infrastructure.Notion.NotionOAuth(cliHttp, notionSettings, TimeProvider.System), new Assembly.Infrastructure.Notion.NotionDetailReader(notionHttp), notionCache, new Assembly.Infrastructure.Notion.NotionRefresh(notionHttp, notionCache, notionSettings, TimeProvider.System), notionEdits, new Assembly.Infrastructure.Notion.NotionImageUpload(Path.Combine(home, "staging", "notion"), notionHttp, notionSettings, notionEdits));
            var appBundle = AppUpdate.BundleOf(AppContext.BaseDirectory);
            IAppInstall? appInstall = givenInstall ?? (appBundle is null || UpdateSources.Checkout is not null || Assembly.Infrastructure.Socket.BackendBuild.Version is not { } appVersion ? null : new AppUpdate(new(appBundle, home, database, appVersion),
                releaseFeed, activity.WhenIdleAsync, () => activity.Held, AppUpdate.StartHelperAsync, AppSwap.Window, status.QuitWindow, updateProgress));
            var updateSource = UpdateSources.ForHost(cliHttp, TimeProvider.System, remoteReleases, home: home, app: appInstall);
            (int Runs, int Terminals) LocalCounts() => (
                summaries.Snapshot().Count(kv => (kv.Value.RunId is not null || kv.Value.Background > 0 || kv.Value.PendingAsk) && sessionStore.Get(kv.Key) is not { Machine: not null }),
                terminals.List().Count(t => t.ExitCode is null));
            var lifecycle = CreateLifecycleServices(db, sessionStore, summaries, registry, machines, profiles, status, terminals, connections,
                machineForward, engine, topics, loginEnv, agentsFile, launcher, providerPolicies, applyBarrier, updateProgress,
                releaseFeed, remoteReleaseInstall, remoteReleases, localReleaseTools, appInstall, updateSource, work, cliHttp, log, home, owningHome, LocalCounts);
            providerOpsStore = lifecycle.ProviderOpsStore;
            var updates = lifecycle.Updates;
            terminalActivitySub = lifecycle.TerminalActivitySub;
            notifyActivityChanged = () => { var c = LocalCounts(); status.SetLocalActivity(c.Runs, c.Terminals); updates.NotifyActivityChanged(); };
            notifyRemoteCaughtUp = lifecycle.Provisioning.OnRemoteCaughtUpAsync;
            foreach (var (activeRemote, _) in connections.ActiveMachines()) lifecycle.Provisioning.OnRemoteCaughtUpAsync(activeRemote);
            var cliUpdates = new UpdateCalls(launcher, engine.Machine, cliHttp, TimeProvider.System, hostStop.Token,
                (machine, ct) => connections.CliLocator(db, machine, ct), new RemoteCliClient(cliHttp, TimeProvider.System));
            branches = new SessionBranches(cutover, git, log);
            hub.Committed += branches.RowsCommitted;
            gitOperations = new GitOperations(work, topics, TimeProvider.System, engine.Machine);
            var patches = new GitTextPatch(git);
            var prReader = new PullRequestReader(git, github.Api, patches);
            var prWriter = new PullRequestWriter(git, github.Api, prReader);
            var sessionGit = new GitSessionOperations(sessionStore, git, prWriter, checkoutWrites, gitOperations, new(git, utility), prReader, db);
            var localFolders = new LocalProjectFolders(git);
            var projectWriter = new GitWriter(git);
            var projectFolders = new ProjectFolderCreation(localFolders, projectWriter, checkoutWrites, gitOperations);
            var projectCoordinator = new NewProjectCoordinator(projectStore, db, localFolders, projectWriter, checkoutWrites, gitOperations, connections, github.GitTokenProvider);
            providerRuntimeSubscriptions = new ProviderRuntimeSubscriptions(topics, connections.CaptureMirrorOwners);
            var gitRoutes = new SourceControlFeature(sessionStore, db, gitOperations, machineForward, connections, git, projectRoots, github.GitTokenProvider);
            var projectPrReads = new ProjectPullRequestReads(db, projectRoots, sessionSources, engine.Machine, prReader, machineForward, connections);
            var projectPrActions = new ProjectPullRequestActions(projectPrReads, gitOperations, sessionGit, machineForward);
            var fileOwners = new FileOwner(sessionStore, db, projectRoots);
            routedTerminals = new RoutedTerminals(terminals, sessionStore, machines, topics, work,
                recordFirstUse: (session, ct) => connections.RecordFirstUseAsync(db, sessionStore, session, ct), projects: projectRoots);
            agentCwdBridge = new AgentCwdRemoteBridge(topics,
                ct => db.Query("SELECT name FROM engine_mirror WHERE state='live'", r => r.Text(0), ct),
                (machine, ct) => OpenRemoteAgentCwdAsync(connections, machine, ct), TimeProvider.System, log);
            var railEngine = new Assembly.Infrastructure.Engine.Sessions.SessionRailEngineBridge(engine, cutover, db, TimeProvider.System);
            var remoteRail = new Assembly.Infrastructure.Engine.Sessions.RemoteSessionRail(connections, db);
            var railMutations = new Assembly.Application.Features.Chat.Sessions.Rail.SessionRailMutations(sessionStore, db, TimeProvider.System,
                projectRoots, projectRoots, railEngine, remoteRail,
                (session, ct) => connections.RecordFirstUseAsync(db, sessionStore, session, ct),
                registry.CloseSessionsForDeleteAsync, () => launcher.Agents, engine.Machine);
            var projectCleanup = new Assembly.Infrastructure.Engine.Sessions.ProjectSessionCleanup(railMutations, db, remoteRail, routedTerminals.CloseProjectViewTerminalsAsync);
            var worktreeStarter = new WorktreeAgentStarter(engine, launcher, projectRoots, TimeProvider.System,
                () => ReadPreferenceString(preferences, "defaultAgent"),
                sessionId => sessionStore.Get(sessionId)?.ProjectId, sessionId => sessionStore.Get(sessionId)?.Agent, cutover, db);
            var workflowRecovery = new WorkflowCommandRecovery(db, Path.Combine(home, "workflow-proof"));
            settingsFeatures.BindSourceIntelligence(topics, sessionStore, machineForward, connections);
            settingsFeatures.AttachRuntime(terminals, registry, work);
            phone = await PhoneHost.StartAsync(PhoneConfig.Load(), db, engine, door, answers, hub, store, sessionStore, summaries,
                attachments, localMachine, terminals, git, checkoutWrites, prReader, topics, TimeProvider.System, log, branches, workflowRecovery, connections);
            var agentsTranscriptFeature = new Assembly.Infrastructure.Transcript.AgentsTranscriptFeature(db, engine, sessionStore, launcher, connections, topics, hub);
            agentsTranscript = agentsTranscriptFeature;
            var (proxyCoordinator, proxyFeature) = CreateUsProxy(engine.Machine, preferences, connections, db, machineForward, log);
            usProxy = proxyCoordinator;
            app = ApiServer.Build(new ApiServices(hub, sessionStore, machines, attachments, token, mcp, db.Writer, topics,
                [.. settingsFeatures.All, proxyFeature, phone.AdminCalls, new NativeFeature(TimeProvider.System), notion, github.Feature, new Assembly.Infrastructure.Remote.SshHostsFeature(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), cliUpdates, updates, lifecycle.ProviderOpsFeature, new InstalledCalls(launcher, TimeProvider.System), new ProviderRuntimeCalls(engine.Machine, agentsFile, machineForward, providerRuntimeSubscriptions, settingsFeatures.ProviderSecrets, registry, settingsFeatures.OpenAiSessions, cliHttp, probeFolder, TimeProvider.System), new Assembly.Infrastructure.Engine.Messages.MessagesCalls(engine, db, machineForward), new EngineCalls(engine, TimeProvider.System, answers, machineForward, starts, door, workflowRecovery, applyBarrier), new Assembly.Infrastructure.Engine.Workflows.WorkflowCalls(engine, machineForward, project => Assembly.Infrastructure.Engine.Workflows.WorkflowCalls.DefinitionRoot(new ProjectRoots(projectStore), project), projects: projectStore, connections: connections, db: db, time: TimeProvider.System, proofRoot: Path.Combine(home, "workflow-proof")), ownerMachineCalls, new SessionTitleCalls(engine, sessionStore, machineForward), new Assembly.Infrastructure.Engine.Sessions.SessionOpenCalls(db, engine, sessionStore, machines, connections), agentsTranscriptFeature, new Assembly.Infrastructure.Transcript.ProviderImportFeature(db, engine, sessionStore, launcher, TimeProvider.System, connections), new Assembly.Infrastructure.SessionContext.SessionContextFeature(db, engine, store, sessionStore, attachments, new DiskPathProbe(), owningHome, Path.Combine(home, "attachments"), connections), new ProvidersFeature(challenges, localEngineMachine: engine.Machine, readRemoteChallenge: signInRelay.ReadChallengeAsync, submitRemoteCode: signInRelay.SubmitCodeAsync, acknowledgeRemoteUrl: signInRelay.AcknowledgeUrlAsync), new TerminalFeature(routedTerminals), new ProcessesFeature(db, engine, sessionStore, projectStore, terminals, TimeProvider.System, forward: machineForward, connections: connections), workflowCalls, new PreferencesFeature(db), clock, new RowsFeature(hub, store, sessionStore, machines, new DiskPathProbe(), owningHome, sessionSources, remoteHistoryStore, remoteHistorySync), new SessionsFeature(sessionStore, machines, sessionSources, projectRoots, engine.Machine, owningHome,
                        (args, call) => connections.CreateSessionAsync(db, projectStore, engine.Machine, args, call),
                        (args, call) => connections.ReadCreatedSessionAsync(db, projectStore, args, call), remoteFolders: localFolders,
                        recordFirstUse: (session, ct) => connections.RecordFirstUseAsync(db, sessionStore, session, ct), mutations: railMutations),
                    new SendFeature(sessionStore, machines, hub, door, applyBarrier), new Assembly.Application.Features.Chat.Sessions.Drafts.DraftsFeature(door), new ConfigFeature(sessionStore, machines, door), machinesFeature,
                    new AttachmentsFeature(sessionStore, machines, Path.Combine(home, "staging", "attachments"), sessionSources),
                    new BrowserMarkupFeature(sessionStore, machines, door, Path.Combine(home, "staging", "browser-markup")),
                    new FilesFeature(sessionStore, fileOwners, work, new FileRemoteRoutes(db, fileOwners, connections, work), sessionSources),
                    new Assembly.Application.Features.Workspaces.WorkspacesFeature(new Assembly.Application.Features.Workspaces.WorkspaceStore(db, TimeProvider.System)),
                    new WorktreesFeature(sessionStore, git, checkoutWrites, gitRoutes, utility, worktreeStarter, TimeProvider.System,
                        () => ReadPreferenceString(preferences, "defaultAgent"), db,
                        (folder, ct) => CloseViewTerminalsInFolderAsync(terminals, folder, ct), agentCwd.OnFolderDeleted,
                        Path.Combine(owningHome, "dev", "work", "worktrees")),
                    new AgentCwdFeature(agentCwd, agentCwdBridge),
                    gitRoutes, new SourceControlWrites(sessionStore, git, checkoutWrites, TimeProvider.System, gitRoutes, branches),
                    new PullRequestsFeature(sessionStore, prReader, gitRoutes, projectPrReads, git, checkoutWrites), new GitProjectOperations(gitOperations, projectFolders, sessionGit, gitRoutes, projectPrActions, projectCoordinator),
                    new FoldersFeature(localFolders), new ProjectsFeature(projectStore,
                        name => name == "local" ? localFolders : new RemoteProjectFolders(connections, name), db, projectCleanup, new NativeFolderPicker())], board, Engine: engine), port, out _);
            app.Lifetime.ApplicationStopping.Register(() => { _ = BeginStop(); });
            var windowGone = new System.Runtime.CompilerServices.StrongBox<bool>();
            RegisterInstallOnQuit(app.Lifetime, appInstall, windowGone, log);
            await app.StartAsync();
            var backend = new DesktopBackend(homeLock, db, hub, registry, work, connections, app, activity, machinesFeature, terminals, routedTerminals, board, boardMirror, topics, boardMachines, hostStop, BeginStop, answers, helperCards, ownerMachineCalls, relay, cliHttp, gitOperations, providerRuntimeSubscriptions, remoteReleases, releaseHttp, signInRelay, notion, settingsFeatures, github, phone);
            backend._updates = updates;
            backend._branches = branches;
            backend._windowGone = windowGone;
            backend._appInstall = appInstall;
            backend._handoffGit = handoffGit;
            backend._agentsTranscript = agentsTranscript;
            backend._providerOpsStore = providerOpsStore;
            backend._terminalActivitySub = terminalActivitySub;
            backend._usProxy = usProxy;
            backend._agentCwd = agentCwd;
            backend._agentCwdBridge = agentCwdBridge;
            endpoint.Listening(backend.Address);
            relay.Start();
            return backend;
        }
        catch
        {
            var stopping = BeginStop();
            if (phone is not null) await phone.DisposeAsync();
            if (terminalActivitySub is not null) topics.Unsubscribe(terminalActivitySub);
            if (app is not null)
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
            if (notion is not null) await notion.DisposeAsync();
            handoffGit?.Dispose();
            if (github is not null) await github.DisposeAsync();
            if (settingsFeatures is not null) await settingsFeatures.DisposeAsync();
            if (remoteReleases is not null) await remoteReleases.DisposeAsync();
            releaseHttp?.Dispose();
            if (answers is not null) await answers.DisposeAsync();
            if (relay is not null) await relay.DisposeAsync();
            if (ownerMachineCalls is not null) await ownerMachineCalls.DisposeAsync();
            await stopping;
            if (boardMachines is not null) topics.Unsubscribe(boardMachines);
            if (boardMirror is not null) await boardMirror.DisposeAsync();
            if (board is not null) await board.DisposeAsync();
            if (gitOperations is not null) await gitOperations.DisposeAsync();
            if (agentCwdBridge is not null) await agentCwdBridge.DisposeAsync();
            if (providerRuntimeSubscriptions is not null) await providerRuntimeSubscriptions.DisposeAsync();
            if (routedTerminals is not null) await routedTerminals.DisposeAsync();
            if (signInRelay is not null) await signInRelay.DisposeAsync();
            if (usProxy is not null) await usProxy.DisposeAsync();
            if (connections is not null) await connections.DisposeAsync();
            if (machinesFeature is not null) await machinesFeature.DisposeAsync();
            if (terminals is not null) await terminals.DisposeAsync();
            if (helperCards is not null) await helperCards.DisposeAsync();
            if (sessions is not null) await sessions.DisposeAsync();
            if (agentCwd is not null) await agentCwd.DisposeAsync();
            if (work is not null) await work.DisposeAsync();
            providerOpsStore?.Dispose();
            cliHttp?.Dispose();
            if (branches is not null) await branches.DisposeAsync();
            agentsTranscript?.Dispose();
            hub?.Dispose();
            activity.Hold(false);
            hostStop?.Dispose();
            db.Dispose();
            throw;
        }
    }
}
