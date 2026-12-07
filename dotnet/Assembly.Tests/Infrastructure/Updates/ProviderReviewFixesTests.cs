using Assembly.Application.Common.Agents;
using Assembly.Application.Features.Preferences;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Topics;
using Assembly.Infrastructure.Updates;
using Assembly.Infrastructure.Updates.Providers;
using Assembly.Tests.Features.Chat.Sessions;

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
