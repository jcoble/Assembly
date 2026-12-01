using System.Collections.Concurrent;
using Assembly.Application.Common;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Terminal;

namespace Assembly.Infrastructure.Resources;

internal sealed record ResourceOwnerRoot(
    int RootPid,
    string Label,
    string Kind,
    string ProcessOwner,
    string? OwnedId,
    string? RootPath,
    string WorkspaceLabel,
    string? ProjectId,
    string? SessionName,
    bool CanStop);

/// <summary>
/// Live host process sampling, owned-process inventory, and verified process-tree stopping.
/// Strictly on-demand (zero background polling when closed).
/// </summary>
internal sealed partial class ResourceSampleService
{
    internal const int StopGraceSeconds = 5;

    private static readonly string[] CategoryOrder =
    [
        "Main app",
        "WebContent",
        "Networking",
        "Graphics and Media/GPU",
        "AutoFill",
        "ACP adapters/sidecars",
        "PTYs",
        "LSPs",
        "Unknown / unattributed"
    ];

    private readonly IAppDatabase _db;
    private readonly TerminalHost? _terminals;
    private readonly SessionRegistry? _sessions;
    private readonly BackgroundWork _work;
    private readonly IResourceProcessSystem _system;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, string> _workspaceLabelCache = new(StringComparer.Ordinal);
    private long _snapshotGeneration;
    private readonly Dictionary<string, CancellationTokenSource> _activeSnapshots = new(StringComparer.Ordinal);
    private readonly Lock _snapshotGate = new();

    public ResourceSampleService(
        IAppDatabase db,
        TerminalHost? terminals,
        SessionRegistry? sessions,
        BackgroundWork work,
        IResourceProcessSystem system,
        TimeProvider time)
    {
        _db = db;
        _terminals = terminals;
        _sessions = sessions;
        _work = work;
        _system = system;
        _time = time;
    }

    internal long CurrentGeneration => Volatile.Read(ref _snapshotGeneration);

    internal async Task<ResourceSampleDto> ReadSampleAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var processes = await _system.SnapshotProcessesAsync(ct);
        var byPid = IndexByPid(processes);
        var children = BuildChildrenMap(processes);
        var appRootPid = ResolveAppRootPid(byPid);
        var owners = await CollectOwnerRootsAsync(byPid, children, appRootPid, ct);

