using System.Net;
using System.Text.Json;
using Assembly.Application.Common.Agents;
using Assembly.Application.Features.Preferences;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Topics;
using Assembly.Infrastructure.Updates;
using Assembly.Infrastructure.Updates.Providers;
using Assembly.Tests.Features.Chat.Sessions;

namespace Assembly.Tests.Infrastructure.Updates;

public sealed class ProviderLifecycleFixesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("assembly-lifecycle-fixes-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    // Bug 4A
    [Fact]
    public async Task LoginEnvironmentSnapshot_preserves_user_xdg_and_package_manager_env_vars_and_bins()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "4a-home")).FullName;
        var appHome = Directory.CreateDirectory(Path.Combine(_root, "4a-app")).FullName;
        var fakeShell = Path.Combine(_root, "fake-login-shell.sh");
        File.WriteAllText(fakeShell, $$"""
            #!/bin/sh
            export HOME="{{home}}"
            export USER="assembly-user"
            export LOGNAME="assembly-logname"
            export TMPDIR="{{home}}/tmp"
            export XDG_CONFIG_HOME="{{home}}/.config-custom"
            export XDG_DATA_HOME="{{home}}/.data-custom"
            export XDG_CACHE_HOME="{{home}}/.cache-custom"
            export XDG_STATE_HOME="{{home}}/.state-custom"
            export PNPM_HOME="{{home}}/pnpm-custom"
            export NPM_CONFIG_PREFIX="{{home}}/npm-prefix-custom"
            export NVM_DIR="{{home}}/nvm-custom"
            export VOLTA_HOME="{{home}}/volta-custom"
            export MISE_DATA_DIR="{{home}}/mise-custom"
            export HOMEBREW_PREFIX="{{home}}/brew-custom"
            export SHELL="{{fakeShell}}"
            export LANG="en_US.UTF-8"
            export LC_ALL="C.UTF-8"
            export PATH="/usr/bin:/bin"
            shift
            exec /bin/sh -c "$1"
            """);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(fakeShell, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var snapshot = new LoginEnvironmentSnapshot(fakeShell, home, appHome);
        var path = await snapshot.RefreshAsync(CancellationToken.None);
        var overlay = snapshot.EnvironmentOverlay();

        string[] expectedKeys =
        [
            "HOME", "USER", "LOGNAME", "TMPDIR",
            "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "XDG_STATE_HOME",
            "PNPM_HOME", "NPM_CONFIG_PREFIX", "NVM_DIR", "VOLTA_HOME",
            "MISE_DATA_DIR", "HOMEBREW_PREFIX", "SHELL", "LANG", "LC_ALL"
        ];
        foreach (var key in expectedKeys)
        {
            Assert.True(overlay.ContainsKey(key), $"Missing preserved key: {key}");
            Assert.False(string.IsNullOrEmpty(overlay[key]), $"Empty preserved key: {key}");
        }

        // Unset host variables must surface exact login-shell values.
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PNPM_HOME")))
            Assert.Equal($"{home}/pnpm-custom", overlay["PNPM_HOME"]);
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NPM_CONFIG_PREFIX")))
            Assert.Equal($"{home}/npm-prefix-custom", overlay["NPM_CONFIG_PREFIX"]);
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VOLTA_HOME")))
            Assert.Equal($"{home}/volta-custom", overlay["VOLTA_HOME"]);
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HOMEBREW_PREFIX")))
            Assert.Equal($"{home}/brew-custom", overlay["HOMEBREW_PREFIX"]);
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MISE_DATA_DIR")))
            Assert.Equal($"{home}/mise-custom", overlay["MISE_DATA_DIR"]);
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NVM_DIR")))
            Assert.Equal($"{home}/nvm-custom", overlay["NVM_DIR"]);

        var pathParts = path.Split(Path.PathSeparator);
        Assert.Contains(overlay["PNPM_HOME"], pathParts);
        Assert.Contains(Path.Combine(overlay["NPM_CONFIG_PREFIX"], "bin"), pathParts);
        Assert.Contains(Path.Combine(overlay["VOLTA_HOME"], "bin"), pathParts);
        Assert.Contains(Path.Combine(overlay["HOMEBREW_PREFIX"], "bin"), pathParts);
        Assert.Contains(Path.Combine(overlay["HOMEBREW_PREFIX"], "sbin"), pathParts);
    }

    // Bug 4B
    [Fact]
    public async Task LocalProviderDetector_applies_ProbeEnv_and_checks_authHint_and_ownership_drift()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "4b-home")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "4b-user")).FullName;
        var binDir = Directory.CreateDirectory(Path.Combine(owningHome, ".local", "bin")).FullName;
        var altBinDir = Directory.CreateDirectory(Path.Combine(_root, "4b-alt")).FullName;

        var museBin = Path.Combine(binDir, "muse");
        var claudeBin = Path.Combine(binDir, "claude");
        var claudeMovedBin = Path.Combine(altBinDir, "claude");
        var codexBin = Path.Combine(binDir, "codex");
        var agyBin = Path.Combine(binDir, "agy");

        // Muse refuses to return a version if MUSE_NO_AUTO_UPDATE != 1.
        WriteExe(museBin, """
            #!/bin/sh
            if [ "${MUSE_NO_AUTO_UPDATE:-}" != "1" ]; then
              echo "self-updating unexpectedly" >&2
              exit 2
            fi
            echo "Muse Code 1.5.0 (1.5.0-R1)"
            """);
        WriteExe(claudeBin, "#!/bin/sh\necho '2.1.0 (Claude Code)'\n");
        WriteExe(claudeMovedBin, "#!/bin/sh\necho '2.1.0 (Claude Code)'\n");
        WriteExe(codexBin, "#!/bin/sh\necho 'codex-cli 0.99.0'\n");
        WriteExe(agyBin, "#!/bin/sh\necho '1.4.5'\n");

        var claudeCfg = Directory.CreateDirectory(Path.Combine(_root, "4b-claude-cfg")).FullName;
        var codexCfg = Directory.CreateDirectory(Path.Combine(_root, "4b-codex-cfg")).FullName;
        var xdgCfg = Directory.CreateDirectory(Path.Combine(_root, "4b-xdg-cfg")).FullName;
        File.WriteAllText(Path.Combine(claudeCfg, ".credentials.json"), "{}");
        File.WriteAllText(Path.Combine(codexCfg, "auth.json"), "{}");
        Directory.CreateDirectory(Path.Combine(owningHome, ".antigravity"));
        File.WriteAllText(Path.Combine(owningHome, ".antigravity", "auth.json"), "{}");
        Directory.CreateDirectory(Path.Combine(xdgCfg, "muse"));
        File.WriteAllText(Path.Combine(xdgCfg, "muse", "auth.json"), "{}");

        var agentsPath = Path.Combine(home, "agents.json");
        File.WriteAllText(agentsPath, JsonSerializer.Serialize(new object[]
        {
            new
            {
                id = "claude", name = "Claude Code", vendorFamily = "claude",
                command = "node", args = new[] { "/gone/entry.js" }, cli = claudeMovedBin,
                env = new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = claudeCfg }
            },
            new
            {
                id = "codex", name = "Codex", vendorFamily = "codex",
                command = "node", args = new[] { "/gone/codex.js" }, cli = codexBin,
                env = new Dictionary<string, string> { ["CODEX_HOME"] = codexCfg }
            },
            new
            {
                id = "antigravity", name = "Antigravity", vendorFamily = "antigravity",
                command = agyBin, args = new[] { "acp" }, cli = agyBin,
                env = new Dictionary<string, string>()
            },
            new
            {
                id = "muse", name = "Muse", vendorFamily = "muse",
                command = museBin, args = new[] { "acp" }, cli = museBin,
                env = new Dictionary<string, string> { ["XDG_CONFIG_HOME"] = xdgCfg, ["MUSE_NO_AUTO_UPDATE"] = "0" }
            }
        }));

        var topics = new Topics();
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", topics);
        using var db = AppDatabase.Open(Path.Combine(home, "assembly.db"), TimeProvider.System, topics);
        var policyStore = new ProviderPolicyStore(new PreferenceStore(db), db.Writer);

        // Claude ownership points to claudeBin while descriptor points to claudeMovedBin -> path drift!
        policyStore.SetCliOwnership("local", "claude", true, claudeBin, "native");
        // Muse ownership matches museBin & standalone -> preserved!
        policyStore.SetCliOwnership("local", "muse", true, museBin, "standalone");
        // Codex ownership says npm while binary is native standalone -> manager drift!
        policyStore.SetCliOwnership("local", "codex", true, codexBin, "npm");

        var shell = WritePathShell(Path.Combine(_root, "4b-shell.sh"), owningHome, $"{binDir}:/usr/bin:/bin");
        var loginEnv = new LoginEnvironmentSnapshot(shell, owningHome, home);
        await loginEnv.RefreshAsync(CancellationToken.None);

        var detector = new LocalProviderDetector(loginEnv, agents, new AgentsOnlyLauncher(() => agents), home, owningHome, TimeProvider.System, policyStore);
        var detected = (await detector.DetectAllAsync("local", refreshEnvironment: false, ct: CancellationToken.None))
            .ToDictionary(d => d.Provider);

        Assert.Equal("installed", detected["muse"].CliStatus);
        Assert.Equal("1.5.0", detected["muse"].CliVersion);
        Assert.Equal("builtin", detected["muse"].AdapterStatus);
        Assert.Null(detected["muse"].HealthCode);

        // AuthHint verified across all 4 built-ins including custom config dirs.
        Assert.True(detected["claude"].AuthHint);
        Assert.True(detected["codex"].AuthHint);
        Assert.True(detected["antigravity"].AuthHint);
        Assert.True(detected["muse"].AuthHint);

        // Ownership drift checks: matching passes, path/manager drift or missing returns false.
        Assert.True(detected["muse"].CliInstalledByAssembly);
        Assert.False(detected["claude"].CliInstalledByAssembly);
        Assert.False(detected["codex"].CliInstalledByAssembly);
        Assert.False(LocalProviderDetector.EvaluateCliOwnership(
            new CliOwnershipRecord(true, "/opt/homebrew/bin/agy", "standalone"), "installed", "/opt/homebrew/bin/agy", "homebrew"));
        Assert.False(LocalProviderDetector.EvaluateCliOwnership(
            new CliOwnershipRecord(true, museBin, "standalone"), "missing", null, null));
        Assert.Null(LocalProviderDetector.EvaluateCliOwnership(null, "missing", null, null));

        // Delete auth files -> AuthHint flips back to false.
        File.Delete(Path.Combine(claudeCfg, ".credentials.json"));
        File.Delete(Path.Combine(codexCfg, "auth.json"));
        File.Delete(Path.Combine(owningHome, ".antigravity", "auth.json"));
        File.Delete(Path.Combine(xdgCfg, "muse", "auth.json"));
        var afterWipe = (await detector.DetectAllAsync("local", refreshEnvironment: false, ct: CancellationToken.None))
            .ToDictionary(d => d.Provider);
        Assert.All(["claude", "codex", "antigravity", "muse"], id => Assert.False(afterWipe[id].AuthHint));
    }

    // Bug 4C
    [Fact]
    public void ProviderPolicyStore_handles_empty_and_csv_provisioned_preferences_without_dropping_entries()
    {
        var topics = new Topics();
        using var db = AppDatabase.Open(Path.Combine(_root, "4c-policy.db"), TimeProvider.System, topics);
        var prefs = new PreferenceStore(db);
        var store = new ProviderPolicyStore(prefs, db.Writer);

        void SeedRaw(string rawValue) =>
            db.Writer.Write("seed.raw", scope =>
            {
                scope.Execute("INSERT INTO preferences(key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value=excluded.value;",
                    new Assembly.Application.Common.Database.SqlArg("$k", ProviderPolicyStore.ProvisionedKey),
                    new Assembly.Application.Common.Database.SqlArg("$v", rawValue));
                return 0;
            });

        SeedRaw("\"\"");
        Assert.Empty(store.ReadProvisioned());
        Assert.Equal("", store.ReadEffectiveProvisionedCsvForMachine("local"));

        SeedRaw("claude, codex , claude");
        Assert.Equal(["claude", "codex"], store.ReadProvisioned());
        Assert.Equal("claude,codex", store.ReadEffectiveProvisionedCsvForMachine("local"));

        SeedRaw("\"antigravity,muse\"");
        Assert.Equal(["antigravity", "muse"], store.ReadProvisioned());

        store.SetProvisioned("claude", true);
        Assert.Equal(["antigravity", "muse", "claude"], store.ReadProvisioned());
    }

    // Bug 4D
    [Fact]
    public async Task ProviderInstallerExecutor_resetCustomPath_clears_stale_builtin_cli_path_and_resolves_from_path()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "4d-home")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "4d-user")).FullName;
        var binDir = Directory.CreateDirectory(Path.Combine(owningHome, ".local", "bin")).FullName;
        var realAgy = Path.Combine(binDir, "agy");
        WriteExe(realAgy, "#!/bin/sh\necho '1.4.5'\n");

        var agentsPath = Path.Combine(home, "agents.json");
        File.WriteAllText(agentsPath, JsonSerializer.Serialize(new[]
        {
            new
            {
                id = "antigravity",
                name = "Antigravity",
                vendorFamily = "antigravity",
                command = "/stale/missing/agy",
                args = new[] { "acp" },
                cli = "/stale/missing/agy",
                env = new Dictionary<string, string>()
            }
        }));

        var topics = new Topics();
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", topics);
        var shell = WritePathShell(Path.Combine(_root, "4d-shell.sh"), owningHome, $"{binDir}:/usr/bin:/bin");
        var loginEnv = new LoginEnvironmentSnapshot(shell, owningHome, home);
        await loginEnv.RefreshAsync(CancellationToken.None);

        var exec = new ProviderInstallerExecutor(
            loginEnv, agents, new AgentsOnlyLauncher(() => agents), home, owningHome,
            new HttpClient(), TimeProvider.System, () => [], () => "antigravity");

        var outcome = await exec.InstallAsync(
            BuiltinProviderCatalog.All["antigravity"], "local", "all",
            forceRepair: false, updateOutdated: false, resetCustomPath: true,
            null, null, null, "antigravity", _ => { }, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.ErrorDetail);
        Assert.Equal(realAgy, outcome.CliPath);
        var entry = Assert.Single(agents, a => a.Id == "antigravity");
        Assert.Equal(realAgy, entry.Command);
        Assert.Equal(realAgy, entry.Cli);
        Assert.Equal(CliCommand.InstallTimeout, Assembly.Remote.Cli.CliUpdateRun.UpdateTimeout);
        Assert.True(Assembly.Remote.Cli.CliUpdateRun.UpdateTimeout >= TimeSpan.FromMinutes(10));
    }

    // Bug 4H (Prerequisites + npm fallback + DetectManager)
    [Fact]
    public async Task ProviderInstallerExecutor_scopes_prerequisites_and_falls_back_to_npm_install()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "4h-home")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "4h-user")).FullName;
        var minimalBin = Directory.CreateDirectory(Path.Combine(_root, "4h-minimal-bin")).FullName;
        var curlBin = Path.Combine(minimalBin, "curl");
        var bashBin = Path.Combine(minimalBin, "bash");
        WriteExe(curlBin, "#!/bin/sh\necho 'curl failed' >&2\nexit 22\n");
        WriteExe(bashBin, "#!/bin/sh\nexit 0\n");

        var agentsPath = Path.Combine(home, "agents.json");
        AgentsFile.EnsureEmptyFile(agentsPath);
        var topics = new Topics();
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", topics);
        var loginEnv = new LoginEnvironmentSnapshot("/bin/sh", owningHome, home);
        var exec = new ProviderInstallerExecutor(
            loginEnv, agents, new AgentsOnlyLauncher(() => agents), home, owningHome,
            new HttpClient(new NotFoundHandler()), TimeProvider.System, () => [], () => "");

        // 1. Scoped prerequisites: builtin_cli (antigravity) install needs ONLY curl + bash (no tar, python3, npm!).
        var minimalEnv = new Dictionary<string, string>(StringComparer.Ordinal) { ["PATH"] = minimalBin };
        var missingDet = new ProviderDetectionDto("local", "antigravity", "missing", null, null, null, null, null, "missing", null, null, null, 270);
        Assert.Null(exec.EvaluatePrerequisites(BuiltinProviderCatalog.All["antigravity"], false, true, true, false, missingDet, null, minimalEnv));

        // Outdated npm update requires npm, NOT curl/tar/python3.
        var outdatedNpmDet = new ProviderDetectionDto("local", "codex", "outdated", "0.1.0", "0.2.0", "/bin/codex", "npm", false, "installed", "1.0.0", "1.0.0", "available", 450);
        var npmPrereqMissing = exec.EvaluatePrerequisites(BuiltinProviderCatalog.All["codex"], false, true, false, false, outdatedNpmDet, null, minimalEnv);
        Assert.NotNull(npmPrereqMissing);
        Assert.Equal("prereq_missing", npmPrereqMissing.ErrorCode);
        Assert.Contains("npm", npmPrereqMissing.ErrorDetail!, StringComparison.Ordinal);
        Assert.DoesNotContain("tar", npmPrereqMissing.ErrorDetail!, StringComparison.Ordinal);

        // With npm available and curl missing, fresh CLI install passes prereq (falls back to npm).
        var npmOnlyBin = Directory.CreateDirectory(Path.Combine(_root, "4h-npm-only")).FullName;
        WriteExe(Path.Combine(npmOnlyBin, "npm"), "#!/bin/sh\nexit 0\n");
        var npmOnlyEnv = new Dictionary<string, string>(StringComparer.Ordinal) { ["PATH"] = npmOnlyBin };
        Assert.Null(exec.EvaluatePrerequisites(BuiltinProviderCatalog.All["codex"], false, true, false, false, missingDet with { Provider = "codex" }, null, npmOnlyEnv));

        // 2. End-to-end InstallAsync(codex, "cli") falls back to `npm install --global --no-audit --no-fund @openai/codex` when script curl fails.
        var fallbackBin = Directory.CreateDirectory(Path.Combine(owningHome, ".local", "bin")).FullName;
        var npmArgsFile = Path.Combine(home, "npm-fallback-args.txt");
        WriteExe(Path.Combine(fallbackBin, "curl"), "#!/bin/sh\necho 'install script unreachable' >&2\nexit 22\n");
        WriteExe(Path.Combine(fallbackBin, "npm"), $$"""
            #!/bin/sh
            printf '%s\n' "$*" > "{{npmArgsFile}}"
            cat <<'EOF' > "{{Path.Combine(fallbackBin, "codex")}}"
            #!/bin/sh
            echo "codex-cli 0.99.5"
            EOF
            chmod +x "{{Path.Combine(fallbackBin, "codex")}}"
            exit 0
            """);

        var shell = WritePathShell(Path.Combine(_root, "4h-shell.sh"), owningHome, $"{fallbackBin}:/usr/bin:/bin");
        var fallbackLoginEnv = new LoginEnvironmentSnapshot(shell, owningHome, home);
        await fallbackLoginEnv.RefreshAsync(CancellationToken.None);
        var fallbackExec = new ProviderInstallerExecutor(
            fallbackLoginEnv, agents, new AgentsOnlyLauncher(() => agents), home, owningHome,
            new HttpClient(new NotFoundHandler()), TimeProvider.System, () => [], () => "codex");

        var installOutcome = await fallbackExec.InstallAsync(
            BuiltinProviderCatalog.All["codex"], "local", "cli",
            forceRepair: false, updateOutdated: false, resetCustomPath: false,
            null, null, null, "codex", _ => { }, CancellationToken.None);

        Assert.True(installOutcome.Succeeded, installOutcome.ErrorDetail);
        Assert.True(installOutcome.CliInstalledByAssembly);
        Assert.Equal("install --global --no-audit --no-fund @openai/codex", File.ReadAllText(npmArgsFile).Trim());
    }

    // Bug 4H (DetectManager)
    [Fact]
    public void CliCommand_DetectManager_distinguishes_homebrew_npm_pnpm_volta_nvm_native_and_local_bin()
    {
        var toolBin = Directory.CreateDirectory(Path.Combine(_root, "mgr-tools")).FullName;
        WriteExe(Path.Combine(toolBin, "npm"), "#!/bin/sh\nexit 0\n");
        WriteExe(Path.Combine(toolBin, "pnpm"), "#!/bin/sh\nexit 0\n");

        var codexRecipe = BuiltinProviderCatalog.All["codex"];
        var claudeRecipe = BuiltinProviderCatalog.All["claude"];
        var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["PATH"] = toolBin };

        // 1. Homebrew Cask vs Homebrew Node `npm -g` inside /opt/homebrew/lib/node_modules/@openai/codex
        var cellarCodex = CreateTarget(Path.Combine(_root, "opt", "homebrew", "Caskroom", "codex", "1.0", "codex"));
        var cellarLink = Path.Combine(toolBin, "codex-brew");
        File.CreateSymbolicLink(cellarLink, cellarCodex);
        Assert.Equal("homebrew", CliCommand.DetectManager(codexRecipe, cellarLink, env));

        var brewNpmTarget = CreateTarget(Path.Combine(_root, "opt", "homebrew", "lib", "node_modules", "@openai", "codex", "bin", "codex.js"));
        Assert.Equal("npm", CliCommand.DetectManager(codexRecipe, brewNpmTarget, env));

        // 2. pnpm store (even containing /node_modules/)
        var pnpmTarget = CreateTarget(Path.Combine(_root, "home", ".local", "share", "pnpm", "global", "5", ".pnpm", "pkg", "node_modules", "@openai", "codex", "bin", "codex.js"));
        Assert.Equal("pnpm", CliCommand.DetectManager(codexRecipe, pnpmTarget, env));

        // 3. volta & nvm node_modules installs
        var voltaTarget = CreateTarget(Path.Combine(_root, "home", ".volta", "tools", "image", "packages", "@openai", "codex", "lib", "node_modules", "@openai", "codex", "bin", "codex.js"));
        Assert.Equal("volta", CliCommand.DetectManager(codexRecipe, voltaTarget, env));

        var nvmTarget = CreateTarget(Path.Combine(_root, "home", ".nvm", "versions", "node", "v22.14.0", "lib", "node_modules", "@openai", "codex", "bin", "codex.js"));
        Assert.Equal("nvm", CliCommand.DetectManager(codexRecipe, nvmTarget, env));

        // 4. Plain global npm vs project-local ./node_modules/.bin/
        var npmTarget = CreateTarget(Path.Combine(_root, "usr", "local", "lib", "node_modules", "@openai", "codex", "bin", "codex.js"));
        var npmBin = Path.Combine(toolBin, "codex-npm");
        File.CreateSymbolicLink(npmBin, npmTarget);
        Assert.Equal("npm", CliCommand.DetectManager(codexRecipe, npmBin, env));

        var localWorkspaceBin = CreateTarget(Path.Combine(_root, "repo", "node_modules", ".bin", "codex"));
        Assert.Equal("unknown", CliCommand.DetectManager(codexRecipe, localWorkspaceBin, env));

        // 5. Native standalone binary
        var nativeClaude = CreateTarget(Path.Combine(_root, "home", ".local", "share", "claude", "versions", "2.1.0"));
        Assert.Equal("native", CliCommand.DetectManager(claudeRecipe, nativeClaude, env));
    }

    [Fact]
    public async Task Executor_runs_explicit_adapter_update_without_wantedAdapters_and_preserves_custom_cli_during_inplace_cli_update()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "home-upd-preserve")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "user-upd-preserve")).FullName;
        var pathBin = Directory.CreateDirectory(Path.Combine(_root, "upd-path-bin")).FullName;
        var customDir = Directory.CreateDirectory(Path.Combine(owningHome, ".local", "share", "claude", "versions")).FullName;

        var adapterLog = Path.Combine(home, "adapter-ran.log");
        var customVersionFlag = Path.Combine(home, "custom-updated.flag");
        var pathClaude = Path.Combine(pathBin, "claude");
        var customClaude = Path.Combine(customDir, "claude");
        var fakeNode = Path.Combine(pathBin, "node");
        var fakeEntry = Path.Combine(home, "adapters", "bundles", "b1", "claude-acp.js");
        Directory.CreateDirectory(Path.GetDirectoryName(fakeEntry)!);
        File.WriteAllText(fakeEntry, "// stub");

        WriteExe(fakeNode, "#!/bin/sh\necho 'v22.14.0'\n");
        WriteExe(pathClaude, "#!/bin/sh\necho '2.1.0 (Claude Code)'\n");
        WriteExe(customClaude, $$"""
            #!/bin/sh
            if [ "$1" = "update" ]; then : > "{{customVersionFlag}}"; exit 0; fi
            if [ -f "{{customVersionFlag}}" ]; then echo "2.2.0 (Claude Code)"; else echo "2.0.0 (Claude Code)"; fi
            """);

        var fakeAgentsScript = Path.Combine(_root, "upd-agents-file.sh");
        WriteExe(fakeAgentsScript, $$"""
            #!/bin/sh
            echo ran >> "{{adapterLog}}"
            cat > "{{home}}/agents.json" <<'JSON'
            [
              {
                "id": "claude",
                "name": "Claude",
                "vendorFamily": "claude",
                "command": "{{fakeNode}}",
                "args": ["{{fakeEntry}}"],
                "env": {}
              }
            ]
            JSON
            """);

        var shell = WritePathShell(Path.Combine(_root, "upd-shell.sh"), owningHome, $"{pathBin}:/usr/bin:/bin");
        var agentsPath = Path.Combine(home, "agents.json");
        AgentsFile.EnsureEmptyFile(agentsPath);
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", new Topics());
        agents.UpsertBuiltin(new AgentDescriptor("claude", "Claude", fakeNode, [fakeEntry],
            new Dictionary<string, string>(), Cli: customClaude, VendorFamily: "claude"));

        var loginEnv = new LoginEnvironmentSnapshot(shell, owningHome, home);
        await loginEnv.RefreshAsync(CancellationToken.None);
        var executor = new ProviderInstallerExecutor(
            loginEnv, agents, new AgentsOnlyLauncher(() => agents), home, owningHome,
            new HttpClient(new NotFoundHandler()), TimeProvider.System, () => [], () => "claude",
            agentsScriptPath: fakeAgentsScript);

        // 1. Explicit adapter update (forceRepair=false, updateOutdated=true) runs agents-file.sh even when already installed!
        var adapterOutcome = await executor.InstallAsync(
            BuiltinProviderCatalog.All["claude"], "local", "adapter",
            forceRepair: false, updateOutdated: true, resetCustomPath: false,
            adapterTagOverride: null, adapterManifestShaOverride: null, targetVersionOverride: null, wantProvidersOverride: "claude",
            _ => { }, CancellationToken.None);
        Assert.True(adapterOutcome.Succeeded, adapterOutcome.ErrorDetail);
        Assert.True(File.Exists(adapterLog), "Explicit adapter update must invoke agents-file.sh.");
        Assert.Equal(customClaude, agents.Single(a => a.Id == "claude").Cli);

        // 2. In-place CLI update on explicitly configured customClaude (2.0.0 -> 2.2.0) preserves customClaude instead of switching to pathClaude!
        var cliOutcome = await executor.InstallAsync(
            BuiltinProviderCatalog.All["claude"], "local", "cli",
            forceRepair: false, updateOutdated: true, resetCustomPath: false,
            adapterTagOverride: null, adapterManifestShaOverride: null, targetVersionOverride: "2.2.0", wantProvidersOverride: "claude",
            _ => { }, CancellationToken.None);
        Assert.True(cliOutcome.Succeeded, cliOutcome.ErrorDetail);
        Assert.True(File.Exists(customVersionFlag), "In-place update must run against configured customClaude.");
        Assert.Equal(customClaude, cliOutcome.CliPath);
        Assert.Equal(customClaude, agents.Single(a => a.Id == "claude").Cli);
    }

    [Fact]
    public void CliInstallVerifier_prefers_newly_written_destination_and_never_claims_unchanged_preexisting_cli()
    {
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "user-verify-own")).FullName;
        var pathBin = Directory.CreateDirectory(Path.Combine(_root, "verify-path-bin")).FullName;
        var preexistingB = Path.Combine(pathBin, "claude");
        WriteExe(preexistingB, "#!/bin/sh\necho '2.0.0 (Claude Code)'\n");

        var recipe = BuiltinProviderCatalog.All["claude"];
        var snapshot = CliInstallVerifier.Capture(recipe, owningHome, preexistingB);

        // 1. Unchanged pre-existing binary B must NOT be claimed as Assembly-owned.
        Assert.Null(CliInstallVerifier.FindNewlyWrittenDestination(snapshot));
        Assert.False(CliInstallVerifier.VerifyInstalledOwnership(snapshot, previouslyOwned: false, preexistingB, "standalone"));

        // 2. When the installer writes destination A (~/.local/bin/claude), FindNewlyWrittenDestination picks A
        //    over pre-existing B and grants ownership strictly to A.
        var destA = Path.Combine(Directory.CreateDirectory(Path.Combine(owningHome, ".local", "bin")).FullName, "claude");
        WriteExe(destA, "#!/bin/sh\necho '2.1.0 (Claude Code)'\n");
        Assert.Equal(destA, CliInstallVerifier.FindNewlyWrittenDestination(snapshot));
        Assert.True(CliInstallVerifier.VerifyInstalledOwnership(snapshot, previouslyOwned: false, destA, "native"));
        Assert.False(CliInstallVerifier.VerifyInstalledOwnership(snapshot, previouslyOwned: false, preexistingB, "standalone"));
    }

    private static string CreateTarget(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WriteExe(path, "#!/bin/sh\nexit 0\n");
        return path;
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

    private sealed class NotFoundHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
