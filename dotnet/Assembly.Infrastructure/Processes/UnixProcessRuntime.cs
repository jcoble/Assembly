using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Assembly.Application.Common.Agents;
using Assembly.Infrastructure.Common.Processes;

namespace Assembly.Infrastructure.Processes;

internal sealed record ProcessInspection(uint Uid, int ParentPid, string CommandName, string? Argv0Name, string? Cwd);

internal interface IProcessSystem
{
    int OwnPid { get; }
    uint CurrentUid { get; }
    Task<IReadOnlyList<ProcessListener>> ListListenersAsync(CancellationToken ct);
    Task<IReadOnlyDictionary<int, string>> ReadCwdsAsync(IReadOnlyList<int> pids, CancellationToken ct);
    Task<string?> ReadPreferredCommandAsync(int pid, string fallbackCommand, CancellationToken ct);
    Task<ProcessInspection?> InspectProcessAsync(int pid, CancellationToken ct);
    Task<IReadOnlySet<int>> CollectAncestorsAsync(int pid, CancellationToken ct);
    IReadOnlyList<int> Descendants(int rootPid);
    bool IsAlive(int pid);
    (bool Ok, int Errno, string Error) SendTerm(int pid);
}

internal interface IProcessRuntime
{
    Task<IReadOnlyList<RuntimeContext>> ListRuntimeContextsAsync(
        IReadOnlyList<RuntimeContextProject> projects,
        CancellationToken ct);

    Task<ProcessKillResult> KillProcessAsync(
        int pid,
        string? expectedCommand,
        Func<IReadOnlyList<string>> authorizedWorkspaceRoots,
        Func<IReadOnlyList<int>> terminalRootPids,
        CancellationToken ct);
}

/// <summary>
/// Cross-platform Unix listening-port discovery and safe single-PID termination.
/// Never kills by process name; validates exact PID, non-system, non-self, non-ancestor,
/// current OS user ownership, command identity, and live terminal-tree or workspace-listener membership.
/// </summary>
internal sealed class UnixProcessRuntime : IProcessRuntime
{
    private const int MaxDiscoveredEntries = 512;
    private static readonly TimeSpan PostTermPollWindow = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan PostTermPollStep = TimeSpan.FromMilliseconds(25);

    private readonly IProcessSystem _system;
    private readonly TimeProvider _time;
    private readonly string _userHome;
    private readonly bool _trustDiscoveredForKill;
    private readonly ConcurrentDictionary<int, string> _discoveredByPid = new();

    public UnixProcessRuntime(
        IProcessSystem? system = null,
        TimeProvider? time = null,
        string? userHome = null,
        bool trustDiscoveredForKill = false)
    {
        _system = system ?? new UnixProcessSystem();
        _time = time ?? TimeProvider.System;
        _userHome = ProcessListenersParser.NormalizePath(
            userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        _trustDiscoveredForKill = trustDiscoveredForKill;
    }

    public async Task<IReadOnlyList<RuntimeContext>> ListRuntimeContextsAsync(
        IReadOnlyList<RuntimeContextProject> projects,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (projects.Count == 0) return [];

        var listeners = await _system.ListListenersAsync(ct);
        if (listeners.Count == 0) return [];

        var uniquePids = listeners.Select(listener => listener.Pid).Distinct().ToArray();
        var cwdByPid = await _system.ReadCwdsAsync(uniquePids, ct);
        var commandByPid = new Dictionary<int, string>();
        var seen = new HashSet<(int Pid, int Port)>();
        var contexts = new List<RuntimeContext>();

        foreach (var listener in listeners)
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add((listener.Pid, listener.Port))) continue;
            if (!cwdByPid.TryGetValue(listener.Pid, out var cwd) || string.IsNullOrWhiteSpace(cwd))
                continue;

            var match = ProcessListenersParser.MatchProjectForCwd(cwd, projects);
            if (match is null) continue;

            if (!commandByPid.TryGetValue(listener.Pid, out var resolvedCommand))
            {
                resolvedCommand = await _system.ReadPreferredCommandAsync(listener.Pid, listener.Command, ct)
                    ?? listener.Command;
                commandByPid[listener.Pid] = resolvedCommand;
            }

            var normalizedCwd = ProcessListenersParser.NormalizePath(cwd);
            if (_trustDiscoveredForKill && IsSafeWorkspacePath(normalizedCwd))
                RememberDiscovered(listener.Pid, normalizedCwd);

            contexts.Add(new RuntimeContext(
                listener.Pid,
                resolvedCommand,
                listener.Port,
                normalizedCwd,
                match.ProjectId,
                match.ProjectName,
                match.RootLabel));
        }

