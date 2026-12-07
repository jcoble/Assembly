using Assembly.Application.Common;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Preferences;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Remote.Install;
using Assembly.Infrastructure.Topics;
using Assembly.Infrastructure.Updates;
using Assembly.Infrastructure.Updates.Providers;
using Assembly.Tests.Features.Chat.Sessions;

namespace Assembly.Tests.Infrastructure.Updates;

public sealed class ProviderQaFixesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("assembly-provider-qa-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    [Fact]
    public void Per_machine_holds_are_subtracted_from_effective_want_providers_and_empty_csv_stays_distinct_from_null()
    {
        var topics = new Topics();
        using var db = AppDatabase.Open(Path.Combine(_root, "holds.db"), TimeProvider.System, topics);
        var policyStore = new ProviderPolicyStore(new PreferenceStore(db), db.Writer);

        policyStore.SetProvisioned("claude", true);
        policyStore.SetProvisioned("codex", true);
        policyStore.SetHold("local", "codex", true);
        policyStore.SetHold("workbox-a", "claude", true);
        policyStore.SetHold("workbox-a", "codex", true);

        Assert.Equal(["claude"], policyStore.ReadEffectiveProvisionedForMachine("local"));
        Assert.Equal("claude", policyStore.ReadEffectiveProvisionedCsvForMachine("local"));
        Assert.Equal(["claude", "codex"], policyStore.ReadEffectiveProvisionedForMachine("workbox-b"));
        Assert.Equal("claude,codex", policyStore.ReadEffectiveProvisionedCsvForMachine("workbox-b"));
        Assert.Empty(policyStore.ReadEffectiveProvisionedForMachine("workbox-a"));
        Assert.Equal("", policyStore.ReadEffectiveProvisionedCsvForMachine("workbox-a"));

        // Explicit empty CSV (all other built-ins held) must NOT fall back to existingBuiltins.
        var allHeldCsv = ProviderInstallerExecutor.BuildWantProvidersCsv(
            wantProvidersOverride: "",
            fallbackCsv: "claude,codex",
            existingBuiltins: ["claude", "codex"],
            installingId: "antigravity");
        Assert.Equal("antigravity", allHeldCsv);

        // Unspecified null CSV preserves existingBuiltins.
        var unspecifiedCsv = ProviderInstallerExecutor.BuildWantProvidersCsv(
            wantProvidersOverride: null,
            fallbackCsv: null,
            existingBuiltins: ["claude"],
            installingId: "codex");
        Assert.Equal("claude,codex", unspecifiedCsv);
    }

    [Fact]
    public async Task TwoTrack_skips_adapter_and_cli_updates_on_machine_with_holds_while_updating_unheld_machines()
    {
        var topics = new Topics();
        using var db = AppDatabase.Open(Path.Combine(_root, "twotrack-holds.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts-tt"), summaries);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        await using var registry = new SessionRegistry(hub, sessions, new FakeLauncher(), TimeProvider.System, TextWriter.Null, work);
        var status = new MachineStatus(topics, ["workbox-unheld"]);
        status.Reachable("workbox-unheld");
        var barrier = new ApplyBarrier();
        var progress = new UpdateProgress(status);
        var safety = new ProviderSafetyService(db, sessions, summaries, registry, null, null, null);
        var policyStore = new ProviderPolicyStore(new PreferenceStore(db), db.Writer);
        policyStore.SetProvisioned("claude", true);
        policyStore.SetHold("local", "claude", true);

        var adapterMachines = new List<string>();
        var cliUpdated = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapterUpdated = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var coordinator = new TwoTrackUpdateCoordinator(
            status, safety, barrier, progress, work, TextWriter.Null,
            autoUpdateToolsEnabled: () => true,
            autoDownloadUpdatesEnabled: () => false,
            isProviderProvisionedAndEnabled: policyStore.IsProvisionedAndEnabled,
            isProviderDisabledOrHeld: (m, p, _) => Task.FromResult(policyStore.IsDisabled(p) || policyStore.HasHold(m ?? "local", p)),
            updateAdaptersSideBySideAsync: (m, _, _, _) =>
            {
                lock (adapterMachines) adapterMachines.Add(m ?? "local");
                adapterUpdated.TrySetResult(m ?? "local");
                return Task.CompletedTask;
            },
            updateSingleCliAsync: (m, p, _, _) =>
            {
                cliUpdated.TrySetResult($"{m ?? "local"}:{p}");
                return Task.FromResult<string?>(null);
            },
            stageRemoteBackendAsync: (_, _, _) => throw new InvalidOperationException(),
            applyStagedRemoteAsync: (_, _, _, _) => Task.CompletedTask,
            stageDesktopAsync: (_, _, _) => Task.CompletedTask,
            restartDesktopAsync: (_, _) => Task.CompletedTask,
            desktopReadyVersion: () => null,
            recheckMachine: _ => { },
            canStageDesktop: false);

        // Local has hold on claude: neither adapter nor CLI update should run locally.
        coordinator.AfterCheck(null, true, [
            new UpdateItem("adapter", "claude-agent-acp", "0.1.0", "0.2.0", UpdateItem.Behind),
            new UpdateItem("cli", "claude", "1.0.0", "2.0.0", UpdateItem.Behind, ManagedBy: "native")
        ]);
        // Remote has no hold on claude: both adapter and CLI updates should run on remote.
        coordinator.AfterCheck("workbox-unheld", true, [
            new UpdateItem("adapter", "claude-agent-acp", "0.1.0", "0.2.0", UpdateItem.Behind),
            new UpdateItem("cli", "claude", "1.0.0", "2.0.0", UpdateItem.Behind, ManagedBy: "native")
        ]);

        Assert.Equal("workbox-unheld", await adapterUpdated.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("workbox-unheld:claude", await cliUpdated.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await work.DisposeAsync();
        Assert.DoesNotContain("local", adapterMachines);
    }

    [Fact]
    public async Task ProviderSafetyService_FindProviderBlockers_ignores_null_agent_workflow_steps_and_other_providers()
    {
        var topics = new Topics();
        using var db = AppDatabase.Open(Path.Combine(_root, "wf-blockers.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts-wf"), summaries);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        await using var registry = new SessionRegistry(hub, sessions, new FakeLauncher(), TimeProvider.System, TextWriter.Null, work);

        var claudeSession = sessions.Create("claude", "/repo");
        db.Writer.Write("seed.workflows", scope =>
        {
            scope.Execute("CREATE TABLE IF NOT EXISTS engine_meta(singleton INTEGER PRIMARY KEY, machine_id TEXT NOT NULL);");
            scope.Execute("INSERT OR REPLACE INTO engine_meta(singleton, machine_id) VALUES (1, 'local-engine');");
            scope.Execute("CREATE TABLE IF NOT EXISTS engine_run(id TEXT PRIMARY KEY, machine TEXT NOT NULL, title TEXT, state TEXT NOT NULL, ended_ms INTEGER);");
            scope.Execute("CREATE TABLE IF NOT EXISTS engine_step(id TEXT PRIMARY KEY, run_id TEXT NOT NULL, session_id TEXT);");
            // Workflow with an unassigned step (session_id NULL -> si.agent IS NULL)
            scope.Execute("INSERT INTO engine_run(id, machine, title, state, ended_ms) VALUES ('run-unassigned', 'local-engine', 'Pending Workflow', 'running', NULL);");
            scope.Execute("INSERT INTO engine_step(id, run_id, session_id) VALUES ('step-null', 'run-unassigned', NULL);");
            // Workflow actively running a Claude step
            scope.Execute("INSERT INTO engine_run(id, machine, title, state, ended_ms) VALUES ('run-claude', 'local-engine', 'Claude Build', 'running', NULL);");
            scope.Execute("INSERT INTO engine_step(id, run_id, session_id) VALUES ('step-claude', 'run-claude', $sid);", new Application.Common.Database.SqlArg("$sid", claudeSession.SessionId));
            return 0;
        });

        var safety = new ProviderSafetyService(db, sessions, summaries, registry, null, null, null);
        Assert.Empty(safety.FindProviderBlockers("local", "muse", CancellationToken.None));
        Assert.Empty(safety.FindProviderBlockers("local", "codex", CancellationToken.None));
        var claudeBlockers = safety.FindProviderBlockers("local", "claude", CancellationToken.None);
        Assert.Single(claudeBlockers);
        Assert.Equal("run-claude", claudeBlockers[0].SessionId);
    }

    [Fact]
    public void CliCommand_detects_antigravity_standalone_manager_for_local_bin_and_strips_stack_traces()
    {
        var fakeHome = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        var localBin = Directory.CreateDirectory(Path.Combine(fakeHome, ".local", "bin")).FullName;
        var agyPath = Path.Combine(localBin, "agy");
        File.WriteAllText(agyPath, "#!/bin/sh\necho 1.2.3\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(agyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["PATH"] = localBin };
        var manager = CliCommand.DetectManager(BuiltinProviderCatalog.All["antigravity"], agyPath, env);
        Assert.Equal("standalone", manager);

        // Stack-trace sanitizer must strip ANSI escapes, stack frames, and npm log footers.
        var rawStderr = new[]
        {
            "\u001b[31mnpm error code EACCES\u001b[0m",
            "npm error syscall unlink",
            "npm error Error: EACCES: permission denied, unlink '/usr/local/lib/node_modules/@openai/codex'",
            "    at Object.unlinkSync (node:fs:1857:18)",
            "    at Module._compile (node:internal/modules/cjs/loader:1546:14)",
            "Node.js v22.14.0",
            "npm error A complete log of this run can be found in: /Users/jesse/.npm/_logs/2026-debug.log"
        };
        var summary = CliErrorSanitizer.SummarizeProcessFailure("npm", 1, rawStderr, []);
        Assert.DoesNotContain("\u001b", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("at Object.unlinkSync", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("complete log", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("Node.js v22", summary, StringComparison.Ordinal);
        Assert.True(summary.Length <= 220);
        Assert.Contains("EACCES", summary, StringComparison.Ordinal);
    }
}
