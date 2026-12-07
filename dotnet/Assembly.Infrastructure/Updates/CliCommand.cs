using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Acp.Messages;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Common.Processes;

namespace Assembly.Infrastructure.Updates;

internal sealed record CliInstalled(string Version, string Manager, string Source, IReadOnlyList<CliFile> Files);
internal sealed record CliFile(string Path, string Resolved, string Hash);
internal sealed record CliUpdateOutcome(string PreviousVersion, string InstalledVersion, bool Updated, string Message);

/// <summary>Fixed CLI version/npm-root reads and verified CLI updates; never launches an adapter.</summary>
internal sealed class CliCommand(TimeProvider time)
{
    private const int StdoutLimit = 64 * 1024, StderrLimit = 16 * 1024;
    private const int UpdateStdoutLimit = 512 * 1024, UpdateStderrLimit = 256 * 1024;
    internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan AuthCommandTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(10);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static bool Supports(string? family) => BuiltinProviderCatalog.TryGet(family, out _);
    internal static string PackageOf(string family) =>
        BuiltinProviderCatalog.TryGet(family, out var recipe) && recipe.NpmPackage is { } pkg ? pkg : "";

    /// <summary>True when npm is not the primary updater for this family's default flow.</summary>
    internal static bool UpdatesItself(string family) =>
        BuiltinProviderCatalog.TryGet(family, out var recipe) &&
        (string.IsNullOrEmpty(recipe.NpmPackage) || recipe.NativeManagerName == "native");

    internal static string VersionShellPrefix(string family) =>
        BuiltinProviderCatalog.TryGet(family, out var recipe) ? recipe.VersionShellPrefix ?? "" : "";

    internal static string SelfUpdateShellCommand(string family) =>
        BuiltinProviderCatalog.TryGet(family, out var recipe) ? recipe.SelfUpdateShellCommand ?? "\"$cli\" update >&2" : "\"$cli\" update >&2";

    /// <summary>The version in what <c>--version</c> printed, or null when it isn't this CLI's stable answer.</summary>
    internal static string? ReadVersion(string family, string output)
    {
        if (!BuiltinProviderCatalog.TryGet(family, out var recipe)) return null;
        return ReadVersion(recipe, output);
    }

    internal static string? ReadVersion(BuiltinProviderRecipe recipe, string output)
    {
        if (!output.StartsWith(recipe.VersionPrefix, StringComparison.Ordinal) ||
            !output.EndsWith(recipe.VersionSuffix, StringComparison.Ordinal) ||
            output.Length <= recipe.VersionPrefix.Length + recipe.VersionSuffix.Length)
            return null;
        var middle = output[recipe.VersionPrefix.Length..(output.Length - recipe.VersionSuffix.Length)].Trim();
        if (recipe.TrailingParentheticalVersion && middle.IndexOf(" (", StringComparison.Ordinal) is > 0 and var paren)
        {
            if (!middle.EndsWith(')') || middle.IndexOfAny(['\r', '\n']) >= 0) return null;
            middle = middle[..paren].Trim();
        }
        return CliVersion.IsStable(middle) ? middle : null;
    }

