using System.Diagnostics;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Common.Processes;

namespace Assembly.Infrastructure.Updates.Providers;

internal sealed partial class ProviderInstallerExecutor
{
    private const int MaxCapturedLines = 128;

    internal static string BuildWantProvidersCsv(string? wantProvidersOverride, string? fallbackCsv, IEnumerable<string> existingBuiltins, string installingId)
    {
        var csvSource = wantProvidersOverride ?? fallbackCsv;
        // Keep "" (explicitly all other built-ins held on this machine) distinct from null (unspecified).
        var seed = csvSource is null
            ? existingBuiltins
            : csvSource.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(',', seed.Concat([installingId]).Distinct(StringComparer.Ordinal));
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

        var outLines = new List<string>();
        var errLines = new List<string>();
        var outTask = DrainAsync(process.StandardOutput, line =>
        {
            if (outLines.Count < MaxCapturedLines) outLines.Add(line);
            onLine?.Invoke(line);
        });
        var errTask = DrainAsync(process.StandardError, line =>
        {
            if (errLines.Count < MaxCapturedLines) errLines.Add(line);
            onLine?.Invoke(line);
        });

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
            var msg = CliErrorSanitizer.SummarizeProcessFailure(fileName, process.ExitCode, errLines, outLines);
            var combined = string.Join('\n', errLines.Concat(outLines));
            var code = combined.Contains("EACCES", StringComparison.OrdinalIgnoreCase)
                       || combined.Contains("EPERM", StringComparison.OrdinalIgnoreCase)
                       || combined.Contains("permission denied", StringComparison.OrdinalIgnoreCase)
                ? "permission_denied"
                : combined.Contains("Could not resolve", StringComparison.OrdinalIgnoreCase)
                  || combined.Contains("Failed to connect", StringComparison.OrdinalIgnoreCase)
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

    private static string TrimStep(string line, string fallback)
    {
        if (string.IsNullOrWhiteSpace(line) || CliErrorSanitizer.IsStackTraceNoise(line))
            return fallback;
        var clean = CliErrorSanitizer.StripAnsi(line).Trim();
        if (clean.Length == 0) return fallback;
        return clean.Length > 72 ? clean[..69] + "…" : clean;
    }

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
