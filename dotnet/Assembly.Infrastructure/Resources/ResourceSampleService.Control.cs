using Assembly.Application.Common.Calls;

namespace Assembly.Infrastructure.Resources;

internal sealed partial class ResourceSampleService
{
    internal long CancelSnapshots()
    {
        var next = Interlocked.Increment(ref _snapshotGeneration);
        List<CancellationTokenSource> toCancel;
        lock (_snapshotGate)
        {
            toCancel = [.. _activeSnapshots.Values];
            _activeSnapshots.Clear();
        }
        foreach (var cts in toCancel)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        return next;
    }

    internal void CancelForConnection(string connection)
    {
        CancellationTokenSource? active;
        lock (_snapshotGate)
        {
            _activeSnapshots.Remove(connection, out active);
        }
        if (active is null) return;
        try { active.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal async Task<ResourceStopReceiptDto> StopProcessTreeAsync(
        ResourceStopProcessTreeArgs args,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (args.RootPid <= 1)
            throw new CallFailed($"Refusing to stop system PID {args.RootPid}.", "protected_pid");

        var processes = await _system.SnapshotProcessesAsync(ct);
        var byPid = IndexByPid(processes);
        var children = BuildChildrenMap(processes);
        var appRootPid = ResolveAppRootPid(byPid);
        var protectedPids = CollectProtectedPids(byPid, appRootPid);

        if (protectedPids.Contains(args.RootPid))
            throw new CallFailed($"Refusing to stop protected application or ancestor PID {args.RootPid}.", "protected_pid");
        if (!byPid.ContainsKey(args.RootPid))
            throw new CallFailed($"Process {args.RootPid} is no longer running.", "root_gone");

        var owners = await CollectOwnerRootsAsync(byPid, children, appRootPid, ct);
        var matchedOwner = FindClosestOwnerForPid(args.RootPid, owners, children);
        if (matchedOwner is null || !matchedOwner.CanStop)
            throw new CallFailed($"Process {args.RootPid} does not belong to an owned stoppable session.", "unowned_root");

        if (!string.IsNullOrWhiteSpace(args.OwnedId) &&
            !string.IsNullOrWhiteSpace(matchedOwner.OwnedId) &&
            !string.Equals(args.OwnedId.Trim(), matchedOwner.OwnedId, StringComparison.Ordinal))
            throw new CallFailed("Process owner identity changed since the list was read.", "owner_mismatch");

        var distances = DescendantDistances(args.RootPid, children);
        foreach (var pid in distances.Keys)
            if (protectedPids.Contains(pid))
                throw new CallFailed($"Target process tree includes protected PID {pid}.", "protected_pid");

        var alreadyGone = new List<int>();
        if (args.ExpectedPids is { Count: > 0 })
        {
            foreach (var expected in args.ExpectedPids.Distinct())
            {
                if (expected <= 0) continue;
                if (!byPid.ContainsKey(expected))
                {
                    alreadyGone.Add(expected);
                }
                else if (!distances.ContainsKey(expected))
                {
                    throw new CallFailed(
                        $"PID {expected} is still running outside the verified process tree of PID {args.RootPid}. Refresh and retry.",
                        "requested_outside_tree");
                }
            }
            alreadyGone.Sort();
        }

        // Deepest-first so child workers terminate before parents can respawn them.
        var orderedTargets = distances
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key)
            .Select(pair => pair.Key)
            .ToList();

        var stopped = new List<int>();
        var targetSnapshots = new Dictionary<int, string>();
        foreach (var pid in orderedTargets)
        {
            ct.ThrowIfCancellationRequested();
            if (byPid.TryGetValue(pid, out var info))
                targetSnapshots[pid] = info.CommandLine;
            var signal = _system.SendSignal(pid, UnixResourceProcessSystem.SigTerm);
            if (signal.Ok)
            {
                stopped.Add(pid);
            }
            else if (signal.Errno == 3 && !alreadyGone.Contains(pid))
            {
                alreadyGone.Add(pid);
            }
        }

        alreadyGone.Sort();
        if (stopped.Count == 0)
            throw new CallFailed($"No running processes under PID {args.RootPid} could be signaled.", "stop_failed");

        // Track the 5-second SIGKILL follow-up through BackgroundWork so shutdown cancels it cleanly.
        _work.Start("resource-stop-grace", async graceCt =>
        {
            await Task.Delay(TimeSpan.FromSeconds(StopGraceSeconds), _time, graceCt);
            var after = await _system.SnapshotProcessesAsync(graceCt);
            var afterByPid = IndexByPid(after);
            foreach (var pid in stopped)
            {
                graceCt.ThrowIfCancellationRequested();
                if (!afterByPid.TryGetValue(pid, out var current)) continue;
                if (targetSnapshots.TryGetValue(pid, out var expectedCmd) &&
                    !string.Equals(current.CommandLine, expectedCmd, StringComparison.Ordinal))
                    continue;
                _system.SendSignal(pid, UnixResourceProcessSystem.SigKill);
            }
        });

        var message = stopped.Count == 1
            ? $"Sent SIGTERM to PID {stopped[0]}. Force-quit follows in {StopGraceSeconds}s if needed."
            : $"Sent SIGTERM to {stopped.Count} processes under PID {args.RootPid}. Force-quit follows in {StopGraceSeconds}s if needed.";

        return new ResourceStopReceiptDto(
            Action: "stop-resource-process-tree",
            RootPid: args.RootPid,
            OwnedId: matchedOwner.OwnedId ?? args.OwnedId,
            Signal: "SIGTERM",
            FollowUpSignal: "SIGKILL",
            GraceSeconds: StopGraceSeconds,
            StoppedPids: stopped,
            AlreadyGonePids: alreadyGone,
            Message: message);
    }

    internal async Task<ResourceSnapshotDto> ReadSnapshotAsync(string connection, CancellationToken ct)
    {
        var generation = Interlocked.Increment(ref _snapshotGeneration);
        using var localCancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        RegisterActiveSnapshot(connection, localCancel);
        try
        {
            return await ReadSnapshotAtGenerationAsync(generation, localCancel.Token);
        }
        finally
        {
            ClearActiveSnapshot(connection, localCancel);
        }
    }

    internal async Task<ResourceCommandReceiptDto> StopOwnedResourceAsync(
        ResourceStopOwnedArgs args,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var currentGen = Volatile.Read(ref _snapshotGeneration);
        if (args.ExpectedGeneration != currentGen)
            throw new CallFailed("Resource snapshot is stale. Refresh and try again.", "stale_snapshot");
        if (args.Pid <= 1)
            throw new CallFailed($"Refusing to stop system PID {args.Pid}.", "protected_pid");

        var snapshot = await ReadSnapshotAtGenerationAsync(currentGen, ct);
        if (Volatile.Read(ref _snapshotGeneration) != currentGen)
            throw new CallFailed("Resource snapshot changed while validating stop.", "stale_snapshot");

        var process = snapshot.Processes.FirstOrDefault(p => p.Pid == args.Pid)
            ?? throw new CallFailed($"Process {args.Pid} is not in the owned resource inventory.", "not_owned");

        if (!process.CanStop || string.Equals(process.Owner, "external", StringComparison.Ordinal))
            throw new CallFailed($"Process {args.Pid} cannot be stopped from Resource Manager.", "protected_pid");
        if (args.ExpectedPgid is { } expectedPgid && process.Pgid != expectedPgid)
            throw new CallFailed("Process group changed since the snapshot was taken.", "process_group_changed");
        if (args.OwnerId is not null && !string.Equals(args.OwnerId, process.OwnerId, StringComparison.Ordinal))
            throw new CallFailed("Process owner changed since the snapshot was taken.", "owner_mismatch");
        if (args.ExpectedRoot is not null && !string.Equals(args.ExpectedRoot, process.Root, StringComparison.Ordinal))
            throw new CallFailed("Process workspace root changed since the snapshot was taken.", "root_mismatch");

        var processes = await _system.SnapshotProcessesAsync(ct);
        var byPid = IndexByPid(processes);
        var appRootPid = ResolveAppRootPid(byPid);
        var protectedPids = CollectProtectedPids(byPid, appRootPid);
        if (protectedPids.Contains(args.Pid))
            throw new CallFailed($"Refusing to stop protected application PID {args.Pid}.", "protected_pid");

        var signal = _system.SendSignal(process.Pid, UnixResourceProcessSystem.SigTerm);
        if (!signal.Ok)
            throw new CallFailed($"Could not signal PID {process.Pid}: {signal.Error}", "stop_failed");

        return new ResourceCommandReceiptDto(
            Action: "stop-owned-resource",
            Pid: process.Pid,
            Pgid: process.Pgid,
            Owner: process.Owner,
            OwnerId: process.OwnerId,
            RegistryGeneration: currentGen,
            Signal: "SIGTERM");
    }

    private async Task<ResourceSnapshotDto> ReadSnapshotAtGenerationAsync(long generation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var processes = await _system.SnapshotProcessesAsync(ct);
        var listeningPorts = await _system.ListeningPortsByPidAsync(ct);
        if (Volatile.Read(ref _snapshotGeneration) != generation)
            throw new OperationCanceledException("Resource inventory cancelled.");

        var byPid = IndexByPid(processes);
        var children = BuildChildrenMap(processes);
        var appRootPid = ResolveAppRootPid(byPid);
        var owners = await CollectOwnerRootsAsync(byPid, children, appRootPid, ct);

        var claimed = new Dictionary<int, ResourceOwnerRoot>();
        foreach (var owner in owners)
        {
            if (!byPid.ContainsKey(owner.RootPid)) continue;
            foreach (var pid in DescendantDistances(owner.RootPid, children).Keys)
                claimed.TryAdd(pid, owner);
        }

        var rows = new List<ResourceProcessDto>(claimed.Count);
        double totalCpu = 0;
        long totalRss = 0;
        foreach (var (pid, owner) in claimed.OrderBy(pair => pair.Key))
        {
            if (!byPid.TryGetValue(pid, out var raw)) continue;
            var p = MeasureFootprint(raw);
            var ports = listeningPorts.TryGetValue(pid, out var found) ? found : [];
            var rssOrFootprint = OperatingSystem.IsMacOS() ? p.PhysicalFootprintBytes : p.RssBytes;
            totalCpu += p.CpuPercent;
            totalRss += rssOrFootprint;
            rows.Add(new ResourceProcessDto(
                Pid: p.Pid,
                Ppid: p.Ppid,
                Pgid: p.Pgid,
                CpuPercent: p.CpuPercent,
                RssBytes: rssOrFootprint,
                ElapsedSeconds: p.ElapsedSeconds,
                User: p.User,
                Command: p.CommandLine,
                ListeningPorts: ports,
                Owner: owner.ProcessOwner,
                OwnerId: owner.OwnedId,
                Root: owner.RootPath,
                RegistryGeneration: generation,
                CanStop: owner.CanStop && p.Pid != _system.OwnPid && p.Pid != appRootPid,
                ProjectId: owner.ProjectId,
                WorkspaceId: owner.WorkspaceLabel,
                SessionName: owner.SessionName ?? owner.Label));
        }

        if (Volatile.Read(ref _snapshotGeneration) != generation)
            throw new OperationCanceledException("Resource inventory cancelled.");

        return new ResourceSnapshotDto(
            Generation: generation,
            CapturedAtMs: _time.GetUtcNow().ToUnixTimeMilliseconds(),
            Processes: rows,
            TotalCpuPercent: totalCpu,
            TotalRssBytes: totalRss);
    }

    private int ResolveAppRootPid(Dictionary<int, LiveProcessInfo> byPid)
    {
        var own = _system.OwnPid;
        if (byPid.TryGetValue(own, out var self) &&
            self.Ppid > 1 &&
            byPid.TryGetValue(self.Ppid, out var parent) &&
            parent.CommandLine.Contains("assembly-desktop", StringComparison.OrdinalIgnoreCase))
            return parent.Pid;
        return own;
    }

    private HashSet<int> CollectProtectedPids(Dictionary<int, LiveProcessInfo> byPid, int appRootPid)
    {
        var set = new HashSet<int> { 0, 1, _system.OwnPid, appRootPid };
        if (_system.FindAttributedXvfbPid(byPid) is { } xvfbPid) set.Add(xvfbPid);
        var cursor = _system.OwnPid;
        for (var hops = 0; hops < 128 && cursor > 1; hops++)
        {
            if (!byPid.TryGetValue(cursor, out var info) || info.Ppid <= 0 || !set.Add(info.Ppid)) break;
            cursor = info.Ppid;
        }
        return set;
    }

    private static ResourceOwnerRoot? FindClosestOwnerForPid(
        int targetPid,
        IReadOnlyList<ResourceOwnerRoot> owners,
        Dictionary<int, List<int>> children)
    {
        ResourceOwnerRoot? best = null;
        var bestDist = int.MaxValue;
        foreach (var owner in owners)
        {
            var dist = DescendantDistances(owner.RootPid, children);
            if (dist.TryGetValue(targetPid, out var d) && d < bestDist)
            {
                best = owner;
                bestDist = d;
            }
        }
        return best;
    }

    private static Dictionary<int, LiveProcessInfo> IndexByPid(IReadOnlyList<LiveProcessInfo> processes)
    {
        var map = new Dictionary<int, LiveProcessInfo>(processes.Count);
        foreach (var p in processes) map[p.Pid] = p;
        return map;
    }

    private static Dictionary<int, List<int>> BuildChildrenMap(IReadOnlyList<LiveProcessInfo> processes)
    {
        var map = new Dictionary<int, List<int>>();
        foreach (var p in processes)
        {
            if (!map.TryGetValue(p.Ppid, out var list))
            {
                list = [];
                map[p.Ppid] = list;
            }
            list.Add(p.Pid);
        }
        foreach (var list in map.Values) list.Sort();
        return map;
    }

    private static Dictionary<int, int> DescendantDistances(int rootPid, Dictionary<int, List<int>> children)
    {
        var result = new Dictionary<int, int> { [rootPid] = 0 };
        var queue = new Queue<int>();
        queue.Enqueue(rootPid);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            var nextDist = result[current] + 1;
            if (!children.TryGetValue(current, out var kids)) continue;
            foreach (var kid in kids)
            {
                if (result.TryAdd(kid, nextDist))
                    queue.Enqueue(kid);
            }
        }
        return result;
    }

    private void RegisterActiveSnapshot(string connection, CancellationTokenSource cts)
    {
        CancellationTokenSource? previous;
        lock (_snapshotGate)
        {
            _activeSnapshots.TryGetValue(connection, out previous);
            _activeSnapshots[connection] = cts;
        }
        if (previous is not null)
        {
            try { previous.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void ClearActiveSnapshot(string connection, CancellationTokenSource cts)
    {
        lock (_snapshotGate)
        {
            if (_activeSnapshots.TryGetValue(connection, out var current) && ReferenceEquals(current, cts))
                _activeSnapshots.Remove(connection);
        }
    }
}
