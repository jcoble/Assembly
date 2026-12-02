using Assembly.Application.Common;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Infrastructure.Remote.Install;

namespace Assembly.Infrastructure.Updates;

/// <summary>
/// Two-Track Update Orchestrator:
/// Track 1 (when autoUpdateTools is enabled): updates enabled + installed ACP adapters side-by-side (zero restart via reloadAgents)
/// and updates idle built-in CLIs per (machine, provider), deferring busy providers until idle via events (no polling timers).
/// Track 2 (when autoDownloadUpdates is enabled): stages desktop .app and connected remote backend packages silently in background
/// without auto-restarting remotes; applies only via <c>updates/applyAll</c> guarded by <see cref="ProviderSafetyService"/> and <see cref="ApplyBarrier"/>.
/// </summary>
internal sealed class TwoTrackUpdateCoordinator
{
    private readonly MachineStatus _status;
    private readonly ProviderSafetyService _safety;
    private readonly ApplyBarrier _barrier;
    private readonly BackgroundWork _work;
    private readonly TextWriter _log;
    private readonly Func<bool> _autoUpdateToolsEnabled;
    private readonly Func<bool> _autoDownloadUpdatesEnabled;
    private readonly Func<string, bool> _isProviderProvisionedAndEnabled;
    private readonly Func<string?, string, CancellationToken, Task<bool>> _isProviderDisabledOrHeld;
    private readonly Func<string?, ToolsBehind, Action<string>, CancellationToken, Task> _updateAdaptersSideBySideAsync;
    private readonly Func<string?, string, string, CancellationToken, Task<string?>> _updateSingleCliAsync;
    private readonly Func<string, Action<string>, CancellationToken, Task<StagedRemoteRelease>> _stageRemoteBackendAsync;
    private readonly Func<string, StagedRemoteRelease, Action<string>, CancellationToken, Task> _applyStagedRemoteAsync;
    private readonly Func<string, Action<string>, CancellationToken, Task> _stageDesktopAsync;
    private readonly Func<Action<string>, CancellationToken, Task> _restartDesktopAsync;
    private readonly Func<string?> _desktopReadyVersion;
    private readonly bool _canStageDesktop;
    private readonly Action<string?> _recheckMachine;
    private readonly UpdateProgress _progress;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, StagedRemoteRelease> _stagedRemotes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (CancellationTokenSource Cts, string Version)> _activeStages = new(StringComparer.Ordinal);
    private readonly HashSet<string> _cancelledStageKeys = new(StringComparer.Ordinal);
    private sealed record DeferredCli(string TargetVersion, bool HasActiveSessionBlockers);

    private readonly Dictionary<(string Machine, string Provider), DeferredCli> _deferredClis = [];
    private readonly HashSet<(string Machine, string Provider)> _activeCliUpdates = [];
    private readonly HashSet<string> _activeAdapterUpdates = new(StringComparer.Ordinal);
    private bool _waitApplyActive;
    private string? _waitApplyScope;
    private bool _waitApplyAllowTerminals;
    private bool _track1Running;
    private int _applyInProgress;

    internal TwoTrackUpdateCoordinator(
        MachineStatus status,
        ProviderSafetyService safety,
        ApplyBarrier barrier,
        UpdateProgress progress,
        BackgroundWork work,
        TextWriter log,
        Func<bool> autoUpdateToolsEnabled,
        Func<bool> autoDownloadUpdatesEnabled,
        Func<string, bool> isProviderProvisionedAndEnabled,
        Func<string?, string, CancellationToken, Task<bool>> isProviderDisabledOrHeld,
        Func<string?, ToolsBehind, Action<string>, CancellationToken, Task> updateAdaptersSideBySideAsync,
        Func<string?, string, string, CancellationToken, Task<string?>> updateSingleCliAsync,
        Func<string, Action<string>, CancellationToken, Task<StagedRemoteRelease>> stageRemoteBackendAsync,
        Func<string, StagedRemoteRelease, Action<string>, CancellationToken, Task> applyStagedRemoteAsync,
        Func<string, Action<string>, CancellationToken, Task> stageDesktopAsync,
        Func<Action<string>, CancellationToken, Task> restartDesktopAsync,
        Func<string?> desktopReadyVersion,
        Action<string?> recheckMachine,
        bool canStageDesktop = true)
    {
        _status = status;
        _safety = safety;
        _barrier = barrier;
        _progress = progress;
        _work = work;
        _log = log;
        _autoUpdateToolsEnabled = autoUpdateToolsEnabled;
        _autoDownloadUpdatesEnabled = autoDownloadUpdatesEnabled;
        _isProviderProvisionedAndEnabled = isProviderProvisionedAndEnabled;
        _isProviderDisabledOrHeld = isProviderDisabledOrHeld;
        _updateAdaptersSideBySideAsync = updateAdaptersSideBySideAsync;
        _updateSingleCliAsync = updateSingleCliAsync;
        _stageRemoteBackendAsync = stageRemoteBackendAsync;
        _applyStagedRemoteAsync = applyStagedRemoteAsync;
        _stageDesktopAsync = stageDesktopAsync;
        _restartDesktopAsync = restartDesktopAsync;
        _desktopReadyVersion = desktopReadyVersion;
        _recheckMachine = recheckMachine;
        _canStageDesktop = canStageDesktop;
    }

