using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Engine.Workflows.Definitions;
using Assembly.Infrastructure.Common.Processes;
using Assembly.Infrastructure.Engine.Workflows;

namespace Assembly.Infrastructure.Native;

internal sealed record RevealCommand(string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory);

/// <summary>Validates a local path and launches the host OS file manager safely with a bounded timeout.</summary>
internal static class HostReveal
{
    private const int MaxPathLength = 4096;
    private const int StdioLimit = 16 * 1024;
    private const string RemotePrefix = "assembly-remote://";
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PipeDrainGrace = TimeSpan.FromMilliseconds(200);

    private static readonly HashSet<string> BlockedBundleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".app", ".workflow", ".bundle", ".action", ".pkg", ".mpkg", ".prefpane",
        ".qlgenerator", ".saver", ".wdgt", ".framework", ".kext", ".plugin", ".xpc", ".scptd"
    };

    private static readonly HashSet<string> BlockedExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".app", ".command", ".sh", ".bash", ".zsh", ".csh", ".ksh", ".fish",
        ".scpt", ".scptd", ".applescript", ".workflow", ".action", ".bundle",
        ".pkg", ".mpkg", ".dmg", ".iso", ".desktop", ".appimage", ".run",
        ".exe", ".bat", ".cmd", ".com", ".msi", ".ps1", ".vbs", ".vbe",
        ".js", ".jse", ".mjs", ".cjs", ".wsf", ".wsh", ".scr", ".pif", ".hta",
        ".jar", ".bin", ".elf", ".out", ".so", ".dylib", ".dll",
        ".py", ".rb", ".pl", ".php", ".lnk", ".url", ".webloc", ".inetloc", ".terminal"
    };

    internal static (string FullPath, bool IsDirectory) ValidatePath(string? path, string? machine)
    {
        if (!string.IsNullOrWhiteSpace(machine) &&
            !string.Equals(machine.Trim(), "local", StringComparison.OrdinalIgnoreCase))
            throw new CallFailed("Files on a remote machine cannot be revealed in the local file manager.", "remote_path");

        if (string.IsNullOrWhiteSpace(path))
            throw new CallBadArguments("A local path is required.");

        if (path.StartsWith(RemotePrefix, StringComparison.OrdinalIgnoreCase))
            throw new CallFailed("Files on a remote machine cannot be revealed in the local file manager.", "remote_path");

        if (path.Length > MaxPathLength || path.Contains('\0') || path.Any(char.IsControl))
            throw new CallBadArguments("Choose a valid local path.");

        if (!Path.IsPathFullyQualified(path))
            throw new CallBadArguments("Choose an absolute local path.");

        if (path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]).Any(part => part is "." or ".."))
            throw new CallBadArguments("Path traversal segments are not allowed.");

        string fullPath;
        try { fullPath = Path.GetFullPath(path); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new CallBadArguments("Choose a valid local path."); }

        var isDirectory = Directory.Exists(fullPath);
        var isFile = !isDirectory && File.Exists(fullPath);
        if (!isDirectory && !isFile)
            throw new CallFailed("That path does not exist on this machine.", "not_found");

        return (fullPath, isDirectory);
    }

    internal static (string FullPath, bool IsDirectory) ValidateOpenPath(string? path, string? machine)
    {
        var (fullPath, _) = ValidatePath(path, machine);

        string canonicalPath;
        try { canonicalPath = WorkflowPaths.Canonical(fullPath, "path"); }
        catch (WorkflowFieldException error) { throw new CallBadArguments(error.Message); }

        var isDirectory = Directory.Exists(canonicalPath);
        var isFile = !isDirectory && File.Exists(canonicalPath);
        if (!isDirectory && !isFile)
            throw new CallFailed("That path does not exist on this machine.", "not_found");

        var requestedExt = Path.GetExtension(Path.TrimEndingDirectorySeparator(fullPath));
        var canonicalExt = Path.GetExtension(Path.TrimEndingDirectorySeparator(canonicalPath));

        if (isDirectory)
        {
            if (BlockedBundleExtensions.Contains(requestedExt) || BlockedBundleExtensions.Contains(canonicalExt))
                throw new CallFailed("Application bundles and packages cannot be opened directly.", "executable_path");
            return (canonicalPath, true);
        }

        if (BlockedExecutableExtensions.Contains(requestedExt) || BlockedExecutableExtensions.Contains(canonicalExt))
            throw new CallFailed("Executable files and scripts cannot be opened directly.", "executable_path");

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                var mode = File.GetUnixFileMode(canonicalPath);
                if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                    throw new CallFailed("Executable files cannot be opened directly.", "executable_path");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                throw new CallFailed("Could not verify permissions for that file.", "launch_failed");
            }
        }

        return (canonicalPath, false);
    }

    internal static RevealCommand BuildCommand(
        string fullPath,
        bool isDirectory,
        bool isMacOs,
        bool isLinux,
        Func<string?> readDisplay)
    {
        var folder = isDirectory ? fullPath : (Path.GetDirectoryName(fullPath) ?? fullPath);
        if (isMacOs)
            return new RevealCommand("/usr/bin/open", ["-R", fullPath], folder);

        if (isLinux)
        {
            if (string.IsNullOrWhiteSpace(readDisplay()))
                throw new CallFailed("Cannot open the file manager because no graphical display is available.", "no_display");
            return new RevealCommand("xdg-open", [folder], folder);
        }

        throw new CallFailed("Revealing files in the local file manager is not supported on this platform.", "unsupported_platform");
    }

    internal static RevealCommand BuildOpenCommand(
        string fullPath,
        bool isDirectory,
        bool isMacOs,
        bool isLinux,
        Func<string?> readDisplay)
    {
        var folder = isDirectory ? fullPath : (Path.GetDirectoryName(fullPath) ?? fullPath);
        if (isMacOs)
            return new RevealCommand("/usr/bin/open", [fullPath], folder);

        if (isLinux)
        {
            if (string.IsNullOrWhiteSpace(readDisplay()))
                throw new CallFailed("Cannot open this path because no graphical display is available.", "no_display");
            return new RevealCommand("xdg-open", [fullPath], folder);
        }

        throw new CallFailed("Opening local paths is not supported on this platform.", "unsupported_platform");
    }

    internal static string? ReadLinuxDisplay()
    {
        var wayland = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
        if (!string.IsNullOrWhiteSpace(wayland)) return wayland;
        var x11 = Environment.GetEnvironmentVariable("DISPLAY");
        return string.IsNullOrWhiteSpace(x11) ? null : x11;
    }

    internal static async Task RunAsync(
        RevealCommand command,
        TimeProvider time,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        ct.ThrowIfCancellationRequested();
        var limit = timeout ?? DefaultTimeout;
        if (limit <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));

        using var deadline = new CancellationTokenSource(limit, time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        using var pipeStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);

        var wrapped = ProcessGroup.Leading(new AgentCommand(command.FileName, command.Arguments, command.WorkingDirectory));
        var start = new ProcessStartInfo(wrapped.FileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = wrapped.WorkingDirectory
        };
        foreach (var arg in wrapped.Arguments) start.ArgumentList.Add(arg);

        Process? child;
        try { child = Process.Start(start); }
        catch (Win32Exception)
        { throw new CallFailed("Could not open the file manager because the launcher is not available.", "launcher_missing"); }
        if (child is null)
            throw new CallFailed("Could not start the local file manager.", "launch_failed");

        using var process = child;
        process.StandardInput.Close();
        var stdout = DrainAsync(process.StandardOutput.BaseStream, StdioLimit, pipeStop.Token);
        var stderr = DrainAsync(process.StandardError.BaseStream, StdioLimit, pipeStop.Token);
        byte[] stderrBytes = [];

        try
        {
            await process.WaitForExitAsync(stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Teardown runs in finally; cancellation and timeout are distinguished below.
        }
        finally
        {
            if (!process.HasExited)
            {
                pipeStop.Cancel();
                ProcessGroup.Kill(process.Id);
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync(CancellationToken.None);
                await Task.WhenAll(stdout, stderr);
                stderrBytes = await stderr;
            }
            else
            {
                // A launched GUI app may inherit stdout/stderr pipes after the launcher exits; cap draining so we never hang.
                using var drainGrace = new CancellationTokenSource(PipeDrainGrace, time);
                try { await Task.WhenAll(stdout, stderr).WaitAsync(drainGrace.Token); }
                catch (OperationCanceledException) { }
                pipeStop.Cancel();
                if (stderr.IsCompletedSuccessfully) stderrBytes = await stderr;
            }
        }

        ct.ThrowIfCancellationRequested();
        if (deadline.IsCancellationRequested)
            throw new CallFailed("Timed out waiting for the local file manager to open.", "timeout");

        if (process.ExitCode != 0)
        {
            var detail = Encoding.UTF8.GetString(stderrBytes).Trim();
            if (detail.StartsWith("exec ", StringComparison.Ordinal) &&
                detail.Contains("No such file or directory", StringComparison.OrdinalIgnoreCase))
                throw new CallFailed("Could not open the file manager because the launcher is not available.", "launcher_missing");

            if (detail.Length > 300) detail = detail[..300];
            throw new CallFailed(
                string.IsNullOrEmpty(detail)
                    ? "Could not open the local file manager."
                    : $"Could not open the local file manager: {detail}",
                "launch_failed");
        }
    }

    private static async Task<byte[]> DrainAsync(Stream stream, int limit, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        try
        {
            while (await stream.ReadAsync(buffer, ct) is var count && count > 0)
            {
                var take = Math.Min(count, Math.Max(0, limit - (int)output.Length));
                if (take > 0) output.Write(buffer, 0, take);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
        return output.ToArray();
    }
}
