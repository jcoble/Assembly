using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Assembly.Application.Common;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Preferences;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Remote;
using Assembly.Infrastructure.Socket;
using Assembly.Infrastructure.Topics;
using Assembly.Infrastructure.Updates;
using Assembly.Infrastructure.Updates.Providers;
using Assembly.Tests.Features.Chat.Sessions;
using Microsoft.Extensions.Time.Testing;

namespace Assembly.Tests.Infrastructure.Updates;

public sealed class ProviderReviewFixesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("assembly-provider-review-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task AdapterOnly_install_preserves_stored_cli_ownership_locally_and_remotely()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "user-home")).FullName;
        var localBin = Directory.CreateDirectory(Path.Combine(owningHome, ".local", "bin")).FullName;
        var agyBin = Path.Combine(localBin, "agy");
        File.WriteAllText(agyBin, "#!/bin/sh\necho '1.4.5'\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(agyBin, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var agentsPath = Path.Combine(home, "agents.json");
        AgentsFile.EnsureEmptyFile(agentsPath);
        var topics = new Topics();
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", topics);

        using var db = AppDatabase.Open(Path.Combine(home, "assembly.db"), TimeProvider.System, topics);
        var policyStore = new ProviderPolicyStore(new PreferenceStore(db), db.Writer);
        policyStore.SetCliOwnership("local", "antigravity", true, agyBin, "native");

        var loginEnv = new LoginEnvironmentSnapshot("/bin/sh", owningHome, home);
        await loginEnv.RefreshAsync(CancellationToken.None);

        var executor = new ProviderInstallerExecutor(
            loginEnv, agents, new AgentsOnlyLauncher(() => agents), home, owningHome,
            new HttpClient(), TimeProvider.System, () => [], () => "antigravity",
            policyStore: policyStore);

        var outcome = await executor.InstallAsync(
            BuiltinProviderCatalog.All["antigravity"], "local", "adapter",
            forceRepair: false, updateOutdated: false, resetCustomPath: false,
            null, null, null, "antigravity", _ => { }, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.True(outcome.CliInstalledByAssembly, "Local adapter-only install must preserve stored CLI ownership.");

        // Remote executor has no desktop ProviderPolicyStore and returns CliInstalledByAssembly=false:
        // caller merge must preserve stored ownership unless replaced by an external Homebrew install.
        var remoteExisting = new CliOwnershipRecord(true, "/home/u/.local/bin/claude", "native");
        var merged = ProviderProvisioningService.ResolveCliOwnershipAfterSuccess(remoteExisting, false, "/home/u/.local/bin/claude", "native");
        Assert.True(merged.InstalledByAssembly);
        Assert.Equal("/home/u/.local/bin/claude", merged.Path);

        var mergedPreexisting = ProviderProvisioningService.ResolveCliOwnershipAfterSuccess(null, false, "/usr/local/bin/claude", "homebrew");
        Assert.False(mergedPreexisting.InstalledByAssembly);

        // Switching to a different pre-existing standalone binary path B must NOT inherit Assembly ownership from path A.
        var mergedSwitchedPath = ProviderProvisioningService.ResolveCliOwnershipAfterSuccess(remoteExisting, false, "/home/u/custom/claude", "standalone");
        Assert.False(mergedSwitchedPath.InstalledByAssembly);
        Assert.Equal("/home/u/custom/claude", mergedSwitchedPath.Path);

        // Switching manager (e.g., native -> npm) at the same or different path must also drop stale ownership.
        var mergedSwitchedManager = ProviderProvisioningService.ResolveCliOwnershipAfterSuccess(remoteExisting, false, "/home/u/.local/bin/claude", "npm");
        Assert.False(mergedSwitchedManager.InstalledByAssembly);
    }

    [Fact]
    public async Task Uninstaller_unlinks_optional_auth_symlink_without_deleting_target_file()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "home-symlink")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "user-symlink")).FullName;
        var docsDir = Directory.CreateDirectory(Path.Combine(owningHome, "Documents")).FullName;
        var targetFile = Path.Combine(docsDir, "important.txt");
        File.WriteAllText(targetFile, "keep-me");

        var codexDir = Directory.CreateDirectory(Path.Combine(owningHome, ".codex")).FullName;
        var authLink = Path.Combine(codexDir, "auth.json");
        File.CreateSymbolicLink(authLink, targetFile);

        var agentsPath = Path.Combine(home, "agents.json");
        AgentsFile.EnsureEmptyFile(agentsPath);
        var topics = new Topics();
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", topics);
        var loginEnv = new LoginEnvironmentSnapshot("/bin/sh", owningHome, home);

        var uninstaller = new ProviderUninstaller(
            loginEnv, agents, new AgentsOnlyLauncher(() => agents), home, owningHome, TimeProvider.System, () => []);

        var result = await uninstaller.UninstallAsync(
            BuiltinProviderCatalog.All["codex"], "local", "all",
            cliInstalledByAssembly: false, removePreexistingCli: false, wipeConfigAndAuth: true, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.False(File.Exists(authLink));
        Assert.Null(new FileInfo(authLink).LinkTarget);
        Assert.True(File.Exists(targetFile), "Auth wipe must unlink symlink only, never delete target file.");
        Assert.Equal("keep-me", File.ReadAllText(targetFile));
    }

    [Fact]
    public async Task Uninstaller_unlinks_uninstall_dir_symlink_and_refuses_ancestor_symlink_without_deleting_target()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "home-dir-symlink")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "user-dir-symlink")).FullName;
        var localBin = Directory.CreateDirectory(Path.Combine(owningHome, ".local", "bin")).FullName;
        var claudeBin = Path.Combine(localBin, "claude");
        File.WriteAllText(claudeBin, "#!/bin/sh\necho '2.1.0'\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(claudeBin, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // 1. Direct symlink inside home: ~/.local/state/claude -> ~/Documents
        var docsDir = Directory.CreateDirectory(Path.Combine(owningHome, "Documents")).FullName;
        var docFile = Path.Combine(docsDir, "important.txt");
        File.WriteAllText(docFile, "keep-me");
        var localState = Directory.CreateDirectory(Path.Combine(owningHome, ".local", "state")).FullName;
        var stateClaudeLink = Path.Combine(localState, "claude");
        Directory.CreateSymbolicLink(stateClaudeLink, docsDir);

        // 2. Ancestor symlink inside home: ~/.local/share -> ~/RedirectedShare (containing claude/keep2.txt)
        var redirectedShareClaude = Directory.CreateDirectory(Path.Combine(owningHome, "RedirectedShare", "claude")).FullName;
        var redirectedFile = Path.Combine(redirectedShareClaude, "keep2.txt");
        File.WriteAllText(redirectedFile, "keep-2");
        Directory.CreateSymbolicLink(Path.Combine(owningHome, ".local", "share"), Path.Combine(owningHome, "RedirectedShare"));

        var agentsPath = Path.Combine(home, "agents.json");
        AgentsFile.EnsureEmptyFile(agentsPath);
        var topics = new Topics();
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", topics);
        var loginEnv = new LoginEnvironmentSnapshot("/bin/sh", owningHome, home);

        var uninstaller = new ProviderUninstaller(
            loginEnv, agents, new AgentsOnlyLauncher(() => agents), home, owningHome, TimeProvider.System, () => []);

        var result = await uninstaller.UninstallAsync(
            BuiltinProviderCatalog.All["claude"], "local", "all",
            cliInstalledByAssembly: true, removePreexistingCli: false, wipeConfigAndAuth: false, CancellationToken.None);

        Assert.True(result.Succeeded, result.ErrorDetail);
        Assert.False(Directory.Exists(stateClaudeLink));
        Assert.Null(new DirectoryInfo(stateClaudeLink).LinkTarget);
        Assert.True(File.Exists(docFile), "Uninstalling symlinked state dir must unlink symlink only, never delete target directory.");
        Assert.Equal("keep-me", File.ReadAllText(docFile));
        Assert.True(File.Exists(redirectedFile), "Uninstalling through a symlinked ancestor dir must not delete redirected target.");
        Assert.Equal("keep-2", File.ReadAllText(redirectedFile));
    }

    [Fact]
    public async Task Uninstaller_rejects_stale_cli_ownership_when_user_switches_to_different_standalone_binary_path()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "home-own-drift")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "user-own-drift")).FullName;
        var ownedDir = Directory.CreateDirectory(Path.Combine(owningHome, ".local", "bin")).FullName;
        var customDir = Directory.CreateDirectory(Path.Combine(owningHome, "custom-bin")).FullName;
        var ownedBinA = Path.Combine(ownedDir, "agy");
        var customBinB = Path.Combine(customDir, "agy");
        WriteExe(ownedBinA, "#!/bin/sh\necho '1.4.5'\n");
        WriteExe(customBinB, "#!/bin/sh\necho '1.5.0'\n");

        var shell = Path.Combine(_root, "own-drift-shell.sh");
        WriteExe(shell, $$"""
            #!/bin/sh
            export HOME="{{owningHome}}"
            export PATH="{{customDir}}:/usr/bin:/bin"
            shift
            exec /bin/sh -c "$1"
            """);

        var agentsPath = Path.Combine(home, "agents.json");
        AgentsFile.EnsureEmptyFile(agentsPath);
        var topics = new Topics();
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", topics);
        agents.UpsertBuiltin(new AgentDescriptor("antigravity", "Antigravity", customBinB, ["acp"],
            new Dictionary<string, string>(), Cli: customBinB, VendorFamily: "antigravity"));

        var loginEnv = new LoginEnvironmentSnapshot(shell, owningHome, home);
        await loginEnv.RefreshAsync(CancellationToken.None);
        var uninstaller = new ProviderUninstaller(
            loginEnv, agents, new AgentsOnlyLauncher(() => agents), home, owningHome, TimeProvider.System, () => []);

        // Stored ownership points to path A, while active configured binary is path B:
        // removePreexistingCli=false must NOT delete path B despite InstalledByAssembly=true for path A.
        var staleOwnership = new CliOwnershipRecord(InstalledByAssembly: true, Path: ownedBinA, Manager: "native");
        var keepResult = await uninstaller.UninstallAsync(
            BuiltinProviderCatalog.All["antigravity"], "local", "all",
            cliInstalledByAssembly: true, removePreexistingCli: false, wipeConfigAndAuth: false,
            CancellationToken.None, storedOwnership: staleOwnership);

        Assert.True(keepResult.Succeeded, keepResult.ErrorDetail);
        Assert.True(File.Exists(customBinB), "Pre-existing standalone CLI at path B must not be deleted by stale ownership for path A.");
    }

    [Fact]
    public async Task Uninstaller_removes_assembly_owned_npm_cli_without_preexisting_opt_in_but_protects_external_npm_cli()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "home-npm-own")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "user-npm-own")).FullName;
        var npmGlobalBin = Directory.CreateDirectory(Path.Combine(owningHome, ".npm-global", "bin")).FullName;
        var npmGlobalPkg = Directory.CreateDirectory(Path.Combine(owningHome, ".npm-global", "lib", "node_modules", "@openai", "codex", "bin")).FullName;

        var npmLog = Path.Combine(home, "npm-uninstall.log");
        var codexTarget = Path.Combine(npmGlobalPkg, "codex.js");
        WriteExe(codexTarget, "#!/bin/sh\necho 'codex-cli 0.99.0'\n");
        var codexBin = Path.Combine(npmGlobalBin, "codex");
        File.CreateSymbolicLink(codexBin, codexTarget);
        var fakeNpm = Path.Combine(npmGlobalBin, "npm");
        WriteExe(fakeNpm, $$"""
            #!/bin/sh
            printf '%s\n' "$*" >> "{{npmLog}}"
            if [ "$1" = "uninstall" ]; then rm -f "{{codexBin}}"; fi
            exit 0
            """);

        var shell = Path.Combine(_root, "npm-own-shell.sh");
        WriteExe(shell, $$"""
            #!/bin/sh
            export HOME="{{owningHome}}"
            export PATH="{{npmGlobalBin}}:/usr/bin:/bin"
            shift
            exec /bin/sh -c "$1"
            """);

        var agentsPath = Path.Combine(home, "agents.json");
        AgentsFile.EnsureEmptyFile(agentsPath);
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", new Topics());
        var loginEnv = new LoginEnvironmentSnapshot(shell, owningHome, home);
        await loginEnv.RefreshAsync(CancellationToken.None);
        var uninstaller = new ProviderUninstaller(
            loginEnv, agents, new AgentsOnlyLauncher(() => agents), home, owningHome, TimeProvider.System, () => []);

        // 1. Pre-existing external npm CLI (not owned) stays untouched when removePreexistingCli=false.
        var externalRes = await uninstaller.UninstallAsync(
            BuiltinProviderCatalog.All["codex"], "local", "all",
            cliInstalledByAssembly: false, removePreexistingCli: false, wipeConfigAndAuth: false, CancellationToken.None);
        Assert.True(externalRes.Succeeded, externalRes.ErrorDetail);
        Assert.True(File.Exists(codexBin));
        Assert.False(File.Exists(npmLog));

        // 2. Validated Assembly-owned npm CLI IS removed when removePreexistingCli=false.
        var ownedRecord = new CliOwnershipRecord(InstalledByAssembly: true, Path: codexBin, Manager: "npm");
        var ownedRes = await uninstaller.UninstallAsync(
            BuiltinProviderCatalog.All["codex"], "local", "all",
            cliInstalledByAssembly: true, removePreexistingCli: false, wipeConfigAndAuth: false,
            CancellationToken.None, storedOwnership: ownedRecord);
        Assert.True(ownedRes.Succeeded, ownedRes.ErrorDetail);
        Assert.False(File.Exists(codexBin));
        Assert.Contains("uninstall --global @openai/codex", File.ReadAllText(npmLog));
    }

    [Fact]
    public async Task Antigravity_uninstall_without_wipeConfigAndAuth_preserves_credential_directories_and_removes_runtime_dir()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "home-agy-keep-auth")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "user-agy-keep-auth")).FullName;
        var localBin = Directory.CreateDirectory(Path.Combine(owningHome, ".local", "bin")).FullName;
        var agyBin = Path.Combine(localBin, "agy");
        WriteExe(agyBin, "#!/bin/sh\necho '1.5.0'\n");

        var agyAuth = Path.Combine(Directory.CreateDirectory(Path.Combine(owningHome, ".antigravity")).FullName, "auth.json");
        var geminiCred = Path.Combine(Directory.CreateDirectory(Path.Combine(owningHome, ".gemini", "antigravity-cli")).FullName, "credentials.json");
        var runtimeDir = Directory.CreateDirectory(Path.Combine(owningHome, ".local", "share", "antigravity")).FullName;
        File.WriteAllText(agyAuth, "{\"token\":\"keep-agy\"}");
        File.WriteAllText(geminiCred, "{\"token\":\"keep-gemini\"}");
        File.WriteAllText(Path.Combine(runtimeDir, "runtime.bin"), "bin");

        var shell = Path.Combine(_root, "agy-keep-auth-shell.sh");
        WriteExe(shell, $"#!/bin/sh\nexport HOME=\"{owningHome}\"\nexport PATH=\"{localBin}:/usr/bin:/bin\"\nshift\nexec /bin/sh -c \"$1\"\n");

        var agentsPath = Path.Combine(home, "agents.json");
        AgentsFile.EnsureEmptyFile(agentsPath);
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", new Topics());
        var loginEnv = new LoginEnvironmentSnapshot(shell, owningHome, home);
        await loginEnv.RefreshAsync(CancellationToken.None);
        var uninstaller = new ProviderUninstaller(loginEnv, agents, new AgentsOnlyLauncher(() => agents), home, owningHome, TimeProvider.System, () => []);

        var res = await uninstaller.UninstallAsync(
            BuiltinProviderCatalog.All["antigravity"], "local", "all",
            cliInstalledByAssembly: true, removePreexistingCli: false, wipeConfigAndAuth: false, CancellationToken.None);

        Assert.True(res.Succeeded, res.ErrorDetail);
        Assert.False(File.Exists(agyBin));
        Assert.False(Directory.Exists(runtimeDir));
        Assert.True(File.Exists(agyAuth), "~/.antigravity/auth.json must survive uninstall when wipeConfigAndAuth=false.");
        Assert.True(File.Exists(geminiCred), "~/.gemini/antigravity-cli/credentials.json must survive uninstall when wipeConfigAndAuth=false.");
    }

    [Fact]
    public async Task AdapterOnly_update_preserves_custom_configured_cli_outside_path_unless_reset_requested()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "home-custom-cli")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "user-custom-cli")).FullName;
        var pathBin = Directory.CreateDirectory(Path.Combine(_root, "path-bin")).FullName;
        var customDir = Directory.CreateDirectory(Path.Combine(_root, "custom-wrapper")).FullName;

        var pathCodex = Path.Combine(pathBin, "codex");
        var customCodex = Path.Combine(customDir, "codex");
        var fakeNode = Path.Combine(pathBin, "node");
        var fakeEntry = Path.Combine(home, "adapters", "bundles", "b1", "codex-acp.js");
        Directory.CreateDirectory(Path.GetDirectoryName(fakeEntry)!);
        File.WriteAllText(fakeEntry, "// stub");
        WriteExe(pathCodex, "#!/bin/sh\necho 'codex-cli 0.99.0'\n");
        WriteExe(customCodex, "#!/bin/sh\necho 'codex-cli 0.99.1'\n");
        WriteExe(fakeNode, "#!/bin/sh\necho 'v22.14.0'\n");

        var fakeAgentsScript = Path.Combine(_root, "fake-agents-file.sh");
        WriteExe(fakeAgentsScript, $$"""
            #!/bin/sh
            cat > "{{home}}/agents.json" <<'JSON'
            [
              {
                "id": "codex",
                "name": "Codex",
                "vendorFamily": "codex",
                "command": "{{fakeNode}}",
                "args": ["{{fakeEntry}}"],
                "env": {}
              }
            ]
            JSON
            """);

        var shell = Path.Combine(_root, "custom-cli-shell.sh");
        WriteExe(shell, $$"""
            #!/bin/sh
            export HOME="{{owningHome}}"
            export PATH="{{pathBin}}:/usr/bin:/bin"
            shift
            exec /bin/sh -c "$1"
            """);

        var agentsPath = Path.Combine(home, "agents.json");
        AgentsFile.EnsureEmptyFile(agentsPath);
        var topics = new Topics();
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", topics);
        agents.UpsertBuiltin(new AgentDescriptor("codex", "Codex", fakeNode, [fakeEntry],
            new Dictionary<string, string>(), Cli: customCodex, VendorFamily: "codex"));

        var loginEnv = new LoginEnvironmentSnapshot(shell, owningHome, home);
        await loginEnv.RefreshAsync(CancellationToken.None);

        var executor = new ProviderInstallerExecutor(
            loginEnv, agents, new AgentsOnlyLauncher(() => agents), home, owningHome,
            new HttpClient(), TimeProvider.System, () => [], () => "codex",
            agentsScriptPath: fakeAgentsScript);

        // Adapter-only update with resetCustomPath=false must preserve explicit customCodex outside PATH.
        var keepOutcome = await executor.InstallAsync(
            BuiltinProviderCatalog.All["codex"], "local", "adapter",
            forceRepair: true, updateOutdated: true, resetCustomPath: false,
            "v1", null, null, "codex", _ => { }, CancellationToken.None);
        Assert.True(keepOutcome.Succeeded, keepOutcome.ErrorDetail);
        Assert.Equal(customCodex, agents.Single(a => a.Id == "codex").Cli);

        // Explicit resetCustomPath=true switches back to the PATH binary.
        var resetOutcome = await executor.InstallAsync(
            BuiltinProviderCatalog.All["codex"], "local", "adapter",
            forceRepair: true, updateOutdated: false, resetCustomPath: true,
            "v1", null, null, "codex", _ => { }, CancellationToken.None);
        Assert.True(resetOutcome.Succeeded, resetOutcome.ErrorDetail);
        Assert.Equal(pathCodex, agents.Single(a => a.Id == "codex").Cli);
    }

    private static void WriteExe(string path, string content)
    {
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public async Task RemoteProviderOpClient_completes_past_30s_socket_limit_and_propagates_cancellation()
    {
        var fakeTime = new FakeTimeProvider();
        var home = Directory.CreateDirectory(Path.Combine(_root, "home-remote-op")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "user-remote-op")).FullName;
        var localBin = Directory.CreateDirectory(Path.Combine(owningHome, ".local", "bin")).FullName;
        var agyBin = Path.Combine(localBin, "agy");
        WriteExe(agyBin, "#!/bin/sh\necho '1.4.5'\n");

        var shell = Path.Combine(_root, "remote-op-shell.sh");
        WriteExe(shell, $$"""
            #!/bin/sh
            export HOME="{{owningHome}}"
            export PATH="{{localBin}}:/usr/bin:/bin"
            shift
            exec /bin/sh -c "$1"
            """);

        var agentsPath = Path.Combine(home, "agents.json");
        AgentsFile.EnsureEmptyFile(agentsPath);
        var topics = new Topics();
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", topics);
        using var db = AppDatabase.Open(Path.Combine(home, "assembly.db"), fakeTime, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, fakeTime, Path.Combine(_root, "checkouts-remote-op"), summaries);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var work = new BackgroundWork(fakeTime, TextWriter.Null);
        var launcher = new AgentsOnlyLauncher(() => agents);
        await using var registry = new SessionRegistry(hub, sessions, launcher, fakeTime, TextWriter.Null, work);
        using var opsStore = new ProviderOpsStore(topics, fakeTime);
        var safety = new ProviderSafetyService(db, sessions, summaries, registry, null, null, null, opsStore.ActiveOpsFor);
        var loginEnv = new LoginEnvironmentSnapshot(shell, owningHome, home);
        await loginEnv.RefreshAsync(CancellationToken.None);

        var feature = new ProviderRemoteOpsFeature(
            loginEnv, agents, launcher, opsStore, safety, work, home, owningHome,
            new HttpClient(), fakeTime, () => []);
        var calls = new DeadlineCallRegistry(fakeTime);
        feature.Register(calls);

        // 1. Hold package lock across TWO 20s wait heartbeats (> 30s SocketDispatcher.Limit):
        //    remote op must survive past 40s and succeed once the lock is released.
        var machineLock = opsStore.MachinePackageLock("local");
        await machineLock.WaitAsync();
        var runTask = RemoteProviderOpClient.RunAsync(
            calls.InvokeAsync,
            "startProvisionOp",
            JsonSerializer.SerializeToElement(new RemoteLocalInstallArgs("antigravity", "adapter", ForceRepair: true), ProviderOpsJson.Default.RemoteLocalInstallArgs),
            onProgress: null,
            CancellationToken.None);

        using var spin = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (calls.WaitCalls < 2)
            await Task.Delay(5, spin.Token);
        fakeTime.Advance(TimeSpan.FromSeconds(20));
        while (calls.WaitCalls < 3)
            await Task.Delay(5, spin.Token);
        fakeTime.Advance(TimeSpan.FromSeconds(20));
        while (calls.WaitCalls < 4)
            await Task.Delay(5, spin.Token);

        Assert.False(runTask.IsCompleted, "Remote op should still be alive past 40s (> 30s RPC deadline).");
        machineLock.Release();
        var reply = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(reply.Succeeded, reply.ErrorDetail);
        Assert.Empty(opsStore.ActiveOpsFor("local", "antigravity"));

        // 2. Cancelling the client token propagates cancelRemoteOp so the remote op exits cleanly.
        await machineLock.WaitAsync();
        try
        {
            using var cancelCts = new CancellationTokenSource();
            var cancelRun = RemoteProviderOpClient.RunAsync(
                calls.InvokeAsync,
                "startProvisionOp",
                JsonSerializer.SerializeToElement(new RemoteLocalInstallArgs("antigravity", "adapter", ForceRepair: true), ProviderOpsJson.Default.RemoteLocalInstallArgs),
                onProgress: null,
                cancelCts.Token);

            while (opsStore.ActiveOpsFor("local", "antigravity").Count == 0)
                await Task.Delay(5, spin.Token);
            cancelCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelRun.WaitAsync(TimeSpan.FromSeconds(5)));

            while (opsStore.ActiveOpsFor("local", "antigravity").Count > 0)
                await Task.Delay(5, spin.Token);
            Assert.Empty(opsStore.ActiveOpsFor("local", "antigravity"));
        }
        finally
        {
            machineLock.Release();
        }
    }

    private sealed class DeadlineCallRegistry(TimeProvider time) : ICallRegistry
    {
        private readonly Dictionary<string, Func<JsonElement, CallContext, Task<JsonElement>>> _reads = new(StringComparer.Ordinal);
        internal int WaitCalls;

        public void Read<TArgs, TResult>(string feature, string method, JsonTypeInfo<TArgs> args, JsonTypeInfo<TResult> result,
            Func<TArgs, CallContext, Task<TResult>> handler, bool bulk = false)
        {
            _reads[$"{feature}/{method}"] = async (json, call) =>
            {
                var parsed = json.Deserialize(args)!;
                var value = await handler(parsed, call);
                return JsonSerializer.SerializeToElement(value, result);
            };
        }

        internal async Task<JsonElement> InvokeAsync(string feature, string method, JsonElement args, CancellationToken ct)
        {
            if (method == "waitRemoteOp") Interlocked.Increment(ref WaitCalls);
            var key = $"{feature}/{method}";
            if (!_reads.TryGetValue(key, out var fn))
                throw new CallFailed($"Unknown call {key}", "not_found");
            using var limit = new CancellationTokenSource(SocketDispatcher.Limit, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
            var ctx = new CallContext(linked.Token, "test-conn", Peer: new OwnerPeer());
            return await fn(args, ctx);
        }

        public void Write<TArgs, TResult>(string feature, string method, JsonTypeInfo<TArgs> args, JsonTypeInfo<TResult> result,
            Func<TArgs, CallContext, Task<Func<IWriteScope, TResult>>> handler, Func<TArgs, string?>? order = null,
            Action<TArgs, CallContext>? failed = null, bool bulk = false) => throw new NotSupportedException();
        public void Save<TValue>(string feature, JsonTypeInfo<TValue> value, Action<string, TValue, IWriteScope> save) => throw new NotSupportedException();
        public void Closed(Action<string> connection) => throw new NotSupportedException();
        public void Topic<TItem>(string topic, JsonTypeInfo<TItem> item, Func<TItem, string> key, Func<string?, CallContext, IReadOnlyList<TItem>> state, bool terminal = false) => throw new NotSupportedException();
        public void Rows(string topic, Func<string, long?, CallContext, (long Seq, IReadOnlyList<string> Rows)> state, Action<string, CallContext>? opened = null) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Antigravity_auth_wipe_removes_real_linux_oauth_tokens_and_preserves_gemini_settings()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "home-agy-wipe")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "user-agy-wipe")).FullName;
        var geminiRoot = Directory.CreateDirectory(Path.Combine(owningHome, ".gemini")).FullName;
        var agyCliDir = Directory.CreateDirectory(Path.Combine(geminiRoot, "antigravity-cli")).FullName;
        var agyAcpDir = Directory.CreateDirectory(Path.Combine(geminiRoot, "antigravity-acp")).FullName;

        var oauthToken = Path.Combine(agyCliDir, "antigravity-oauth-token");
        var jetskiToken = Path.Combine(geminiRoot, "jetski-standalone-oauth-token");
        var acpToken = Path.Combine(agyAcpDir, "acp_token.json");
        var settingsFile = Path.Combine(geminiRoot, "settings.json");

        File.WriteAllText(oauthToken, "tok-1");
        File.WriteAllText(jetskiToken, "tok-2");
        File.WriteAllText(acpToken, "{}");
        File.WriteAllText(settingsFile, "{\"keep\":true}");

        var agentsPath = Path.Combine(home, "agents.json");
        AgentsFile.EnsureEmptyFile(agentsPath);
        var topics = new Topics();
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", topics);
        var loginEnv = new LoginEnvironmentSnapshot("/bin/sh", owningHome, home);

        var uninstaller = new ProviderUninstaller(
            loginEnv, agents, new AgentsOnlyLauncher(() => agents), home, owningHome, TimeProvider.System, () => []);

        var result = await uninstaller.UninstallAsync(
            BuiltinProviderCatalog.All["antigravity"], "local", "all",
            cliInstalledByAssembly: false, removePreexistingCli: false, wipeConfigAndAuth: true, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.False(File.Exists(oauthToken));
        Assert.False(File.Exists(jetskiToken));
        Assert.False(File.Exists(acpToken));
        Assert.True(File.Exists(settingsFile), "Wipe must preserve ~/.gemini/settings.json.");
    }

    [Fact]
    public void LoginEnvironmentSnapshot_preserves_proxy_and_tls_ca_environment_variables()
    {
        var prevProxy = Environment.GetEnvironmentVariable("HTTPS_PROXY");
        var prevCa = Environment.GetEnvironmentVariable("NODE_EXTRA_CA_CERTS");
        try
        {
            Environment.SetEnvironmentVariable("HTTPS_PROXY", "http://127.0.0.1:3128");
            Environment.SetEnvironmentVariable("NODE_EXTRA_CA_CERTS", "/etc/ssl/certs/qa-proxy.crt");
            var snapshot = new LoginEnvironmentSnapshot("/bin/sh", _root, _root);
            var overlay = snapshot.EnvironmentOverlay();
            Assert.Equal("http://127.0.0.1:3128", overlay["HTTPS_PROXY"]);
            Assert.Equal("/etc/ssl/certs/qa-proxy.crt", overlay["NODE_EXTRA_CA_CERTS"]);
            Assert.False(string.IsNullOrWhiteSpace(overlay["PATH"]));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HTTPS_PROXY", prevProxy);
            Environment.SetEnvironmentVariable("NODE_EXTRA_CA_CERTS", prevCa);
        }
    }
}
