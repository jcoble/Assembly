using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Assembly.Application.Common.Projects;
using Assembly.Infrastructure.Common.Processes;

namespace Assembly.Infrastructure.Projects;

/// <summary>Runs the host OS's native folder dialog on the desktop machine without touching desktop Rust code.</summary>
internal sealed class NativeFolderPicker : ILocalFolderPicker
{
    private const string PromptTitle = "Choose a project folder";

    public async Task<string?> PickFolderAsync(string? initialPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var startDir = ResolveInitialDirectory(initialPath);
        if (OperatingSystem.IsMacOS())
            return await PickOnMacAsync(startDir, ct);
        if (OperatingSystem.IsLinux())
            return await PickOnLinuxAsync(startDir, ct);
        return null;
    }

    private static string? ResolveInitialDirectory(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var candidate = raw.Trim();
        if (candidate is "~" || candidate.StartsWith("~/", StringComparison.Ordinal))
        {
            var home = Environment.GetEnvironmentVariable("HOME");
            if (string.IsNullOrEmpty(home)) return null;
            candidate = candidate.Length <= 1 ? home : Path.Combine(home, candidate[2..]);
        }
        if (!Path.IsPathFullyQualified(candidate)) return null;
        try
        {
            var full = Path.GetFullPath(candidate);
            return Directory.Exists(full) ? full : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static async Task<string?> PickOnMacAsync(string? startDir, CancellationToken ct)
    {
        List<string> args = ["-e", "on run argv"];
        if (startDir is not null)
        {
            args.Add("-e");
            args.Add($"POSIX path of (choose folder with prompt \"{PromptTitle}\" default location (POSIX file (item 1 of argv)))");
        }
        else
        {
            args.Add("-e");
            args.Add($"POSIX path of (choose folder with prompt \"{PromptTitle}\")");
        }
        args.Add("-e");
        args.Add("end run");
        if (startDir is not null)
        {
            args.Add("--");
            args.Add(startDir);
        }
        var run = await RunPickerAsync("osascript", args, ct);
        return run is { ExitCode: 0 } ? NormalizeSelected(run.Stdout) : null;
    }

    private static async Task<string?> PickOnLinuxAsync(string? startDir, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")) &&
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            return null;

        List<string> zenityArgs = ["--file-selection", "--directory", $"--title={PromptTitle}"];
        if (startDir is not null)
            zenityArgs.Add($"--filename={EnsureTrailingSeparator(startDir)}");
        var zenity = await RunPickerAsync("zenity", zenityArgs, ct);
        if (zenity is not null)
            return zenity.ExitCode == 0 ? NormalizeSelected(zenity.Stdout) : null;

        var fallbackStart = startDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var kdialog = await RunPickerAsync("kdialog", ["--getexistingdirectory", fallbackStart, "--title", PromptTitle], ct);
        return kdialog is { ExitCode: 0 } ? NormalizeSelected(kdialog.Stdout) : null;
    }

    private static string EnsureTrailingSeparator(string folder) =>
        folder.EndsWith(Path.DirectorySeparatorChar) ? folder : folder + Path.DirectorySeparatorChar;

    private static string? NormalizeSelected(string stdout)
    {
        var trimmed = stdout.Trim();
        if (trimmed.Length == 0) return null;
        return trimmed.Length > 1 ? Path.TrimEndingDirectorySeparator(trimmed) : trimmed;
    }

    private sealed record PickerRun(int ExitCode, string Stdout);

    private static async Task<PickerRun?> RunPickerAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        Process process;
        try { process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {fileName}."); }
        catch (Win32Exception error) when (error.NativeErrorCode == 2) { return null; }

        var tree = new ProcessTree(process);
        using (process)
        using (ct.Register(tree.Kill))
        {
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                await process.WaitForExitAsync(CancellationToken.None);
                var stdout = await output;
                _ = await error;
                ct.ThrowIfCancellationRequested();
                return new(process.ExitCode, stdout);
            }
            finally
            {
                tree.Kill();
                await process.WaitForExitAsync(CancellationToken.None);
                await Task.WhenAll(output, error);
                await tree.GoneAsync();
            }
        }
    }
}
