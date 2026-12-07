using System.ComponentModel;
using System.Diagnostics;
using Assembly.Application.Common.Agents;

namespace Assembly.Infrastructure.Updates;

/// <summary>
/// Resolves effective PATH for Finder/systemd-launched hosts by merging login shell PATH, well-known user tool dirs
/// (<c>~/.local/bin</c>, Homebrew, npm-global, cargo, nvm/fnm/volta), and managed Node LTS under <c>appHome/runtimes/node</c>.
/// Refreshes whenever <see cref="Invalidate"/> is called (after installs, uninstalls, or AgentsFile reloads).
/// </summary>
internal sealed class LoginEnvironmentSnapshot(string? loginShell, string? homeDirectory = null, string? appHome = null)
{
    private readonly Lock _gate = new();
    private string? _resolvedPath;
    private IReadOnlyDictionary<string, string>? _shellEnv;

    internal string HomeDirectory => string.IsNullOrEmpty(homeDirectory)
        ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        : homeDirectory;

    internal void Invalidate()
    {
        lock (_gate)
        {
            _resolvedPath = null;
            _shellEnv = null;
        }
    }

    private const string EnvStartMarker = "__ASSEMBLY_ENV_START__";
    private const string EnvEndMarker = "__ASSEMBLY_ENV_END__";

    private static readonly string[] PreservedEnvVars =
    [
        "HOME", "USER", "LOGNAME", "TMPDIR",
        "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "XDG_STATE_HOME",
        "PNPM_HOME", "NPM_CONFIG_PREFIX", "NVM_DIR", "VOLTA_HOME", "MISE_DATA_DIR", "HOMEBREW_PREFIX",
        "SHELL", "LANG", "LC_ALL",
        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY",
        "http_proxy", "https_proxy", "all_proxy", "no_proxy",
        "SSL_CERT_FILE", "SSL_CERT_DIR", "CURL_CA_BUNDLE", "NODE_EXTRA_CA_CERTS"
    ];

    internal IReadOnlyDictionary<string, string> EnvironmentOverlay()
    {
        IReadOnlyDictionary<string, string>? shellEnv;
        lock (_gate) shellEnv = _shellEnv;
        var ambientHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var isolatedHome = IsIsolatedHome(HomeDirectory, ambientHome);
        var env = new Dictionary<string, string>(ConfigTargetIdentity.EnvironmentComparer)
        {
            ["PATH"] = ResolvePath()
        };
        foreach (var key in PreservedEnvVars)
        {
            if (Environment.GetEnvironmentVariable(key) is { Length: > 0 } value &&
                (!isolatedHome || !IsInsideDirectory(value, ambientHome)))
                env[key] = value;
            else if (shellEnv is not null && shellEnv.TryGetValue(key, out var shellValue) && !string.IsNullOrEmpty(shellValue))
                env[key] = shellValue;
        }
        if (!env.ContainsKey("HOME") && !string.IsNullOrWhiteSpace(HomeDirectory))
            env["HOME"] = HomeDirectory;
        if (!env.ContainsKey("SHELL") && !string.IsNullOrWhiteSpace(loginShell))
            env["SHELL"] = loginShell;
        return env;
    }

