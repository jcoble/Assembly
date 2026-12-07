using System.Net;
using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Preferences;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Machines;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Remote;
using Assembly.Infrastructure.Remote.Forwarding;
using Assembly.Infrastructure.Remote.Install;
using Assembly.Infrastructure.Topics;
using Assembly.Infrastructure.Updates;
using Assembly.Infrastructure.Updates.Providers;
using Assembly.Tests.Features.Chat.Sessions;

namespace Assembly.Tests.Infrastructure.Updates;

public sealed class ProviderUninstallAndTrack1FixesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("assembly-uninstall-track1-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    // Bug 4E: ProviderProvisioningService.UninstallAsync (cli hold, builtin_cli cleanup, triggerCheck, rollback on failure)
    [Fact]
    public async Task Provisioning_UninstallAsync_sets_cli_hold_triggers_check_cleans_builtin_cli_and_rolls_back_on_failure()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "4e-home")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "4e-user")).FullName;
        var localBin = Directory.CreateDirectory(Path.Combine(owningHome, ".local", "bin")).FullName;
        var nonOwnedDir = Directory.CreateDirectory(Path.Combine(_root, "4e-opt-vendor")).FullName;

        var agyOwned = Path.Combine(localBin, "agy");
        var agyVendor = Path.Combine(nonOwnedDir, "agy");
        WriteExe(agyOwned, "#!/bin/sh\necho '1.4.5'\n");
        WriteExe(agyVendor, "#!/bin/sh\necho '1.4.5'\n");

        var agentsPath = Path.Combine(home, "agents.json");
        File.WriteAllText(agentsPath, JsonSerializer.Serialize(new[]
        {
            new
            {
                id = "antigravity",
                name = "Antigravity",
                vendorFamily = "antigravity",
                command = agyOwned,
                args = new[] { "acp" },
                cli = agyOwned,
                env = new Dictionary<string, string>()
            }
        }));

        var topics = new Topics();
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", topics);
        using var db = AppDatabase.Open(Path.Combine(home, "assembly.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts-4e"), summaries);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        var launcher = new AgentsOnlyLauncher(() => agents);
        await using var registry = new SessionRegistry(hub, sessions, launcher, TimeProvider.System, TextWriter.Null, work);
        var profiles = new MachineStore(db);
        var status = new MachineStatus(topics, []);
        var machines = new MachineSet(new LocalMachine(hub, sessions, registry, new Assembly.Infrastructure.Chat.Attachments.AttachmentStore(Path.Combine(home, "att"))));
        var machinesFeature = new MachinesFeature(machines, status, () => { }, TimeProvider.System, store: profiles);
        await using var connections = new RemoteConnections(profiles, db.Writer, machines, status, hub, sessions, topics, TextWriter.Null, machinesFeature);
        var policyStore = new ProviderPolicyStore(new PreferenceStore(db), db.Writer);
        using var opsStore = new ProviderOpsStore(topics, TimeProvider.System);
        var safety = new ProviderSafetyService(db, sessions, summaries, registry, null, null, null, opsStore.ActiveOpsFor);
        var triggeredChecks = new List<(string? Machine, string Provider)>();

        // Point PATH first to non-owned vendor dir to verify policy rollback when uninstall fails.
        var failShell = WritePathShell(Path.Combine(_root, "4e-fail-shell.sh"), owningHome, $"{nonOwnedDir}:/usr/bin:/bin");
        var loginEnv = new LoginEnvironmentSnapshot(failShell, owningHome, home);
        await loginEnv.RefreshAsync(CancellationToken.None);
        agents.SetBuiltinCli("antigravity", agyVendor);
        policyStore.SetProvisioned("antigravity", true);

        using var http = new HttpClient(new NotFoundHandler());
        var service = new ProviderProvisioningService(
            policyStore, opsStore, safety, loginEnv, agents, launcher, profiles, connections,
            new StubUpdateSource(), new RemoteReleaseFeed(http), work, TimeProvider.System, http, TextWriter.Null,
            home, owningHome, () => [],
            (machine, provider, _) => { triggeredChecks.Add((machine, provider)); return Task.CompletedTask; },
            (_, _, _) => Task.CompletedTask);

        // 1. Uninstall fails asynchronously because agyVendor is outside owningHome & not a known standalone marker -> rolls back policy!
        var failAll = await service.UninstallAsync(
            new ProviderUninstallArgs("provider_all", "local", "antigravity", "all", RemovePreexistingCli: true), CancellationToken.None);
        var failAllOp = await WaitForTerminalOpAsync(opsStore, Assert.Single(failAll.Operations).OpId);
        Assert.Equal("failed", failAllOp.State);
        Assert.Equal("permission_denied", failAllOp.ErrorCode);
        Assert.Contains("antigravity", policyStore.ReadProvisioned());
        Assert.Empty(triggeredChecks);

        var failCli = await service.UninstallAsync(
            new ProviderUninstallArgs("component", "local", "antigravity", "cli", RemovePreexistingCli: true), CancellationToken.None);
        var failCliOp = await WaitForTerminalOpAsync(opsStore, Assert.Single(failCli.Operations).OpId);
        Assert.Equal("failed", failCliOp.State);
        Assert.False(policyStore.HasHold("local", "antigravity"));

        // 2. Switch to valid owned path: component == "cli" sets hold, cleans builtin_cli agents entry, and calls SafeTriggerCheckProviderAsync!
        agents.SetBuiltinCli("antigravity", agyOwned);
        policyStore.SetCliOwnership("local", "antigravity", true, agyOwned, "standalone");
        var okShell = WritePathShell(Path.Combine(_root, "4e-ok-shell.sh"), owningHome, $"{localBin}:/usr/bin:/bin");
        var okLoginEnv = new LoginEnvironmentSnapshot(okShell, owningHome, home);
        await okLoginEnv.RefreshAsync(CancellationToken.None);
        var okService = new ProviderProvisioningService(
            policyStore, opsStore, safety, okLoginEnv, agents, launcher, profiles, connections,
            new StubUpdateSource(), new RemoteReleaseFeed(http), work, TimeProvider.System, http, TextWriter.Null,
            home, owningHome, () => [],
            (machine, provider, _) => { triggeredChecks.Add((machine, provider)); return Task.CompletedTask; },
            (_, _, _) => Task.CompletedTask);

        var reply = await okService.UninstallAsync(
            new ProviderUninstallArgs("component", "local", "antigravity", "cli", RemovePreexistingCli: false), CancellationToken.None);
        var okOp = await WaitForTerminalOpAsync(opsStore, Assert.Single(reply.Operations).OpId);

        Assert.True(reply.Uninstalled);
        Assert.Equal("completed", okOp.State);
        Assert.True(policyStore.HasHold("local", "antigravity"));
        Assert.Null(policyStore.GetCliOwnership("local", "antigravity"));
        Assert.False(File.Exists(agyOwned));
        Assert.DoesNotContain(agents, a => a.Id == "antigravity");
        Assert.Single(triggeredChecks, c => c.Machine is null && c.Provider == "antigravity");
    }

    [Fact]
    public async Task Provisioning_UninstallAsync_survives_request_cancellation_and_finalizes_on_op_cancel()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "cancel-home")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "cancel-user")).FullName;
        var agentsPath = Path.Combine(home, "agents.json");
        AgentsFile.EnsureEmptyFile(agentsPath);

        var topics = new Topics();
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", topics);
        using var db = AppDatabase.Open(Path.Combine(home, "assembly.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts-cancel"), summaries);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        var launcher = new AgentsOnlyLauncher(() => agents);
        await using var registry = new SessionRegistry(hub, sessions, launcher, TimeProvider.System, TextWriter.Null, work);
        var profiles = new MachineStore(db);
        var status = new MachineStatus(topics, []);
        var machines = new MachineSet(new LocalMachine(hub, sessions, registry, new Assembly.Infrastructure.Chat.Attachments.AttachmentStore(Path.Combine(home, "att"))));
        var machinesFeature = new MachinesFeature(machines, status, () => { }, TimeProvider.System, store: profiles);
        await using var connections = new RemoteConnections(profiles, db.Writer, machines, status, hub, sessions, topics, TextWriter.Null, machinesFeature);
        var policyStore = new ProviderPolicyStore(new PreferenceStore(db), db.Writer);
        using var opsStore = new ProviderOpsStore(topics, TimeProvider.System);
        var safety = new ProviderSafetyService(db, sessions, summaries, registry, null, null, null, opsStore.ActiveOpsFor);
        var loginEnv = new LoginEnvironmentSnapshot("/bin/sh", owningHome, home);
        policyStore.SetProvisioned("antigravity", true);

        using var http = new HttpClient(new NotFoundHandler());
        var service = new ProviderProvisioningService(
            policyStore, opsStore, safety, loginEnv, agents, launcher, profiles, connections,
            new StubUpdateSource(), new RemoteReleaseFeed(http), work, TimeProvider.System, http, TextWriter.Null,
            home, owningHome, () => [],
            (_, _, _) => Task.CompletedTask,
            (_, _, _) => Task.CompletedTask);

        // 1. Hold package lock so uninstall waits in BackgroundWork; cancelling the caller's request token
        //    (simulating the 30s socket deadline) must NOT cancel the owned uninstall op.
        var machineLock = opsStore.MachinePackageLock("local");
        await machineLock.WaitAsync();
        string firstOpId;
        try
        {
            using var requestCts = new CancellationTokenSource();
            var reply = await service.UninstallAsync(
                new ProviderUninstallArgs("provider_all", "local", "antigravity", "all"), requestCts.Token);
            firstOpId = Assert.Single(reply.Operations).OpId;
            requestCts.Cancel();
            Assert.Single(opsStore.ActiveOpsFor("local", "antigravity"));
        }
        finally
        {
            machineLock.Release();
        }
        var completedOp = await WaitForTerminalOpAsync(opsStore, firstOpId);
        Assert.Equal("completed", completedOp.State);
        Assert.Empty(opsStore.ActiveOpsFor("local", "antigravity"));

        // 2. Cancelling the op itself via opsStore.Cancel while waiting on package lock transitions it cleanly
        //    to cancelled (not stuck in queued) and rolls back provisioning policy.
        policyStore.SetProvisioned("antigravity", true);
        await machineLock.WaitAsync();
        string secondOpId;
        try
        {
            var reply2 = await service.UninstallAsync(
                new ProviderUninstallArgs("provider_all", "local", "antigravity", "all"), CancellationToken.None);
            secondOpId = Assert.Single(reply2.Operations).OpId;
            Assert.True(opsStore.Cancel(secondOpId));
        }
        finally
        {
            machineLock.Release();
        }

        var cancelledOp = await WaitForTerminalOpAsync(opsStore, secondOpId);
        Assert.Equal("cancelled", cancelledOp.State);
        Assert.Empty(opsStore.ActiveOpsFor("local", "antigravity"));
        // Wait briefly for the post-loop rollback on BackgroundWork completion.
        await work.DisposeAsync();
        Assert.Contains("antigravity", policyStore.ReadProvisioned());
    }

    private static async Task<ProviderProvisionOpDto> WaitForTerminalOpAsync(ProviderOpsStore opsStore, string opId)
    {
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var op = opsStore.Get(opId);
            if (op is not null && ProviderOpsStore.IsTerminal(op.State))
                return op;
            await Task.Delay(10, wait.Token);
        }
    }

    // Bug 4E: ProviderUninstaller (pnpm global uninstall, CliCommand.LogoutAsync before binary deletion, standalone paths)
    [Fact]
    public async Task ProviderUninstaller_supports_pnpm_remove_calls_cli_logout_before_delete_and_guards_standalone_paths()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "4eu-home")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "4eu-user")).FullName;
        var pnpmDir = Directory.CreateDirectory(Path.Combine(owningHome, "Library", "pnpm")).FullName;
        var standaloneUsrLocalBin = Directory.CreateDirectory(Path.Combine(_root, "opt-prefix", "usr", "local", "bin")).FullName;
        var customDisallowedDir = Directory.CreateDirectory(Path.Combine(_root, "opt-disallowed")).FullName;

        var opsOrderLog = Path.Combine(home, "ops-order.log");
        var fakeCodex = Path.Combine(pnpmDir, "codex");
        var fakePnpm = Path.Combine(pnpmDir, "pnpm");
        WriteExe(fakeCodex, $$"""
            #!/bin/sh
            if [ "$1" = "--version" ]; then echo "codex-cli 0.99.0"; exit 0; fi
            if [ "$1" = "logout" ]; then printf 'logout:%s\n' "${HOME:-}" >> "{{opsOrderLog}}"; exit 0; fi
            exit 0
            """);
        WriteExe(fakePnpm, $$"""
            #!/bin/sh
            printf 'pnpm:%s\n' "$*" >> "{{opsOrderLog}}"
            if [ "$1" = "remove" ] && [ "$2" = "--global" ]; then
              rm -f "{{fakeCodex}}"
              exit 0
            fi
            exit 1
            """);

        var standaloneAgy = Path.Combine(standaloneUsrLocalBin, "agy");
        var disallowedAgy = Path.Combine(customDisallowedDir, "agy");
        WriteExe(standaloneAgy, "#!/bin/sh\necho '1.4.5'\n");
        WriteExe(disallowedAgy, "#!/bin/sh\necho '1.4.5'\n");

        var codexDir = Directory.CreateDirectory(Path.Combine(owningHome, ".codex")).FullName;
        File.WriteAllText(Path.Combine(codexDir, "auth.json"), "{\"token\":\"secret\"}");

        var agentsPath = Path.Combine(home, "agents.json");
        File.WriteAllText(agentsPath, JsonSerializer.Serialize(new[]
        {
            new
            {
                id = "codex", name = "Codex", vendorFamily = "codex",
                command = "node", args = new[] { "/gone/codex.js" }, cli = fakeCodex,
                env = new Dictionary<string, string>()
            },
            new
            {
                id = "antigravity", name = "Antigravity", vendorFamily = "antigravity",
                command = standaloneAgy, args = new[] { "acp" }, cli = standaloneAgy,
                env = new Dictionary<string, string>()
            }
        }));

        var topics = new Topics();
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", topics);

        var shell = WritePathShell(Path.Combine(_root, "4eu-shell.sh"), owningHome, $"{pnpmDir}:{standaloneUsrLocalBin}:/usr/bin:/bin");
        var loginEnv = new LoginEnvironmentSnapshot(shell, owningHome, home);
        await loginEnv.RefreshAsync(CancellationToken.None);
        var uninstaller = new ProviderUninstaller(loginEnv, agents, new AgentsOnlyLauncher(() => agents), home, owningHome, TimeProvider.System, () => []);

        // 1. Codex via pnpm runs `codex logout` (isolated HOME) BEFORE `pnpm remove --global @openai/codex` and wipes auth.json.
        var codexRes = await uninstaller.UninstallAsync(
            BuiltinProviderCatalog.All["codex"], "local", "all",
            cliInstalledByAssembly: false, removePreexistingCli: true, wipeConfigAndAuth: true, CancellationToken.None);
        Assert.True(codexRes.Succeeded, codexRes.ErrorDetail);
        var lines = File.ReadAllLines(opsOrderLog);
        Assert.Equal(2, lines.Length);
        Assert.Equal($"logout:{owningHome}", lines[0]);
        Assert.Equal("pnpm:remove --global @openai/codex", lines[1]);
        Assert.False(File.Exists(Path.Combine(codexDir, "auth.json")));

        // 2. Writable opted-in /usr/local/bin/agy outside owningHome is deleted cleanly.
        var agyRes = await uninstaller.UninstallAsync(
            BuiltinProviderCatalog.All["antigravity"], "local", "cli",
            cliInstalledByAssembly: false, removePreexistingCli: true, wipeConfigAndAuth: false, CancellationToken.None);
        Assert.True(agyRes.Succeeded, agyRes.ErrorDetail);
        Assert.False(File.Exists(standaloneAgy));
        Assert.DoesNotContain(agents, a => a.Id == "antigravity");

        // 3. Non-owned non-standalone path outside owningHome is safely refused with permission_denied.
        agents.UpsertBuiltin(new AgentDescriptor("antigravity", "Antigravity", disallowedAgy, ["acp"],
            new Dictionary<string, string>(), Cli: disallowedAgy, VendorFamily: "antigravity"));
        var refused = await uninstaller.UninstallAsync(
            BuiltinProviderCatalog.All["antigravity"], "local", "all",
            cliInstalledByAssembly: false, removePreexistingCli: true, wipeConfigAndAuth: false, CancellationToken.None);
        Assert.False(refused.Succeeded);
        Assert.Equal("permission_denied", refused.ErrorCode);
        Assert.True(File.Exists(disallowedAgy));
    }

    // Bug 4E: Tier 3 RemoteHostUninstallService clears CLI ownership & US proxy state for retired machine
    [Fact]
    public async Task Tier3_RemoteHostUninstallService_clears_cli_ownership_and_us_proxy_state_for_retired_machine()
    {
        var topics = new Topics();
        using var db = AppDatabase.Open(Path.Combine(_root, "4e-tier3.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts-t3"), summaries);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var registry = new SessionRegistry(hub, sessions, new FakeLauncher(), TimeProvider.System, TextWriter.Null, work);
        var status = new MachineStatus(topics, ["workbox-retire", "workbox-keep"]);
        var machines = new MachineSet(new LocalMachine(hub, sessions, registry, new Assembly.Infrastructure.Chat.Attachments.AttachmentStore(Path.Combine(_root, "att-t3"))));
        var profiles = new MachineStore(db);
        profiles.Import(new SavedMachine("workbox-retire", "retire.example", 2222, SavedMachine.InstalledTokenFile));
        profiles.Import(new SavedMachine("workbox-keep", "keep.example", 2223, SavedMachine.InstalledTokenFile));
        db.Writer.Write("mirror.t3", scope =>
        {
            scope.Execute("CREATE TABLE IF NOT EXISTS engine_mirror(machine TEXT PRIMARY KEY, name TEXT NOT NULL, generation INTEGER NOT NULL DEFAULT 0, through INTEGER NOT NULL DEFAULT 0, at_json TEXT, retained_after INTEGER NOT NULL DEFAULT 0, state TEXT NOT NULL, updated_ms INTEGER NOT NULL DEFAULT 0);");
            scope.Execute("CREATE TABLE IF NOT EXISTS engine_mirror_row(machine TEXT NOT NULL, entity_kind TEXT NOT NULL, entity_id TEXT NOT NULL, generation INTEGER NOT NULL, version INTEGER NOT NULL, row_json TEXT NOT NULL, PRIMARY KEY(machine,generation,entity_kind,entity_id));");
            scope.Execute("CREATE TABLE IF NOT EXISTS engine_event(id TEXT PRIMARY KEY, version INTEGER NOT NULL, machine TEXT NOT NULL, created_ms INTEGER NOT NULL, updated_ms INTEGER NOT NULL, seq INTEGER NOT NULL, kind TEXT NOT NULL, entity_kind TEXT NOT NULL, entity_id TEXT NOT NULL, entity_version INTEGER NOT NULL, at_ms INTEGER NOT NULL, late INTEGER NOT NULL, data_json TEXT NOT NULL);");
            scope.Execute("INSERT INTO engine_mirror(machine,name,generation,through,retained_after,state,updated_ms) VALUES('engine-retire','workbox-retire',1,0,0,'live',1000);");
            return 0;
        });

        var prefs = new PreferenceStore(db);
        var policyStore = new ProviderPolicyStore(prefs, db.Writer);
        policyStore.SetCliOwnership("workbox-retire", "claude", true, "/home/u/.local/bin/claude", "native");
        policyStore.SetCliOwnership("workbox-keep", "claude", true, "/home/u/.local/bin/claude", "native");

        prefs.Save(JsonSerializer.SerializeToElement(new Dictionary<string, Dictionary<string, Dictionary<string, string>>>
        {
            [UsProxyCoordinator.PreferenceKey] = new()
            {
                ["engine-retire"] = new() { ["muse"] = "ssh" },
                ["engine-keep"] = new() { ["muse"] = "auto" }
            }
        }));

        await using var coordinator = new UsProxyCoordinator("local", prefs, null, null, null, TextWriter.Null);
        var okShell = new RecordingRemoteShell();
        var releaseFeed = new RemoteReleaseFeed(new HttpClient(new NotFoundHandler()));
        var machinesFeature = new MachinesFeature(machines, status, () => { }, TimeProvider.System, store: profiles);
        await using var connections = new RemoteConnections(profiles, db.Writer, machines, status, hub, sessions, topics, TextWriter.Null, machinesFeature);
        var safety = new ProviderSafetyService(db, sessions, summaries, registry, null, null, null);

        var svc = new RemoteHostUninstallService(
            db, profiles, connections, new RemoteReleaseInstall(releaseFeed, okShell, TimeProvider.System),
            safety, policyStore, TimeProvider.System,
            clearUsProxyAsync: coordinator.ClearMachineAsync);

        var reply = await svc.UninstallAsync(new UninstallRemoteArgs("workbox-retire", DeleteRemoteData: false, PurgeLocalCache: false), CancellationToken.None);

        Assert.True(reply.Uninstalled);
        Assert.Null(policyStore.GetCliOwnership("workbox-retire", "claude"));
        Assert.NotNull(policyStore.GetCliOwnership("workbox-keep", "claude"));
        Assert.Empty(coordinator.ReadSavedProvidersForMachineLocked("engine-retire"));
        Assert.Single(coordinator.ReadSavedProvidersForMachineLocked("engine-keep"));

        // Also verify remote uninstall inspection enriches remote impact with validated desktop CLI ownership:
        var remoteImpactMatching = new ProviderUninstallMachineImpactDto(
            "local", "local", true, true, true, CliInstalledByAssembly: false, "native", "/home/u/.local/bin/claude", false);
        var serviceForInspect = new ProviderProvisioningService(
            policyStore, new ProviderOpsStore(topics, TimeProvider.System), safety,
            new LoginEnvironmentSnapshot("/bin/sh", _root, _root), null, new FakeLauncher(), profiles, connections,
            new StubUpdateSource(), new RemoteReleaseFeed(new HttpClient(new NotFoundHandler())), work, TimeProvider.System,
            new HttpClient(new NotFoundHandler()), TextWriter.Null, _root, _root, () => [],
            (_, _, _) => Task.CompletedTask, (_, _, _) => Task.CompletedTask);
        var enrichedOwned = serviceForInspect.EnrichRemoteImpactOwnership("workbox-keep", "claude", remoteImpactMatching);
        Assert.True(enrichedOwned.CliInstalledByAssembly);
        var remoteImpactDrifted = remoteImpactMatching with { CliPath = "/home/u/other/claude" };
        var enrichedDrifted = serviceForInspect.EnrichRemoteImpactOwnership("workbox-keep", "claude", remoteImpactDrifted);
        Assert.False(enrichedDrifted.CliInstalledByAssembly);

        // And verify RemoteHostUninstallService StartUninstallAsync + WaitUninstallAsync runs detached from request deadline:
        var slowGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var detachedSvc = new RemoteHostUninstallService(
            db, profiles, connections,
            new RemoteReleaseInstall(releaseFeed, new GatedRemoteShell(slowGate.Task), TimeProvider.System),
            safety, policyStore, TimeProvider.System,
            clearUsProxyAsync: coordinator.ClearMachineAsync,
            work: work);
        using var expiredRpc = new CancellationTokenSource();
        var started = await detachedSvc.StartUninstallAsync(
            new UninstallRemoteArgs("workbox-keep", DeleteRemoteData: false, PurgeLocalCache: false), expiredRpc.Token);
        expiredRpc.Cancel();
        var pending = await detachedSvc.WaitUninstallAsync(started.OpId, 10, CancellationToken.None);
        Assert.False(pending.Done);
        slowGate.TrySetResult("");
        var done = await detachedSvc.WaitUninstallAsync(started.OpId, 5_000, CancellationToken.None);
        Assert.True(done.Done);
        Assert.True(done.Result?.Uninstalled);
        Assert.Null(profiles.Get("workbox-keep", CancellationToken.None));
    }

    // Bug 4F
    [Fact]
    public async Task TwoTrack_preserves_error_after_finally_distinguishes_homebrew_and_tracks_running_per_machine()
    {
        var topics = new Topics();
        using var db = AppDatabase.Open(Path.Combine(_root, "4f-twotrack.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts-4f"), summaries);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        await using var registry = new SessionRegistry(hub, sessions, new FakeLauncher(), TimeProvider.System, TextWriter.Null, work);
        var status = new MachineStatus(topics, ["box-a", "box-b"]);
        status.Reachable("box-a");
        status.Reachable("box-b");
        var barrier = new ApplyBarrier();
        var progress = new UpdateProgress(status);
        var safety = new ProviderSafetyService(db, sessions, summaries, registry, null, null, null);

        var boxAEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBoxA = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var boxBDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var localDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var coordinator = new TwoTrackUpdateCoordinator(
            status, safety, barrier, progress, work, TextWriter.Null,
            autoUpdateToolsEnabled: () => true,
            autoDownloadUpdatesEnabled: () => false,
            isProviderProvisionedAndEnabled: _ => true,
            isProviderDisabledOrHeld: (_, _, _) => Task.FromResult(false),
            updateAdaptersSideBySideAsync: (machine, _, _, _) =>
            {
                if (machine is null)
                    throw new CallFailed("adapter bundle download failed", "network");
                return Task.CompletedTask;
            },
            updateSingleCliAsync: async (machine, provider, _, _) =>
            {
                if (machine == "box-a")
                {
                    boxAEntered.TrySetResult(true);
                    return await releaseBoxA.Task;
                }
                if (machine == "box-b")
                {
                    boxBDone.TrySetResult(true);
                    return provider == "codex" ? "external_managed" : "homebrew";
                }
                return null;
            },
            stageRemoteBackendAsync: (_, _, _) => throw new InvalidOperationException(),
            applyStagedRemoteAsync: (_, _, _, _) => Task.CompletedTask,
            stageDesktopAsync: (_, _, _) => Task.CompletedTask,
            restartDesktopAsync: (_, _) => Task.CompletedTask,
            desktopReadyVersion: () => null,
            recheckMachine: _ => { },
            canStageDesktop: false);

        // 1. Adapter error on local must remain preserved in AutoToolsStatus after finally completes!
        coordinator.AfterCheck(null, true, [new UpdateItem("adapter", "claude-agent-acp", "0.1.0", "0.2.0", UpdateItem.Behind)]);
        // 2. Concurrent Track 1 on box-a (held open) and box-b (returns external_managed vs homebrew).
        coordinator.AfterCheck("box-a", true, [new UpdateItem("cli", "claude", "1.0.0", "2.0.0", UpdateItem.Behind, ManagedBy: "native")]);
        coordinator.AfterCheck("box-b", true, [
            new UpdateItem("cli", "codex", "0.1.0", "0.2.0", UpdateItem.Behind, ManagedBy: "volta"),
            new UpdateItem("cli", "claude", "1.0.0", "2.0.0", UpdateItem.Behind, ManagedBy: "npm")
        ]);

        await boxAEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await boxBDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (status.Items.Single(i => i.Name is null).AutoToolsStatus is not { Running: false, Error: not null })
            await Task.Delay(20, waitCts.Token);

        var localAuto = status.Items.Single(i => i.Name is null).AutoToolsStatus!;
        Assert.Equal("adapter bundle download failed", localAuto.Error);
        Assert.Equal("adapter bundle download failed", localAuto.Summary);
        localDone.TrySetResult(true);

        // Wait until box-b finishes updating its items.
        while (status.Items.Single(i => i.Name == "box-b").Updates?.Any(u => u.Name == "codex" && u.StageState == "external_managed") != true)
            await Task.Delay(20, waitCts.Token);

        // While box-a CLI update is STILL running, local and box-b finishing must NOT clear box-a's per-machine running flag!
        Assert.True(coordinator.IsTrack1Running("box-a"));
        Assert.False(coordinator.IsTrack1Running("box-b"));
        Assert.False(coordinator.IsTrack1Running(null));

        var boxBCodex = status.Items.Single(i => i.Name == "box-b").Updates!.Single(u => u.Name == "codex");
        Assert.Equal("external_managed", boxBCodex.StageState);
        Assert.Equal("volta", boxBCodex.ManagedBy);
        Assert.DoesNotContain("Homebrew", boxBCodex.DeferReason ?? "", StringComparison.OrdinalIgnoreCase);

        var boxBClaude = status.Items.Single(i => i.Name == "box-b").Updates!.Single(u => u.Name == "claude");
        Assert.Equal("external_managed", boxBClaude.StageState);
        Assert.Equal("Managed via Homebrew", boxBClaude.DeferReason);

        // Unblock box-a cleanly and dispose work queue.
        releaseBoxA.TrySetResult(null);
        await work.DisposeAsync();
        Assert.False(coordinator.IsTrack1Running("box-a"));
    }

    private static void WriteExe(string path, string content)
    {
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static string WritePathShell(string path, string isolatedHome, string forcedPath)
    {
        WriteExe(path, $$"""
            #!/bin/sh
            export HOME="{{isolatedHome}}"
            export PATH="{{forcedPath}}"
            shift
            exec /bin/sh -c "$1"
            """);
        return path;
    }

    private sealed class RecordingRemoteShell : RemoteReleaseShell
    {
        internal override Task<string> RunAsync(string target, string command, Action<string>? line, CancellationToken ct) =>
            Task.FromResult("");
    }

    private sealed class GatedRemoteShell(Task<string> gate) : RemoteReleaseShell
    {
        internal override Task<string> RunAsync(string target, string command, Action<string>? line, CancellationToken ct) => gate;
    }

    private sealed class StubUpdateSource : IUpdateSource
    {
        public Task<UpdateWanted> WantedAsync(CancellationToken ct, bool fresh = false) =>
            Task.FromResult(new UpdateWanted(
                null,
                null,
                new Dictionary<string, string?>(),
                null,
                new Dictionary<string, string?>()));
        public bool StartsRemoteUpdates(string machine) => false;
        public Task InstallAsync(string machine, Action<string> progress, CancellationToken ct) => Task.CompletedTask;
        public Task UpdateAsync(IReadOnlyList<MachineBehind> machines, bool automatic, Action<string> progress, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NotFoundHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