    internal void AfterCheck(string? machine, bool reachable, IReadOnlyList<UpdateItem> items)
    {
        var enriched = AnnotateItems(machine, items);
        _status.Updates(machine, enriched);

        if (machine is not null && !reachable) return;

        // Track 2: background stage-only downloads (zero auto-restart).
        if (_autoDownloadUpdatesEnabled())
        {
            if (machine is null)
            {
                var desktop = enriched.FirstOrDefault(i => i.Kind == "desktop" && i.State == UpdateItem.Behind && i.Wanted is not null);
                if (_canStageDesktop && desktop?.Wanted is { } appVer && _desktopReadyVersion() != appVer)
                    TryStartStage(null, appVer);
            }
            else
            {
                var backend = enriched.FirstOrDefault(i => i.Kind == "backend" && i.State == UpdateItem.Behind && i.Wanted is not null);
                if (backend?.Wanted is { } backendVer)
                    TryStartStage(machine, backendVer);
            }
        }

        // Track 1: automatic startup & remote welcome tool updates (enabled + installed only).
        if (_autoUpdateToolsEnabled())
            StartTrack1(machine, enriched);
    }

    internal async Task<ApplyPreviewReply> ApplyPreviewAsync(string? targetMachine, CancellationToken ct)
    {
        var staged = SnapshotStagedTargets();
        return await _safety.BuildApplyPreviewAsync(targetMachine, staged, ct);
    }

    internal async Task<ApplyAllReply> ApplyAllAsync(ApplyAllArgs args, CancellationToken ct)
    {
        var mode = args.Mode is "now_if_idle" or "wait_idle" or "idle_only" ? args.Mode : throw new CallFailed("Invalid apply mode.", "bad_args");
        var scope = string.IsNullOrEmpty(args.Machine) || args.Machine == "local" ? (args.Machine == "local" ? "local" : null) : args.Machine;
        var staged = SnapshotStagedTargets();
        if (staged.Count == 0)
            return new ApplyAllReply(false, Reason: "no_staged_updates");

        var preview = await _safety.BuildApplyPreviewAsync(scope, staged, ct);
        if (preview.Machines is null or { Count: 0 })
            return new ApplyAllReply(false, Reason: "no_staged_updates");

        var hasAgentBlockers = preview.ActiveAgentSessions.Count > 0;
        var hasTerminalsOnly = !hasAgentBlockers && preview.OpenTerminals.Count > 0;

        if (!preview.CanApplyImmediately)
        {
            if (mode == "wait_idle")
            {
                lock (_gate)
                {
                    _waitApplyActive = true;
                    _waitApplyScope = scope;
                    _waitApplyAllowTerminals = args.AllowCloseTerminals;
                }
                foreach (var item in _status.Items)
                    if (item.ApplyWaitingIdle) _status.SetApplyWaiting(item.Name, false, 0);
                var busyCount = preview.ActiveAgentSessions.Count + (args.AllowCloseTerminals ? 0 : preview.OpenTerminals.Count);
                foreach (var machineInfo in preview.Machines.Where(m => !m.Idle))
                    _status.SetApplyWaiting(machineInfo.Machine == "local" ? null : machineInfo.Machine, true, busyCount);
                return new ApplyAllReply(false, WaitingIdle: true, ActiveCount: busyCount,
                    DeferredMachines: preview.BusyStagedMachines, Reason: hasAgentBlockers ? "active_sessions_running" : "open_terminals");
            }
            if (mode == "now_if_idle")
            {
                if (hasTerminalsOnly && args.AllowCloseTerminals)
                {
                    // Explicit user approval to close open terminals before applying.
                }
                else
                {
                    return new ApplyAllReply(false, WaitingIdle: false,
                        ActiveCount: preview.ActiveAgentSessions.Count + preview.OpenTerminals.Count,
                        DeferredMachines: preview.BusyStagedMachines,
                        Reason: hasAgentBlockers ? "active_sessions_running" : "open_terminals");
                }
            }
        }

        List<(string Machine, string? StagedVersion)> targetsToApply;
        if (mode == "idle_only")
        {
            var idleSet = new HashSet<string>(preview.IdleStagedMachines, StringComparer.Ordinal);
            if (args.AllowCloseTerminals)
            {
                foreach (var m in preview.Machines.Where(x => x.ActiveSessionCount == 0))
                    idleSet.Add(m.Machine);
            }
            targetsToApply = [.. staged.Where(s => idleSet.Contains(s.Machine))];
            if (targetsToApply.Count == 0)
                return new ApplyAllReply(false, ActiveCount: preview.ActiveAgentSessions.Count + preview.OpenTerminals.Count,
                    DeferredMachines: preview.BusyStagedMachines, Reason: hasAgentBlockers ? "active_sessions_running" : "open_terminals");
        }
        else
        {
            targetsToApply = [.. (scope is null ? staged : staged.Where(s => s.Machine == scope))];
        }

        if (Interlocked.CompareExchange(ref _applyInProgress, 1, 0) != 0)
            return new ApplyAllReply(false, Reason: "apply_in_progress");

        var applied = targetsToApply.Select(t => t.Machine).ToArray();
        _work.Start("apply staged updates", stop => ExecuteApplyAsync(targetsToApply, args.AllowCloseTerminals, scope, stop));
        return new ApplyAllReply(true, AppliedMachines: applied, DeferredMachines: mode == "idle_only" ? preview.BusyStagedMachines : []);
    }