    internal async Task<string> EnsureRefreshedAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            if (_resolvedPath is { } cached) return cached;
        }
        return await RefreshAsync(ct);
    }

    internal async Task<string> RefreshAsync(CancellationToken ct)
    {
        var shellEnv = await ReadLoginEnvAsync(loginShell, HomeDirectory, ct);
        var shellPath = shellEnv?.GetValueOrDefault("PATH");
        var computed = BuildMergedPath(shellPath, HomeDirectory, appHome, Environment.GetEnvironmentVariable("PATH") ?? "", shellEnv);
        lock (_gate)
        {
            _shellEnv = shellEnv;
            _resolvedPath = computed;
        }
        return computed;
    }

    internal string ResolvePath()
    {
        IReadOnlyDictionary<string, string>? shellEnv;
        lock (_gate)
        {
            if (_resolvedPath is { } cached) return cached;
            shellEnv = _shellEnv;
        }
        var computed = BuildMergedPath(null, HomeDirectory, appHome, Environment.GetEnvironmentVariable("PATH") ?? "", shellEnv);
        lock (_gate) _resolvedPath ??= computed;
        return _resolvedPath;
    }

    internal static string? FindManagedNode(string? appHome)
    {
        if (string.IsNullOrEmpty(appHome)) return null;
        var current = Path.Combine(appHome, "runtimes", "node", "current", "bin", "node");
        if (IsExecutableFile(current)) return current;
        var root = Path.Combine(appHome, "runtimes", "node");
        if (!Directory.Exists(root)) return null;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root).OrderByDescending(d => d, StringComparer.Ordinal))
            {
                var candidate = Path.Combine(dir, "bin", "node");
                if (IsExecutableFile(candidate)) return candidate;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    internal static string BuildMergedPath(string? loginShellPath, string home, string? appHome, string ambientPath) =>
        BuildMergedPath(loginShellPath, home, appHome, ambientPath, shellEnv: null);

    internal static string BuildMergedPath(
        string? loginShellPath,
        string home,
        string? appHome,
        string ambientPath,
        IReadOnlyDictionary<string, string>? shellEnv)
    {
        var parts = new List<string>();
        var seen = new HashSet<string>(ConfigTargetIdentity.EnvironmentComparer);

        void Add(string? folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return;
            var trimmed = folder.Trim();
            if (Path.IsPathFullyQualified(trimmed) && seen.Add(trimmed))
                parts.Add(trimmed);
        }

        var ambientHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var isolatedHome = IsIsolatedHome(home, ambientHome);

        string? ReadEnv(string key)
        {
            var ambient = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrEmpty(ambient) && (!isolatedHome || !IsInsideDirectory(ambient, ambientHome)))
                return ambient;
            return shellEnv is not null && shellEnv.TryGetValue(key, out var shellVal) && !string.IsNullOrEmpty(shellVal)
                ? shellVal
                : null;
        }

        // Preserve any explicit non-standard prefix prepended to ambient PATH before standard discovery dirs,
        // without letting a host's real $HOME tool dirs shadow an explicitly isolated homeDirectory (e.g. tests).
        foreach (var dir in ambientPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = dir.Trim();
            if (!IsStandardSystemDir(trimmed) && !(isolatedHome && IsInsideDirectory(trimmed, ambientHome)))
                Add(trimmed);
        }

        if (FindManagedNode(appHome) is { } managedNode)
            Add(Path.GetDirectoryName(managedNode));

        if (!string.IsNullOrWhiteSpace(loginShellPath))
        {
            foreach (var dir in loginShellPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = dir.Trim();
                if (!(isolatedHome && IsInsideDirectory(trimmed, ambientHome)))
                    Add(trimmed);
            }
        }

        if (ReadEnv("PNPM_HOME") is { } pnpmHome)
            Add(pnpmHome);
        if (ReadEnv("NPM_CONFIG_PREFIX") is { } npmPrefix)
            Add(Path.Combine(npmPrefix, "bin"));
        if (ReadEnv("VOLTA_HOME") is { } voltaHome)
            Add(Path.Combine(voltaHome, "bin"));
        if (ReadEnv("HOMEBREW_PREFIX") is { } brewPrefix)
        {
            Add(Path.Combine(brewPrefix, "bin"));
            Add(Path.Combine(brewPrefix, "sbin"));
        }

        if (!string.IsNullOrWhiteSpace(home) && Path.IsPathFullyQualified(home))
        {
            Add(Path.Combine(home, ".local", "bin"));
            Add(Path.Combine(home, "Library", "pnpm"));
            Add(Path.Combine(home, ".local", "share", "pnpm"));
            Add(Path.Combine(home, ".npm-global", "bin"));
            Add(Path.Combine(home, ".cargo", "bin"));
            Add(Path.Combine(home, ".volta", "bin"));
            Add(Path.Combine(home, ".fnm", "aliases", "default", "bin"));
            Add(Path.Combine(home, ".local", "share", "fnm", "aliases", "default", "bin"));
            Add(Path.Combine(home, ".nvm", "current", "bin"));
            var nvmVersions = Path.Combine(home, ".nvm", "versions", "node");
            if (Directory.Exists(nvmVersions))
            {
                try
                {
                    foreach (var versionDir in Directory.EnumerateDirectories(nvmVersions).OrderByDescending(d => d, StringComparer.Ordinal))
                        Add(Path.Combine(versionDir, "bin"));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        Add("/opt/homebrew/bin");
        Add("/opt/homebrew/sbin");
        Add("/usr/local/bin");

        foreach (var dir in ambientPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = dir.Trim();
            if (!(isolatedHome && IsInsideDirectory(trimmed, ambientHome)))
                Add(trimmed);
        }

        Add("/usr/bin");
        Add("/bin");
        return string.Join(Path.PathSeparator, parts);
    }

    private static readonly string LoginEnvProbeCommand =
        $"exec /bin/sh -c 'printf \"{EnvStartMarker}\\0\"; " +
        $"for k in PATH {string.Join(' ', PreservedEnvVars)}; do eval \"v=\\${{$k-}}\"; [ -n \"$v\" ] && printf \"%s=%s\\0\" \"$k\" \"$v\"; done; " +
        $"printf \"{EnvEndMarker}\\0\"'";

    private static async Task<IReadOnlyDictionary<string, string>?> ReadLoginEnvAsync(string? shell, string home, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shell) || !Path.IsPathFullyQualified(shell) || !File.Exists(shell))
            return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var start = new ProcessStartInfo(shell)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Directory.Exists(home) ? home : Directory.GetCurrentDirectory()
        };
        start.ArgumentList.Add("-lc");
        start.ArgumentList.Add(LoginEnvProbeCommand);
        Process? process = null;
        try
        {
            process = Process.Start(start);
            if (process is null) return null;
            process.StandardInput.Close();
            var output = await process.StandardOutput.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            return process.ExitCode == 0 && output.Length > 0 ? ParseLoginEnvOutput(output) : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException) { return null; }
        finally
        {
            if (process is not null)
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None);
                }
                catch (InvalidOperationException) { }
                process.Dispose();
            }
        }
    }

    private static Dictionary<string, string>? ParseLoginEnvOutput(string output)
    {
        var startToken = EnvStartMarker + '\0';
        var startIdx = output.IndexOf(startToken, StringComparison.Ordinal);
        if (startIdx < 0) return null;
        var bodyStart = startIdx + startToken.Length;
        var endIdx = output.IndexOf(EnvEndMarker, bodyStart, StringComparison.Ordinal);
        var body = endIdx >= bodyStart ? output[bodyStart..endIdx] : output[bodyStart..];
        var parsed = new Dictionary<string, string>(ConfigTargetIdentity.EnvironmentComparer);
        foreach (var entry in body.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = entry.IndexOf('=');
            if (eq <= 0) continue;
            var key = entry[..eq];
            var val = entry[(eq + 1)..];
            if (val.Length > 0)
                parsed[key] = val;
        }
        return parsed.Count > 0 ? parsed : null;
    }

    private static bool IsStandardSystemDir(string dir) =>
        dir is "/usr/bin" or "/bin" or "/usr/sbin" or "/sbin" or "/usr/local/bin" or "/opt/homebrew/bin" or "/opt/homebrew/sbin";

    private static bool IsIsolatedHome(string? home, string? ambientHome) =>
        !string.IsNullOrWhiteSpace(home) &&
        !string.IsNullOrWhiteSpace(ambientHome) &&
        !string.Equals(home.TrimEnd(Path.DirectorySeparatorChar), ambientHome.TrimEnd(Path.DirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool IsInsideDirectory(string path, string root)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var normRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), normRoot, cmp) ||
               path.StartsWith(normRoot + Path.DirectorySeparatorChar, cmp);
    }

    private static bool IsExecutableFile(string path) => File.Exists(path) && (OperatingSystem.IsWindows() ||
        (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0);
}
