using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Assembly.Application.Common.Agents;
using Assembly.Infrastructure.Common.Processes;
using Assembly.Infrastructure.Processes;

namespace Assembly.Infrastructure.Resources;

internal sealed record LiveProcessInfo(
    int Pid,
    int Ppid,
    int Pgid,
    double CpuPercent,
    long RssBytes,
    long PhysicalFootprintBytes,
    long ElapsedSeconds,
    string ElapsedText,
    string User,
    string Name,
    string CommandLine);

internal interface IResourceProcessSystem
{
    int OwnPid { get; }
    Task<IReadOnlyList<LiveProcessInfo>> SnapshotProcessesAsync(CancellationToken ct);
    Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> ListeningPortsByPidAsync(CancellationToken ct);
    bool IsAlive(int pid);
    (bool Ok, int Errno, string Error) SendSignal(int pid, int signal);
    Task<string?> RunGitAsync(string workingDirectory, IReadOnlyList<string> args, CancellationToken ct);
    long MeasurePhysicalFootprintBytes(LiveProcessInfo process) => process.PhysicalFootprintBytes;
    int? FindAttributedXvfbPid(IReadOnlyDictionary<int, LiveProcessInfo> byPid) => null;
}

/// <summary>
/// Cross-platform Unix (macOS + Linux) process telemetry, footprint measurement, listening-port mapping,
/// and exact-PID signaling. Never kills by name and threads cancellation through every subprocess.
/// </summary>
internal sealed partial class UnixResourceProcessSystem : IResourceProcessSystem
{
    internal const int SigTerm = 15;
    internal const int SigKill = 9;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5);

    public int OwnPid => Environment.ProcessId;

    public async Task<IReadOnlyList<LiveProcessInfo>> SnapshotProcessesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var ps = await TryRunCommandAsync(
            "ps",
            ["-axo", "pid=,ppid=,pgid=,%cpu=,rss=,etime=,user=,command="],
            "/",
            CommandTimeout,
            ct);
        if (ps is not { Started: true } || (ps.ExitCode != 0 && string.IsNullOrWhiteSpace(ps.StdOut)))
            return [];

        var list = new List<LiveProcessInfo>(256);
        foreach (var rawLine in ps.StdOut.Split('\n'))
        {
            ct.ThrowIfCancellationRequested();
            if (ParsePsRow(rawLine) is not { } parsed) continue;
            list.Add(parsed);
        }
        return list;
    }

    public async Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> ListeningPortsByPidAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        IReadOnlyList<ProcessListener> listeners = [];
        if (OperatingSystem.IsLinux())
        {
            var ss = await TryRunCommandAsync("ss", ["-H", "-ltnp"], "/", CommandTimeout, ct);
            if (ss is { Started: true } && (ss.ExitCode == 0 || !string.IsNullOrWhiteSpace(ss.StdOut)))
                listeners = ProcessListenersParser.ParseSsTcpListeners(ss.StdOut);
        }
        if (listeners.Count == 0)
        {
            var lsof = await TryRunCommandAsync("lsof", ["-nP", "-iTCP", "-sTCP:LISTEN", "-Fpcn"], "/", CommandTimeout, ct);
            if (lsof is { Started: true } && (lsof.ExitCode == 0 || !string.IsNullOrWhiteSpace(lsof.StdOut)))
                listeners = ProcessListenersParser.ParseLsofTcpListeners(lsof.StdOut);
        }

        var map = new Dictionary<int, HashSet<int>>();
        foreach (var listener in listeners)
        {
            if (!map.TryGetValue(listener.Pid, out var set))
            {
                set = [];
                map[listener.Pid] = set;
            }
            set.Add(listener.Port);
        }

        var result = new Dictionary<int, IReadOnlyList<int>>(map.Count);
        foreach (var (pid, ports) in map)
        {
            var sorted = ports.ToArray();
            Array.Sort(sorted);
            result[pid] = sorted;
        }
        return result;
    }

    public bool IsAlive(int pid) => pid > 1 && ProcessGroup.Listed(pid);

    public (bool Ok, int Errno, string Error) SendSignal(int pid, int signal)
    {
        if (pid <= 1) return (false, 1, "Refusing to signal system process.");
        if (kill(pid, signal) == 0) return (true, 0, "");
        var errno = Marshal.GetLastWin32Error();
        var text = errno switch
        {
            1 => "Operation not permitted",
            3 => "No such process",
            _ => $"Signal failed (errno {errno})"
        };
        return (false, errno, text);
    }

    public async Task<string?> RunGitAsync(string workingDirectory, IReadOnlyList<string> args, CancellationToken ct)
    {
        var run = await TryRunCommandAsync("git", args, workingDirectory, CommandTimeout, ct);
        return run is { Started: true, ExitCode: 0 } ? run.StdOut : null;
    }

    internal static LiveProcessInfo? ParsePsRow(string rawLine)
    {
        var line = rawLine.Trim();
        if (line.Length == 0) return null;

        // Fields: pid ppid pgid %cpu rss etime user command...
        var span = line.AsSpan();
        if (!TryTakeToken(ref span, out var pidToken) ||
            !TryTakeToken(ref span, out var ppidToken) ||
            !TryTakeToken(ref span, out var pgidToken) ||
            !TryTakeToken(ref span, out var cpuToken) ||
            !TryTakeToken(ref span, out var rssToken) ||
            !TryTakeToken(ref span, out var etimeToken) ||
            !TryTakeToken(ref span, out var userToken))
            return null;

        if (!int.TryParse(pidToken, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0)
            return null;
        if (!int.TryParse(ppidToken, NumberStyles.None, CultureInfo.InvariantCulture, out var ppid) || ppid < 0)
            return null;
        if (!int.TryParse(pgidToken, NumberStyles.None, CultureInfo.InvariantCulture, out var pgid) || pgid < 0)
            return null;
        if (!double.TryParse(cpuToken, NumberStyles.Float, CultureInfo.InvariantCulture, out var cpu) || !double.IsFinite(cpu))
            cpu = 0;
        if (!long.TryParse(rssToken, NumberStyles.None, CultureInfo.InvariantCulture, out var rssKb) || rssKb < 0)
            rssKb = 0;

        var commandLine = span.Trim().ToString();
        var etimeText = etimeToken.ToString();
        var user = userToken.ToString();
        var name = ExtractProcessName(commandLine);
        var rssBytes = checked(rssKb * 1024L);
        var elapsedSeconds = ParseElapsedSeconds(etimeText);

        return new LiveProcessInfo(
            pid,
            ppid,
            pgid,
            Math.Max(0, cpu),
            rssBytes,
            rssBytes,
            elapsedSeconds,
            etimeText,
            user,
            name,
            commandLine);
    }

    internal static long ParseElapsedSeconds(string elapsed)
    {
        var text = elapsed.Trim();
        if (text.Length == 0) return 0;
        long days = 0;
        var clock = text;
        var dash = text.IndexOf('-');
        if (dash >= 0)
        {
            if (!long.TryParse(text[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out days))
                return 0;
            clock = text[(dash + 1)..];
        }

        var parts = clock.Split(':');
        if (parts.Length is < 1 or > 3) return 0;
        long seconds = 0;
        foreach (var part in parts)
        {
            if (!long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                return 0;
            seconds = seconds * 60 + value;
        }
        return days * 86_400 + seconds;
    }

    internal static string ExtractProcessName(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return "process";
        var first = commandLine.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)[0];
        if (first.StartsWith('[') && first.EndsWith(']')) return first;
        var trimmed = first.TrimStart('-');
        var slash = trimmed.LastIndexOf('/');
        var leaf = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
        return string.IsNullOrWhiteSpace(leaf) ? "process" : leaf;
    }

    public long MeasurePhysicalFootprintBytes(LiveProcessInfo process) =>
        MeasurePhysicalFootprintBytes(process.Pid, process.RssBytes);

    public int? FindAttributedXvfbPid(IReadOnlyDictionary<int, LiveProcessInfo> byPid)
    {
        if (!OperatingSystem.IsLinux()) return null;
        return ResolveXvfbPid(
            Environment.GetEnvironmentVariable("DISPLAY"),
            OwnPid,
            byPid,
            TryReadTextFile);
    }

    internal static long MeasurePhysicalFootprintBytes(int pid, long rssBytes)
    {
        if (OperatingSystem.IsMacOS())
        {
            var rusage = new RusageInfoV0();
            if (proc_pid_rusage(pid, 0, ref rusage) == 0 && rusage.RiPhysFootprint > 0 && rusage.RiPhysFootprint <= long.MaxValue)
                return (long)rusage.RiPhysFootprint;
            return rssBytes;
        }

        if (OperatingSystem.IsLinux() && TryReadLinuxFootprintBytes(pid) is { } footprint)
            return footprint;

        return rssBytes;
    }

    internal static long? TryReadLinuxFootprintBytes(int pid)
    {
        if (!OperatingSystem.IsLinux() || pid <= 0) return null;
        try
        {
            return ParseLinuxSmapsRollupBytes(File.ReadLines($"/proc/{pid}/smaps_rollup"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static long? ParseLinuxSmapsRollupBytes(IEnumerable<string> lines)
    {
        long? pssKb = null;
        long swapPssKb = 0;
        foreach (var line in lines)
        {
            if (line.StartsWith("Pss:", StringComparison.Ordinal))
            {
                if (TryParseProcKb(line, out var kb)) pssKb = kb;
            }
            else if (line.StartsWith("SwapPss:", StringComparison.Ordinal))
            {
                if (TryParseProcKb(line, out var kb)) swapPssKb = kb;
            }
        }
        return pssKb is { } pss ? checked((pss + swapPssKb) * 1024L) : null;
    }

    internal static int? ParseLocalDisplayNumber(string? display)
    {
        if (string.IsNullOrWhiteSpace(display)) return null;
        var trimmed = display.Trim();
        if (!trimmed.StartsWith(':')) return null;
        var rest = trimmed[1..];
        var dot = rest.IndexOf('.');
        var numPart = dot >= 0 ? rest[..dot] : rest;
        if (dot >= 0 && !int.TryParse(rest[(dot + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out _))
            return null;
        return int.TryParse(numPart, NumberStyles.None, CultureInfo.InvariantCulture, out var displayNumber)
            ? displayNumber
            : null;
    }

    internal static int? ResolveXvfbPid(
        string? display,
        int ownPid,
        IReadOnlyDictionary<int, LiveProcessInfo> byPid,
        Func<string, string?> readText)
    {
        if (ParseLocalDisplayNumber(display) is not { } displayNumber) return null;
        var ownUser = byPid.TryGetValue(ownPid, out var self) ? self.User : null;

        if (readText($"/tmp/.X{displayNumber}-lock") is { } lockText &&
            int.TryParse(lockText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var lockPid) &&
            byPid.TryGetValue(lockPid, out var lockedProc) &&
            IsAttributedXvfbProcess(lockedProc, ownUser))
            return lockPid;

        var displayArg = $":{displayNumber}";
        foreach (var proc in byPid.Values)
        {
            if (!IsAttributedXvfbProcess(proc, ownUser)) continue;
            var tokens = proc.CommandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Any(t => string.Equals(t, displayArg, StringComparison.Ordinal)))
                return proc.Pid;
        }
        return null;
    }

    private static bool IsAttributedXvfbProcess(LiveProcessInfo proc, string? ownUser) =>
        string.Equals(proc.Name, "Xvfb", StringComparison.OrdinalIgnoreCase) &&
        (string.IsNullOrWhiteSpace(ownUser) || string.Equals(proc.User, ownUser, StringComparison.Ordinal));

    private static bool TryParseProcKb(string line, out long kb)
    {
        kb = 0;
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out kb);
    }

    private static string? TryReadTextFile(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool TryTakeToken(ref ReadOnlySpan<char> span, out ReadOnlySpan<char> token)
    {
        span = span.TrimStart();
        if (span.IsEmpty)
        {
            token = default;
            return false;
        }
        var index = 0;
        while (index < span.Length && !char.IsWhiteSpace(span[index])) index++;
        token = span[..index];
        span = span[index..];
        return true;
    }

    private sealed record CommandRunResult(bool Started, int ExitCode, string StdOut, string StdErr);

    private static async Task<CommandRunResult> TryRunCommandAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var leading = ProcessGroup.Leading(new AgentCommand(fileName, arguments, workingDirectory));
        var info = new ProcessStartInfo(leading.FileName)
        {
            WorkingDirectory = leading.WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var arg in leading.Arguments) info.ArgumentList.Add(arg);

        Process? process;
        try { process = Process.Start(info); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException)
        {
            return new(false, -1, "", error.Message);
        }
        if (process is null) return new(false, -1, "", "process failed to start");

        using (process)
        {
            using var limit = new CancellationTokenSource(timeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
            var stdoutTask = process.StandardOutput.ReadToEndAsync(linked.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(linked.Token);
            try
            {
                await process.WaitForExitAsync(linked.Token);
                var outputs = await Task.WhenAll(stdoutTask, stderrTask);
                return new(true, process.ExitCode, outputs[0], outputs[1]);
            }
            catch (OperationCanceledException)
            {
                ProcessGroup.Kill(process.Id);
                await process.WaitForExitAsync(CancellationToken.None);
                try { await Task.WhenAll(stdoutTask, stderrTask); }
                catch (Exception error) when (error is OperationCanceledException or IOException) { }
                if (ct.IsCancellationRequested) throw;
                return new(true, -1, "", $"{fileName} timed out");
            }
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    [DllImport("libproc", SetLastError = true)]
    private static extern int proc_pid_rusage(int pid, int flavor, ref RusageInfoV0 buffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct RusageInfoV0
    {
        public ulong RiUuid0;
        public ulong RiUuid1;
        public ulong RiUserTime;
        public ulong RiSystemTime;
        public ulong RiPkgIdleWkups;
        public ulong RiInterruptWkups;
        public ulong RiPageins;
        public ulong RiWiredSize;
        public ulong RiResidentSize;
        public ulong RiPhysFootprint;
        public ulong RiProcStartAbstime;
        public ulong RiProcExitAbstime;
    }
}
