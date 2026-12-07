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

    internal string HomeDirectory => string.IsNullOrEmpty(homeDirectory)
        ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        : homeDirectory;

    internal void Invalidate()
    {
        lock (_gate) _resolvedPath = null;
    }

    private static readonly string[] PreservedProxyAndTlsEnvVars =
    [
        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY",
        "http_proxy", "https_proxy", "all_proxy", "no_proxy",
        "SSL_CERT_FILE", "SSL_CERT_DIR", "CURL_CA_BUNDLE", "NODE_EXTRA_CA_CERTS"
    ];

    internal IReadOnlyDictionary<string, string> EnvironmentOverlay()
    {
        var env = new Dictionary<string, string>(ConfigTargetIdentity.EnvironmentComparer)
        {
            ["PATH"] = ResolvePath()
        };
        foreach (var key in PreservedProxyAndTlsEnvVars)
        {
            if (Environment.GetEnvironmentVariable(key) is { Length: > 0 } value)
                env[key] = value;
        }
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
        var shellPath = await ReadLoginPathAsync(loginShell, HomeDirectory, ct);
        var computed = BuildMergedPath(shellPath, HomeDirectory, appHome, Environment.GetEnvironmentVariable("PATH") ?? "");
        lock (_gate) _resolvedPath = computed;
        return computed;
    }

    internal string ResolvePath()
    {
        lock (_gate)
        {
            if (_resolvedPath is { } cached) return cached;
        }
        var computed = BuildMergedPath(null, HomeDirectory, appHome, Environment.GetEnvironmentVariable("PATH") ?? "");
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

    internal static string BuildMergedPath(string? loginShellPath, string home, string? appHome, string ambientPath)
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

        // Preserve any explicit non-standard prefix prepended to ambient PATH before standard discovery dirs.
        foreach (var dir in ambientPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = dir.Trim();
            if (!IsStandardSystemDir(trimmed))
                Add(trimmed);
        }

        if (FindManagedNode(appHome) is { } managedNode)
            Add(Path.GetDirectoryName(managedNode));

        if (!string.IsNullOrWhiteSpace(loginShellPath))
        {
            foreach (var dir in loginShellPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                Add(dir);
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
            Add(dir);

        Add("/usr/bin");
        Add("/bin");
        return string.Join(Path.PathSeparator, parts);
    }

    private static async Task<string?> ReadLoginPathAsync(string? shell, string home, CancellationToken ct)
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
        start.ArgumentList.Add("exec /bin/sh -c 'printf \"%s\" \"$PATH\"'");
        Process? process = null;
        try
        {
            process = Process.Start(start);
            if (process is null) return null;
            process.StandardInput.Close();
            var output = await process.StandardOutput.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            return process.ExitCode == 0 && output.Length > 0 ? output.Trim() : null;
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

    private static bool IsStandardSystemDir(string dir) =>
        dir is "/usr/bin" or "/bin" or "/usr/sbin" or "/sbin" or "/usr/local/bin" or "/opt/homebrew/bin" or "/opt/homebrew/sbin";

    private static bool IsExecutableFile(string path) => File.Exists(path) && (OperatingSystem.IsWindows() ||
        (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0);
}
