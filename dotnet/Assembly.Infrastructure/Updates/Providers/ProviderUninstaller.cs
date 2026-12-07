using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Agents;

namespace Assembly.Infrastructure.Updates.Providers;

/// <summary>
/// Safely executes Tier 1 (component) and Tier 2 (per-provider) uninstalls on a host machine:
/// removes <c>agents.json</c> entry without harming <c>custom</c>/<c>openai</c> entries or SQLite history,
/// preserves shared adapter bundles still referenced by other providers or retired adapters,
/// respects CLI ownership before touching pre-existing CLIs, and enforces canonical path allowlists
/// so <c>~/.gemini</c>, <c>CLAUDE.md</c>, and <c>AGENTS.md</c> are never deleted.
/// </summary>
internal sealed class ProviderUninstaller(
    LoginEnvironmentSnapshot loginEnv,
    AgentsFile agentsFile,
    IAgentLauncher launcher,
    string home,
    string owningHome,
    TimeProvider time,
    Func<IReadOnlyList<string>> pinnedBundles)
{
    internal sealed record Result(bool Succeeded, string? ErrorCode = null, string? ErrorDetail = null);

    internal async Task<Result> UninstallAsync(
        BuiltinProviderRecipe recipe,
        string machineKey,
        string component,
        bool cliInstalledByAssembly,
        bool removePreexistingCli,
        bool wipeConfigAndAuth,
        CancellationToken ct)
    {
        try
        {
            await loginEnv.RefreshAsync(ct);
            var env = loginEnv.EnvironmentOverlay();
            var detector = new LocalProviderDetector(loginEnv, agentsFile, launcher, home, owningHome, time);
            var detected = (await detector.DetectAllAsync(machineKey, refreshEnvironment: false, targetProvider: recipe.Id, ct: ct))[0];

            var removingAdapter = component is not "cli";
            var removingCli = component is not "adapter";

            if (removingAdapter && agentsFile.Any(a => a.Id == recipe.Id && !a.IsCustom))
            {
                agentsFile.RemoveBuiltin(recipe.Id, ct);
                GarbageCollectUnreferencedBundles();
            }

            if (removingCli && detected.CliPath is { } cliPath)
            {
                var ownedByAssembly = cliInstalledByAssembly || detected.CliInstalledByAssembly == true;
                var manager = detected.Manager;
                var canRemoveCli = manager switch
                {
                    "homebrew" or "npm" => removePreexistingCli,
                    _ => ownedByAssembly || removePreexistingCli
                };

                if (canRemoveCli)
                    await RemoveCliAsync(recipe, cliPath, manager, env, ct);
            }

            if (wipeConfigAndAuth)
                WipeSafeTokenFiles(recipe);

            await loginEnv.RefreshAsync(ct);
            return new Result(true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new Result(false, "cancelled", "Cancelled");
        }
        catch (CallFailed error)
        {
            var summary = CliErrorSanitizer.SummarizeMessage(error.Message, $"Couldn't uninstall {recipe.Name}.");
            return new Result(false, error.Reason ?? "uninstall_failed", summary);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var summary = CliErrorSanitizer.SummarizeMessage(ex.Message, $"Couldn't uninstall {recipe.Name}.");
            return new Result(false, ex is UnauthorizedAccessException ? "permission_denied" : "uninstall_failed", summary);
        }
    }

    internal void GarbageCollectUnreferencedBundles()
    {
        var adaptersDir = Path.Combine(home, "adapters");
        var bundlesRoot = Path.Combine(adaptersDir, "bundles");
        if (!Directory.Exists(bundlesRoot)) return;

        var keepBundles = new HashSet<string>(StringComparer.Ordinal);
        var anyExternalAdapter = false;
        foreach (var descriptor in agentsFile)
        {
            if (!descriptor.IsCustom && BuiltinProviderCatalog.TryGet(descriptor.Id, out var r) && r.HasExternalAdapter)
                anyExternalAdapter = true;
            if (InstalledCalls.ManifestOf(descriptor.Args) is { } manifestPath &&
                Path.GetDirectoryName(manifestPath) is { } bundleDir)
            {
                keepBundles.Add(AgentsFile.CanonicalPath(bundleDir));
            }
        }
        foreach (var pin in pinnedBundles())
        {
            var expanded = AgentsFile.CanonicalPath(pin);
            var dir = File.Exists(expanded) ? Path.GetDirectoryName(expanded) : expanded;
            if (dir is not null)
            {
                // Walk up from pinned entrypoint or bundle dir until bundlesRoot child is found.
                var probe = dir;
                while (probe is not null && !string.Equals(Path.GetDirectoryName(probe), AgentsFile.CanonicalPath(bundlesRoot), StringComparison.Ordinal))
                    probe = Path.GetDirectoryName(probe);
                if (probe is not null) keepBundles.Add(probe);
                keepBundles.Add(dir);
            }
        }

        var currentLink = Path.Combine(adaptersDir, "current");
        var linkInfo = new DirectoryInfo(currentLink);
        if (!anyExternalAdapter && keepBundles.Count == 0 && (Directory.Exists(currentLink) || File.Exists(currentLink) || linkInfo.LinkTarget is not null))
        {
            try
            {
                if (linkInfo.LinkTarget is not null) linkInfo.Delete();
                else Directory.Delete(currentLink);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(bundlesRoot))
            {
                var canonical = AgentsFile.CanonicalPath(dir);
                if (!keepBundles.Contains(canonical))
                    Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async Task RemoveCliAsync(
        BuiltinProviderRecipe recipe,
        string cliPath,
        string? manager,
        IReadOnlyDictionary<string, string> env,
        CancellationToken ct)
    {
        if (manager == "homebrew" && recipe.SupportsHomebrew && !string.IsNullOrEmpty(recipe.HomebrewCask))
        {
            var brew = CliCommand.Resolve("brew", "brew", env)
                ?? throw new CallFailed("Homebrew was not found on PATH.", "prereq_missing");
            await ProviderInstallerExecutor.RunGroupCommandAsync(brew, ["uninstall", "--cask", recipe.HomebrewCask], owningHome, env, null, CliCommand.InstallTimeout, ct);
            return;
        }
        if (manager == "pnpm" && !string.IsNullOrEmpty(recipe.NpmPackage))
        {
            var pnpm = CliCommand.Resolve("pnpm", "pnpm", env)
                ?? throw new CallFailed("pnpm was not found on PATH.", "prereq_missing");
            await ProviderInstallerExecutor.RunGroupCommandAsync(pnpm, ["remove", "--global", recipe.NpmPackage], owningHome, env, null, CliCommand.InstallTimeout, ct);
            return;
        }
        if (manager == "npm" && !string.IsNullOrEmpty(recipe.NpmPackage))
        {
            var npm = CliCommand.Resolve("npm", "npm", env)
                ?? throw new CallFailed("npm was not found on PATH.", "prereq_missing");
            await ProviderInstallerExecutor.RunGroupCommandAsync(npm, ["uninstall", "--global", recipe.NpmPackage], owningHome, env, null, CliCommand.InstallTimeout, ct);
            return;
        }

        var canonicalHome = AgentsFile.CanonicalPath(owningHome);
        foreach (var template in recipe.SafeUninstallBinaries)
        {
            var expanded = BuiltinProviderCatalog.ExpandUserPath(template, owningHome);
            DeleteSafeFileOrSymlink(expanded, canonicalHome);
        }
        if (IsSafeUserSubpath(cliPath, canonicalHome, allowDirectBinaryMatch: recipe.SafeUninstallBinaries))
            DeleteSafeFileOrSymlink(cliPath, canonicalHome);

        foreach (var dirTemplate in recipe.SafeUninstallDirs)
        {
            var expandedDir = BuiltinProviderCatalog.ExpandUserPath(dirTemplate, owningHome);
            if (!Directory.Exists(expandedDir)) continue;
            var canonicalTarget = AgentsFile.CanonicalPath(expandedDir);
            if (IsSafeUninstallDirectory(canonicalTarget, canonicalHome))
                Directory.Delete(canonicalTarget, recursive: true);
        }
    }

    private void WipeSafeTokenFiles(BuiltinProviderRecipe recipe)
    {
        var canonicalHome = AgentsFile.CanonicalPath(owningHome);
        foreach (var template in recipe.SafeOptionalWipeFiles)
        {
            var expanded = BuiltinProviderCatalog.ExpandUserPath(template, owningHome);
            // Never delete config root directories, instruction files, or symlink targets;
            // only delete explicit auth files or unlink the symlink itself.
            DeleteSafeFileOrSymlink(expanded, canonicalHome);
        }
    }

    private void DeleteSafeFileOrSymlink(string candidatePath, string canonicalHome)
    {
        if (!File.Exists(candidatePath) && new FileInfo(candidatePath).LinkTarget is null)
            return;
        var parent = Path.GetDirectoryName(candidatePath);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return;
        var canonicalParent = AgentsFile.CanonicalPath(parent);
        if (!IsInsideOrEqualHome(canonicalParent, canonicalHome)) return;

        // If candidate is a symlink, remove only the symlink itself — never delete its target.
        var fileInfo = new FileInfo(candidatePath);
        if (fileInfo.LinkTarget is not null)
        {
            fileInfo.Delete();
            return;
        }
        var canonicalFile = AgentsFile.CanonicalPath(candidatePath);
        if (IsStrictlyInsideHome(canonicalFile, canonicalHome))
            File.Delete(canonicalFile);
    }

    private bool IsSafeUserSubpath(string candidate, string canonicalHome, IReadOnlyList<string> allowDirectBinaryMatch)
    {
        var normalized = Path.GetFullPath(candidate);
        foreach (var template in allowDirectBinaryMatch)
        {
            var expanded = Path.GetFullPath(BuiltinProviderCatalog.ExpandUserPath(template, owningHome));
            if (string.Equals(normalized, expanded, StringComparison.Ordinal))
                return true;
        }
        var canonical = AgentsFile.CanonicalPath(normalized);
        return IsStrictlyInsideHome(canonical, canonicalHome);
    }

    internal static bool IsSafeUninstallDirectory(string canonicalTarget, string canonicalHome)
    {
        if (!IsStrictlyInsideHome(canonicalTarget, canonicalHome)) return false;
        var rel = Path.GetRelativePath(canonicalHome, canonicalTarget).Replace('\\', '/');
        if (rel is "." or ".." or ".config" or ".local" or ".local/share" or ".local/bin" or ".local/state" or ".claude" or ".codex" or ".gemini")
            return false;
        return !rel.StartsWith("../", StringComparison.Ordinal);
    }

    private static bool IsInsideOrEqualHome(string canonicalPath, string canonicalHome) =>
        string.Equals(canonicalPath, canonicalHome, StringComparison.Ordinal) ||
        IsStrictlyInsideHome(canonicalPath, canonicalHome);

    private static bool IsStrictlyInsideHome(string canonicalPath, string canonicalHome)
    {
        var prefix = canonicalHome.EndsWith(Path.DirectorySeparatorChar)
            ? canonicalHome
            : canonicalHome + Path.DirectorySeparatorChar;
        return canonicalPath.StartsWith(prefix, StringComparison.Ordinal) && canonicalPath.Length > prefix.Length;
    }
}