    internal bool CancelApplyWait(string? machine)
    {
        bool clearAll;
        var cancelled = false;
        lock (_gate)
        {
            clearAll = machine is null || (_waitApplyActive && _waitApplyScope is null);
            if (clearAll || string.Equals(_waitApplyScope, machine, StringComparison.Ordinal))
            {
                cancelled = _waitApplyActive || _waitApplyScope is not null;
                _waitApplyActive = false;
                _waitApplyScope = null;
                _waitApplyAllowTerminals = false;
            }
        }
        foreach (var item in _status.Items)
        {
            if (clearAll || (machine == "local" ? item.Name is null : item.Name == machine))
            {
                if (item.ApplyWaitingIdle) cancelled = true;
                _status.SetApplyWaiting(item.Name, false, 0);
            }
        }
        return cancelled;
    }

    internal bool CancelStage(string? machine)
    {
        var key = machine ?? "local";
        CancellationTokenSource? cts = null;
        lock (_gate)
        {
            if (_activeStages.TryGetValue(key, out var entry))
            {
                _cancelledStageKeys.Add($"{key}:{entry.Version}");
                cts = entry.Cts;
            }
            if (machine is not null) _stagedRemotes.Remove(machine);
        }
        if (cts is not null) { cts.Cancel(); return true; }
        return false;
    }

    internal bool CancelAllStages()
    {
        CancellationTokenSource[] list;
        lock (_gate)
        {
            list = [.. _activeStages.Values.Select(v => v.Cts)];
            foreach (var (key, entry) in _activeStages) _cancelledStageKeys.Add($"{key}:{entry.Version}");
            _stagedRemotes.Clear();
        }
        foreach (var cts in list) cts.Cancel();
        return list.Length > 0;
    }

    internal void ClearStageSuppression(string? machine)
    {
        var key = (machine ?? "local") + ":";
        lock (_gate) _cancelledStageKeys.RemoveWhere(k => k.StartsWith(key, StringComparison.Ordinal));
    }

    internal void NotifyActivityChanged()
    {
        (string Machine, string Provider, string Version)[] deferred;
        bool waitActive;
        string? waitScope;
        bool allowTerms;
        lock (_gate)
        {
            deferred = [.. _deferredClis.Select(pair => (pair.Key.Machine, pair.Key.Provider, pair.Value.TargetVersion))];
            waitActive = _waitApplyActive;
            waitScope = _waitApplyScope;
            allowTerms = _waitApplyAllowTerminals;
        }

        foreach (var (machine, provider, version) in deferred)
            _work.Start("resume deferred cli update", stop => TryRunCliUpdateAsync(machine == "local" ? null : machine, provider, version, stop));

        if (waitActive)
            _work.Start("check apply waiting idle", stop => TryResumeWaitingApplyAsync(waitScope, allowTerms, stop));
    }