        contexts.Sort((left, right) =>
        {
            var byProject = string.CompareOrdinal(left.ProjectName, right.ProjectName);
            if (byProject != 0) return byProject;
            var byRoot = string.CompareOrdinal(left.RootLabel, right.RootLabel);
            if (byRoot != 0) return byRoot;
            var byPort = left.Port.CompareTo(right.Port);
            if (byPort != 0) return byPort;
            return string.CompareOrdinal(left.Command, right.Command);
        });
        return contexts;
    }

    public async Task<ProcessKillResult> KillProcessAsync(
        int pid,
        string? expectedCommand,
        Func<IReadOnlyList<string>> authorizedWorkspaceRoots,
        Func<IReadOnlyList<int>> terminalRootPids,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (pid <= 1)
        {
            return new ProcessKillResult(
                false,
                $"{pid} is not a process this app will stop — it is the system's own, and stopping it would take the machine down.");
        }
        if (pid == _system.OwnPid)
        {
            return new ProcessKillResult(
                false,
                "That number belongs to this app itself, so nothing was stopped.");
        }

        var ancestors = await _system.CollectAncestorsAsync(_system.OwnPid, ct);
        if (ancestors.Contains(pid))
        {
            return new ProcessKillResult(
                false,
                $"Process {pid} is an ancestor of this app, so nothing was stopped.");
        }

        var inspection = await _system.InspectProcessAsync(pid, ct);
        if (inspection is null)
        {
            _discoveredByPid.TryRemove(pid, out _);
            return new ProcessKillResult(
                false,
                $"Process {pid} has already exited, so there was nothing to stop.");
        }

        if (inspection.Uid != _system.CurrentUid)
        {
            return new ProcessKillResult(
                false,
                $"Process {pid} belongs to another user, so nothing was stopped.");
        }

        var expected = expectedCommand?.Trim();
        if (!string.IsNullOrEmpty(expected))
        {
            var matchedCommand = ProcessListenersParser.CommandsMatch(inspection.CommandName, expected)
                || (inspection.Argv0Name is { Length: > 0 } argv0 &&
                    ProcessListenersParser.CommandsMatch(argv0, expected));
            if (!matchedCommand)
            {
                var shown = string.IsNullOrWhiteSpace(inspection.Argv0Name)
                    ? inspection.CommandName
                    : inspection.Argv0Name;
                return new ProcessKillResult(
                    false,
                    $"Process {pid} now belongs to \"{shown}\", not \"{expected}\" — the number was reused by something else, so nothing was stopped. Refresh the list and try again.");
            }
        }

        var authorized = await IsAuthorizedTargetAsync(pid, inspection, authorizedWorkspaceRoots, terminalRootPids, ct);
        if (!authorized)
        {
            return new ProcessKillResult(
                false,
                $"Process {pid} is not a tracked workspace or listening runtime process, so nothing was stopped.");
        }

        ct.ThrowIfCancellationRequested();
        var signaled = _system.SendTerm(pid);
        if (!signaled.Ok)
        {
            if (signaled.Errno == 3)
            {
                _discoveredByPid.TryRemove(pid, out _);
                return new ProcessKillResult(
                    false,
                    $"Could not stop process {pid} (it may have already exited): {signaled.Error}.");
            }
            return new ProcessKillResult(
                false,
                $"Could not stop process {pid}: {signaled.Error}.");
        }

        _discoveredByPid.TryRemove(pid, out _);

        // Wait briefly for quick-exiting processes (like python/node dev servers) so an immediate refresh sees the port freed.
        var deadline = _time.GetUtcNow() + PostTermPollWindow;
        while (_time.GetUtcNow() < deadline && _system.IsAlive(pid))
        {
            await Task.Delay(PostTermPollStep, _time, ct);
        }

        return new ProcessKillResult(
            true,
            $"Asked process {pid} to stop. It may take a moment to finish shutting down.");
    }

    private async Task<bool> IsAuthorizedTargetAsync(
        int pid,
        ProcessInspection inspection,
        Func<IReadOnlyList<string>> authorizedWorkspaceRoots,
        Func<IReadOnlyList<int>> terminalRootPids,
        CancellationToken ct)
    {
        foreach (var rootPid in terminalRootPids())
        {
            ct.ThrowIfCancellationRequested();
            if (rootPid <= 1) continue;
            if (rootPid == pid) return true;
            foreach (var child in _system.Descendants(rootPid))
                if (child == pid) return true;
        }

        var cwd = inspection.Cwd is { Length: > 0 } rawCwd
            ? ProcessListenersParser.NormalizePath(rawCwd)
            : null;
        if (cwd is null || !IsSafeWorkspacePath(cwd)) return false;

        var listeners = await _system.ListListenersAsync(ct);
        if (!listeners.Any(listener => listener.Pid == pid)) return false;

        foreach (var root in authorizedWorkspaceRoots())
        {
            var normalizedRoot = ProcessListenersParser.NormalizePath(root);
            if (!IsSafeWorkspacePath(normalizedRoot)) continue;
            if (ProcessListenersParser.IsPathWithin(cwd, normalizedRoot)) return true;
            var worktreeMatch = ProcessListenersParser.MatchProjectForCwd(
                cwd,
                [new RuntimeContextProject(normalizedRoot, Path.GetFileName(normalizedRoot), normalizedRoot)]);
            if (worktreeMatch is not null) return true;
        }

        if (_trustDiscoveredForKill &&
            _discoveredByPid.TryGetValue(pid, out var discoveredCwd) &&
            string.Equals(discoveredCwd, cwd, StringComparison.Ordinal))
            return true;

        return false;
    }

    private bool IsSafeWorkspacePath(string normalizedPath)
    {
        if (string.IsNullOrWhiteSpace(normalizedPath) || normalizedPath == "/") return false;
        if (!string.IsNullOrEmpty(_userHome) &&
            string.Equals(normalizedPath, _userHome, StringComparison.Ordinal))
            return false;
        return true;
    }

    private void RememberDiscovered(int pid, string normalizedCwd)
    {
        if (_discoveredByPid.Count >= MaxDiscoveredEntries && !_discoveredByPid.ContainsKey(pid))
            _discoveredByPid.Clear();
        _discoveredByPid[pid] = normalizedCwd;
    }
}

