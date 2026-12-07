using System.Text.Json;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Agents;

namespace Assembly.Infrastructure.Updates.Providers;

/// <summary>
/// Detects installed CLIs, adapters, package managers, custom binary paths, and Node LTS runtime on the current machine
/// using <see cref="LoginEnvironmentSnapshot"/> and <see cref="BuiltinProviderCatalog"/> without spawning ACP adapters.
/// </summary>
internal sealed class LocalProviderDetector(
    LoginEnvironmentSnapshot loginEnv,
    AgentsFile? agentsFile,
    IAgentLauncher? launcher,
    string home,
    string owningHome,
    TimeProvider time,
    ProviderPolicyStore? policyStore = null)
{
    private sealed record ManifestInfo(IReadOnlyDictionary<string, string> Versions);

    internal async Task<IReadOnlyList<ProviderDetectionDto>> DetectAllAsync(
        string machineKey,
        bool refreshEnvironment = false,
        IReadOnlyDictionary<string, string?>? wantedClis = null,
        IReadOnlyDictionary<string, string?>? wantedAdapters = null,
        string? targetProvider = null,
        CancellationToken ct = default)
    {
        if (refreshEnvironment)
            await loginEnv.RefreshAsync(ct);
        else
            await loginEnv.EnsureRefreshedAsync(ct);

        var env = loginEnv.EnvironmentOverlay();
        var descriptors = (agentsFile ?? launcher?.Agents ?? [])
            .Where(a => !a.IsCustom)
            .ToDictionary(a => a.Id, StringComparer.Ordinal);

        var nodeStatus = await DetectNodeStatusAsync(env, ct);
        var manifestVersions = ReadManifestVersions(descriptors.Values);

        var recipes = BuiltinProviderCatalog.Ordered
            .Where(r => string.IsNullOrEmpty(targetProvider) || string.Equals(r.Id, targetProvider, StringComparison.Ordinal))
            .ToArray();

        return await Task.WhenAll(recipes.Select(recipe =>
            DetectOneAsync(machineKey, recipe, descriptors.GetValueOrDefault(recipe.Id), env, nodeStatus, manifestVersions,
                wantedClis?.GetValueOrDefault(recipe.Id),
                recipe.ShortAdapterName is { } adapterKey ? wantedAdapters?.GetValueOrDefault(adapterKey) : null,
                ct)));
    }

    internal async Task<string> DetectNodeStatusAsync(IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        var candidates = new List<string>();
        if (LoginEnvironmentSnapshot.FindManagedNode(home) is { } managed)
            candidates.Add(managed);
        if (CliCommand.Resolve("node", "node", env) is { } pathNode &&
            !candidates.Contains(pathNode, ConfigTargetIdentity.EnvironmentComparer))
            candidates.Add(pathNode);

        var sawOlder = false;
        foreach (var candidate in candidates)
        {
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3), time);
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
                var raw = (await CliCommand.ReadAsync(candidate, ["-v"], env, stop.Token)).Trim();
                if (TryParseNodeMajor(raw, out var major))
                {
                    if (major >= 20) return "available";
                    sawOlder = true;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (CallFailed) { }
            catch (OperationCanceledException) { }
        }
        return sawOlder ? "outdated" : "missing";
    }

    private async Task<ProviderDetectionDto> DetectOneAsync(
        string machineKey,
        BuiltinProviderRecipe recipe,
        AgentDescriptor? descriptor,
        IReadOnlyDictionary<string, string> baseEnv,
        string nodeStatus,
        IReadOnlyDictionary<string, string> manifestVersions,
        string? latestCliVersion,
        string? latestAdapterVersion,
        CancellationToken ct)
    {
        var env = MergeDescriptorEnv(baseEnv, descriptor, recipe);
        var (configuredCli, customPathMissing) = InspectConfiguredCli(recipe, descriptor);
        var resolvedCli = configuredCli is not null && Executable(configuredCli)
            ? configuredCli
            : ResolveCliBinary(recipe, env);

        string cliStatus = "missing";
        string? cliVersion = null;
        string? manager = null;
        string? healthCode = null;
        string? detail = null;
        bool regionBlocked = false;

        if (resolvedCli is not null)
        {
            manager = CliCommand.DetectManager(recipe, resolvedCli, env);
            try
            {
                using var limit = new CancellationTokenSource(CliCommand.ProbeTimeout, time);
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
                var output = (await CliCommand.ReadAsync(resolvedCli, ["--version"], env, stop.Token)).TrimEnd('\r', '\n');
                cliVersion = CliCommand.ReadVersion(recipe, output);
                if (cliVersion is null)
                {
                    cliStatus = "installed";
                    healthCode = "unrecognized_version";
                    detail = $"Unrecognized {recipe.CliBinaryName} --version output.";
                }
                else if (latestCliVersion is not null &&
                         CliVersion.Compare(cliVersion, latestCliVersion) == "update_available")
                {
                    cliStatus = "outdated";
                }
                else
                {
                    cliStatus = "installed";
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException)
            {
                cliStatus = "installed";
                healthCode = "timeout";
                detail = $"{recipe.CliBinaryName} --version timed out.";
            }
            catch (CallFailed error)
            {
                cliStatus = "installed";
                healthCode = error.Reason ?? "probe_failed";
                detail = error.Message;
                if (LooksRegionBlocked(error.Message)) regionBlocked = true;
            }
        }

        if (customPathMissing && resolvedCli is null)
        {
            healthCode ??= "custom_path_missing";
            detail ??= $"Configured CLI path for {recipe.Name} was not found.";
        }

        var (adapterStatus, adapterVersion) = EvaluateAdapter(recipe, descriptor, cliVersion, env, nodeStatus, manifestVersions, latestAdapterVersion);

        var owned = EvaluateCliOwnership(policyStore?.GetCliOwnership(machineKey, recipe.Id), cliStatus, resolvedCli, manager);

        var pausedSync = policyStore is not null && policyStore.HasHold(machineKey, recipe.Id);
        var authHint = HasAuthHint(recipe, descriptor, env);

        double estimatedMb = 0;
        if (cliStatus is "missing" or "outdated")
            estimatedMb = recipe.EstimatedDownloadMb;
        else if (recipe.HasExternalAdapter && adapterStatus is "missing" or "outdated")
            estimatedMb = recipe.EstimatedAdapterDownloadMb;

        return new ProviderDetectionDto(
            Machine: machineKey,
            Provider: recipe.Id,
            CliStatus: cliStatus,
            CliVersion: cliVersion,
            LatestVersion: latestCliVersion,
            CliPath: resolvedCli,
            Manager: manager,
            CliInstalledByAssembly: owned,
            AdapterStatus: adapterStatus,
            AdapterVersion: adapterVersion,
            LatestAdapterVersion: latestAdapterVersion,
            NodeStatus: recipe.HasExternalAdapter ? nodeStatus : null,
            EstimatedDownloadMb: estimatedMb,
            CustomPathMissing: customPathMissing,
            PausedSync: pausedSync,
            RegionBlocked: regionBlocked,
            AuthHint: authHint,
            HealthCode: healthCode,
            Detail: detail);
    }

    private (string? ConfiguredCli, bool CustomMissing) InspectConfiguredCli(BuiltinProviderRecipe recipe, AgentDescriptor? descriptor)
    {
        if (descriptor is null) return (null, false);
        var candidate = recipe.HasExternalAdapter ? descriptor.Cli : descriptor.Command;
        if (string.IsNullOrWhiteSpace(candidate)) return (null, false);
        if (Path.IsPathFullyQualified(candidate))
            return Executable(candidate) ? (candidate, false) : (null, true);
        return (null, false);
    }

    private string? ResolveCliBinary(BuiltinProviderRecipe recipe, IReadOnlyDictionary<string, string> env)
    {
        if (CliCommand.Resolve(recipe.CliBinaryName, recipe.CliBinaryName, env) is { } onPath)
            return onPath;
        foreach (var template in recipe.SafeUninstallBinaries)
        {
            var expanded = BuiltinProviderCatalog.ExpandUserPath(template, owningHome);
            if (Path.GetFileName(expanded) == recipe.CliBinaryName && Executable(expanded))
                return expanded;
        }
        return null;
    }

    private (string AdapterStatus, string? AdapterVersion) EvaluateAdapter(
        BuiltinProviderRecipe recipe,
        AgentDescriptor? descriptor,
        string? cliVersion,
        IReadOnlyDictionary<string, string> env,
        string nodeStatus,
        IReadOnlyDictionary<string, string> manifestVersions,
        string? latestAdapterVersion)
    {
        if (!recipe.HasExternalAdapter)
        {
            var registered = descriptor is not null && (!Path.IsPathFullyQualified(descriptor.Command) || Executable(descriptor.Command));
            return (registered ? "builtin" : "missing", cliVersion);
        }

        string? adapterVersion = null;
        if (recipe.ShortAdapterName is { } shortName && manifestVersions.TryGetValue(shortName, out var found))
            adapterVersion = found;

        if (descriptor is null)
            return ("missing", adapterVersion);

        var commandOk = Path.IsPathFullyQualified(descriptor.Command)
            ? Executable(descriptor.Command)
            : nodeStatus == "available" || CliCommand.Resolve(descriptor.Command, descriptor.Command, env) is not null;
        var entryOk = descriptor.Args.Count > 0 && Path.IsPathFullyQualified(descriptor.Args[0]) && File.Exists(descriptor.Args[0]);
        if (!commandOk || !entryOk)
            return ("missing", adapterVersion);

        if (adapterVersion is null && InstalledCalls.ManifestOf(descriptor.Args) is { } manifestFile)
        {
            var localManifest = ReadManifestFile(manifestFile);
            if (localManifest is not null && recipe.ShortAdapterName is { } name &&
                localManifest.Versions.TryGetValue(name, out var direct))
                adapterVersion = direct;
        }

        if (latestAdapterVersion is not null && adapterVersion is not null &&
            CliVersion.IsStable(adapterVersion) &&
            CliVersion.Compare(adapterVersion, latestAdapterVersion) == "update_available")
            return ("outdated", adapterVersion);

        return ("installed", adapterVersion);
    }

    private IReadOnlyDictionary<string, string> ReadManifestVersions(IEnumerable<AgentDescriptor> descriptors)
    {
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var descriptor in descriptors)
        {
            if (InstalledCalls.ManifestOf(descriptor.Args) is not { } path) continue;
            if (ReadManifestFile(path) is not { } info) continue;
            foreach (var (k, v) in info.Versions)
                merged[k] = v;
        }
        if (merged.Count == 0)
        {
            var currentManifest = Path.Combine(home, "adapters", "current", InstalledCalls.Manifest);
            if (File.Exists(currentManifest) && ReadManifestFile(currentManifest) is { } currentInfo)
            {
                foreach (var (k, v) in currentInfo.Versions)
                    merged[k] = v;
            }
        }
        return merged;
    }

    private static ManifestInfo? ReadManifestFile(string path)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(path));
            if (!json.RootElement.TryGetProperty("versions", out var versions) || versions.ValueKind != JsonValueKind.Object)
                return null;
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var prop in versions.EnumerateObject())
                if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { } v)
                    map[prop.Name] = v;
            return new ManifestInfo(map);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyDictionary<string, string> MergeDescriptorEnv(
        IReadOnlyDictionary<string, string> baseEnv,
        AgentDescriptor? descriptor,
        BuiltinProviderRecipe recipe)
    {
        var merged = new Dictionary<string, string>(baseEnv, ConfigTargetIdentity.EnvironmentComparer);
        if (descriptor?.Env is { } explicitEnv)
        {
            foreach (var (k, v) in explicitEnv)
            {
                if (!string.Equals(k, "PATH", StringComparison.OrdinalIgnoreCase))
                    merged[k] = v;
            }
            if (explicitEnv.TryGetValue("PATH", out var explicitPath) && !string.IsNullOrWhiteSpace(explicitPath))
            {
                var basePath = baseEnv.GetValueOrDefault("PATH", "");
                merged["PATH"] = string.IsNullOrWhiteSpace(basePath)
                    ? explicitPath
                    : string.Join(Path.PathSeparator,
                        (explicitPath + Path.PathSeparator + basePath)
                        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Distinct(ConfigTargetIdentity.EnvironmentComparer));
            }
        }
        if (!string.IsNullOrEmpty(recipe.ProbeDisableEnvVar) && !merged.ContainsKey(recipe.ProbeDisableEnvVar))
            merged[recipe.ProbeDisableEnvVar] = "true";
        if (recipe.ProbeEnv is { Count: > 0 })
        {
            foreach (var (k, v) in recipe.ProbeEnv)
                merged[k] = v;
        }
        return merged;
    }

    internal static bool? EvaluateCliOwnership(
        CliOwnershipRecord? ownership,
        string cliStatus,
        string? cliPath,
        string? manager)
    {
        if (cliStatus == "missing")
            return ownership is null ? null : false;
        if (ownership is not { InstalledByAssembly: true })
            return false;
        if (string.Equals(manager, "homebrew", StringComparison.Ordinal))
            return false;
        if (!string.IsNullOrEmpty(ownership.Path) && !string.IsNullOrEmpty(cliPath) && !PathsEqual(ownership.Path, cliPath))
            return false;
        if (!string.IsNullOrEmpty(ownership.Manager) && !string.IsNullOrEmpty(manager) && !ManagersCompatible(ownership.Manager, manager))
            return false;
        return true;
    }

    private bool HasAuthHint(BuiltinProviderRecipe recipe, AgentDescriptor? descriptor, IReadOnlyDictionary<string, string> env)
    {
        var allowInheritedEnv = env.TryGetValue("HOME", out var envHome) && PathsEqual(owningHome, envHome);
        var configVar = AccountContext.ConfigHomeVariable(recipe.Id);
        string? configDir = null;
        if (configVar is not null)
        {
            if (descriptor?.Env is not null && descriptor.Env.TryGetValue(configVar, out var explicitConfig) && !string.IsNullOrWhiteSpace(explicitConfig))
                configDir = explicitConfig;
            else if (allowInheritedEnv && env.TryGetValue(configVar, out var inheritedConfig) && !string.IsNullOrWhiteSpace(inheritedConfig))
                configDir = inheritedConfig;
        }

        string? xdgConfigHome = null;
        if (descriptor?.Env is not null && descriptor.Env.TryGetValue("XDG_CONFIG_HOME", out var explicitXdg) && !string.IsNullOrWhiteSpace(explicitXdg))
            xdgConfigHome = explicitXdg;
        else if (allowInheritedEnv && env.TryGetValue("XDG_CONFIG_HOME", out var inheritedXdg) && !string.IsNullOrWhiteSpace(inheritedXdg))
            xdgConfigHome = inheritedXdg;

        foreach (var template in recipe.SafeOptionalWipeFiles)
        {
            if (File.Exists(BuiltinProviderCatalog.ExpandUserPath(template, owningHome)))
                return true;
            if (!string.IsNullOrEmpty(configDir) && Path.GetFileName(template) is { Length: > 0 } fileName &&
                File.Exists(Path.Combine(configDir, fileName)))
                return true;
            if (!string.IsNullOrEmpty(xdgConfigHome) && template.StartsWith("~/.config/", StringComparison.Ordinal) &&
                File.Exists(Path.Combine(xdgConfigHome, template["~/.config/".Length..])))
                return true;
        }
        return false;
    }

    private static bool ManagersCompatible(string recorded, string detected)
    {
        if (string.Equals(recorded, detected, StringComparison.Ordinal)) return true;
        return recorded is "native" or "standalone" && detected is "native" or "standalone";
    }

    private static bool PathsEqual(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var fullLeft = Path.GetFullPath(left);
        var fullRight = Path.GetFullPath(right);
        if (string.Equals(fullLeft, fullRight, cmp)) return true;
        try
        {
            if (File.Exists(fullLeft) && File.Exists(fullRight))
                return string.Equals(AgentsFile.CanonicalPath(fullLeft), AgentsFile.CanonicalPath(fullRight), cmp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CallFailed) { }
        return false;
    }

    private static bool TryParseNodeMajor(string versionOutput, out int major)
    {
        major = 0;
        var span = versionOutput.AsSpan().Trim();
        if (span.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            span = span[1..];
        var dot = span.IndexOf('.');
        var majorSpan = dot > 0 ? span[..dot] : span;
        return int.TryParse(majorSpan, out major);
    }

    private static bool LooksRegionBlocked(string message) =>
        message.Contains("region", StringComparison.OrdinalIgnoreCase)
        || message.Contains("country", StringComparison.OrdinalIgnoreCase)
        || message.Contains("451", StringComparison.Ordinal)
        || message.Contains("403 Forbidden", StringComparison.OrdinalIgnoreCase);

    private static bool Executable(string path) => File.Exists(path) && (OperatingSystem.IsWindows() ||
        (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0);
}
