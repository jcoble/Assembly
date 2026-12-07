using System.Runtime.InteropServices;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Desktop.Serve;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Updates;
using Assembly.Infrastructure.Updates.Providers;
using Assembly.Remote.Serve;

namespace Assembly.Tests.Features.Updates;

public sealed class BuiltinProviderCatalogTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("assembly-catalog-tests-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    [Fact]
    public void Builtin_catalog_and_uninstaller_guards_never_permit_deleting_home_or_gemini_root()
    {
        var canonicalHome = AgentsFile.CanonicalPath(_root);
        Assert.False(ProviderUninstaller.IsSafeUninstallDirectory(canonicalHome, canonicalHome));
        Assert.False(ProviderUninstaller.IsSafeUninstallDirectory(Path.Combine(canonicalHome, ".gemini"), canonicalHome));
        Assert.False(ProviderUninstaller.IsSafeUninstallDirectory(Path.Combine(canonicalHome, ".claude"), canonicalHome));
        Assert.False(ProviderUninstaller.IsSafeUninstallDirectory(Path.Combine(canonicalHome, ".codex"), canonicalHome));
        Assert.False(ProviderUninstaller.IsSafeUninstallDirectory(Path.Combine(canonicalHome, ".local", "share"), canonicalHome));
        Assert.False(ProviderUninstaller.IsSafeUninstallDirectory(Path.Combine(canonicalHome, ".config"), canonicalHome));

        foreach (var recipe in BuiltinProviderCatalog.Ordered)
        {
            foreach (var dir in recipe.SafeUninstallDirs)
            {
                var expanded = Path.GetFullPath(BuiltinProviderCatalog.ExpandUserPath(dir, canonicalHome));
                Assert.True(ProviderUninstaller.IsSafeUninstallDirectory(expanded, canonicalHome),
                    $"Recipe {recipe.Id} uninstall dir '{dir}' must remain strictly scoped inside a provider subdir.");
            }
            foreach (var file in recipe.SafeOptionalWipeFiles)
            {
                var expanded = Path.GetFullPath(BuiltinProviderCatalog.ExpandUserPath(file, canonicalHome));
                Assert.NotEqual(Path.Combine(canonicalHome, ".gemini"), expanded);
                Assert.NotEqual(Path.Combine(canonicalHome, "CLAUDE.md"), Path.GetFileName(expanded));
                Assert.NotEqual(Path.Combine(canonicalHome, "AGENTS.md"), Path.GetFileName(expanded));
            }
        }
    }

    [Fact]
    public void Desktop_and_remote_build_outputs_include_agents_file_script_and_canonical_icons()
    {
        var desktopScript = Path.Combine(Path.GetDirectoryName(typeof(DesktopBackend).Assembly.Location)!, "agents-file.sh");
        var remoteScript = Path.Combine(Path.GetDirectoryName(typeof(ServeRun).Assembly.Location)!, "agents-file.sh");
        Assert.True(File.Exists(desktopScript), $"Expected shipped agents-file.sh beside DesktopBackend at {desktopScript}.");
        Assert.True(File.Exists(remoteScript), $"Expected shipped agents-file.sh beside ServeRun at {remoteScript}.");
        Assert.NotNull(ProviderInstallerExecutor.ResolveAgentsScript());

        foreach (var recipe in BuiltinProviderCatalog.Ordered)
            Assert.Equal(ProviderGlyph.Of(recipe.Id), recipe.Icon);
    }

    [Fact]
    public void MachineLabel_reflects_platform_naturally()
    {
        Assert.Equal("This Mac", MachineLabel.Local(OSPlatform.OSX));
        Assert.Equal("This computer", MachineLabel.Local(OSPlatform.Linux));
    }

    [Fact]
    public async Task Codex_manager_routes_strictly_by_brew_standalone_or_npm_without_cross_manager_fallback()
    {
        var binDir = Directory.CreateDirectory(Path.Combine(_root, "bin")).FullName;
        var cellarBin = Directory.CreateDirectory(Path.Combine(_root, "opt", "homebrew", "Caskroom", "codex", "0.9.0")).FullName;
        var brewShim = Path.Combine(binDir, "brew");
        var brewTarget = Path.Combine(cellarBin, "codex");
        var brewLink = Path.Combine(binDir, "codex");
        var brewLog = Path.Combine(_root, "brew-log");
        var npmLog = Path.Combine(_root, "npm-log");

        File.WriteAllText(brewTarget, "#!/bin/sh\necho 'codex-cli 0.9.0'\n");
        File.WriteAllText(brewShim, $"#!/bin/sh\necho \"$*\" >> \"{brewLog}\"\ncat <<'EOF' > \"{brewTarget}\"\n#!/bin/sh\necho 'codex-cli 0.9.5'\nEOF\nchmod +x \"{brewTarget}\"\n");
        File.WriteAllText(Path.Combine(binDir, "npm"), $"#!/bin/sh\necho \"$*\" >> \"{npmLog}\"\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            foreach (var path in new[] { brewTarget, brewShim, Path.Combine(binDir, "npm") })
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // Symlink inside Cellar/Caskroom triggers homebrew detection even under non-/opt/homebrew temp test root.
        File.CreateSymbolicLink(brewLink, brewTarget);

        var env = new Dictionary<string, string>(ConfigTargetIdentity.EnvironmentComparer)
        {
            ["PATH"] = $"{binDir}{Path.PathSeparator}/bin{Path.PathSeparator}/usr/bin",
            ["HOME"] = _root
        };
        var recipe = BuiltinProviderCatalog.All["codex"];
        var detectedManager = CliCommand.DetectManager(recipe, brewLink, env);
        Assert.Equal("homebrew", detectedManager);

        var descriptor = new AgentDescriptor("codex", "Codex", "node", ["/bin/false"], env, Cli: brewLink, VendorFamily: "codex");
        var launcher = new AgentsOnlyLauncher(() => [descriptor]);
        var cli = new CliCommand(TimeProvider.System);

        var outcome = await cli.UpdateAsync(launcher, descriptor, env, "0.9.5", CancellationToken.None);
        Assert.True(outcome.Updated);
        Assert.Equal("0.9.5", outcome.InstalledVersion);
        Assert.Contains("upgrade --cask codex", File.ReadAllText(brewLog), StringComparison.Ordinal);
        Assert.False(File.Exists(npmLog), "Homebrew installation must never invoke npm install -g.");

        // Remove brew and place standalone binary under /.codex/packages/standalone/.
        File.Delete(brewShim);
        File.Delete(brewLink);
        var standaloneDir = Directory.CreateDirectory(Path.Combine(_root, ".codex", "packages", "standalone")).FullName;
        var standaloneBin = Path.Combine(standaloneDir, "codex");
        var standaloneVersion = Path.Combine(_root, "standalone-version");
        File.WriteAllText(standaloneVersion, "0.9.0");
        File.WriteAllText(standaloneBin, $"#!/bin/sh\nif [ \"$1\" = \"--version\" ]; then echo \"codex-cli $(cat '{standaloneVersion}')\"; elif [ \"$1\" = \"update\" ]; then echo '0.9.5' > '{standaloneVersion}'; fi\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(standaloneBin, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.CreateSymbolicLink(brewLink, standaloneBin);

        Assert.Equal("standalone", CliCommand.DetectManager(recipe, brewLink, env));
        var standaloneOutcome = await cli.UpdateAsync(new AgentsOnlyLauncher(() => [descriptor]), descriptor, env, "0.9.5", CancellationToken.None);
        Assert.True(standaloneOutcome.Updated);
        Assert.Equal("0.9.5", standaloneOutcome.InstalledVersion);
        Assert.False(File.Exists(npmLog), "Standalone installation must self-update via `codex update`, never npm.");
    }

    [Fact]
    public void LoginEnvironmentSnapshot_merges_managed_node_and_preserves_custom_test_prefixes()
    {
        var appHome = Directory.CreateDirectory(Path.Combine(_root, "app-home")).FullName;
        var managedBin = Directory.CreateDirectory(Path.Combine(appHome, "runtimes", "node", "current", "bin")).FullName;
        var nodeFile = Path.Combine(managedBin, "node");
        File.WriteAllText(nodeFile, "#!/bin/sh\necho 'v22.14.0'\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(nodeFile, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var testPrefix = Directory.CreateDirectory(Path.Combine(_root, "test-prefix")).FullName;
        var loginPath = "/opt/custom-shell/bin";
        var merged = LoginEnvironmentSnapshot.BuildMergedPath(loginPath, _root, appHome, $"{testPrefix}:/usr/bin");

        var parts = merged.Split(Path.PathSeparator);
        Assert.True(Array.IndexOf(parts, testPrefix) < Array.IndexOf(parts, managedBin),
            "Explicit non-standard test prefixes must remain ahead of fallback dirs.");
        Assert.Contains(managedBin, parts);
        Assert.Contains(loginPath, parts);
        Assert.Contains(Path.Combine(_root, ".local", "bin"), parts);
    }
}
