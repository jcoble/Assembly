using Assembly.Application.Common;
using Assembly.Application.Common.Calls;

namespace Assembly.Infrastructure.Resources;

/// <summary>
/// Discovers and safely stops Playwright browser/daemon/server/MCP processes by exact PID verification.
/// Never touches the user's normal Chrome, Assembly itself, ancestor processes, or unowned PGID siblings.
/// </summary>
internal sealed class PlaywrightProcessService
{
    private static readonly TimeSpan StopGrace = TimeSpan.FromMilliseconds(800);

    private readonly IResourceProcessSystem _system;
    private readonly BackgroundWork _work;
    private readonly TimeProvider _time;

    public PlaywrightProcessService(IResourceProcessSystem system, BackgroundWork work, TimeProvider time)
    {
        _system = system;
        _work = work;
        _time = time;
    }

    internal async Task<IReadOnlyList<PlaywrightSessionInfoDto>> ListSessionsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var processes = await _system.SnapshotProcessesAsync(ct);
        var protectedPids = CollectProtectedPids(processes, _system.OwnPid);
        return GroupPlaywrightProcesses(processes, protectedPids);
    }

    internal async Task<PlaywrightCleanupResultDto> KillSessionAsync(int pgid, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var sessions = await ListSessionsAsync(ct);
        var target = pgid > 0
            ? sessions.FirstOrDefault(s => s.Pgid == pgid && s.Pids.Count > 0)
            : null;
        if (target is null)
            throw new CallFailed(
                $"No Playwright session is running in process group {pgid}, so nothing was stopped.",
                "no_playwright_session");

        return StopSessions([target], ct);
    }

    internal async Task<PlaywrightCleanupResultDto> KillAllSessionsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var sessions = await ListSessionsAsync(ct);
        if (sessions.Count == 0)
            return new PlaywrightCleanupResultDto([], [], []);

        return StopSessions(sessions, ct);
    }

    private PlaywrightCleanupResultDto StopSessions(
        IReadOnlyList<PlaywrightSessionInfoDto> targets,
        CancellationToken ct)
    {
        var terminatedPgids = new List<int>();
        var terminatedPids = new List<int>();
        var failures = new List<PlaywrightCleanupFailureDto>();

        foreach (var session in targets)
        {
            ct.ThrowIfCancellationRequested();
            var anySignaled = false;
            foreach (var pid in session.Pids)
            {
                ct.ThrowIfCancellationRequested();
                if (pid <= 1 || pid == _system.OwnPid)
                {
                    failures.Add(new PlaywrightCleanupFailureDto(session.Pgid, pid, $"Refusing to signal unsafe process {pid}."));
                    continue;
                }
                var signal = _system.SendSignal(pid, UnixResourceProcessSystem.SigTerm);
                if (signal.Ok)
                {
                    terminatedPids.Add(pid);
                    anySignaled = true;
                }
                else if (signal.Errno != 3)
                {
                    failures.Add(new PlaywrightCleanupFailureDto(session.Pgid, pid, signal.Error));
                }
            }
            if (anySignaled) terminatedPgids.Add(session.Pgid);
        }

        if (terminatedPids.Count > 0)
        {
            var expectedSet = terminatedPids.ToHashSet();
            _work.Start("playwright-stop-grace", async graceCt =>
            {
                await Task.Delay(StopGrace, _time, graceCt);
                var remaining = await ListSessionsAsync(graceCt);
                foreach (var session in remaining)
                {
                    foreach (var pid in session.Pids)
                    {
                        graceCt.ThrowIfCancellationRequested();
                        if (!expectedSet.Contains(pid) || pid <= 1 || pid == _system.OwnPid) continue;
                        _system.SendSignal(pid, UnixResourceProcessSystem.SigKill);
                    }
                }
            });
        }

        return new PlaywrightCleanupResultDto(terminatedPgids, terminatedPids, failures);
    }

    internal static IReadOnlyList<PlaywrightSessionInfoDto> GroupPlaywrightProcesses(
        IReadOnlyList<LiveProcessInfo> processes,
        HashSet<int> protectedPids)
    {
        var byPgid = new SortedDictionary<int, List<PlaywrightProcessInfoDto>>();
        foreach (var process in processes)
        {
            if (process.Pid <= 1 || protectedPids.Contains(process.Pid)) continue;
            var label = ClassifyPlaywrightLabel(process.Name, process.CommandLine);
            if (label is null) continue;

            var info = new PlaywrightProcessInfoDto(
                Pid: process.Pid,
                Pgid: process.Pgid,
                Name: DisplayName(process.CommandLine),
                Label: label,
                Elapsed: process.ElapsedText,
                Command: process.CommandLine,
                Args: process.CommandLine);

            if (!byPgid.TryGetValue(process.Pgid, out var list))
            {
                list = [];
                byPgid[process.Pgid] = list;
            }
            list.Add(info);
        }

        var result = new List<PlaywrightSessionInfoDto>(byPgid.Count);
        foreach (var (pgid, list) in byPgid)
        {
            list.Sort((a, b) => a.Pid.CompareTo(b.Pid));
            var groupLabel = list.FirstOrDefault(p => !string.Equals(p.Label, "Playwright browser", StringComparison.Ordinal))?.Label
                ?? list[0].Label
                ?? "Playwright session";
            result.Add(new PlaywrightSessionInfoDto(
                Pgid: pgid,
                Label: groupLabel,
                Pids: list.Select(p => p.Pid).ToArray(),
                Processes: list));
        }
        return result;
    }

    internal static string? ClassifyPlaywrightLabel(string command, string args)
    {
        var combined = $"{command} {args}";
        var tokens = combined.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return null;

        // 1. Playwright CLI daemon
        foreach (var rawToken in tokens)
        {
            var token = rawToken.Replace('\\', '/');
            if (token.EndsWith("/cliDaemon.js", StringComparison.Ordinal) &&
                (token.Contains("/node_modules/playwright-core/", StringComparison.Ordinal) ||
                 token.Contains("/node_modules/playwright/", StringComparison.Ordinal) ||
                 token.Contains("/node_modules/@playwright/", StringComparison.Ordinal)))
                return "Playwright CLI daemon";
        }

        // 2. Playwright CLI server
        var hasPlaywrightCliJs = false;
        var hasRunCliServer = false;
        foreach (var rawToken in tokens)
        {
            var token = rawToken.Replace('\\', '/');
            if (token.EndsWith("/node_modules/playwright/cli.js", StringComparison.Ordinal))
                hasPlaywrightCliJs = true;
            if (string.Equals(rawToken, "run-cli-server", StringComparison.Ordinal))
                hasRunCliServer = true;
        }
        if (hasPlaywrightCliJs && hasRunCliServer) return "Playwright CLI server";

        // 3. Playwright MCP
        foreach (var rawToken in tokens)
        {
            var leaf = LeafName(rawToken);
            if (string.Equals(leaf, "playwright-mcp", StringComparison.Ordinal) ||
                string.Equals(leaf, "playwright-mcp.js", StringComparison.Ordinal))
                return "Playwright MCP";
        }

        // 4. Playwright-owned Chrome/Chromium browser (never user's own Chrome!)
        if (LooksLikeChromeCommand(command, args) && HasPlaywrightProfileArg(tokens))
            return "Playwright browser";

        return null;
    }

    private static bool LooksLikeChromeCommand(string command, string args)
    {
        var cmdLower = command.ToLowerInvariant();
        if (cmdLower.Contains("chrome", StringComparison.Ordinal) ||
            cmdLower.Contains("chromium", StringComparison.Ordinal))
            return true;
        var argsLower = args.ToLowerInvariant();
        return argsLower.Contains("google chrome", StringComparison.Ordinal) ||
               argsLower.Contains("chromium", StringComparison.Ordinal);
    }

    private static bool HasPlaywrightProfileArg(string[] tokens)
    {
        const string Prefix = "--user-data-dir=";
        foreach (var token in tokens)
        {
            if (!token.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            var dirValue = token[Prefix.Length..].Trim('"', '\'');
            var leaf = LeafName(dirValue);
            if (leaf.StartsWith("playwright_chromiumdev_profile-", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string DisplayName(string args)
    {
        if (args.Contains("Google Chrome", StringComparison.Ordinal)) return "Google Chrome";
        if (args.Contains("Chromium", StringComparison.Ordinal)) return "Chromium";
        if (args.Contains("playwright-mcp", StringComparison.Ordinal)) return "playwright-mcp";
        if (args.Contains("cliDaemon.js", StringComparison.Ordinal)) return "cliDaemon.js";
        if (args.Contains("playwright/cli.js", StringComparison.Ordinal)) return "playwright/cli.js";
        var first = args.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        var leaf = LeafName(first);
        return string.IsNullOrWhiteSpace(leaf) ? "process" : leaf;
    }

    private static string LeafName(string token)
    {
        var normalized = token.Replace('\\', '/').TrimEnd('/');
        var slash = normalized.LastIndexOf('/');
        return slash >= 0 ? normalized[(slash + 1)..] : normalized;
    }

    private static HashSet<int> CollectProtectedPids(IReadOnlyList<LiveProcessInfo> processes, int ownPid)
    {
        var byPid = new Dictionary<int, int>(processes.Count);
        foreach (var p in processes) byPid[p.Pid] = p.Ppid;
        var set = new HashSet<int> { 0, 1, ownPid };
        var cursor = ownPid;
        for (var hops = 0; hops < 128 && cursor > 1; hops++)
        {
            if (!byPid.TryGetValue(cursor, out var ppid) || ppid <= 0 || !set.Add(ppid)) break;
            cursor = ppid;
        }
        return set;
    }
}