        var (sample, _) = BuildSample(byPid, children, appRootPid, owners, ct);
        return sample;
    }

    internal async Task<ResourceSampleTotalsDto> ReadTotalsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var processes = await _system.SnapshotProcessesAsync(ct);
        var byPid = IndexByPid(processes);
        var children = BuildChildrenMap(processes);
        var appRootPid = ResolveAppRootPid(byPid);
        var attributed = CollectAttributedPids(byPid, children, appRootPid);

        double cpu = 0;
        long footprint = 0;
        long rss = 0;
        foreach (var pid in attributed)
        {
            var p = MeasureFootprint(byPid[pid]);
            cpu += p.CpuPercent;
            footprint += p.PhysicalFootprintBytes;
            rss += p.RssBytes;
        }
        return new ResourceSampleTotalsDto(cpu, footprint, rss, attributed.Count, 0);
    }

    private LiveProcessInfo MeasureFootprint(LiveProcessInfo process)
    {
        var footprint = _system.MeasurePhysicalFootprintBytes(process);
        return footprint == process.PhysicalFootprintBytes
            ? process
            : process with { PhysicalFootprintBytes = footprint };
    }

    private HashSet<int> CollectAttributedPids(
        Dictionary<int, LiveProcessInfo> byPid,
        Dictionary<int, List<int>> children,
        int appRootPid)
    {
        var attributed = new HashSet<int>();

        if (_terminals is not null)
        {
            foreach (var terminal in _terminals.List())
            {
                if (terminal.ExitCode is not null || terminal.Pid <= 1 || !byPid.ContainsKey(terminal.Pid))
                    continue;
                foreach (var pid in DescendantDistances(terminal.Pid, children).Keys)
                {
                    if (byPid.ContainsKey(pid)) attributed.Add(pid);
                }
            }
        }

        if (children.TryGetValue(_system.OwnPid, out var directChildren))
        {
            foreach (var childPid in directChildren)
            {
                if (childPid == appRootPid || !byPid.TryGetValue(childPid, out var proc)) continue;
                if (!IsProviderAdapterCommand(proc.CommandLine)) continue;
                foreach (var pid in DescendantDistances(childPid, children).Keys)
                {
                    if (byPid.ContainsKey(pid)) attributed.Add(pid);
                }
            }
        }

        var addedAppDescendant = false;
        foreach (var pid in DescendantDistances(appRootPid, children).Keys)
        {
            if (!byPid.ContainsKey(pid)) continue;
            attributed.Add(pid);
            addedAppDescendant = true;
        }
        if (!addedAppDescendant && byPid.ContainsKey(_system.OwnPid))
            attributed.Add(_system.OwnPid);

        if (_system.FindAttributedXvfbPid(byPid) is { } xvfbPid && byPid.ContainsKey(xvfbPid))
            attributed.Add(xvfbPid);

        return attributed;
    }

    private static bool IsProviderAdapterCommand(string commandLine)
    {
        var cmdLower = commandLine.ToLowerInvariant();
        return cmdLower.Contains("acp", StringComparison.Ordinal) ||
            cmdLower.Contains("adapter", StringComparison.Ordinal) ||
            cmdLower.Contains("node", StringComparison.Ordinal);
    }

    private (ResourceSampleDto Sample, int[] AttributedPids) BuildSample(
        Dictionary<int, LiveProcessInfo> byPid,
        Dictionary<int, List<int>> children,
        int appRootPid,
        IReadOnlyList<ResourceOwnerRoot> owners,
        CancellationToken ct)
    {
        var claims = new Dictionary<int, (ResourceOwnerRoot Owner, int Distance)>();
        foreach (var owner in owners)
        {
            if (!byPid.ContainsKey(owner.RootPid)) continue;
            foreach (var (pid, distance) in DescendantDistances(owner.RootPid, children))
            {
                if (!claims.TryGetValue(pid, out var existing) || distance < existing.Distance)
                    claims[pid] = (owner, distance);
            }
        }

        var measured = new Dictionary<int, LiveProcessInfo>();
        LiveProcessInfo Measured(LiveProcessInfo proc)
        {
            if (measured.TryGetValue(proc.Pid, out var cached)) return cached;
            var resolved = MeasureFootprint(proc);
            measured[proc.Pid] = resolved;
            return resolved;
        }

        var sessionsByOwner = new Dictionary<ResourceOwnerRoot, List<LiveProcessInfo>>();
        foreach (var (pid, (owner, _)) in claims)
        {
            if (!byPid.TryGetValue(pid, out var p)) continue;
            if (!sessionsByOwner.TryGetValue(owner, out var list))
            {
                list = [];
                sessionsByOwner[owner] = list;
            }
            list.Add(Measured(p));
        }

        var groupsMap = new SortedDictionary<string, List<ResourceSampleSessionDto>>(StringComparer.Ordinal);
        foreach (var owner in owners)
        {
            if (!sessionsByOwner.TryGetValue(owner, out var list) || list.Count == 0) continue;
            var sortedProcs = list
                .OrderByDescending(p => p.PhysicalFootprintBytes)
                .ThenBy(p => p.Pid)
                .Select(p => new ResourceSampleProcessDto(p.Pid, p.Name, p.CpuPercent, p.PhysicalFootprintBytes, p.RssBytes))
                .ToArray();
            if (!groupsMap.TryGetValue(owner.WorkspaceLabel, out var groupSessions))
            {
                groupSessions = [];
                groupsMap[owner.WorkspaceLabel] = groupSessions;
            }
            groupSessions.Add(new ResourceSampleSessionDto(owner.OwnedId, owner.Label, owner.Kind, owner.RootPid, sortedProcs));
        }

        var groups = groupsMap
            .Select(pair => new ResourceSampleGroupDto(pair.Key, pair.Value))
            .ToArray();

        var appDescendants = DescendantDistances(appRootPid, children);
        var appPartsRaw = new List<LiveProcessInfo>();
        var appPartPids = new HashSet<int>();
        foreach (var pid in appDescendants.Keys)
        {
            if (claims.ContainsKey(pid)) continue;
            if (byPid.TryGetValue(pid, out var p) && appPartPids.Add(pid)) appPartsRaw.Add(Measured(p));
        }
        if (appPartsRaw.Count == 0 && byPid.TryGetValue(_system.OwnPid, out var selfProc) && appPartPids.Add(selfProc.Pid))
            appPartsRaw.Add(Measured(selfProc));
        if (_system.FindAttributedXvfbPid(byPid) is { } xvfbPid &&
            !claims.ContainsKey(xvfbPid) &&
            byPid.TryGetValue(xvfbPid, out var xvfbProc) &&
            appPartPids.Add(xvfbPid))
            appPartsRaw.Add(Measured(xvfbProc));

        var appParts = appPartsRaw
            .OrderBy(p => p.Pid == appRootPid ? 0 : 1)
            .ThenByDescending(p => p.PhysicalFootprintBytes)
            .ThenBy(p => p.Pid)
            .Select(p => new ResourceSampleAppPartDto(
                LabelForAppPart(p, appRootPid, _system.OwnPid),
                p.Pid,
                p.CpuPercent,
                p.PhysicalFootprintBytes,
                p.RssBytes))
            .ToArray();

        var categoryBuckets = CategoryOrder.ToDictionary(
            name => name,
            _ => (Cpu: 0.0, Footprint: 0L, Rss: 0L, Count: 0),
            StringComparer.Ordinal);

        var attributed = new HashSet<int>();
        foreach (var (pid, (owner, _)) in claims)
        {
            if (!byPid.TryGetValue(pid, out var raw)) continue;
            var p = Measured(raw);
            attributed.Add(pid);
            var category = CategoryForClaimed(owner);
            var cur = categoryBuckets[category];
            categoryBuckets[category] = (cur.Cpu + p.CpuPercent, cur.Footprint + p.PhysicalFootprintBytes, cur.Rss + p.RssBytes, cur.Count + 1);
        }

        foreach (var p in appPartsRaw)
        {
            if (!attributed.Add(p.Pid)) continue;
            var category = CategoryForAppPart(p, appRootPid);
            var cur = categoryBuckets[category];
            categoryBuckets[category] = (cur.Cpu + p.CpuPercent, cur.Footprint + p.PhysicalFootprintBytes, cur.Rss + p.RssBytes, cur.Count + 1);
        }

        var categories = CategoryOrder
            .Select(label =>
            {
                var b = categoryBuckets[label];
                return new ResourceSampleCategoryDto(label, b.Cpu, b.Footprint, b.Rss, b.Count);
            })
            .ToArray();

        double totalCpu = 0;
        long totalFootprint = 0;
        long totalRss = 0;
        foreach (var pid in attributed)
        {
            var p = Measured(byPid[pid]);
            totalCpu += p.CpuPercent;
            totalFootprint += p.PhysicalFootprintBytes;
            totalRss += p.RssBytes;
        }

        var totals = new ResourceSampleTotalsDto(totalCpu, totalFootprint, totalRss, attributed.Count, 0);
        var sidecarCount = owners.Count(o => o.ProcessOwner == "provider-sidecar");
        var diagnostics = ReadDiagnostics(sidecarCount, ct);

        var sortedAttributed = attributed.ToArray();
        Array.Sort(sortedAttributed);
        var sample = new ResourceSampleDto(
            GeneratedAtMs: _time.GetUtcNow().ToUnixTimeMilliseconds(),
            Totals: totals,
            Diagnostics: diagnostics,
            App: new ResourceSampleAppDto(appParts),
            ProcessCategories: categories,
            Groups: groups);
        return (sample, sortedAttributed);
    }

    private async Task<IReadOnlyList<ResourceOwnerRoot>> CollectOwnerRootsAsync(
        Dictionary<int, LiveProcessInfo> byPid,
        Dictionary<int, List<int>> children,
        int appRootPid,
        CancellationToken ct)
    {
        var owners = new List<ResourceOwnerRoot>();
        var claimedRoots = new HashSet<int>();

        var userCount = 0;
        var runCount = 0;
        if (_terminals is not null)
        {
            foreach (var terminal in _terminals.List().Where(t => t.ExitCode is null && t.Pid > 1).OrderBy(t => t.StartedAt))
            {
                if (!byPid.ContainsKey(terminal.Pid) || !claimedRoots.Add(terminal.Pid)) continue;
                var isRun = !string.IsNullOrWhiteSpace(terminal.Command);
                var label = isRun ? $"Run {++runCount}" : $"Terminal {++userCount}";
                var kind = isRun ? "other" : "terminal";
                var workspace = await ResolveWorkspaceLabelAsync(terminal.Cwd, ct);
                owners.Add(new ResourceOwnerRoot(
                    RootPid: terminal.Pid,
                    Label: label,
                    Kind: kind,
                    ProcessOwner: "owned-session",
                    OwnedId: terminal.Owner ?? terminal.Id,
                    RootPath: terminal.Cwd,
                    WorkspaceLabel: workspace,
                    ProjectId: null,
                    SessionName: label,
                    CanStop: true));
            }
        }

        if (children.TryGetValue(_system.OwnPid, out var directChildren))
        {
            var sidecarIndex = 0;
            foreach (var childPid in directChildren.OrderBy(p => p))
            {
                if (childPid == appRootPid || claimedRoots.Contains(childPid)) continue;
                if (!byPid.TryGetValue(childPid, out var proc)) continue;
                if (!IsProviderAdapterCommand(proc.CommandLine)) continue;

                claimedRoots.Add(childPid);
                var label = $"Provider adapter {++sidecarIndex}";
                owners.Add(new ResourceOwnerRoot(
                    RootPid: childPid,
                    Label: label,
                    Kind: "conversation",
                    ProcessOwner: "provider-sidecar",
                    OwnedId: $"adapter-{childPid}",
                    RootPath: null,
                    WorkspaceLabel: "Provider adapters",
                    ProjectId: null,
                    SessionName: label,
                    CanStop: true));
            }
        }

        return owners;
    }

    private ResourceDiagnosticsDto ReadDiagnostics(int sidecarProcesses, CancellationToken ct)
    {
        var hasEngineSession = TableExists("engine_session", ct);
        var durableRows = hasEngineSession ? QueryCount("SELECT COUNT(*) FROM engine_session", ct) : 0;
        var activeTurns = hasEngineSession ? QueryCount("SELECT COUNT(*) FROM engine_session WHERE state = 'running'", ct) : 0;
        var pendingNeeds = TableExists("engine_needs_me", ct)
            ? QueryCount("SELECT COUNT(*) FROM engine_needs_me WHERE state = 'open'", ct)
            : 0;
        var liveTools = TableExists("engine_tool_call", ct)
            ? QueryCount("SELECT COUNT(*) FROM engine_tool_call WHERE ended_ms IS NULL", ct)
            : 0;
        var openSessions = _sessions?.OpenSessions.Count() ?? 0;

        var termList = _terminals?.List() ?? [];
        var liveTerms = termList.Count(t => t.ExitCode is null);
        var userPtys = termList.Count(t => t.ExitCode is null && string.IsNullOrWhiteSpace(t.Command));
        var runConfigs = termList.Count(t => t.ExitCode is null && !string.IsNullOrWhiteSpace(t.Command));
        var exitedTerms = termList.Count(t => t.ExitCode is not null);

        var gc = GC.GetGCMemoryInfo();
        return new ResourceDiagnosticsDto(
            Conversations: new ResourceConversationDiagnosticsDto(
                DurableSessionRows: durableRows,
                LiveSessionOverlays: openSessions,
                LiveRuntimeHandles: openSessions,
                SidecarProcesses: sidecarProcesses,
                ActiveTurns: activeTurns,
                PendingPermissions: pendingNeeds,
                PendingInputs: 0,
                LiveToolCalls: liveTools,
                BackgroundWork: _work.Running,
                SuspendableSessions: Math.Max(0, openSessions - activeTurns),
                AdapterPools: sidecarProcesses),
            Database: new ResourceDatabaseDiagnosticsDto(1, 0, 0),
            Terminals: new ResourceTerminalDiagnosticsDto(
                LiveSessions: liveTerms,
                TranscriptProjections: liveTerms,
                UserPtys: userPtys,
                AgentToolPtys: 0,
                RunConfigurations: runConfigs,
                BrowserAutomations: 0,
                ExitedSessionsRetained: exitedTerms),
            Streams: new ResourceStreamDiagnosticsDto(0, 0, 0, 0),
            LanguageServers: new ResourceLanguageServerDiagnosticsDto(0),
            Browser: new ResourceBrowserDiagnosticsDto(0),
            Gc: new ResourceGcDiagnosticsDto(
                TotalMemoryBytes: GC.GetTotalMemory(forceFullCollection: false),
                HeapSizeBytes: gc.HeapSizeBytes,
                FragmentedBytes: gc.FragmentedBytes,
                TotalCommittedBytes: gc.TotalCommittedBytes,
                MemoryLoadBytes: gc.MemoryLoadBytes,
                HighMemoryLoadThresholdBytes: gc.HighMemoryLoadThresholdBytes,
                TotalAvailableMemoryBytes: gc.TotalAvailableMemoryBytes,
                PinnedObjectsCount: gc.PinnedObjectsCount,
                Gen0Collections: GC.CollectionCount(0),
                Gen1Collections: GC.CollectionCount(1),
                Gen2Collections: GC.CollectionCount(2),
                PauseTimePercentage: gc.PauseTimePercentage));
    }

    private bool TableExists(string name, CancellationToken ct) =>
        _db.QueryFirst(
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name",
            row => row.Long(0),
            ct,
            new SqlArg("$name", name)) > 0;

    private int QueryCount(string sql, CancellationToken ct) =>
        checked((int)_db.QueryFirst(sql, row => row.Long(0), ct));

    private async Task<string> ResolveWorkspaceLabelAsync(string cwd, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cwd)) return "Workspace";
        var normalized = cwd.TrimEnd('/');
        if (normalized.Length == 0) return "/";
        if (_workspaceLabelCache.TryGetValue(normalized, out var cached)) return cached;

        string? label = null;
        if (Directory.Exists(normalized))
        {
            var top = (await _system.RunGitAsync(normalized, ["rev-parse", "--show-toplevel"], ct))?.Trim();
            var common = (await _system.RunGitAsync(normalized, ["rev-parse", "--git-common-dir"], ct))?.Trim();
            if (!string.IsNullOrWhiteSpace(top))
            {
                var workspaceLeaf = Path.GetFileName(top.TrimEnd('/'));
                string? projectLeaf = null;
                if (!string.IsNullOrWhiteSpace(common))
                {
                    var fullCommon = Path.IsPathFullyQualified(common)
                        ? Path.GetFullPath(common)
                        : Path.GetFullPath(Path.Combine(normalized, common));
                    var parentDir = Path.GetDirectoryName(fullCommon.TrimEnd('/'));
                    if (!string.IsNullOrWhiteSpace(parentDir))
                        projectLeaf = Path.GetFileName(parentDir.TrimEnd('/'));
                }
                label = !string.IsNullOrWhiteSpace(projectLeaf) && !string.Equals(projectLeaf, workspaceLeaf, StringComparison.Ordinal)
                    ? $"{projectLeaf} / {workspaceLeaf}"
                    : workspaceLeaf;
            }
        }

        if (string.IsNullOrWhiteSpace(label))
        {
            var leaf = Path.GetFileName(normalized);
            var parent = Path.GetDirectoryName(normalized);
            var parentLeaf = string.IsNullOrWhiteSpace(parent) ? null : Path.GetFileName(parent.TrimEnd('/'));
            label = !string.IsNullOrWhiteSpace(parentLeaf) && !string.Equals(parentLeaf, leaf, StringComparison.Ordinal)
                ? $"{parentLeaf} / {leaf}"
                : (string.IsNullOrWhiteSpace(leaf) ? normalized : leaf);
        }

        _workspaceLabelCache[normalized] = label;
        return label;
    }

    private static string LabelForAppPart(LiveProcessInfo process, int appRootPid, int ownPid)
    {
        if (process.Pid == appRootPid) return "Main process";
        if (process.Pid == ownPid) return "Backend service";
        if (process.Name == "com.apple.WebKit.WebContent") return "Web content";
        if (process.Name == "com.apple.WebKit.Networking") return "Networking";
        if (process.Name == "com.apple.WebKit.GPU") return "Graphics and Media";
        if (string.Equals(process.Name, "Xvfb", StringComparison.OrdinalIgnoreCase)) return "Display server (Xvfb)";
        var lower = process.Name.ToLowerInvariant();
        if (lower.Contains("webview", StringComparison.Ordinal) ||
            lower.Contains("webkit", StringComparison.Ordinal) ||
            lower.Contains("renderer", StringComparison.Ordinal))
            return "Webview / renderer";
        if (lower.Contains("node", StringComparison.Ordinal) ||
            lower.Contains("acp", StringComparison.Ordinal) ||
            lower.Contains("adapter", StringComparison.Ordinal))
            return "ACP bridge / node";
        return string.IsNullOrWhiteSpace(process.Name) ? "App helper" : $"App helper / {process.Name}";
    }

    private static string CategoryForClaimed(ResourceOwnerRoot owner)
    {
        if (owner.Kind == "conversation") return "ACP adapters/sidecars";
        if (owner.Kind == "terminal" || owner.Label.StartsWith("Agent tool ", StringComparison.Ordinal)) return "PTYs";
        if (owner.Label.EndsWith(" language server", StringComparison.Ordinal)) return "LSPs";
        return "Unknown / unattributed";
    }

    private static string CategoryForAppPart(LiveProcessInfo process, int appRootPid)
    {
        if (process.Pid == appRootPid) return "Main app";
        return process.Name switch
        {
            "com.apple.WebKit.WebContent" => "WebContent",
            "com.apple.WebKit.Networking" => "Networking",
            "com.apple.WebKit.GPU" => "Graphics and Media/GPU",
            "AutoFillPanelService" or "com.apple.AutoFillPanel" => "AutoFill",
            _ when process.Name.StartsWith("WebKitWebProces", StringComparison.Ordinal) => "WebContent",
            _ when process.Name.StartsWith("WebKitNetworkPr", StringComparison.Ordinal) => "Networking",
            _ when string.Equals(process.Name, "Xvfb", StringComparison.OrdinalIgnoreCase) => "Graphics and Media/GPU",
            _ => "Unknown / unattributed"
        };
    }
}