    private async Task TryResumeWaitingApplyAsync(string? scope, bool allowTerms, CancellationToken ct)
    {
        var staged = SnapshotStagedTargets();
        if (staged.Count == 0) { CancelApplyWait(scope); return; }
        var preview = await _safety.BuildApplyPreviewAsync(scope, staged, ct);
        if (preview.ActiveAgentSessions.Count > 0) return;
        if (preview.OpenTerminals.Count > 0 && !allowTerms) return;

        bool shouldFire;
        lock (_gate)
        {
            shouldFire = _waitApplyActive && _status.Items.Any(i => i.ApplyWaitingIdle) && Interlocked.CompareExchange(ref _applyInProgress, 1, 0) == 0;
            if (shouldFire) { _waitApplyActive = false; _waitApplyScope = null; _waitApplyAllowTerminals = false; }
        }
        if (!shouldFire) return;
        foreach (var item in _status.Items) _status.SetApplyWaiting(item.Name, false, 0);
        var targets = scope is null ? staged : [.. staged.Where(s => s.Machine == scope)];
        await ExecuteApplyAsync(targets, allowTerms, scope, ct);
    }

    private async Task ExecuteApplyAsync(
        IReadOnlyList<(string Machine, string? StagedVersion)> targets,
        bool allowCloseTerminals,
        string? scope,
        CancellationToken ct)
    {
        var guards = new List<IDisposable>();
        try
        {
            // Re-run ApplyPreview synchronously immediately before swapping so no late session gets cut off.
            var recheck = await _safety.BuildApplyPreviewAsync(scope, targets, ct);
            if (recheck.ActiveAgentSessions.Count > 0 || (recheck.OpenTerminals.Count > 0 && !allowCloseTerminals))
            {
                _log.WriteLine("apply postponed: active session or open terminal appeared right before swap");
                return;
            }
            foreach (var (machine, _) in targets)
                guards.Add(_barrier.Acquire(machine == "local" ? null : machine));

            if (allowCloseTerminals)
            {
                foreach (var (machine, _) in targets)
                    await _safety.CloseOpenTerminalsAsync(machine, ct);
            }

            var remoteTargets = targets.Where(t => t.Machine != "local").ToArray();
            if (remoteTargets.Length > 0)
            {
                await Task.WhenAll(remoteTargets.Select(async target =>
                {
                    StagedRemoteRelease? stagedRelease;
                    lock (_gate) _stagedRemotes.TryGetValue(target.Machine, out stagedRelease);
                    if (stagedRelease is null) return;
                    _status.PatchUpdates(target.Machine, list => [.. list.Select(u => u.Kind == "backend" ? u with { StageState = "applying" } : u)]);
                    try
                    {
                        await _applyStagedRemoteAsync(target.Machine, stagedRelease, note => _status.Updating(target.Machine, true, note), ct);
                        lock (_gate) _stagedRemotes.Remove(target.Machine);
                        _status.Updating(target.Machine, false, null);
                        _recheckMachine(target.Machine);
                    }
                    catch (CallFailed error)
                    {
                        _status.Updating(target.Machine, false, $"Update failed: {error.Message}");
                        _status.PatchUpdates(target.Machine, list => [.. list.Select(u => u.Kind == "backend" ? u with { StageState = "failed", DeferReason = error.Message } : u)]);
                    }
                }));
            }

            if (targets.Any(t => t.Machine == "local") && _desktopReadyVersion() is not null)
            {
                _status.Restarting(true, "Restarting Assembly…");
                try
                {
                    await _restartDesktopAsync(note => _status.Restarting(true, note), ct);
                }
                catch (CallFailed error)
                {
                    _status.Restarting(false, $"Couldn't restart: {error.Message}");
                }
            }
        }
        finally
        {
            foreach (var guard in guards) guard.Dispose();
            Volatile.Write(ref _applyInProgress, 0);
        }
    }