    public async Task<CliInstalled> ProbeAsync(IAgentLauncher launcher, AgentDescriptor descriptor, IReadOnlyDictionary<string, string> environment, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(ProbeTimeout, time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            if (descriptor.VendorFamily is null || !BuiltinProviderCatalog.TryGet(descriptor.VendorFamily, out var recipe))
                throw Failure("unsupported_provider");
            var executable = Resolve(descriptor.Cli ?? recipe.CliBinaryName, recipe.CliBinaryName, environment) ?? throw Failure("cli_missing");
            var executableFile = await CaptureFile(executable, stop.Token);
            RequireSelectedConfiguration(launcher, descriptor, environment);
            var probeEnv = WithProbeVars(recipe, environment);
            var output = (await ReadAsync(executable, ["--version"], probeEnv, stop.Token)).TrimEnd('\r', '\n');
            var version = ReadVersion(recipe, output) ?? throw Failure("unrecognized_version");
            var files = new List<CliFile> { executableFile };

            // 1. Homebrew detection (Mac/Linuxbrew Cellar/Caskroom/prefix) takes precedence over npm guessing.
            if (recipe.SupportsHomebrew && IsHomebrewBinary(executableFile, environment))
            {
                var installedBrew = new CliInstalled(version, "homebrew", "homebrew", files);
                await RequireUnchangedAsync(installedBrew, stop.Token);
                return installedBrew;
            }

            // 2. Native/Standalone installer detection via immutable install path markers.
            if (IsStandaloneBinary(recipe, executableFile))
            {
                var installedNative = new CliInstalled(version, recipe.NativeManagerName, recipe.NativeManagerName, files);
                await RequireUnchangedAsync(installedNative, stop.Token);
                return installedNative;
            }

            // 2b. pnpm global installation verification (macOS ~/Library/pnpm, Linux ~/.local/share/pnpm, or PNPM_HOME).
            if (!string.IsNullOrEmpty(recipe.NpmPackage) && IsPnpmBinary(executableFile, environment))
            {
                var pnpm = Resolve("pnpm", "pnpm", environment);
                if (pnpm is not null)
                {
                    var pnpmFile = await CaptureFile(pnpm, stop.Token);
                    files.Add(pnpmFile);
                    var installedPnpm = new CliInstalled(version, "pnpm", "pnpm", files);
                    await RequireUnchangedAsync(installedPnpm, stop.Token);
                    return installedPnpm;
                }
            }

            // 3. npm global installation verification.
            if (string.IsNullOrEmpty(recipe.NpmPackage)) return new(version, "unknown", "unknown", files);
            var npm = Resolve("npm", "npm", environment);
            if (npm is null) return new(version, "unknown", "unknown", files);
            var npmFile = await CaptureFile(npm, stop.Token);
            RequireSelectedConfiguration(launcher, descriptor, environment);
            var root = (await ReadAsync(npm, ["root", "-g"], environment, stop.Token)).TrimEnd('\r', '\n');
            if (!Path.IsPathFullyQualified(root) || root.Contains('\n') || root.Contains('\r')) return new(version, "unknown", "unknown", files);
            var package = Path.Combine(root, recipe.NpmPackage);
            var metadata = Path.Combine(package, "package.json");
            if (!File.Exists(metadata) || new FileInfo(metadata).Length > StdoutLimit) return new(version, "unknown", "unknown", files);
            var metadataFile = await CaptureFile(metadata, stop.Token);
            await using var metadataStream = File.OpenRead(metadata);
            var bytes = new byte[StdoutLimit + 1];
            var count = await metadataStream.ReadAtLeastAsync(bytes, bytes.Length, false, stop.Token);
            Array.Resize(ref bytes, count);
            if (bytes.Length > StdoutLimit || Convert.ToHexStringLower(SHA256.HashData(bytes)) != metadataFile.Hash) throw Failure("installation_changed");
            using var json = JsonDocument.Parse(bytes);
            var fields = json.RootElement;
            if (fields.ValueKind != JsonValueKind.Object || fields.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1) ||
                !fields.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String || name.GetString() != recipe.NpmPackage ||
                !fields.TryGetProperty("version", out var actual) || actual.ValueKind != JsonValueKind.String || actual.GetString() != version ||
                !fields.TryGetProperty("bin", out var bin) || bin.ValueKind != JsonValueKind.Object ||
                bin.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1) ||
                !bin.TryGetProperty(recipe.CliBinaryName, out var entry) || entry.ValueKind != JsonValueKind.String || entry.GetString() is not { } relative ||
                Path.IsPathRooted(relative) || relative.Split('/', '\\').Any(p => p is "" or "." or ".."))
                return new(version, "unknown", "unknown", files);
            var linked = await CaptureFile(Path.Combine(package, relative), stop.Token);
            if (linked.Resolved != executableFile.Resolved) return new(version, "unknown", "unknown", files);
            files.AddRange([npmFile, metadataFile, linked]);
            var installed = new CliInstalled(version, "npm", "npm", files);
            await RequireUnchangedAsync(installed, stop.Token);
            return installed;
        }
        catch (OperationCanceledException) { ct.ThrowIfCancellationRequested(); throw Failure("timeout"); }
        catch (CallFailed) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or DecoderFallbackException or Win32Exception or ArgumentException)
        { throw Failure("probe_failed"); }
    }

    public async Task<CliUpdateOutcome> UpdateAsync(IAgentLauncher launcher, AgentDescriptor descriptor,
        IReadOnlyDictionary<string, string> environment, string? targetVersion, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(InstallTimeout, time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            if (descriptor.VendorFamily is null || !BuiltinProviderCatalog.TryGet(descriptor.VendorFamily, out var recipe))
                throw UpdateFailure("unsupported_provider");
            var before = await ProbeAsync(launcher, descriptor, environment, stop.Token);
            RequireSelectedConfiguration(launcher, descriptor, environment);
            await RequireUnchangedAsync(before, stop.Token);
            var updatesBySelf = before.Manager is "standalone" or "native" || UpdatesItself(recipe.Id);
            if (before.Manager == "homebrew")
            {
                if (!recipe.SupportsHomebrew || string.IsNullOrEmpty(recipe.HomebrewCask))
                    throw UpdateFailure("external_managed", "Managed via Homebrew; run brew upgrade manually.");
                var brew = Resolve("brew", "brew", environment)
                    ?? throw UpdateFailure("external_managed", $"Managed via Homebrew; run 'brew upgrade --cask {recipe.HomebrewCask}' to update.");
                await ReadAsync(brew, ["upgrade", "--cask", recipe.HomebrewCask], environment, stop.Token, UpdateStdoutLimit, UpdateStderrLimit, "Homebrew CLI update failed.");
            }
            else if (before.Manager == "pnpm" && recipe.NpmPackage is not null)
            {
                if (targetVersion is null || !CliVersion.IsStable(targetVersion))
                    throw UpdateFailure("release_unverified", "Verified release version is unavailable.");
                if (CliVersion.Compare(before.Version, targetVersion) != "update_available")
                    return new(before.Version, before.Version, false, $"Already up to date ({before.Version}).");
                var pnpm = Resolve("pnpm", "pnpm", environment)
                    ?? throw UpdateFailure("pnpm_missing", "pnpm is required to update this CLI.");
                await ReadAsync(pnpm, ["add", "--global", $"{recipe.NpmPackage}@{targetVersion}"],
                    environment, stop.Token, UpdateStdoutLimit, UpdateStderrLimit, "CLI update failed.");
            }
            else if (before.Manager == "npm" && recipe.NpmPackage is not null)
            {
                if (targetVersion is null || !CliVersion.IsStable(targetVersion))
                    throw UpdateFailure("release_unverified", "Verified release version is unavailable.");
                if (CliVersion.Compare(before.Version, targetVersion) != "update_available")
                    return new(before.Version, before.Version, false, $"Already up to date ({before.Version}).");
                var npm = Resolve("npm", "npm", environment)
                    ?? throw UpdateFailure("npm_missing", "npm is required to update this CLI.");
                await ReadAsync(npm, ["install", "--global", "--no-audit", "--no-fund", $"{recipe.NpmPackage}@{targetVersion}"],
                    environment, stop.Token, UpdateStdoutLimit, UpdateStderrLimit, "CLI update failed.");
            }
            else if (updatesBySelf)
            {
                if (targetVersion is not null && CliVersion.IsStable(targetVersion) &&
                    CliVersion.Compare(before.Version, targetVersion) != "update_available")
                    return new(before.Version, before.Version, false, $"Already up to date ({before.Version}).");
                var executable = Resolve(descriptor.Cli ?? recipe.CliBinaryName, recipe.CliBinaryName, environment)
                    ?? throw UpdateFailure("cli_missing", "CLI executable is missing.");
                var updateArgs = recipe.UpdateArgs ?? ["update"];
                var updateEnv = MergeEnvironment(environment, recipe.UpdateEnv);
                try
                {
                    await ReadAsync(executable, updateArgs, updateEnv, stop.Token, UpdateStdoutLimit, UpdateStderrLimit, "CLI update failed.");
                }
                catch (CallFailed error) when (error.Reason == "nonzero_exit" && recipe.FallbackUpdateEnv is not null)
                {
                    await ReadAsync(executable, recipe.FallbackUpdateArgs ?? [], MergeEnvironment(environment, recipe.FallbackUpdateEnv),
                        stop.Token, UpdateStdoutLimit, UpdateStderrLimit, "CLI update failed.");
                }
            }
            else
            {
                throw UpdateFailure("unsupported_installation", "This CLI was not installed with npm; update it the way it was installed.");
            }

            RequireSelectedConfiguration(launcher, descriptor, environment);
            var after = await ProbeAsync(launcher, descriptor, environment, stop.Token);
            if (before.Manager is "npm" or "pnpm" && targetVersion is not null && CliVersion.Compare(after.Version, targetVersion) == "update_available")
                throw UpdateFailure("version_readback_mismatch", $"CLI still reports {after.Version} after updating to {targetVersion}.");
            var updated = !string.Equals(before.Version, after.Version, StringComparison.Ordinal);
            var message = updated ? $"Updated from {before.Version} to {after.Version}." : $"Already up to date ({after.Version}).";
            return new(before.Version, after.Version, updated, message);
        }
        catch (OperationCanceledException) { ct.ThrowIfCancellationRequested(); throw UpdateFailure("timeout", "CLI update timed out."); }
        catch (CallFailed) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or DecoderFallbackException or Win32Exception or ArgumentException)
        { throw UpdateFailure("update_failed"); }
    }

    internal static string? Resolve(string configured, string bare, IReadOnlyDictionary<string, string> environment)
    {
        if (Path.IsPathFullyQualified(configured)) return Executable(configured) ? configured : null;
        if (configured != bare) return null;
        foreach (var folder in environment.GetValueOrDefault("PATH", "").Split(Path.PathSeparator))
            if (Path.IsPathFullyQualified(folder) && Executable(Path.Combine(folder, bare))) return Path.Combine(folder, bare);
        return null;
    }

    internal static string? DetectManager(BuiltinProviderRecipe recipe, string executablePath, IReadOnlyDictionary<string, string> environment)
    {
        try
        {
            var resolved = RealPath(executablePath);
            var file = new CliFile(executablePath, resolved, "");
            if (recipe.SupportsHomebrew && IsHomebrewBinary(file, environment)) return "homebrew";
            if (IsStandaloneBinary(recipe, file)) return recipe.NativeManagerName;
            if (!string.IsNullOrEmpty(recipe.NpmPackage))
            {
                if (IsPnpmBinary(file, environment)) return "pnpm";
                if (IsVoltaBinary(file, environment)) return "volta";
                if (IsNvmBinary(file, environment)) return "nvm";
                var normPath = executablePath.Replace('\\', '/');
                var normResolved = resolved.Replace('\\', '/');
                if (!normPath.Contains("/node_modules/.bin/", StringComparison.Ordinal) &&
                    !normResolved.Contains("/node_modules/.bin/", StringComparison.Ordinal) &&
                    Resolve("npm", "npm", environment) is not null &&
                    normResolved.Contains("/node_modules/" + recipe.NpmPackage + "/", StringComparison.Ordinal))
                    return "npm";
            }
            return "unknown";
        }
        catch (CallFailed) { return "unknown"; }
        catch (IOException) { return "unknown"; }
        catch (UnauthorizedAccessException) { return "unknown"; }
    }

    private static IReadOnlyDictionary<string, string> WithProbeVars(BuiltinProviderRecipe recipe, IReadOnlyDictionary<string, string> environment)
    {
        var hasDisableVar = !string.IsNullOrEmpty(recipe.ProbeDisableEnvVar) && !environment.ContainsKey(recipe.ProbeDisableEnvVar);
        var hasProbeEnv = recipe.ProbeEnv is { Count: > 0 };
        if (!hasDisableVar && !hasProbeEnv)
            return environment;
        var copy = new Dictionary<string, string>(environment, ConfigTargetIdentity.EnvironmentComparer);
        if (hasDisableVar)
            copy[recipe.ProbeDisableEnvVar!] = "true";
        if (hasProbeEnv)
        {
            foreach (var (key, value) in recipe.ProbeEnv!)
                copy[key] = value;
        }
        return copy;
    }

    private static bool IsHomebrewBinary(CliFile file, IReadOnlyDictionary<string, string> environment)
    {
        var path = file.Path.Replace('\\', '/');
        var resolved = file.Resolved.Replace('\\', '/');
        if (resolved.Contains("/Cellar/", StringComparison.Ordinal) || resolved.Contains("/Caskroom/", StringComparison.Ordinal))
            return true;
        // Global npm packages under Homebrew Node resolve into <prefix>/lib/node_modules/<pkg>, not /Cellar/ or /Caskroom/.
        if (resolved.Contains("/node_modules/", StringComparison.Ordinal))
            return false;
        if (resolved.StartsWith("/opt/homebrew/", StringComparison.Ordinal) ||
            resolved.StartsWith("/home/linuxbrew/", StringComparison.Ordinal) ||
            path.StartsWith("/opt/homebrew/", StringComparison.Ordinal) ||
            path.StartsWith("/home/linuxbrew/", StringComparison.Ordinal))
            return true;
        return MatchesEnvPrefix(path, resolved, environment, "HOMEBREW_PREFIX");
    }

    private static bool IsStandaloneBinary(BuiltinProviderRecipe recipe, CliFile file)
    {
        var path = file.Path.Replace('\\', '/');
        var resolved = file.Resolved.Replace('\\', '/');
        return recipe.StandalonePathMarkers.Any(marker => MatchesPathMarker(path, marker) || MatchesPathMarker(resolved, marker));
    }

    private static bool IsPnpmBinary(CliFile file, IReadOnlyDictionary<string, string> environment) =>
        MatchesManagerPath(file, environment, "PNPM_HOME", ["/Library/pnpm/", "/.local/share/pnpm/", "/pnpm/global/", "/pnpm/store/", "/.pnpm/"]);

    private static bool IsVoltaBinary(CliFile file, IReadOnlyDictionary<string, string> environment) =>
        MatchesManagerPath(file, environment, "VOLTA_HOME", ["/.volta/"]);

    private static bool IsNvmBinary(CliFile file, IReadOnlyDictionary<string, string> environment) =>
        MatchesManagerPath(file, environment, "NVM_DIR", ["/.nvm/"]);

    private static bool MatchesManagerPath(CliFile file, IReadOnlyDictionary<string, string> environment, string envVar, string[] markers)
    {
        var path = file.Path.Replace('\\', '/');
        var resolved = file.Resolved.Replace('\\', '/');
        if (MatchesEnvPrefix(path, resolved, environment, envVar)) return true;
        return markers.Any(m => path.Contains(m, StringComparison.Ordinal) || resolved.Contains(m, StringComparison.Ordinal));
    }

    private static bool MatchesEnvPrefix(string path, string resolved, IReadOnlyDictionary<string, string> environment, string envVar)
    {
        if (!environment.TryGetValue(envVar, out var value) || string.IsNullOrWhiteSpace(value)) return false;
        var normPrefix = value.Replace('\\', '/').TrimEnd('/') + "/";
        return path.StartsWith(normPrefix, StringComparison.Ordinal) || resolved.StartsWith(normPrefix, StringComparison.Ordinal);
    }

    private static bool MatchesPathMarker(string normalizedPath, string marker) =>
        marker.EndsWith('/')
            ? normalizedPath.Contains(marker, StringComparison.Ordinal)
            : normalizedPath.EndsWith(marker, StringComparison.Ordinal)
              || normalizedPath.Contains(marker + "/", StringComparison.Ordinal);

    // This local check retains the original explicit map; auth callers may intentionally carry a flattened map.
    internal static void RequireSelectedConfiguration(IAgentLauncher launcher, AgentDescriptor captured,
        IReadOnlyDictionary<string, string> environment)
    {
        var current = ConfigTargetIdentity.RequireSameConfiguration(launcher, captured, environment);
        var expected = new Dictionary<string, string>(captured.Env ?? new Dictionary<string, string>(), ConfigTargetIdentity.EnvironmentComparer);
        var actual = new Dictionary<string, string>(current.Env ?? new Dictionary<string, string>(), ConfigTargetIdentity.EnvironmentComparer);
        if (current.Invalid() is not null || actual.Count != expected.Count ||
            actual.Any(pair => !expected.TryGetValue(pair.Key, out var value) || value != pair.Value))
            throw Failure("selection_changed");
    }

    public static async Task RequireUnchangedAsync(CliInstalled installed, CancellationToken ct)
    {
        foreach (var file in installed.Files)
            if (await CaptureFile(file.Path, ct) != file) throw Failure("installation_changed");
    }

    private static bool Executable(string path) => File.Exists(path) && (OperatingSystem.IsWindows() ||
        (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0);

    internal static string RealPath(string path)
    {
        path = Path.GetFullPath(path);
        var current = Path.GetPathRoot(path)!;
        foreach (var part in path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileSystemInfo item = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (item.LinkTarget is not null) current = item.ResolveLinkTarget(true)?.FullName ?? throw Failure("installation_changed");
        }
        return current;
    }

    private static async Task<CliFile> CaptureFile(string path, CancellationToken ct)
    {
        var resolved = RealPath(path);
        await using var input = new FileStream(resolved, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, FileOptions.Asynchronous);
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, ct));
        if (RealPath(path) != resolved) throw Failure("installation_changed");
        return new(path, resolved, hash);
    }

    internal static async Task<AuthStatus?> CheckAuthStatusAsync(AgentDescriptor descriptor,
        IReadOnlyDictionary<string, string> environment, TimeProvider time, CancellationToken ct)
    {
        var recipe = BuiltinProviderCatalog.FindRecipe(descriptor);
        if (recipe is null || recipe.CliAuthStatusArgs is not { Count: > 0 } args || recipe.AuthStatusMode == CliAuthStatusMode.None)
            return null;
        var executable = Resolve(descriptor.Cli ?? recipe.CliBinaryName, recipe.CliBinaryName, environment);
        if (executable is null) return null;
        using var deadline = new CancellationTokenSource(AuthCommandTimeout, time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            var captured = await RunCaptureAsync(executable, args, WithAuthEnv(recipe, environment), stop.Token);
            if (captured is null || captured.Overflow) return null;
            return ClassifyAuthStatus(recipe.AuthStatusMode, captured.ExitCode, captured.Stdout, captured.Stderr);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException or Win32Exception or ArgumentException)
        {
            return null;
        }
    }

    internal static async Task<bool> LogoutAsync(AgentDescriptor descriptor,
        IReadOnlyDictionary<string, string> environment, TimeProvider time, CancellationToken ct)
    {
        var recipe = BuiltinProviderCatalog.FindRecipe(descriptor);
        if (recipe is null || recipe.CliLogoutArgs is not { Count: > 0 } args) return false;
        var executable = Resolve(descriptor.Cli ?? recipe.CliBinaryName, recipe.CliBinaryName, environment);
        if (executable is null) return false;
        using var deadline = new CancellationTokenSource(ProbeTimeout, time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            var captured = await RunCaptureAsync(executable, args, WithAuthEnv(recipe, environment), stop.Token);
            return captured is { Overflow: false, ExitCode: 0 };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException or Win32Exception or ArgumentException)
        {
            return false;
        }
    }

    internal static AuthStatus? ClassifyAuthStatus(CliAuthStatusMode mode, int exitCode, string stdout, string stderr)
    {
        var combined = string.Concat(stdout, "\n", stderr);
        if (mode == CliAuthStatusMode.JsonLoggedIn)
        {
            var rawJson = !string.IsNullOrWhiteSpace(stdout) ? stdout : stderr;
            try
            {
                using var doc = JsonDocument.Parse(rawJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("loggedIn", out var loggedIn) &&
                    loggedIn.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    return loggedIn.GetBoolean() ? new AuthStatus("account", null) : new AuthStatus("none", null);
                }
            }
            catch (JsonException) { }
            if (ContainsSignedOutText(combined)) return new AuthStatus("none", null);
            return exitCode == 0 && !string.IsNullOrWhiteSpace(combined) ? new AuthStatus("account", null) : null;
        }
        if (mode == CliAuthStatusMode.ExitAndText)
        {
            if (ContainsSignedOutText(combined)) return new AuthStatus("none", null);
            if (exitCode == 0 && combined.Contains("logged in", StringComparison.OrdinalIgnoreCase))
                return new AuthStatus("account", null);
            if (exitCode != 0 && !LooksLikeCliUsageError(combined))
                return new AuthStatus("none", null);
        }
        return null;
    }

    private static bool ContainsSignedOutText(string text) =>
        text.Contains("not logged in", StringComparison.OrdinalIgnoreCase)
        || text.Contains("logged out", StringComparison.OrdinalIgnoreCase)
        || text.Contains("not authenticated", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeCliUsageError(string text) =>
        text.Contains("unknown command", StringComparison.OrdinalIgnoreCase)
        || text.Contains("unknown option", StringComparison.OrdinalIgnoreCase)
        || text.Contains("unrecognized", StringComparison.OrdinalIgnoreCase)
        || text.Contains("usage:", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyDictionary<string, string> WithAuthEnv(BuiltinProviderRecipe recipe, IReadOnlyDictionary<string, string> environment)
    {
        var copy = new Dictionary<string, string>(WithProbeVars(recipe, environment), ConfigTargetIdentity.EnvironmentComparer);
        if (recipe.AuthEnvKeysToStrip is { Count: > 0 } strip)
            foreach (var key in strip) copy.Remove(key);
        return copy;
    }

    internal static async Task<string> ReadAsync(string executable, IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string> environment, CancellationToken ct,
        int stdoutLimit = StdoutLimit, int stderrLimit = StderrLimit, string failureMessage = "CLI check unavailable.")
    {
        var captured = await RunCaptureAsync(executable, args, environment, ct, stdoutLimit, stderrLimit)
            ?? throw new CallFailed(failureMessage, "start_failed");
        if (captured.Overflow) throw new CallFailed(failureMessage, "output_too_large");
        if (captured.ExitCode != 0)
        {
            if (captured.Stderr.Contains("EACCES", StringComparison.OrdinalIgnoreCase) ||
                captured.Stderr.Contains("permission denied", StringComparison.OrdinalIgnoreCase))
                throw new CallFailed(failureMessage, "permission_denied");
            throw new CallFailed(failureMessage, "nonzero_exit");
        }
        return captured.Stdout;
    }

    private sealed record CapturedOutput(int ExitCode, string Stdout, string Stderr, bool Overflow);

    private static async Task<CapturedOutput?> RunCaptureAsync(string executable, IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string> environment, CancellationToken ct,
        int stdoutLimit = StdoutLimit, int stderrLimit = StderrLimit)
    {
        ct.ThrowIfCancellationRequested();
        var command = ProcessGroup.Leading(new(executable, args, Path.GetDirectoryName(executable)!, environment, ReplaceEnvironment: true));
        var info = new ProcessStartInfo(command.FileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = command.WorkingDirectory
        };
        foreach (var arg in command.Arguments) info.ArgumentList.Add(arg);
        info.Environment.Clear(); foreach (var (key, value) in environment) info.Environment[key] = value;
        using var process = Process.Start(info);
        if (process is null) return null;
        process.StandardInput.Close();
        using var overflow = new CancellationTokenSource();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, overflow.Token);
        var stdout = Drain(process.StandardOutput.BaseStream, stdoutLimit, overflow);
        var stderr = Drain(process.StandardError.BaseStream, stderrLimit, overflow);
        try { await process.WaitForExitAsync(stop.Token); }
        catch (OperationCanceledException) when (overflow.IsCancellationRequested && !ct.IsCancellationRequested) { }
        finally
        {
            ProcessGroup.Kill(process.Id);
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(stdout, stderr);
        }
        if (overflow.IsCancellationRequested) return new(-1, "", "", true);
        ct.ThrowIfCancellationRequested();
        return new(process.ExitCode, Utf8.GetString(await stdout), Utf8.GetString(await stderr), false);
    }

    private static async Task<byte[]> Drain(Stream stream, int limit, CancellationTokenSource overflow)
    {
        using var output = new MemoryStream(); var buffer = new byte[8192];
        while (await stream.ReadAsync(buffer) is var count && count != 0)
        {
            if (output.Length + count > limit) { overflow.Cancel(); return []; }
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    private static IReadOnlyDictionary<string, string> MergeEnvironment(
        IReadOnlyDictionary<string, string> environment,
        IReadOnlyDictionary<string, string>? overrides)
    {
        if (overrides is null || overrides.Count == 0) return environment;
        var merged = new Dictionary<string, string>(environment, ConfigTargetIdentity.EnvironmentComparer);
        foreach (var (key, value) in overrides) merged[key] = value;
        return merged;
    }

    private static CallFailed Failure(string reason) => new("CLI check unavailable.", reason);
    private static CallFailed UpdateFailure(string reason, string message = "CLI update unavailable.") => new(message, reason);
}
