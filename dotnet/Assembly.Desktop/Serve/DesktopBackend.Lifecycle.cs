using System.Runtime.CompilerServices;
using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Agents;
using Assembly.Application.Features.Chat.AgentCwd;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Preferences;
using Assembly.Application.Features.Terminal;
using Assembly.Domain.Rows;
using Assembly.Engine.Contracts;
using Assembly.Engine.Effects;
using Assembly.Engine.Providers;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Chat;
using Assembly.Infrastructure.Chat.AgentCwd;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Engine.Auth;
using Assembly.Infrastructure.Engine.Checkouts;
using Assembly.Infrastructure.Engine.Workflows;
using Assembly.Infrastructure.Git;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Remote;
using Assembly.Infrastructure.Remote.Install;
using Assembly.Infrastructure.Topics;
using Assembly.Infrastructure.Updates;
using Assembly.Infrastructure.Updates.Providers;
using Assembly.Infrastructure.Workflows;
using Microsoft.Extensions.Hosting;

namespace Assembly.Desktop.Serve;

public sealed partial class DesktopBackend
{
    internal sealed record LifecycleWiring(
        MachineUpdates Updates,
        ProviderOpsStore ProviderOpsStore,
        ProviderOpsFeature ProviderOpsFeature,
        ProviderProvisioningService Provisioning,
        Topics.Subscription TerminalActivitySub);

    private AgentCwdTracker? _agentCwd;
    private AgentCwdRemoteBridge? _agentCwdBridge;

