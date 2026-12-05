using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Common.Processes;
using Assembly.Infrastructure.Remote.Install;

namespace Assembly.Infrastructure.Updates.Providers;

internal sealed record ProviderProgressSample(
    string State,
    string Phase,
    int StepIndex,
    int StepCount,
    string StepText,
    int? Percent,
    long? BytesDownloaded = null,
    long? BytesTotal = null,
    bool Cancellable = true);

/// <summary>
/// Executes single-machine provider installation/repair/update operations locally or on a remote host:
/// preflight checks, user-space managed Node LTS download (only when an external Node adapter needs it),
/// upstream CLI installer or package manager upgrade, ACP adapter bundle installation via <c>agents-file.sh</c> or
/// direct <see cref="AgentsFile.UpsertBuiltin"/>, and ProcessGroup cancellation teardown.
/// </summary>
internal sealed class ProviderInstallerExecutor(
    LoginEnvironmentSnapshot loginEnv,
    AgentsFile agentsFile,
    IAgentLauncher launcher,
    string home,
    string owningHome,
    HttpClient http,
    TimeProvider time,
    Func<IReadOnlyList<string>> pinnedBundles,
    Func<string> wantProvisionedCsv,
    RemoteReleaseFeed? releaseFeed = null,
    string? agentsScriptPath = null,
    string? nodeDistBaseUrl = null,
    string? localAssetsDir = null,
    ProviderPolicyStore? policyStore = null)
{
    private const string ManagedNodeVersion = "v22.14.0";
    private const string DefaultNodeDistBaseUrl = "https://nodejs.org/dist/" + ManagedNodeVersion;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal sealed record Outcome(bool Succeeded, bool CliInstalledByAssembly, string? CliPath, string? CliManager, string? ErrorCode = null, string? ErrorDetail = null, string? RecoveryAction = null, string? PrereqCommand = null);

    internal async Task<Outcome> InstallAsync(
        BuiltinProviderRecipe recipe,
        string machineKey,
        string component,
        bool forceRepair,
        bool updateOutdated,
        bool resetCustomPath,
        string? adapterTagOverride,
        string? adapterManifestShaOverride,
        string? targetVersionOverride,
        string? wantProvidersOverride,
        Action<ProviderProgressSample> report,
        CancellationToken ct)
    {
        if (resetCustomPath)
        {
            agentsFile.SetBuiltinCli(recipe.Id, recipe.CliBinaryName, ct);
            loginEnv.Invalidate();
        }

        await loginEnv.RefreshAsync(ct);
        var detector = new LocalProviderDetector(loginEnv, agentsFile, launcher, home, owningHome, time, policyStore);

        if (CheckPrerequisites(recipe) is { } prereqFailure)
            return prereqFailure;

        var preCheck = (await detector.DetectAllAsync(machineKey, refreshEnvironment: false, targetProvider: recipe.Id, ct: ct))[0];

        var needNode = recipe.HasExternalAdapter && component != "cli" && preCheck.NodeStatus != "available";
        var needCli = component is "all" or "cli" or "missing" &&
                      (preCheck.CliStatus == "missing" || forceRepair || (updateOutdated && preCheck.CliStatus == "outdated"));
        var needAdapter = component is "all" or "adapter" or "missing" &&
                          (preCheck.AdapterStatus is "missing" || forceRepair || (updateOutdated && preCheck.AdapterStatus == "outdated"));

        var stepCount = 1 + (needNode ? 1 : 0) + (needCli ? 1 : 0) + (needAdapter ? 1 : 0);
        var stepIndex = 1;
        var cliInstalledByAssembly = preCheck.CliInstalledByAssembly ?? false;

        try
        {
            if (needNode)
            {
                report(new("running", "node_runtime", stepIndex, stepCount, $"Installing Assembly Node LTS ({ManagedNodeVersion})…", 15, Cancellable: true));
                await EnsureManagedNodeAsync(done =>
                {
                    var pct = done.total > 0 ? (int)Math.Clamp(15 + (done.downloaded * 20L / done.total), 15, 35) : 25;
                    report(new("running", "node_runtime", stepIndex, stepCount, $"Downloading Node {ManagedNodeVersion}…", pct, done.downloaded, done.total, true));
                }, ct);
                stepIndex++;
            }

            if (needCli)
            {
                if (preCheck.CliStatus == "installed" && preCheck.Manager == "homebrew" && !forceRepair)
                    return new(false, cliInstalledByAssembly, preCheck.CliPath, preCheck.Manager, "external_managed",
                        $"Run 'brew upgrade --cask {recipe.HomebrewCask}' to update {recipe.Name}.", "external_managed");

                if (preCheck.CliStatus == "outdated" && preCheck.Manager is "homebrew" or "npm" or "standalone" or "native" && !forceRepair)
                {
                    report(new("running", "cli", stepIndex, stepCount, $"Updating {recipe.Name} CLI…", 45, Cancellable: true));
                    var desc = CreateTempDescriptor(recipe, preCheck.CliPath);
                    await new CliCommand(time).UpdateAsync(launcher, desc, loginEnv.EnvironmentOverlay(), targetVersionOverride, ct);
                }
                else
                {
                    report(new("running", "cli", stepIndex, stepCount, $"Installing {recipe.Name} CLI…", 45, Cancellable: true));
                    await InstallCliFromScriptAsync(recipe, line =>
                        report(new("running", "cli", stepIndex, stepCount, TrimStep(line, $"Installing {recipe.Name} CLI…"), 55, Cancellable: true)), ct);
                    cliInstalledByAssembly = true;
                }
                await loginEnv.RefreshAsync(ct);
                stepIndex++;
            }

            if (needAdapter)
            {
                report(new("running", "adapter", stepIndex, stepCount, $"Installing {recipe.Name} ACP adapter…", 75, Cancellable: true));
                var updatedEnv = loginEnv.EnvironmentOverlay();
                var freshCli = FindResolvedCli(recipe, updatedEnv) ?? recipe.CliBinaryName;

                if (!recipe.HasExternalAdapter)
                {
                    report(new("verifying", "finalize", stepIndex, stepCount, $"Registering {recipe.Name}…", 90, Cancellable: false));
                    var descriptor = new AgentDescriptor(
                        recipe.Id,
                        recipe.Name,
                        freshCli,
                        recipe.LaunchArgs,
                        BuiltinProviderCatalog.DefaultInstallerEnv(recipe, owningHome, updatedEnv),
                        Cli: freshCli,
                        VendorFamily: recipe.Id);
                    var installerEnvKeys = BuiltinProviderCatalog.DefaultInstallerEnv(recipe, owningHome, updatedEnv).Keys.ToHashSet(StringComparer.Ordinal);
                    agentsFile.UpsertBuiltin(descriptor, installerEnvKeys, preserveExistingCli: false, CancellationToken.None);
                }
                else
                {
                    await RunAgentsScriptAsync(recipe, adapterTagOverride, adapterManifestShaOverride, wantProvidersOverride, ct);
                    report(new("verifying", "finalize", stepIndex, stepCount, $"Finalizing {recipe.Name} configuration…", 92, Cancellable: false));
                    agentsFile.Reload();
                    if (FindResolvedCli(recipe, loginEnv.EnvironmentOverlay()) is { } pathOnDisk)
                        agentsFile.SetBuiltinCli(recipe.Id, pathOnDisk, CancellationToken.None);
                }
                await loginEnv.RefreshAsync(CancellationToken.None);
                stepIndex++;
            }
            else if (FindResolvedCli(recipe, loginEnv.EnvironmentOverlay()) is { } cliPath &&
                     agentsFile.Any(a => a.Id == recipe.Id && !a.IsCustom))
            {
                agentsFile.SetBuiltinCli(recipe.Id, cliPath, ct);
            }

            report(new("verifying", "verify", stepCount, stepCount, $"Verifying {recipe.Name}…", 96, Cancellable: false));
            var post = (await detector.DetectAllAsync(machineKey, refreshEnvironment: false, targetProvider: recipe.Id, ct: ct))[0];
            if (component != "adapter" && post.CliStatus == "missing")
                return new(false, cliInstalledByAssembly, post.CliPath, post.Manager, "verify_failed",
                    $"{recipe.Name} CLI was not found on PATH after installation.", "retry");
            if (component != "cli" && post.AdapterStatus == "missing")
                return new(false, cliInstalledByAssembly, post.CliPath, post.Manager, "verify_failed",
                    $"{recipe.Name} ACP configuration was not registered after installation.", "retry");

            return new(true, cliInstalledByAssembly, post.CliPath, post.Manager);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new(false, cliInstalledByAssembly, preCheck.CliPath, preCheck.Manager, "cancelled", "Cancelled");
        }
        catch (CallFailed error)
        {
            return new(false, cliInstalledByAssembly, preCheck.CliPath, preCheck.Manager,
                error.Reason ?? "install_failed", error.Message, RecoveryFor(error.Reason));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException)
        {
            var code = ex is UnauthorizedAccessException ? "permission_denied" : ex is HttpRequestException ? "network" : "install_failed";
            return new(false, cliInstalledByAssembly, preCheck.CliPath, preCheck.Manager, code, ex.Message, RecoveryFor(code));
        }
    }

    internal async Task EnsureManagedNodeAsync(Action<(long downloaded, long total)> onBytes, CancellationToken ct)
    {
        var baseUrl = (nodeDistBaseUrl ?? DefaultNodeDistBaseUrl).TrimEnd('/');
        var platformTag = (OperatingSystem.IsMacOS() ? "darwin" : "linux") + "-" +
                          (RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64");
        var archiveName = $"node-{ManagedNodeVersion}-{platformTag}.tar.gz";
        var shasums = await http.GetStringAsync($"{baseUrl}/SHASUMS256.txt", ct);
        var expectedSha = ParseShaSum(shasums, archiveName)
            ?? throw new CallFailed($"Managed Node checksum missing for {archiveName}.", "checksum_mismatch");

        var runtimeRoot = Path.Combine(home, "runtimes", "node");
        Directory.CreateDirectory(runtimeRoot);
        var stageDir = Path.Combine(runtimeRoot, $".stage-{Guid.NewGuid():N}");
        var archiveFile = Path.Combine(stageDir, archiveName);
        var extractDir = Path.Combine(stageDir, "extract");
        var finalDir = Path.Combine(runtimeRoot, ManagedNodeVersion);
        var currentLink = Path.Combine(runtimeRoot, "current");

        try
        {
            Directory.CreateDirectory(extractDir);
            using var response = await http.GetAsync($"{baseUrl}/{archiveName}", HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? 28_000_000L;
            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = File.Create(archiveFile))
            {
                var buffer = new byte[64 * 1024];
                long downloaded = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    downloaded += read;
                    onBytes((downloaded, total));
                }
            }

            await using (var verifyStream = File.OpenRead(archiveFile))
            {
                var actualSha = Convert.ToHexStringLower(await SHA256.HashDataAsync(verifyStream, ct));
                if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                    throw new CallFailed("Downloaded Node runtime checksum mismatch.", "checksum_mismatch");
            }

            var env = loginEnv.EnvironmentOverlay();
            var tar = CliCommand.Resolve("tar", "tar", env) ?? "/usr/bin/tar";
            await RunGroupCommandAsync(tar, ["-xzf", archiveFile, "-C", extractDir, "--strip-components=1"], stageDir, env, null, CliCommand.InstallTimeout, ct);

            if (Directory.Exists(finalDir)) Directory.Delete(finalDir, recursive: true);
            Directory.Move(extractDir, finalDir);
            if (Directory.Exists(currentLink) || File.Exists(currentLink))
                Directory.Delete(currentLink);
            Directory.CreateSymbolicLink(currentLink, ManagedNodeVersion);

            var installedBin = Path.Combine(finalDir, "bin", "node");
            if (!File.Exists(installedBin))
                throw new CallFailed("Managed Node binary was missing after extraction.", "install_failed");

            await loginEnv.RefreshAsync(ct);
        }
        finally
        {
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async Task InstallCliFromScriptAsync(BuiltinProviderRecipe recipe, Action<string> onLine, CancellationToken ct)
    {
        var env = new Dictionary<string, string>(loginEnv.EnvironmentOverlay(), ConfigTargetIdentity.EnvironmentComparer)
        {
            ["HOME"] = owningHome
        };
        var localBin = Path.Combine(owningHome, ".local", "bin");
        Directory.CreateDirectory(localBin);

        var shellPath = CliCommand.Resolve(recipe.InstallShell, recipe.InstallShell, env)
            ?? $"/bin/{recipe.InstallShell}";
        var cmd = $"set -eu; curl -fsSL --connect-timeout 15 --max-time 300 {Quote(recipe.InstallScriptUrl)} | {Quote(shellPath)}";
        await RunGroupCommandAsync("/bin/sh", ["-c", cmd], owningHome, env, onLine, CliCommand.InstallTimeout, ct);
    }

    internal static string? ResolveAgentsScript(string? explicitOverride = null, string? checkout = null, string? baseDirectory = null, string? currentDirectory = null)
    {
        if (!string.IsNullOrEmpty(explicitOverride))
            return File.Exists(explicitOverride) ? explicitOverride : null;

        var baseDir = baseDirectory ?? AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(baseDir, "agents-file.sh"),
            Path.Combine(baseDir, "dotnet", "scripts", "agents-file.sh")
        };
        if ((checkout ?? UpdateSources.Checkout) is { Length: > 0 } root)
            candidates.Add(Path.Combine(root, "dotnet", "scripts", "agents-file.sh"));

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        foreach (var start in new[] { baseDir, currentDirectory ?? Directory.GetCurrentDirectory() })
        {
            var dir = string.IsNullOrEmpty(start) ? null : new DirectoryInfo(start);
            while (dir is not null)
            {
                var probe = Path.Combine(dir.FullName, "dotnet", "scripts", "agents-file.sh");
                if (File.Exists(probe))
                    return probe;
                dir = dir.Parent;
            }
        }

        return null;
    }

    private async Task RunAgentsScriptAsync(BuiltinProviderRecipe recipe, string? tagOverride, string? shaOverride, string? wantProvidersOverride, CancellationToken ct)
    {
        var script = ResolveAgentsScript(agentsScriptPath)
            ?? throw new CallFailed($"Missing agents-file.sh at {agentsScriptPath ?? Path.Combine(AppContext.BaseDirectory, "agents-file.sh")}.", "prereq_missing");

        var csvSource = wantProvidersOverride ?? wantProvisionedCsv();
        var existingBuiltins = agentsFile
            .Where(a => !a.IsCustom && BuiltinProviderCatalog.Contains(a.Id))
            .Select(a => a.Id);
        var existingWant = csvSource
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Concat(string.IsNullOrWhiteSpace(csvSource) ? existingBuiltins : [])
            .Concat([recipe.Id])
            .Distinct(StringComparer.Ordinal);
        var env = new Dictionary<string, string>(loginEnv.EnvironmentOverlay(), ConfigTargetIdentity.EnvironmentComparer)
        {
            ["HOME"] = owningHome,
            ["ASSEMBLY_WANT_PROVIDERS"] = string.Join(',', existingWant),
            ["ASSEMBLY_RUNTIME_ROOT"] = home
        };

        var pins = pinnedBundles();
        if (pins.Count > 0)
            env["ASSEMBLY_PINNED_BUNDLES"] = string.Join(Path.PathSeparator, pins);

        var bash = CliCommand.Resolve("bash", "bash", env) ?? "/bin/bash";
        var adaptersDir = Path.Combine(home, "adapters");
        var platform = (OperatingSystem.IsMacOS() ? "darwin" : "linux") + "-" +
                       (RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64");
        var localAssets = FindLocalAssetsDirectory(localAssetsDir, platform);
        IReadOnlyList<string> args = [script, adaptersDir, agentsFile.Path];

        if (!string.IsNullOrEmpty(tagOverride) && !string.IsNullOrEmpty(shaOverride))
        {
            env["ASSEMBLY_ADAPTER_TAG"] = tagOverride;
            env["ASSEMBLY_ADAPTER_MANIFEST_SHA256"] = shaOverride;
        }
        else if (localAssets is not null)
        {
            args = [script, adaptersDir, agentsFile.Path, localAssets];
        }
        else if (releaseFeed is not null)
        {
            try
            {
                var verified = await releaseFeed.AdaptersForAsync(platform, ct);
                env["ASSEMBLY_ADAPTER_TAG"] = verified.Tag;
                env["ASSEMBLY_ADAPTER_MANIFEST_SHA256"] = verified.ManifestSha256;
            }
            catch (CallFailed error)
            {
                if (TryReadActiveValidatedBundle(adaptersDir, platform, out var cachedTag, out var cachedSha))
                {
                    env["ASSEMBLY_ADAPTER_TAG"] = cachedTag;
                    env["ASSEMBLY_ADAPTER_MANIFEST_SHA256"] = cachedSha;
                }
                else if (error.Reason == "rate_limited")
                {
                    throw new CallFailed(
                        "GitHub release check hit the API rate limit. Wait a few minutes and retry, or set ASSEMBLY_LOCAL_ADAPTERS.",
                        "rate_limited");
                }
                else
                {
                    throw;
                }
            }
        }

        await RunGroupCommandAsync(bash, args, home, env, null, CliCommand.InstallTimeout, ct);
    }

    private static string? FindLocalAssetsDirectory(string? explicitDir, string platform)
    {
        var candidate = explicitDir ?? Environment.GetEnvironmentVariable("ASSEMBLY_LOCAL_ADAPTERS");
        if (string.IsNullOrWhiteSpace(candidate) || !Directory.Exists(candidate))
            return null;
        var manifest = Path.Combine(candidate, $"assembly-adapters-{platform}.json");
        var archive = Path.Combine(candidate, $"assembly-adapters-{platform}.tar.gz");
        return File.Exists(manifest) && File.Exists(archive) ? candidate : null;
    }

    private bool TryReadActiveValidatedBundle(string adaptersDir, string platform, out string tag, out string manifestSha256)
    {
        tag = "";
        manifestSha256 = "";
        var bundlesRoot = Path.GetFullPath(Path.Combine(adaptersDir, "bundles"));
        if (!Directory.Exists(bundlesRoot)) return false;

        var externalRecipes = BuiltinProviderCatalog.Ordered
            .Where(r => r.HasExternalAdapter && r.PackageRelativeEntrypoint is not null)
            .ToArray();
        if (externalRecipes.Length == 0) return false;

        string? commonBundleDir = null;
        var marker = $"{Path.DirectorySeparatorChar}node_modules{Path.DirectorySeparatorChar}";
        foreach (var item in externalRecipes)
        {
            var desc = agentsFile.FirstOrDefault(a => !a.IsCustom && string.Equals(a.Id, item.Id, StringComparison.Ordinal));
            if (desc is null || desc.Args.Count == 0 || !Path.IsPathFullyQualified(desc.Args[0]) || !File.Exists(desc.Args[0]))
                return false;
            var entryPath = Path.GetFullPath(desc.Args[0]);
            var idx = entryPath.IndexOf(marker, StringComparison.Ordinal);
            if (idx <= 0) return false;
            var bundleDir = entryPath[..idx];
            if (!bundleDir.StartsWith(bundlesRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                return false;
            commonBundleDir ??= bundleDir;
            if (!string.Equals(commonBundleDir, bundleDir, StringComparison.Ordinal))
                return false;
        }

        if (commonBundleDir is null) return false;
        var tagPath = Path.Combine(commonBundleDir, "provider-tag");
        var manifestPath = Path.Combine(commonBundleDir, InstalledCalls.Manifest);
        if (!File.Exists(tagPath) || !File.Exists(manifestPath)) return false;

        try
        {
            var rawTag = File.ReadAllText(tagPath).Trim();
            if (string.IsNullOrEmpty(rawTag)) return false;
            var manifestBytes = File.ReadAllBytes(manifestPath);
            using var doc = JsonDocument.Parse(manifestBytes);
            if (!doc.RootElement.TryGetProperty("target", out var t) || t.GetString() != platform)
                return false;
            tag = rawTag;
            manifestSha256 = Convert.ToHexStringLower(SHA256.HashData(manifestBytes));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private Outcome? CheckPrerequisites(BuiltinProviderRecipe recipe)
    {
        var env = loginEnv.EnvironmentOverlay();
        var required = new HashSet<string>(StringComparer.Ordinal) { "curl", "tar", "python3", recipe.InstallShell };
        var missing = required.Where(tool => CliCommand.Resolve(tool, tool, env) is null).Order(StringComparer.Ordinal).ToArray();
        if (missing.Length > 0)
            return new(false, false, null, null, "prereq_missing",
                $"Missing required install tool(s): {string.Join(", ", missing)}.", "install_prereqs", BuildPrereqCommand(missing));

        try
        {
            Directory.CreateDirectory(home);
            var probe = Path.Combine(home, $".write-probe-{Guid.NewGuid():N}");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, false, null, null, "permission_denied",
                $"Assembly home directory {home} is not writable ({ex.Message}).", "check_permissions");
        }
        return null;
    }

    internal static async Task RunGroupCommandAsync(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        IReadOnlyDictionary<string, string> env,
        Action<string>? onLine,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(timeout);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);

        var cmd = ProcessGroup.Leading(new AgentCommand(fileName, args, workingDirectory, env, ReplaceEnvironment: true));
        var start = new ProcessStartInfo(cmd.FileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Directory.Exists(workingDirectory) ? workingDirectory : Directory.GetCurrentDirectory()
        };
        foreach (var arg in cmd.Arguments) start.ArgumentList.Add(arg);
        start.Environment.Clear();
        foreach (var (k, v) in env) start.Environment[k] = v;

        using var process = Process.Start(start) ?? throw new CallFailed($"Failed to start {fileName}.", "start_failed");
        process.StandardInput.Close();

        string? lastErrorLine = null;
        var outTask = DrainAsync(process.StandardOutput, line => { onLine?.Invoke(line); });
        var errTask = DrainAsync(process.StandardError, line => { lastErrorLine = line; onLine?.Invoke(line); });

        try
        {
            await process.WaitForExitAsync(stop.Token);
        }
        catch (OperationCanceledException)
        {
            var pids = ProcessGroup.KillTree(process.Id);
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await ProcessGroup.WaitExitedAsync(pids, TimeSpan.FromSeconds(2));
            await Task.WhenAll(outTask, errTask);
            if (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
                throw new CallFailed("Installation timed out.", "timeout");
            throw;
        }

        await Task.WhenAll(outTask, errTask);
        if (process.ExitCode != 0)
        {
            var msg = string.IsNullOrWhiteSpace(lastErrorLine) ? $"{Path.GetFileName(fileName)} exited with code {process.ExitCode}." : lastErrorLine;
            var code = msg.Contains("EACCES", StringComparison.OrdinalIgnoreCase) || msg.Contains("permission denied", StringComparison.OrdinalIgnoreCase)
                ? "permission_denied"
                : msg.Contains("Could not resolve", StringComparison.OrdinalIgnoreCase) || msg.Contains("Failed to connect", StringComparison.OrdinalIgnoreCase)
                    ? "network"
                    : "install_failed";
            throw new CallFailed(msg, code);
        }
    }

    private static async Task DrainAsync(StreamReader reader, Action<string> onLine)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            if (!string.IsNullOrWhiteSpace(line))
                onLine(line);
        }
    }

    private static AgentDescriptor CreateTempDescriptor(BuiltinProviderRecipe recipe, string? cliPath) =>
        new(recipe.Id, recipe.Name, recipe.CliBinaryName, recipe.LaunchArgs, new Dictionary<string, string>(StringComparer.Ordinal),
            Cli: cliPath ?? recipe.CliBinaryName, VendorFamily: recipe.Id);

    private string? FindResolvedCli(BuiltinProviderRecipe recipe, IReadOnlyDictionary<string, string> env)
    {
        if (CliCommand.Resolve(recipe.CliBinaryName, recipe.CliBinaryName, env) is { } found)
            return found;
        foreach (var bin in recipe.SafeUninstallBinaries)
        {
            var expanded = BuiltinProviderCatalog.ExpandUserPath(bin, owningHome);
            if (Path.GetFileName(expanded) == recipe.CliBinaryName && File.Exists(expanded))
                return expanded;
        }
        return null;
    }

    private static string? ParseShaSum(string content, string fileName)
    {
        foreach (var rawLine in content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = rawLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && string.Equals(parts[1], fileName, StringComparison.Ordinal) && parts[0].Length == 64)
                return parts[0];
        }
        return null;
    }

    private static string BuildPrereqCommand(string[] missing)
    {
        if (OperatingSystem.IsMacOS())
            return $"xcode-select --install || brew install {string.Join(' ', missing)}";
        if (File.Exists("/etc/debian_version"))
            return $"sudo apt-get update && sudo apt-get install -y {string.Join(' ', missing)}";
        if (File.Exists("/etc/fedora-release"))
            return $"sudo dnf install -y {string.Join(' ', missing)}";
        return $"Install the following tools using your package manager: {string.Join(' ', missing)}";
    }

    private static string TrimStep(string line, string fallback) =>
        line.Length > 72 ? line[..69] + "…" : (string.IsNullOrWhiteSpace(line) ? fallback : line);

    private static string RecoveryFor(string? code) => code switch
    {
        "prereq_missing" => "install_prereqs",
        "permission_denied" => "check_permissions",
        "external_managed" => "external_managed",
        "network" or "timeout" => "retry",
        _ => "retry"
    };

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
