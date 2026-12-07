using Assembly.Application.Common;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Preferences;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Topics;
using Assembly.Infrastructure.Updates;
using Assembly.Infrastructure.Updates.Providers;
using Assembly.Tests.Features.Chat.Sessions;

namespace Assembly.Tests.Infrastructure.Updates;

public sealed class ProviderStartupLoopFixesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("assembly-startup-loop-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task TwoTrack_does_not_loop_when_cli_or_adapter_update_does_not_advance_version()
    {
        var topics = new Topics();
        using var db = AppDatabase.Open(Path.Combine(_root, "loop.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts"), summaries);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        await using var registry = new SessionRegistry(hub, sessions, new FakeLauncher(), TimeProvider.System, TextWriter.Null, work);
        var status = new MachineStatus(topics, []);
        var barrier = new ApplyBarrier();
        var progress = new UpdateProgress(status);
        var safety = new ProviderSafetyService(db, sessions, summaries, registry, null, null, null);
        var policyStore = new ProviderPolicyStore(new PreferenceStore(db), db.Writer);
        policyStore.SetProvisioned("codex", true);

        var items = new UpdateItem[]
        {
            new("adapter", "codex-acp", "0.1.0", "0.2.0", UpdateItem.Behind),
            new("cli", "codex", "0.1.0", "0.2.0", UpdateItem.Behind, ManagedBy: "npm")
        };

        var adapterCalls = 0;
        var cliCalls = 0;
        var recheckCount = 0;
        var firstAdapterDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCliDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCliDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        TwoTrackUpdateCoordinator? coordinator = null;
        coordinator = new TwoTrackUpdateCoordinator(
            status, safety, barrier, progress, work, TextWriter.Null,
            autoUpdateToolsEnabled: () => true,
            autoDownloadUpdatesEnabled: () => false,
            isProviderProvisionedAndEnabled: policyStore.IsProvisionedAndEnabled,
            isProviderDisabledOrHeld: (_, _, _) => Task.FromResult(false),
            updateAdaptersSideBySideAsync: (_, _, _, _) =>
            {
                var n = Interlocked.Increment(ref adapterCalls);
                if (n == 1) firstAdapterDone.TrySetResult();
                return Task.CompletedTask;
            },
            updateSingleCliAsync: (_, _, _, _) =>
            {
                var n = Interlocked.Increment(ref cliCalls);
                if (n == 1) firstCliDone.TrySetResult();
                if (n == 2) secondCliDone.TrySetResult();
                return Task.FromResult<string?>(null);
            },
            stageRemoteBackendAsync: (_, _, _) => throw new InvalidOperationException(),
            applyStagedRemoteAsync: (_, _, _, _) => Task.CompletedTask,
            stageDesktopAsync: (_, _, _) => Task.CompletedTask,
            restartDesktopAsync: (_, _) => Task.CompletedTask,
            desktopReadyVersion: () => null,
            recheckMachine: machine =>
            {
                // Cap test recursion so a broken loop fails cleanly instead of hanging forever.
                if (Interlocked.Increment(ref recheckCount) <= 10)
                    coordinator!.AfterCheck(machine, true, items);
            },
            canStageDesktop: false);

        coordinator.AfterCheck(null, true, items);
        await Task.WhenAll(
            firstAdapterDone.Task.WaitAsync(TimeSpan.FromSeconds(5)),
            firstCliDone.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // Drain any cascading background rechecks.
        await work.DisposeAsync();

        Assert.Equal(1, adapterCalls);
        Assert.Equal(1, cliCalls);

        // Explicit manual Check for updates clears suppression so user can retry once.
        await using var work2 = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        var retryCalls = 0;
        var retryDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TwoTrackUpdateCoordinator? coord2 = null;
        coord2 = new TwoTrackUpdateCoordinator(
            status, safety, barrier, progress, work2, TextWriter.Null,
            autoUpdateToolsEnabled: () => true,
            autoDownloadUpdatesEnabled: () => false,
            isProviderProvisionedAndEnabled: policyStore.IsProvisionedAndEnabled,
            isProviderDisabledOrHeld: (_, _, _) => Task.FromResult(false),
            updateAdaptersSideBySideAsync: (_, _, _, _) => Task.CompletedTask,
            updateSingleCliAsync: (_, _, _, _) =>
            {
                var n = Interlocked.Increment(ref retryCalls);
                if (n == 2) retryDone.TrySetResult();
                return Task.FromResult<string?>(null);
            },
            stageRemoteBackendAsync: (_, _, _) => throw new InvalidOperationException(),
            applyStagedRemoteAsync: (_, _, _, _) => Task.CompletedTask,
            stageDesktopAsync: (_, _, _) => Task.CompletedTask,
            restartDesktopAsync: (_, _) => Task.CompletedTask,
            desktopReadyVersion: () => null,
            recheckMachine: _ => { },
            canStageDesktop: false);

        coord2.AfterCheck(null, true, [items[1]]);
        coord2.ClearStageSuppression(null);
        coord2.AfterCheck(null, true, [items[1]]);
        await retryDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await work2.DisposeAsync();
        Assert.Equal(2, retryCalls);
    }

    [Fact]
    public async Task ProviderInstallerExecutor_passes_targetVersionOverride_into_detection_and_refuses_silent_noop_on_external_cli()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "home-ext")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "user-ext")).FullName;
        var customBin = Directory.CreateDirectory(Path.Combine(_root, "custom-bin")).FullName;
        var codexBin = Path.Combine(customBin, "codex");
        File.WriteAllText(codexBin, "#!/bin/sh\necho 'codex-cli 0.1.0'\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(codexBin, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var agentsPath = Path.Combine(home, "agents.json");
        var originalJson = $$"""
            [
              {
                "id": "codex",
                "vendorFamily": "codex",
                "name": "Codex",
                "command": "node",
                "args": ["adapter.js"],
                "cli": "{{codexBin.Replace("\\", "\\\\")}}",
                "env": {}
              }
            ]
            """;
        File.WriteAllText(agentsPath, originalJson);
        var topics = new Topics();
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", topics);
        var published = 0;
        using var sub = topics.Subscribe(AgentsFile.Topic, "local", _ => { }, (_, _) => Interlocked.Increment(ref published));

        var prevPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", $"{customBin}{Path.PathSeparator}{prevPath}");
            var loginEnv = new LoginEnvironmentSnapshot("/bin/sh", owningHome, home);
            await loginEnv.RefreshAsync(CancellationToken.None);

            var executor = new ProviderInstallerExecutor(
                loginEnv, agents, new AgentsOnlyLauncher(() => agents), home, owningHome,
                new HttpClient(), TimeProvider.System, () => [], () => "codex");

            var outcome = await executor.InstallAsync(
                BuiltinProviderCatalog.All["codex"], "local", "cli",
                forceRepair: false, updateOutdated: true, resetCustomPath: false,
                adapterTagOverride: null, adapterManifestShaOverride: null,
                targetVersionOverride: "0.2.0", wantProvidersOverride: "codex",
                _ => { }, CancellationToken.None);

            Assert.False(outcome.Succeeded, "Outdated externally-managed CLI must not silently report Succeeded=true without updating.");
            Assert.Equal("external_managed", outcome.ErrorCode);
            Assert.Equal(0, Volatile.Read(ref published));
            Assert.Equal(originalJson, File.ReadAllText(agentsPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", prevPath);
        }
    }

    [Fact]
    public void AgentsFile_SetBuiltinCli_with_unchanged_path_does_not_rewrite_or_publish()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "agents-noop")).FullName;
        var agentsPath = Path.Combine(home, "agents.json");
        var prettyJson = """
            [
              {
                "id": "codex",
                "vendorFamily": "codex",
                "name": "Codex",
                "command": "node",
                "args": ["adapter.js"],
                "cli": "/fixture/codex",
                "env": {}
              }
            ]
            """;
        File.WriteAllText(agentsPath, prettyJson);
        var topics = new Topics();
        var source = new AgentsFile(agentsPath);
        source.BindOwner("local-engine", topics);
        var published = new List<string>();
        using var sub = topics.Subscribe(AgentsFile.Topic, "local-engine", _ => { }, (_, json) => published.Add(json));

        var beforeRevision = source.Revision;
        var afterRevision = source.SetBuiltinCli("codex", "/fixture/codex");

        Assert.Equal(beforeRevision, afterRevision);
        Assert.Empty(published);
        Assert.Equal(prettyJson, File.ReadAllText(agentsPath));
    }

    [Fact]
    public async Task AgentsFile_concurrent_in_process_reads_serialize_without_runtime_settings_busy()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "agents-concurrent")).FullName;
        var agentsPath = Path.Combine(home, "agents.json");
        File.WriteAllText(agentsPath, """
            [{"id":"codex","name":"Codex","vendorFamily":"codex","command":"node","args":["adapter.js"],"cli":"/fixture/codex","env":{}}]
            """);
        var topics = new Topics();
        var source = new AgentsFile(agentsPath);
        source.BindOwner("local-engine", topics);

        using var barrier = new Barrier(16);
        var tasks = Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
        {
            barrier.SignalAndWait();
            for (var i = 0; i < 8; i++)
            {
                var reply = source.Read("codex");
                Assert.Equal("codex", reply.Provider);
            }
        })).ToArray();

        await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task Pnpm_installed_cli_is_detected_and_updated_via_pnpm_add_global()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "pnpm-home")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "pnpm-owner")).FullName;
        var pnpmDir = Directory.CreateDirectory(Path.Combine(owningHome, "Library", "pnpm")).FullName;
        var versionFile = Path.Combine(home, "codex-version.txt");
        var pnpmArgsFile = Path.Combine(home, "pnpm-args.txt");
        File.WriteAllText(versionFile, "0.166.0\n");

        var fakeCodex = Path.Combine(pnpmDir, "codex");
        var fakePnpm = Path.Combine(pnpmDir, "pnpm");
        File.WriteAllText(fakeCodex, $$"""
            #!/bin/sh
            printf 'codex-cli %s\n' "$(cat '{{versionFile}}')"
            """);
        File.WriteAllText(fakePnpm, $$"""
            #!/bin/sh
            printf '%s\n' "$*" > '{{pnpmArgsFile}}'
            if [ "$1" = "add" ] && [ "$2" = "--global" ]; then
              printf '0.174.0\n' > '{{versionFile}}'
              exit 0
            fi
            exit 1
            """);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(fakeCodex, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(fakePnpm, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var agentsPath = Path.Combine(home, "agents.json");
        File.WriteAllText(agentsPath, $$$"""
            [{"id":"codex","name":"Codex","vendorFamily":"codex","command":"node","args":["adapter.js"],"cli":"{{{fakeCodex}}}","env":{}}]
            """);
        var topics = new Topics();
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", topics);

        var prevPath = Environment.GetEnvironmentVariable("PATH") ?? "";
        try
        {
            Environment.SetEnvironmentVariable("PATH", $"{pnpmDir}{Path.PathSeparator}{prevPath}");
            var loginEnv = new LoginEnvironmentSnapshot("/bin/sh", owningHome, home);
            await loginEnv.RefreshAsync(CancellationToken.None);

            var executor = new ProviderInstallerExecutor(
                loginEnv, agents, new AgentsOnlyLauncher(() => agents), home, owningHome,
                new HttpClient(), TimeProvider.System, () => [], () => "codex");

            var outcome = await executor.InstallAsync(
                BuiltinProviderCatalog.All["codex"], "local", "cli",
                forceRepair: false, updateOutdated: true, resetCustomPath: false,
                adapterTagOverride: null, adapterManifestShaOverride: null,
                targetVersionOverride: "0.174.0", wantProvidersOverride: "codex",
                _ => { }, CancellationToken.None);

            Assert.True(outcome.Succeeded, outcome.ErrorDetail);
            Assert.Equal("pnpm", outcome.CliManager);
            Assert.Equal("add --global @openai/codex@0.174.0", File.ReadAllText(pnpmArgsFile).Trim());
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", prevPath);
        }
    }
}