    internal static HttpClient CreateReleaseHttp() => new(new SocketsHttpHandler
    {
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    internal static int CountLocalActiveRuns(SessionSummaries summaries, SessionStore sessionStore) =>
        summaries.Snapshot().Count(kv => (kv.Value.RunId is not null || kv.Value.Background > 0 || kv.Value.PendingAsk) && sessionStore.Get(kv.Key) is not { Machine: not null });

    internal static bool HasLocalRunOpen(SessionSummaries summaries, SessionStore sessionStore) =>
        CountLocalActiveRuns(summaries, sessionStore) > 0;

    internal static void RegisterInstallOnQuit(
        IHostApplicationLifetime lifetime,
        IAppInstall? appInstall,
        StrongBox<bool> windowGone,
        TextWriter log)
    {
        if (appInstall is null) return;
        lifetime.ApplicationStopping.Register(() =>
        {
            if (windowGone.Value) return;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { appInstall.InstallOnQuitAsync(limit.Token).GetAwaiter().GetResult(); }
            catch (Exception error) when (error is CallFailed or IOException or UnauthorizedAccessException or OperationCanceledException or System.ComponentModel.Win32Exception)
            { log.WriteLine($"update on quit: {error.Message}"); }
        });
    }

    internal static bool IsConfiguredProvider(IAgentLauncher launcher, string provider, string account)
    {
        try
        {
            var capture = ConfigTargetIdentity.Capture(launcher, provider);
            var current = ConfigTargetIdentity.RequireSameConfiguration(launcher, capture.Descriptor, capture.Environment);
            return AccountContext.Of(current, key => capture.Environment.GetValueOrDefault(key)) == account;
        }
        catch (CallFailed) { return false; }
    }

    internal static IEngineEffects CreateDefaultEngineEffects(
        AppDatabase db,
        SessionRegistry sessions,
        SessionStore sessionStore,
        RowStore store,
        TerminalHost terminals,
        IAgentLauncher launcher,
        ChallengeBoard challenges,
        EngineRuntime runtime,
        GitCli git,
        CheckoutWrites checkoutWrites,
        WorkflowReceiptServices workflowReceipts,
        string home,
        string probeFolder,
        TextWriter log)
    {
        var catalogue = new AgentCatalogue(sessions, probeFolder, TimeProvider.System);
        var runner = new SignInRunner(challenges, terminals, launcher, probeFolder, TimeProvider.System, log);
        var signIn = new SignInEffects(db, runner, launcher, sessions, challenges, runtime, TimeProvider.System);
        var proofRoot = Path.Combine(home, "workflow-proof");
        var workspace = new WorkspaceEffects(db, runtime.Commands, runtime.Machine, proofRoot,
            new WorkflowWorkspace(proofRoot, git), TimeProvider.System, git);
        var commands = new CommandStepEffects(db, runtime.Commands, runtime.Machine, proofRoot, TimeProvider.System,
            async (folder, ct) => (await new ReceiptCheckout(git).Capture(folder, ct)).Fingerprint);
        return new EffectRouter(new AdapterEffects(db, sessions, sessionStore, store))
            .Add("checkout", new CheckoutEffects(db, git, checkoutWrites, sessions,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "dev", "work", "worktrees")))
            .Add("probe_provider", new ProviderEffects(db, catalogue, launcher, runtime, TimeProvider.System))
            .Add("begin_sign_in", signIn)
            .Add("cancel_sign_in", signIn)
            .Add("workflow_setup", workspace)
            .Add("workflow_workspace", workspace)
            .Add("workflow_command", commands)
            .Add("workflow_receipt", workflowReceipts.Effects);
    }

    public Task WaitForShutdownAsync() => _app.WaitForShutdownAsync();

    internal static ValueTask CloseViewTerminalsInFolderAsync(TerminalHost terminals, string folder, CancellationToken ct)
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

    private static async IAsyncEnumerable<JsonElement> OpenRemoteAgentCwdAsync(
        RemoteConnections connections, string machineName, [EnumeratorCancellation] CancellationToken ct)
    {
        var owner = await connections.CaptureProjectOwnerAsync(machineName, ct);
        await foreach (var frame in owner.Machine.TopicFramesAsync(AgentCwdFeature.Topic, owner.Binding, ct))
            yield return frame;
    }

    private static string? ReadPreferenceString(PreferenceStore preferences, string key)
    {
        if (preferences.Read(key) is not { } raw) return null;
        try { using var doc = JsonDocument.Parse(raw); return doc.RootElement.ValueKind == JsonValueKind.String ? doc.RootElement.GetString() : null; }
        catch (JsonException) { return null; }
    }

    internal static LifecycleWiring CreateLifecycleServices(
        AppDatabase db,
        SessionStore sessionStore,
        SessionSummaries summaries,
        SessionRegistry registry,
        MachineSet machines,
        MachineStore profiles,
        MachineStatus status,
        TerminalHost terminals,
        RemoteConnections connections,
        MachineForward machineForward,
        EngineRuntime engine,
        Topics topics,
        LoginEnvironmentSnapshot loginEnv,
        AgentsFile? agentsFile,
        IAgentLauncher launcher,
        ProviderPolicyStore policyStore,
        ApplyBarrier applyBarrier,
        UpdateProgress updateProgress,
        RemoteReleaseFeed releaseFeed,
        RemoteReleaseInstall remoteReleaseInstall,
        RemoteReleaseJobs remoteReleases,
        LocalReleaseTools? localTools,
        IAppInstall? appInstall,
        IUpdateSource updateSource,
        BackgroundWork work,
        HttpClient cliHttp,
        TextWriter log,
        string home,
        string owningHome,
        Func<(int Runs, int Terminals)> localActivityCounts,
        Func<string, string?, CancellationToken, Task>? clearUsProxyAsync = null)
    {
        var opsStore = new ProviderOpsStore(topics, TimeProvider.System);
        var safety = new ProviderSafetyService(
            db,
            sessionStore,
            summaries,
            registry,
            terminals,
            async (machineName, ct) =>
            {
                if (connections.ByName(machineName) is not { } remoteMachine) return [];
                var raw = await remoteMachine.CallFeatureAsync("terminal", "list",
                    JsonSerializer.SerializeToElement(new ListArgs(), TerminalJson.Default.ListArgs), ct);
                return raw.Deserialize(TerminalJson.Default.IReadOnlyListTerminalInfo) ?? [];
            },
            async (machineName, ct) =>
            {
                if (connections.ByName(machineName) is not { } remoteMachine) return;
                var listRaw = await remoteMachine.CallFeatureAsync("terminal", "list",
                    JsonSerializer.SerializeToElement(new ListArgs(), TerminalJson.Default.ListArgs), ct);
                var items = listRaw.Deserialize(TerminalJson.Default.IReadOnlyListTerminalInfo) ?? [];
                foreach (var term in items.Where(t => t.ExitCode is null))
                {
                    await remoteMachine.CallFeatureAsync("terminal", "close",
                        JsonSerializer.SerializeToElement(new TerminalKey(term.Id), TerminalJson.Default.TerminalKey), ct);
                }
            },
            opsStore.ActiveOpsFor);

        async Task TriggerCheckProviderAsync(string? machineName, string providerId, CancellationToken ct)
        {
            var targetId = $"{providerId}/";
            var nowMs = TimeProvider.System.GetUtcNow().ToUnixTimeMilliseconds();
            if (machineName is null)
            {
                var ver = db.QueryFirst("SELECT version FROM engine_provider WHERE id=$id",
                    row => row.Long(0), ct, new SqlArg("$id", targetId));
                var res = db.Writer.Write("provider.check", scope => engine.Commands.Apply(scope,
                    new CommandContext(Guid.NewGuid(), engine.Machine, new(ActorKind.Window, "owner"), targetId, ver, 0, nowMs),
                    new CheckProvider()));
                if (!res.Applied && res.Error == "version_conflict")
                {
                    db.Writer.Write("provider.check.retry", scope => engine.Commands.Apply(scope,
                        new CommandContext(Guid.NewGuid(), engine.Machine, new(ActorKind.Window, "owner"), targetId, res.Version, 0, nowMs),
                        new CheckProvider()));
                }
                return;
            }

            var engineMachine = db.QueryFirst("SELECT machine FROM engine_mirror WHERE name=$name AND state<>'retired'",
                row => row.Text(0), ct, new SqlArg("$name", machineName));
            if (engineMachine is null) return;
            var remoteVer = db.QueryFirst(
                "SELECT json_extract(row_json, '$.version') FROM engine_mirror_row WHERE machine=$m AND entity_kind='provider' AND entity_id=$id",
                row => row.IsNull(0) ? 0 : row.Long(0), ct, new SqlArg("$m", engineMachine), new SqlArg("$id", targetId));
            var remoteRes = await machineForward.CommandAsync(engineMachine,
                new WindowCommand(Guid.NewGuid(), targetId, remoteVer, 0, new CheckProvider(), engineMachine), ct);
            if (!remoteRes.Applied && remoteRes.Error == "version_conflict")
            {
                await machineForward.CommandAsync(engineMachine,
                    new WindowCommand(Guid.NewGuid(), targetId, remoteRes.Version, 0, new CheckProvider(), engineMachine), ct);
            }
        }

        async Task StopSessionsAsync(string? machineName, IReadOnlyList<string> sessionIds, CancellationToken ct)
        {
            if (sessionIds.Count == 0) return;
            if (machineName is null)
            {
                await registry.CloseSessionsForDeleteAsync(sessionIds, ct);
                return;
            }
            if (connections.ByName(machineName) is { } remoteConn)
            {
                try
                {
                    await RemoteProviderOpClient.StopRemoteSessionsAsync(remoteConn, sessionIds, ct);
                    return;
                }
                catch (CallFailed error) when (error.Reason == "not_found")
                {
                    // Older remote host without providers/stopLocalSessions: stop foreground runs below and refuse uncloseable helpers.
                }
            }
            if (machines.Named(machineName) is { } remoteMachine)
            {
                var summarySnapshot = summaries.Snapshot();
                var hasUncloseableHelpers = false;
                foreach (var sid in sessionIds)
                {
                    if (sessionStore.Get(sid) is not { } info) continue;
                    summarySnapshot.TryGetValue(sid, out var summary);
                    var runId = remoteMachine.ActiveRun(info) ?? summary?.RunId;
                    if (runId is not null)
                        await remoteMachine.StopAsync(info, runId, ct);
                    if (summary is { Background: > 0 })
                        hasUncloseableHelpers = true;
                }
                if (hasUncloseableHelpers)
                    throw new CallFailed($"Cannot drain background helper work on older remote host {machineName}. Wait for it to finish or update {machineName} first.", "active_sessions_running");
            }
        }

        var remoteHostUninstall = new RemoteHostUninstallService(
            db, profiles, connections, remoteReleaseInstall, safety, policyStore, TimeProvider.System,
            (machineName, sids, ct) => StopSessionsAsync(machineName, sids, ct),
            clearUsProxyAsync,
            work);

        var provisioning = new ProviderProvisioningService(
            policyStore,
            opsStore,
            safety,
            loginEnv,
            agentsFile,
            launcher,
            profiles,
            connections,
            updateSource,
            releaseFeed,
            work,
            TimeProvider.System,
            cliHttp,
            log,
            home,
            owningHome,
            registry.PinnedAdapterPaths,
            TriggerCheckProviderAsync,
            StopSessionsAsync,
            remoteHostUninstall.InspectAsync);

        var updates = new MachineUpdates(
            updateSource,
            status,
            new InstalledCalls(launcher, TimeProvider.System),
            async (machine, ct) => connections.ByName(machine) is { } reached ? await reached.InstalledToolsAsync(ct) : null,
            agentsFile is null ? null : () => agentsFile.Reload(),
            work,
            log,
            updateProgress);

        var twoTrack = new TwoTrackUpdateCoordinator(
            status,
            safety,
            applyBarrier,
            updateProgress,
            work,
            log,
            policyStore.AutoUpdateTools,
            policyStore.AutoDownloadUpdates,
            policyStore.IsProvisionedAndEnabled,
            (machine, provider, _) => Task.FromResult(policyStore.IsDisabled(provider) || policyStore.HasHold(machine ?? "local", provider)),
            async (machineName, tools, progress, ct) =>
            {
                if (machineName is null)
                {
                    if (localTools is not null)
                        await localTools.UpdateAsync(tools with { Clis = [] }, progress, ct);
                    agentsFile?.Reload();
                    return;
                }
                if (connections.ByName(machineName) is { } remoteMachine)
                {
                    var firstExternal = BuiltinProviderCatalog.Ordered
                        .FirstOrDefault(r => r.HasExternalAdapter && policyStore.IsProvisionedAndEnabled(r.Id) && !policyStore.HasHold(machineName, r.Id));
                    if (firstExternal is not null)
                    {
                        var adapters = await releaseFeed.AdaptersForAsync("linux-x64", ct);
                        var args = new RemoteLocalInstallArgs(
                            firstExternal.Id,
                            "adapter",
                            UpdateOutdated: true,
                            AdapterTag: adapters.Tag,
                            AdapterManifestSha256: adapters.ManifestSha256,
                            WantProvidersCsv: policyStore.ReadEffectiveProvisionedCsvForMachine(machineName));
                        try
                        {
                            var res = await RemoteProviderOpClient.RunInstallAsync(remoteMachine, args, onProgress: null, ct);
                            if (res.Succeeded)
                            {
                                connections.RefreshCliLocator(machineName);
                                return;
                            }
                        }
                        catch (CallFailed err) when (err.Reason == "not_found")
                        {
                        }
                    }
                }
                await remoteReleases.UpdateToolsAsync(machineName, tools with { Clis = [] }, progress, ct);
            },
            async (machineName, providerId, targetVersion, ct) =>
            {
                if (!BuiltinProviderCatalog.TryGet(providerId, out var recipe)) return "unsupported_provider";
                var key = machineName ?? "local";
                var sem = opsStore.MachinePackageLock(key);
                await sem.WaitAsync(ct);
                try
                {
                    if (machineName is null)
                    {
                        if (agentsFile is null) return "local_update_unavailable";
                        var exec = new ProviderInstallerExecutor(loginEnv, agentsFile, launcher, home, owningHome, cliHttp, TimeProvider.System,
                            registry.PinnedAdapterPaths, () => policyStore.ReadEffectiveProvisionedCsvForMachine("local"), releaseFeed, policyStore: policyStore);
                        var res = await exec.InstallAsync(recipe, "local", "cli", false, true, false, null, null, targetVersion,
                            policyStore.ReadEffectiveProvisionedCsvForMachine("local"), _ => { }, ct);
                        if (!res.Succeeded)
                            return res.ErrorCode == "external_managed" && res.CliManager == "homebrew"
                                ? "homebrew"
                                : res.ErrorCode ?? res.ErrorDetail ?? "update_failed";
                        var updatedOwn = ProviderProvisioningService.ResolveCliOwnershipAfterSuccess(
                            policyStore.GetCliOwnership("local", recipe.Id), res.CliInstalledByAssembly, res.CliPath, res.CliManager);
                        policyStore.SetCliOwnership("local", recipe.Id, updatedOwn.InstalledByAssembly, updatedOwn.Path, updatedOwn.Manager);
                        return null;
                    }
                    if (connections.ByName(machineName) is { } remoteMachine)
                    {
                        var args = new RemoteLocalInstallArgs(recipe.Id, "cli", UpdateOutdated: true, TargetVersion: targetVersion,
                            WantProvidersCsv: policyStore.ReadEffectiveProvisionedCsvForMachine(machineName));
                        var reply = await RemoteProviderOpClient.RunInstallAsync(remoteMachine, args, onProgress: null, ct);
                        if (reply.Succeeded)
                        {
                            connections.RefreshCliLocator(machineName);
                            var updatedOwn = ProviderProvisioningService.ResolveCliOwnershipAfterSuccess(
                                policyStore.GetCliOwnership(machineName, recipe.Id), reply.CliInstalledByAssembly, reply.CliPath, reply.CliManager);
                            policyStore.SetCliOwnership(machineName, recipe.Id, updatedOwn.InstalledByAssembly, updatedOwn.Path, updatedOwn.Manager);
                            return null;
                        }
                        if (reply.ErrorCode == "external_managed" && reply.CliManager == "homebrew")
                            return "homebrew";
                        return reply.ErrorCode ?? reply.ErrorDetail ?? "update_failed";
                    }
                    return "disconnected";
                }
                finally
                {
                    sem.Release();
                }
            },
            (machine, progress, ct) => remoteReleases.StageAsync(machine, progress, ct),
            (machine, staged, progress, ct) => remoteReleases.ApplyStagedAsync(machine, staged, progress, ct, keepAdapters: false, wantProviders: policyStore.ReadEffectiveProvisionedCsvForMachine(machine)),
            (version, progress, ct) => appInstall is not null
                ? appInstall.StageAsync(version, progress, ct)
                : throw new CallFailed("No desktop installer is available in this build.", "app_update_unavailable"),
            updateSource.RestartAppAsync,
            () => updateSource.AppReady,
            machine => updates.Check(machine),
            canStageDesktop: appInstall is not null);

        updates.EnableTwoTrack(twoTrack);

        var (runs, termCount) = localActivityCounts();
        status.SetLocalActivity(runs, termCount);

        var terminalSub = topics.Subscribe("terminals", null, _ => { }, (_, _) =>
        {
            var counts = localActivityCounts();
            status.SetLocalActivity(counts.Runs, counts.Terminals);
            updates.NotifyActivityChanged();
        });

        var feature = new ProviderOpsFeature(opsStore, provisioning, remoteHostUninstall);
        return new LifecycleWiring(updates, opsStore, feature, provisioning, terminalSub);
    }

    /// <summary>
    /// Stops it, as SIGTERM does, once <paramref name="input"/> ends: the window's launcher holds this process's stdin
    /// open for its whole life, so its quit or crash ends this backend too. The dispose cancels the read.
    /// </summary>
    public void StopAtEndOf(Stream input) => _work.Start("stdin", async stop =>
    {
        var buffer = new byte[256];
        // WaitAsync, as a console stream's read doesn't see the token.
        while (await input.ReadAsync(buffer, stop).AsTask().WaitAsync(stop) > 0)
        {
        }
        _windowGone.Value = true;
        _app.Lifetime.StopApplication();
    });

    public async ValueTask DisposeAsync()
    {
        var stopping = _beginStop();
        await _phone.DisposeAsync();
        if (_terminalActivitySub is not null) _topics.Unsubscribe(_terminalActivitySub);
        await _app.StopAsync();
        await _app.DisposeAsync();
        await _notion.DisposeAsync();
        _handoffGit?.Dispose();
        await _github.DisposeAsync();
        await _settingsFeatures.DisposeAsync();
        await _remoteReleases.DisposeAsync();
        _releaseHttp.Dispose();
        await _answers.DisposeAsync();
        await _relay.DisposeAsync();
        await _ownerMachineCalls.DisposeAsync();
        await stopping;
        if (_boardMachines is not null) _topics.Unsubscribe(_boardMachines);
        if (_boardMirror is not null) await _boardMirror.DisposeAsync();
        await _board.DisposeAsync();
        await _gitOperations.DisposeAsync();
        _hostStop.Dispose();
        // Before the remote, so no probe is still out on it.
        if (_agentCwdBridge is not null) await _agentCwdBridge.DisposeAsync();
        await _providerRuntimeSubscriptions.DisposeAsync();
        await _routedTerminals.DisposeAsync();
        await _signInRelay.DisposeAsync();
        await DisposeUsProxyAsync();
        await _connections.DisposeAsync();
        await _machinesFeature.DisposeAsync();
        await _terminals.DisposeAsync();
        await _helperCards.DisposeAsync();
        await _sessions.DisposeAsync();
        if (_agentCwd is not null) await _agentCwd.DisposeAsync();
        if (_branches is not null) await _branches.DisposeAsync();
        // After the sessions, so a stop's cancel fails fast; before the database, which a write still finishing needs.
        await _work.DisposeAsync();
        _providerOpsStore?.Dispose();
        _cliHttp.Dispose();
        _agentsTranscript?.Dispose();
        _hub.Dispose();
        _activity.Hold(false);
        _db.Dispose();
        _homeLock.Dispose();
    }
}