internal sealed partial class UnixProcessSystem : IProcessSystem
{
    private const int SigTerm = 15;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5);

    public int OwnPid => Environment.ProcessId;
    public uint CurrentUid => geteuid();

    public async Task<IReadOnlyList<ProcessListener>> ListListenersAsync(CancellationToken ct)
    {
        if (OperatingSystem.IsLinux())
        {
            var ss = await TryRunCommandAsync("ss", ["-H", "-ltnp"], CommandTimeout, ct);
            if (ss is { Started: true } && (ss.ExitCode == 0 || !string.IsNullOrWhiteSpace(ss.StdOut)))
                return ProcessListenersParser.ParseSsTcpListeners(ss.StdOut);
        }

        var lsof = await TryRunCommandAsync("lsof", ["-nP", "-iTCP", "-sTCP:LISTEN", "-Fpcn"], CommandTimeout, ct);
        if (lsof is not { Started: true }) return [];
        if (lsof.ExitCode != 0 && string.IsNullOrWhiteSpace(lsof.StdOut)) return [];
        return ProcessListenersParser.ParseLsofTcpListeners(lsof.StdOut);
    }

    public async Task<IReadOnlyDictionary<int, string>> ReadCwdsAsync(IReadOnlyList<int> pids, CancellationToken ct)
    {
        var result = new Dictionary<int, string>();
        if (pids.Count == 0) return result;

        if (OperatingSystem.IsLinux())
        {
            foreach (var pid in pids)
            {
                ct.ThrowIfCancellationRequested();
                if (ReadLinuxProcCwd(pid) is { Length: > 0 } cwd)
                    result[pid] = cwd;
            }
            return result;
        }

        var csv = string.Join(',', pids.Select(pid => pid.ToString(CultureInfo.InvariantCulture)));
        var batch = await TryRunCommandAsync("lsof", ["-a", "-p", csv, "-d", "cwd", "-Fpn"], CommandTimeout, ct);
        if (batch is { Started: true } && !string.IsNullOrWhiteSpace(batch.StdOut))
        {
            foreach (var (pid, cwd) in ProcessListenersParser.ParseLsofCwdByPid(batch.StdOut))
                result[pid] = cwd;
        }
        return result;
    }

    public async Task<string?> ReadPreferredCommandAsync(int pid, string fallbackCommand, CancellationToken ct)
    {
        if (OperatingSystem.IsLinux())
        {
            var argv0 = await ReadLinuxProcArgv0Async(pid, ct);
            if (!string.IsNullOrWhiteSpace(argv0)) return argv0;
            var comm = await ReadLinuxProcCommAsync(pid, ct);
            if (!string.IsNullOrWhiteSpace(comm)) return comm;
        }
        return fallbackCommand;
    }

    public async Task<ProcessInspection?> InspectProcessAsync(int pid, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (OperatingSystem.IsLinux())
        {
            var status = await TryReadTextAsync($"/proc/{pid}/status", ct);
            if (status is null) return null;
            var uid = ProcessListenersParser.ParseProcStatusUid(status);
            var ppid = ProcessListenersParser.ParseProcStatusParentPid(status);
            if (uid is null || ppid is null) return null;
            var comm = await ReadLinuxProcCommAsync(pid, ct) ?? "";
            var argv0 = await ReadLinuxProcArgv0Async(pid, ct);
            var cwd = ReadLinuxProcCwd(pid);
            return new ProcessInspection(uid.Value, ppid.Value, comm, argv0, cwd);
        }

        var ps = await TryRunCommandAsync("ps", ["-p", pid.ToString(CultureInfo.InvariantCulture), "-o", "uid=,ppid=,comm="], CommandTimeout, ct);
        if (ps is not { Started: true, ExitCode: 0 }) return null;
        if (ProcessListenersParser.ParsePsIdentity(ps.StdOut) is not { } parsed) return null;
        var lsof = await TryRunCommandAsync("lsof", ["-a", "-p", pid.ToString(CultureInfo.InvariantCulture), "-d", "cwd", "-Fn"], CommandTimeout, ct);
        var lsofCwd = lsof is { Started: true } ? ProcessListenersParser.ParseLsofCwd(lsof.StdOut) : null;
        return new ProcessInspection(parsed.Uid, parsed.ParentPid, parsed.Command, ProcessListenersParser.BaseFileName(parsed.Command), lsofCwd);
    }

    public async Task<IReadOnlySet<int>> CollectAncestorsAsync(int pid, CancellationToken ct)
    {
        var ancestors = new HashSet<int>();
        if (OperatingSystem.IsLinux())
        {
            var current = pid;
            for (var hops = 0; hops < 128 && current > 1; hops++)
            {
                ct.ThrowIfCancellationRequested();
                var status = await TryReadTextAsync($"/proc/{current}/status", ct);
                if (status is null) break;
                var ppid = ProcessListenersParser.ParseProcStatusParentPid(status);
                if (ppid is null || ppid <= 0 || !ancestors.Add(ppid.Value)) break;
                current = ppid.Value;
            }
            return ancestors;
        }

        var ps = await TryRunCommandAsync("ps", ["-A", "-o", "pid=,ppid="], CommandTimeout, ct);
        if (ps is not { Started: true, ExitCode: 0 }) return ancestors;
        var parentByPid = new Dictionary<int, int>();
        foreach (var line in ps.StdOut.Split('\n'))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 2 &&
                int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var child) &&
                int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parent))
                parentByPid[child] = parent;
        }
        var cursor = pid;
        for (var hops = 0; hops < 128 && cursor > 1; hops++)
        {
            if (!parentByPid.TryGetValue(cursor, out var parent) || parent <= 0 || !ancestors.Add(parent))
                break;
            cursor = parent;
        }
        return ancestors;
    }

    public IReadOnlyList<int> Descendants(int rootPid) => ProcessGroup.Descendants(rootPid);

    public bool IsAlive(int pid) => ProcessGroup.Listed(pid);

    public (bool Ok, int Errno, string Error) SendTerm(int pid)
    {
        if (kill(pid, SigTerm) == 0) return (true, 0, "");
        var errno = Marshal.GetLastWin32Error();
        var text = errno switch
        {
            1 => "Operation not permitted",
            3 => "No such process",
            _ => $"Signal failed (errno {errno})"
        };
        return (false, errno, text);
    }

    private static string? ReadLinuxProcCwd(int pid)
    {
        try
        {
            return File.ResolveLinkTarget($"/proc/{pid}/cwd", returnFinalTarget: true)?.FullName;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task<string?> ReadLinuxProcCommAsync(int pid, CancellationToken ct)
    {
        var text = await TryReadTextAsync($"/proc/{pid}/comm", ct);
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static async Task<string?> ReadLinuxProcArgv0Async(int pid, CancellationToken ct)
    {
        try
        {
            var bytes = await File.ReadAllBytesAsync($"/proc/{pid}/cmdline", ct);
            return ProcessListenersParser.ParseProcCmdlineCommand(bytes);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task<string?> TryReadTextAsync(string path, CancellationToken ct)
    {
        try
        {
            return await File.ReadAllTextAsync(path, ct);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private sealed record CommandRunResult(bool Started, int ExitCode, string StdOut, string StdErr);

    private static async Task<CommandRunResult> TryRunCommandAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var leading = ProcessGroup.Leading(new AgentCommand(fileName, arguments, "/"));
        var info = new ProcessStartInfo(leading.FileName)
        {
            WorkingDirectory = leading.WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var arg in leading.Arguments) info.ArgumentList.Add(arg);

        Process? process;
        try
        {
            process = Process.Start(info);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException)
        {
            return new CommandRunResult(false, -1, "", error.Message);
        }
        if (process is null) return new CommandRunResult(false, -1, "", "process failed to start");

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
                return new CommandRunResult(true, process.ExitCode, outputs[0], outputs[1]);
            }
            catch (OperationCanceledException)
            {
                ProcessGroup.Kill(process.Id);
                await process.WaitForExitAsync(CancellationToken.None);
                try { await Task.WhenAll(stdoutTask, stderrTask); }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                if (ct.IsCancellationRequested) throw;
                return new CommandRunResult(true, -1, "", $"{fileName} timed out after {timeout.TotalSeconds:0}s");
            }
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    [DllImport("libc")]
    private static extern uint geteuid();
}
