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
        CancellationToken ct,
        CliOwnershipRecord? storedOwnership = null)
    {
        try
        {
            await loginEnv.RefreshAsync(ct);
            var env = loginEnv.EnvironmentOverlay();
            var existingDescriptor = agentsFile.FirstOrDefault(a => a.Id == recipe.Id && !a.IsCustom);
            var detector = new LocalProviderDetector(loginEnv, agentsFile, launcher, home, owningHome, time);
            var detected = (await detector.DetectAllAsync(machineKey, refreshEnvironment: false, targetProvider: recipe.Id, ct: ct))[0];

            var removingAdapter = component is not "cli";
            var removingCli = component is not "adapter";
            var canonicalHome = AgentsFile.CanonicalPath(owningHome);

            var canRemoveCli = false;
            if (removingCli && detected.CliPath is { } cliPath)
            {
                var ownership = storedOwnership ?? (cliInstalledByAssembly ? new CliOwnershipRecord(true, null, null) : null);
                var ownedByAssembly = LocalProviderDetector.EvaluateCliOwnership(
                    ownership, detected.CliStatus, detected.CliPath, detected.Manager) == true;
                canRemoveCli = detected.Manager switch
                {
                    "homebrew" or "npm" or "pnpm" => removePreexistingCli,
                    _ => ownedByAssembly || removePreexistingCli
                };
                if (canRemoveCli)
                    PreflightCliRemoval(recipe, cliPath, detected.Manager, env, canonicalHome);
            }

            if (wipeConfigAndAuth)
                await RunCliLogoutAsync(recipe, existingDescriptor, detected.CliPath, env, ct);

            var cliRemoved = false;
            if (canRemoveCli && detected.CliPath is { } cliPathToRemove)
            {
                await RemoveCliAsync(recipe, cliPathToRemove, detected.Manager, env, canonicalHome, ct);
                cliRemoved = true;
            }

            if (removingAdapter && agentsFile.Any(a => a.Id == recipe.Id && !a.IsCustom))
            {
                agentsFile.RemoveBuiltin(recipe.Id, ct);
                GarbageCollectUnreferencedBundles();
            }
            else if (removingCli && !removingAdapter && existingDescriptor is not null)
            {
                if (!recipe.HasExternalAdapter && (cliRemoved || detected.CliPath is null))
                    agentsFile.RemoveBuiltin(recipe.Id, ct);
                else if (cliRemoved)
                    agentsFile.SetBuiltinCli(recipe.Id, null, ct);
            }

            if (wipeConfigAndAuth)
                WipeSafeTokenFiles(recipe, existingDescriptor?.Env);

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
                keepBundles.Add(TryCanonicalPath(bundleDir));
            }
        }
        var canonicalBundlesRoot = TryCanonicalPath(bundlesRoot);
        foreach (var pin in pinnedBundles())
        {
            var expanded = TryCanonicalPath(pin);
            var dir = File.Exists(expanded) ? Path.GetDirectoryName(expanded) : expanded;
            if (dir is not null)
            {
                // Walk up from pinned entrypoint or bundle dir until bundlesRoot child is found.
                var probe = dir;
                while (probe is not null && !string.Equals(Path.GetDirectoryName(probe), canonicalBundlesRoot, StringComparison.Ordinal))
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

    private void PreflightCliRemoval(
        BuiltinProviderRecipe recipe,
        string cliPath,
        string? manager,
        IReadOnlyDictionary<string, string> env,
        string canonicalHome)
    {
        if (manager == "homebrew" && recipe.SupportsHomebrew && !string.IsNullOrEmpty(recipe.HomebrewCask))
        {
            if (CliCommand.Resolve("brew", "brew", env) is null)
                throw new CallFailed("Homebrew was not found on PATH.", "prereq_missing");
            return;
        }
        if (manager == "pnpm" && !string.IsNullOrEmpty(recipe.NpmPackage))
        {
            if (CliCommand.Resolve("pnpm", "pnpm", env) is null)
                throw new CallFailed("pnpm was not found on PATH.", "prereq_missing");
            return;
        }
        if (manager == "npm" && !string.IsNullOrEmpty(recipe.NpmPackage))
        {
            if (CliCommand.Resolve("npm", "npm", env) is null)
                throw new CallFailed("npm was not found on PATH.", "prereq_missing");
            return;
        }

        ValidateStandaloneCliPath(recipe, cliPath, canonicalHome);
    }

    private async Task RemoveCliAsync(
        BuiltinProviderRecipe recipe,
        string cliPath,
        string? manager,
        IReadOnlyDictionary<string, string> env,
        string canonicalHome,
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

        foreach (var template in recipe.SafeUninstallBinaries)
        {
            var expanded = BuiltinProviderCatalog.ExpandUserPath(template, owningHome);
            DeleteSafeFileOrSymlink(expanded, canonicalHome);
        }
        if (IsSafeUserSubpath(cliPath, canonicalHome, allowDirectBinaryMatch: recipe.SafeUninstallBinaries) &&
            IsParentInsideHome(cliPath, canonicalHome))
        {
            DeleteSafeFileOrSymlink(cliPath, canonicalHome);
        }
        else
        {
            DeleteWritableStandaloneFileOrSymlink(recipe, cliPath, canonicalHome);
        }

        foreach (var dirTemplate in recipe.SafeUninstallDirs)
        {
            var expandedDir = BuiltinProviderCatalog.ExpandUserPath(dirTemplate, owningHome);
            DeleteSafeDirectoryOrSymlink(expandedDir, canonicalHome);
        }
    }

    private void DeleteSafeDirectoryOrSymlink(string expandedDir, string canonicalHome)
    {
        var parent = Path.GetDirectoryName(expandedDir);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return;
        var canonicalParent = AgentsFile.CanonicalPath(parent);
        if (!IsInsideOrEqualHome(canonicalParent, canonicalHome)) return;

        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var expectedParent = Path.GetFullPath(Path.Combine(
            canonicalHome,
            Path.GetRelativePath(Path.GetFullPath(owningHome), Path.GetFullPath(parent))));
        if (!string.Equals(canonicalParent, expectedParent, cmp)) return;

        // If the uninstall directory itself is a symlink (including dangling symlinks),
        // unlink only the symlink and never delete its target directory.
        var dirInfo = new DirectoryInfo(expandedDir);
        var fileInfo = new FileInfo(expandedDir);
        if (dirInfo.LinkTarget is not null || fileInfo.LinkTarget is not null)
        {
            if (dirInfo.LinkTarget is not null && Directory.Exists(expandedDir))
                dirInfo.Delete();
            else
                fileInfo.Delete();
            return;
        }

        if (!Directory.Exists(expandedDir)) return;
        var canonicalTarget = AgentsFile.CanonicalPath(expandedDir);
        var expectedCanonical = Path.GetFullPath(Path.Combine(
            canonicalHome,
            Path.GetRelativePath(Path.GetFullPath(owningHome), Path.GetFullPath(expandedDir))));
        if (!string.Equals(canonicalTarget, expectedCanonical, cmp)) return;
        if (IsSafeUninstallDirectory(canonicalTarget, canonicalHome))
            Directory.Delete(canonicalTarget, recursive: true);
    }

    private async Task RunCliLogoutAsync(
        BuiltinProviderRecipe recipe,
        AgentDescriptor? existingDescriptor,
        string? detectedCliPath,
        IReadOnlyDictionary<string, string> env,
        CancellationToken ct)
    {
        if (recipe.CliLogoutArgs is not { Count: > 0 }) return;
        var logoutEnv = BuildIsolatedAuthEnv(recipe, existingDescriptor?.Env, env);
        var effectiveCli = detectedCliPath ?? existingDescriptor?.Cli ?? recipe.CliBinaryName;
        var logoutDesc = existingDescriptor is not null
            ? existingDescriptor with { Cli = effectiveCli, Env = logoutEnv }
            : new AgentDescriptor(recipe.Id, recipe.Name, recipe.CliBinaryName, recipe.LaunchArgs, logoutEnv,
                Cli: effectiveCli, VendorFamily: recipe.Id);
        await CliCommand.LogoutAsync(logoutDesc, logoutEnv, time, ct);
    }

    private Dictionary<string, string> BuildIsolatedAuthEnv(
        BuiltinProviderRecipe recipe,
        IReadOnlyDictionary<string, string>? descriptorEnv,
        IReadOnlyDictionary<string, string> baseEnv)
    {
        var logoutEnv = new Dictionary<string, string>(baseEnv, ConfigTargetIdentity.EnvironmentComparer);
        var realHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var sameAsRealHome = !string.IsNullOrEmpty(realHome) &&
            string.Equals(AgentsFile.CanonicalPath(owningHome), AgentsFile.CanonicalPath(realHome), pathCmp);
        if (!sameAsRealHome)
        {
            if (AccountContext.ConfigHomeVariable(recipe.Id) is { } configVar)
                logoutEnv.Remove(configVar);
            logoutEnv.Remove("XDG_CONFIG_HOME");
            logoutEnv.Remove("XDG_DATA_HOME");
            logoutEnv.Remove("XDG_STATE_HOME");
            logoutEnv.Remove("XDG_CACHE_HOME");
        }
        if (descriptorEnv is not null)
        {
            foreach (var (k, v) in descriptorEnv)
                logoutEnv[k] = v;
        }
        logoutEnv[OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME"] = owningHome;
        if (!OperatingSystem.IsWindows())
            logoutEnv["HOME"] = owningHome;
        return logoutEnv;
    }

    private void ValidateStandaloneCliPath(BuiltinProviderRecipe recipe, string cliPath, string canonicalHome)
    {
        var info = new FileInfo(cliPath);
        if (!File.Exists(cliPath) && info.LinkTarget is null) return;
        if (IsProtectedSystemPath(cliPath))
            throw new CallFailed($"Cannot automatically remove {recipe.Name} CLI at system path {cliPath}; remove it using your package manager.", "permission_denied");

        var parent = Path.GetDirectoryName(cliPath);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return;
        var canonicalParent = AgentsFile.CanonicalPath(parent);
        var insideHome = IsInsideOrEqualHome(canonicalParent, canonicalHome);
        if (!insideHome && !MatchesStandalonePathMarker(recipe, cliPath))
            throw new CallFailed($"Cannot remove non-owned {recipe.Name} CLI at {cliPath}; remove it manually.", "permission_denied");
        if (!CanWriteDirectory(canonicalParent))
            throw new CallFailed($"Permission denied removing {recipe.Name} CLI at {cliPath}; check directory permissions or remove it manually.", "permission_denied");
        if (!insideHome && info.LinkTarget is null && IsProtectedSystemPath(AgentsFile.CanonicalPath(cliPath)))
            throw new CallFailed($"Cannot automatically remove {recipe.Name} CLI at system path {cliPath}; remove it using your package manager.", "permission_denied");
    }

    private void DeleteWritableStandaloneFileOrSymlink(BuiltinProviderRecipe recipe, string cliPath, string canonicalHome)
    {
        ValidateStandaloneCliPath(recipe, cliPath, canonicalHome);
        var info = new FileInfo(cliPath);
        if (!File.Exists(cliPath) && info.LinkTarget is null) return;
        if (info.LinkTarget is not null)
        {
            info.Delete();
            return;
        }
        File.Delete(cliPath);
    }

    private bool IsParentInsideHome(string candidatePath, string canonicalHome)
    {
        var parent = Path.GetDirectoryName(candidatePath);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return false;
        return IsInsideOrEqualHome(AgentsFile.CanonicalPath(parent), canonicalHome);
    }

    private static bool MatchesStandalonePathMarker(BuiltinProviderRecipe recipe, string cliPath)
    {
        var normalized = Path.GetFullPath(cliPath).Replace('\\', '/');
        string? resolved = null;
        try { resolved = AgentsFile.CanonicalPath(cliPath).Replace('\\', '/'); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CallFailed) { }
        foreach (var marker in recipe.StandalonePathMarkers)
        {
            var matchNormalized = marker.EndsWith('/')
                ? normalized.Contains(marker, StringComparison.Ordinal)
                : normalized.EndsWith(marker, StringComparison.Ordinal) || normalized.Contains(marker + "/", StringComparison.Ordinal);
            if (matchNormalized) return true;
            if (resolved is not null)
            {
                var matchResolved = marker.EndsWith('/')
                    ? resolved.Contains(marker, StringComparison.Ordinal)
                    : resolved.EndsWith(marker, StringComparison.Ordinal) || resolved.Contains(marker + "/", StringComparison.Ordinal);
                if (matchResolved) return true;
            }
        }
        return false;
    }

    private static bool IsProtectedSystemPath(string path)
    {
        var full = Path.GetFullPath(path).Replace('\\', '/');
        if (IsProtectedPrefix(full)) return true;
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
        {
            try
            {
                var canonicalParent = AgentsFile.CanonicalPath(parent).Replace('\\', '/');
                if (IsProtectedPrefix(canonicalParent + "/")) return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CallFailed) { }
        }
        return false;
    }

    private static bool IsProtectedPrefix(string normalized) =>
        normalized.StartsWith("/bin/", StringComparison.Ordinal)
        || normalized.StartsWith("/sbin/", StringComparison.Ordinal)
        || normalized.StartsWith("/usr/bin/", StringComparison.Ordinal)
        || normalized.StartsWith("/usr/sbin/", StringComparison.Ordinal)
        || normalized.StartsWith("/lib/", StringComparison.Ordinal)
        || normalized.StartsWith("/usr/lib/", StringComparison.Ordinal)
        || normalized.StartsWith("/System/", StringComparison.Ordinal);

    private static bool CanWriteDirectory(string directory)
    {
        var probe = Path.Combine(directory, $".assembly-rm-probe-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private void WipeSafeTokenFiles(BuiltinProviderRecipe recipe, IReadOnlyDictionary<string, string>? descriptorEnv = null)
    {
        var canonicalHome = AgentsFile.CanonicalPath(owningHome);
        var configVar = AccountContext.ConfigHomeVariable(recipe.Id);
        var rawConfig = configVar is not null && descriptorEnv?.TryGetValue(configVar, out var explicitConfig) == true &&
                        !string.IsNullOrWhiteSpace(explicitConfig)
            ? BuiltinProviderCatalog.ExpandUserPath(explicitConfig, owningHome)
            : null;
        var canonicalConfig = rawConfig is not null && Path.IsPathFullyQualified(rawConfig) && Directory.Exists(rawConfig)
            ? AgentsFile.CanonicalPath(rawConfig)
            : null;
        var rawXdg = descriptorEnv?.TryGetValue("XDG_CONFIG_HOME", out var explicitXdg) == true &&
                     !string.IsNullOrWhiteSpace(explicitXdg)
            ? BuiltinProviderCatalog.ExpandUserPath(explicitXdg, owningHome)
            : null;
        var canonicalXdg = rawXdg is not null && Path.IsPathFullyQualified(rawXdg) && Directory.Exists(rawXdg)
            ? AgentsFile.CanonicalPath(rawXdg)
            : null;

        foreach (var template in recipe.SafeOptionalWipeFiles)
        {
            // Never delete config root directories, instruction files, or symlink targets;
            // only delete the selected account's auth file (or unlink the symlink itself).
            if (rawConfig is not null)
            {
                if (canonicalConfig is not null && Path.GetFileName(template) is { Length: > 0 } fileName)
                    DeleteSafeFileOrSymlink(Path.Combine(rawConfig, fileName), canonicalConfig);
                continue;
            }
            if (rawXdg is not null && template.StartsWith("~/.config/", StringComparison.Ordinal))
            {
                if (canonicalXdg is not null)
                    DeleteSafeFileOrSymlink(Path.Combine(rawXdg, template["~/.config/".Length..]), canonicalXdg);
                continue;
            }
            var expanded = BuiltinProviderCatalog.ExpandUserPath(template, owningHome);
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

    private static string TryCanonicalPath(string path)
    {
        try { return AgentsFile.CanonicalPath(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CallFailed) { return Path.GetFullPath(path); }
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
