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
}