    private void TryStartStage(string? machine, string version)
    {
        var key = machine ?? "local";
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_cancelledStageKeys.Contains($"{key}:{version}")) return;
            if (machine is not null && _stagedRemotes.TryGetValue(machine, out var ready) && ready.Version == version) return;
            if (_activeStages.ContainsKey(key)) return;
            cts = new CancellationTokenSource();
            _activeStages[key] = (cts, version);
        }
        _work.Start($"stage update {key}", async hostStop =>
        {
            var place = machine ?? UpdateProgress.ThisMachine;
            var progressToken = _progress.Begin(machine, place, 0, downloads: true);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, hostStop, progressToken);
            try
            {
                _status.Updating(machine, true, $"Downloading {version}…");
                _status.PatchUpdates(machine, list => [.. list.Select(u => u.Kind is "desktop" or "backend" ? u with { StageState = "downloading" } : u)]);
                if (machine is null)
                {
                    await _stageDesktopAsync(version, note => _status.Updating(null, true, note), linked.Token);
                    _status.RestartReady(_desktopReadyVersion());
                }
                else
                {
                    var staged = await _stageRemoteBackendAsync(machine, note => _status.Updating(machine, true, note), linked.Token);
                    lock (_gate) _stagedRemotes[machine] = staged;
                }
                _status.Updating(machine, false, null);
                _status.PatchUpdates(machine, list => [.. list.Select(u => u.Kind is "desktop" or "backend" ? u with { StageState = "staged", StagedVersion = version } : u)]);
            }
            catch (OperationCanceledException)
            {
                lock (_gate) _cancelledStageKeys.Add($"{key}:{version}");
                _status.Updating(machine, false, null);
                _status.PatchUpdates(machine, list => [.. list.Select(u => u.Kind is "desktop" or "backend" ? u with { StageState = "none", StagedVersion = null } : u)]);
            }
            catch (CallFailed error)
            {
                _status.Updating(machine, false, error.Message);
                _status.PatchUpdates(machine, list => [.. list.Select(u => u.Kind is "desktop" or "backend" ? u with { StageState = "failed", DeferReason = error.Message } : u)]);
            }
            finally
            {
                _progress.End(place);
                lock (_gate) _activeStages.Remove(key);
                cts.Dispose();
            }
        });
    }

    private void StartTrack1(string? machine, IReadOnlyList<UpdateItem> items)
    {
        var key = machine ?? "local";
        var adaptersBehind = items.Any(i => i.Kind == "adapter" && i.State == UpdateItem.Behind);
        var enabledAdapters = adaptersBehind && BuiltinProviderCatalog.Ordered.Any(r => r.HasExternalAdapter && _isProviderProvisionedAndEnabled(r.Id));
        if (enabledAdapters)
        {
            lock (_gate)
            {
                if (_activeAdapterUpdates.Add(key))
                    _work.Start($"track1 adapters {key}", stop => RunSideBySideAdaptersAsync(machine, key, stop));
            }
        }

        foreach (var cliItem in items.Where(i => i.Kind == "cli" && i.State == UpdateItem.Behind && i.Wanted is not null))
        {
            if (!_isProviderProvisionedAndEnabled(cliItem.Name)) continue;
            if (cliItem.ManagedBy is "homebrew" or "custom")
            {
                _status.PatchUpdates(machine, list => [.. list.Select(u => u.Kind == "cli" && u.Name == cliItem.Name
                    ? u with { StageState = "external_managed", DeferReason = $"Managed outside Assembly ({cliItem.ManagedBy})" }
                    : u)]);
                continue;
            }
            _work.Start($"track1 cli {key}:{cliItem.Name}", stop => TryRunCliUpdateAsync(machine, cliItem.Name, cliItem.Wanted!, stop));
        }
    }

    private async Task RunSideBySideAdaptersAsync(string? machine, string key, CancellationToken ct)
    {
        try
        {
            UpdateAutoToolsStatus(machine, running: true, label: "Updating ACP adapters…");
            await _updateAdaptersSideBySideAsync(machine, new ToolsBehind(Adapters: true, Clis: []), _ => { }, ct);
            _recheckMachine(machine);
        }
        catch (Exception error) when (error is CallFailed or IOException)
        {
            UpdateAutoToolsStatus(machine, running: false, error: error.Message);
        }
        finally
        {
            lock (_gate) _activeAdapterUpdates.Remove(key);
            UpdateAutoToolsStatus(machine, running: false);
        }
    }

    private async Task TryRunCliUpdateAsync(string? machine, string provider, string targetVersion, CancellationToken ct)
    {
        var machineKey = machine ?? "local";
        if (await _isProviderDisabledOrHeld(machine, provider, ct)) return;
        lock (_gate)
        {
            if (!_activeCliUpdates.Add((machineKey, provider))) return;
        }
        try
        {
            var idle = await _safety.CheckProviderIdleAsync(machineKey, provider, ct);
            for (var attempt = 0; attempt < 3 && !idle.Idle && idle.ActiveSessionCount == 0 && idle.AdapterBusy; attempt++)
            {
                await Task.Delay(250, ct);
                idle = await _safety.CheckProviderIdleAsync(machineKey, provider, ct);
            }
            if (!idle.Idle)
            {
                var hasSessions = idle.ActiveSessionCount > 0;
                lock (_gate) _deferredClis[(machineKey, provider)] = new DeferredCli(targetVersion, hasSessions);
                if (hasSessions)
                {
                    _status.PatchUpdates(machine, list => [.. list.Select(u => u.Kind == "cli" && u.Name == provider
                        ? u with { StageState = "waiting_idle", DeferReason = $"Waiting for active {provider} session" }
                        : u)]);
                }
                UpdateAutoToolsStatus(machine, running: false);
                return;
            }
            lock (_gate) _deferredClis.Remove((machineKey, provider));
            UpdateAutoToolsStatus(machine, running: true, label: $"Updating {provider} CLI…");
            var failureReason = await _updateSingleCliAsync(machine, provider, targetVersion, ct);
            if (failureReason is "external_managed" or "homebrew")
            {
                _status.PatchUpdates(machine, list => [.. list.Select(u => u.Kind == "cli" && u.Name == provider
                    ? u with { StageState = "external_managed", ManagedBy = "homebrew", DeferReason = "Managed via Homebrew" }
                    : u)]);
            }
            else if (failureReason is not null)
            {
                _status.PatchUpdates(machine, list => [.. list.Select(u => u.Kind == "cli" && u.Name == provider
                    ? u with { StageState = "failed", DeferReason = failureReason }
                    : u)]);
            }
            else
            {
                _recheckMachine(machine);
            }
        }
        catch (Exception error) when (error is CallFailed or IOException)
        {
            UpdateAutoToolsStatus(machine, running: false, error: error.Message);
        }
        finally
        {
            lock (_gate) _activeCliUpdates.Remove((machineKey, provider));
            UpdateAutoToolsStatus(machine, running: false);
        }
    }

    private void UpdateAutoToolsStatus(string? machine, bool running, string? label = null, string? error = null)
    {
        var key = machine ?? "local";
        int deferredSessionCount;
        bool anyRunning;
        lock (_gate)
        {
            deferredSessionCount = _deferredClis.Count(kv => kv.Key.Machine == key && kv.Value.HasActiveSessionBlockers);
            anyRunning = running || _activeAdapterUpdates.Contains(key) || _activeCliUpdates.Any(k => k.Machine == key);
            _track1Running = anyRunning;
        }
        var summary = error is not null ? error
            : deferredSessionCount > 0 ? $"Waiting for {deferredSessionCount} active session(s)"
            : anyRunning ? label ?? "Updating CLIs & adapters…"
            : null;
        _status.SetAutoToolsStatus(machine, new AutoToolsStatus(_track1Running, deferredSessionCount, label, summary, error));
    }

    private IReadOnlyList<(string Machine, string? StagedVersion)> SnapshotStagedTargets()
    {
        var list = new List<(string Machine, string? StagedVersion)>();
        if (_desktopReadyVersion() is { } localVer)
            list.Add(("local", localVer));
        lock (_gate)
        {
            foreach (var (machine, staged) in _stagedRemotes)
                list.Add((machine, staged.Version));
        }
        return list;
    }

    private IReadOnlyList<UpdateItem> AnnotateItems(string? machine, IReadOnlyList<UpdateItem> items)
    {
        var key = machine ?? "local";
        lock (_gate)
        {
            return [.. items.Select(item =>
            {
                if (item.Kind is "desktop" or "backend")
                {
                    if (_activeStages.ContainsKey(key)) return item with { StageState = "downloading" };
                    if (machine is null && _desktopReadyVersion() is { } appVer)
                        return item with { StageState = "staged", StagedVersion = appVer };
                    if (machine is not null && _stagedRemotes.TryGetValue(machine, out var staged))
                        return item with { StageState = "staged", StagedVersion = staged.Version };
                }
                if (item.Kind == "cli" && _deferredClis.TryGetValue((key, item.Name), out var deferred) && deferred.HasActiveSessionBlockers)
                    return item with { StageState = "waiting_idle", DeferReason = $"Waiting for active {item.Name} session" };
                return item;
            })];
        }
    }
}
