using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Remote.Install;

namespace Assembly.Infrastructure.Updates;

internal sealed partial class TwoTrackUpdateCoordinator
{
    private sealed record WaitResume(long Generation, string? Scope, bool AllowCloseTerminals);

    private sealed class ActiveApply(string? scope, CancellationTokenSource recheckCts, Dictionary<string, (CancellationTokenSource Cts, string Place)> targets) : IDisposable
    {
        internal readonly string? Scope = scope;
        internal readonly CancellationTokenSource RecheckCts = recheckCts;
        internal readonly Dictionary<string, (CancellationTokenSource Cts, string Place)> Targets = targets;
        internal bool InRecheck = true;
        internal bool LocalCancelled;
        internal bool AnyCancelled;

        public void Dispose()
        {
            RecheckCts.Dispose();
            foreach (var entry in Targets.Values) entry.Cts.Dispose();
        }
    }

    internal bool CancelApplyWait(string? machine)
    {
        bool clearAll;
        var cancelled = false;
        List<CancellationTokenSource> cancels = [];
        lock (_gate)
        {
            clearAll = machine is null || (_waitApplyActive && _waitApplyScope is null);
            if (clearAll || string.Equals(_waitApplyScope, machine, StringComparison.Ordinal))
            {
                cancelled = _waitApplyActive || _waitApplyScope is not null;
                if (cancelled) _waitGeneration++;
                _waitApplyActive = false;
                _waitApplyScope = null;
                _waitApplyAllowTerminals = false;
            }
            if (_activeApply is { } active)
            {
                var matchesScope = machine is null || active.Scope is null || string.Equals(active.Scope, machine, StringComparison.Ordinal);
                if (matchesScope)
                {
                    if (active.InRecheck) cancels.Add(active.RecheckCts);
                    foreach (var (name, entry) in active.Targets)
                    {
                        if (machine is null || active.Scope is null || string.Equals(name, machine, StringComparison.Ordinal))
                        {
                            if (name != "local" && _progress.IsInstalling(entry.Place)) continue;
                            cancels.Add(entry.Cts);
                            if (name == "local") active.LocalCancelled = true;
                            active.AnyCancelled = true;
                        }
                    }
                    if (cancels.Count > 0) _waitGeneration++;
                }
            }
        }
        foreach (var cts in cancels)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        foreach (var item in _status.Items)
        {
            if (clearAll || (machine == "local" ? item.Name is null : item.Name == machine))
            {
                if (item.ApplyWaitingIdle) cancelled = true;
                _status.SetApplyWaiting(item.Name, false, 0);
            }
        }
        return cancelled || cancels.Count > 0;
    }

    private async Task TryResumeWaitingApplyAsync(long waitGen, string? scope, bool allowTerms, CancellationToken ct)
    {
        var staged = SnapshotStagedTargets();
        if (staged.Count == 0) { CancelApplyWait(scope); return; }
        var preview = await _safety.BuildApplyPreviewAsync(scope, staged, ct);
        if (preview.ActiveAgentSessions.Count > 0) return;
        if (preview.OpenTerminals.Count > 0 && !allowTerms) return;

        var targets = scope is null ? staged : [.. staged.Where(s => s.Machine == scope)];
        if (targets.Count == 0) { CancelApplyWait(scope); return; }

        ActiveApply? activeApply = null;
        lock (_gate)
        {
            var shouldFire = _waitApplyActive && _waitGeneration == waitGen && _status.Items.Any(i => i.ApplyWaitingIdle)
                && Interlocked.CompareExchange(ref _applyInProgress, 1, 0) == 0;
            if (!shouldFire) return;
            _waitApplyActive = false;
            _waitApplyScope = null;
            _waitApplyAllowTerminals = false;
            activeApply = _activeApply = CreateActiveApply(scope, targets);
        }
        foreach (var item in _status.Items) _status.SetApplyWaiting(item.Name, false, 0);
        await ExecuteApplyAsync(targets, allowTerms, scope, activeApply, new(waitGen, scope, allowTerms), ct);
    }

    private ActiveApply CreateActiveApply(string? scope, IReadOnlyList<(string Machine, string? StagedVersion)> targets)
    {
        var map = new Dictionary<string, (CancellationTokenSource Cts, string Place)>(StringComparer.Ordinal);
        foreach (var (machine, _) in targets)
        {
            var place = machine == "local"
                ? UpdateProgress.ThisMachine
                : _status.Items.FirstOrDefault(i => i.Name == machine)?.Ssh ?? machine;
            map[machine] = (new CancellationTokenSource(), place);
        }
        return new(scope, new CancellationTokenSource(), map);
    }

    private async Task ExecuteApplyAsync(
        IReadOnlyList<(string Machine, string? StagedVersion)> targets,
        bool allowCloseTerminals,
        string? scope,
        ActiveApply activeApply,
        WaitResume? waitResume,
        CancellationToken ct)
    {
        var guards = new List<IDisposable>();
        var restoredWait = false;
        var seqBefore = Interlocked.Read(ref _activitySeq);
        try
        {
            using var precommitLinked = CancellationTokenSource.CreateLinkedTokenSource(ct, activeApply.RecheckCts.Token);
            // Re-run ApplyPreview immediately before acquiring ApplyBarrier so no late session gets cut off.
            var recheck = await _safety.BuildApplyPreviewAsync(scope, targets, precommitLinked.Token);
            if (recheck.ActiveAgentSessions.Count > 0 || (recheck.OpenTerminals.Count > 0 && !allowCloseTerminals))
            {
                if (waitResume is { } resume)
                {
                    lock (_gate)
                    {
                        if (_waitGeneration == resume.Generation && !activeApply.AnyCancelled)
                        {
                            _waitApplyActive = true;
                            _waitApplyScope = resume.Scope;
                            _waitApplyAllowTerminals = resume.AllowCloseTerminals;
                            restoredWait = true;
                        }
                    }
                    if (restoredWait && recheck.Machines is not null)
                    {
                        var busyCount = recheck.ActiveAgentSessions.Count + (allowCloseTerminals ? 0 : recheck.OpenTerminals.Count);
                        foreach (var machineInfo in recheck.Machines.Where(m => !m.Idle))
                            _status.SetApplyWaiting(machineInfo.Machine == "local" ? null : machineInfo.Machine, true, busyCount);
                    }
                }
                else
                {
                    _log.WriteLine("apply postponed: active session or open terminal appeared right before swap");
                }
                return;
            }
            foreach (var (machine, _) in targets)
            {
                guards.Add(_barrier.Acquire(machine == "local" ? null : machine));
                if (machine != "local" && _safety.ResolveEngineMachineId(machine, precommitLinked.Token) is { Length: > 0 } engineId &&
                    !string.Equals(engineId, machine, StringComparison.Ordinal))
                {
                    guards.Add(_barrier.Acquire(engineId));
                }
            }

            if (allowCloseTerminals)
            {
                foreach (var (machine, _) in targets)
                    await _safety.CloseOpenTerminalsAsync(machine, precommitLinked.Token);
            }

            lock (_gate) activeApply.InRecheck = false;

            var remoteTargets = targets.Where(t => t.Machine != "local").ToArray();
            if (remoteTargets.Length > 0)
            {
                await Task.WhenAll(remoteTargets.Select(target => ApplyRemoteTargetAsync(target, activeApply, ct)));
            }

            await ApplyLocalTargetAsync(targets, activeApply, ct);
        }
        catch (OperationCanceledException) when (activeApply.RecheckCts.IsCancellationRequested || activeApply.AnyCancelled)
        {
            foreach (var (machine, _) in targets.Where(t => t.Machine != "local"))
            {
                RestoreRemoteStageState(machine);
                _status.Updating(machine, false, null);
            }
        }
        finally
        {
            foreach (var guard in guards) guard.Dispose();
            lock (_gate)
            {
                if (ReferenceEquals(_activeApply, activeApply)) _activeApply = null;
            }
            activeApply.Dispose();
            Volatile.Write(ref _applyInProgress, 0);
            if (restoredWait && waitResume is not null && Interlocked.Read(ref _activitySeq) != seqBefore)
                _work.Start("recheck apply waiting idle", stop => TryResumeWaitingApplyAsync(waitResume.Generation, waitResume.Scope, waitResume.AllowCloseTerminals, stop));
        }
    }

    private async Task ApplyRemoteTargetAsync((string Machine, string? StagedVersion) target, ActiveApply activeApply, CancellationToken ct)
    {
        StagedRemoteRelease? stagedRelease;
        CancellationTokenSource targetCts;
        string place;
        lock (_gate)
        {
            _stagedRemotes.TryGetValue(target.Machine, out stagedRelease);
            (targetCts, place) = activeApply.Targets[target.Machine];
        }
        if (stagedRelease is null) return;
        var progressToken = _progress.Begin(target.Machine, place, 0, downloads: true);
        using var linkedTarget = CancellationTokenSource.CreateLinkedTokenSource(ct, targetCts.Token, progressToken);
        _status.PatchUpdates(target.Machine, list => [.. list.Select(u => u.Kind == "backend" ? u with { StageState = "applying" } : u)]);
        try
        {
            await _applyStagedRemoteAsync(target.Machine, stagedRelease, note => _status.Updating(target.Machine, true, note), linkedTarget.Token);
            lock (_gate) _stagedRemotes.Remove(target.Machine);
            _status.Updating(target.Machine, false, null);
            _recheckMachine(target.Machine);
        }
        catch (OperationCanceledException) when (targetCts.IsCancellationRequested || progressToken.IsCancellationRequested)
        {
            RestoreRemoteStageState(target.Machine);
            _status.Updating(target.Machine, false, null);
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
        {
            _status.Updating(target.Machine, false, $"Update failed: {error.Message}");
            _status.PatchUpdates(target.Machine, list => [.. list.Select(u => u.Kind == "backend" ? u with { StageState = "failed", DeferReason = error.Message } : u)]);
        }
        catch (CallFailed error)
        {
            _status.Updating(target.Machine, false, $"Update failed: {error.Message}");
            _status.PatchUpdates(target.Machine, list => [.. list.Select(u => u.Kind == "backend" ? u with { StageState = "failed", DeferReason = error.Message } : u)]);
        }
        finally
        {
            _progress.End(place);
        }
    }

    private async Task ApplyLocalTargetAsync(IReadOnlyList<(string Machine, string? StagedVersion)> targets, ActiveApply activeApply, CancellationToken ct)
    {
        bool skipLocal;
        CancellationTokenSource? localCts = null;
        lock (_gate)
        {
            skipLocal = activeApply.LocalCancelled || activeApply.AnyCancelled;
            if (!skipLocal && activeApply.Targets.TryGetValue("local", out var localEntry))
                localCts = localEntry.Cts;
        }
        if (skipLocal || !targets.Any(t => t.Machine == "local") || _desktopReadyVersion() is null) return;

        string? restartEnding = null;
        _status.Restarting(true, "Restarting Assembly…");
        _status.UpdateFigure(null, _status.Items.FirstOrDefault(i => i.Name is null)?.UpdatePercent, true);
        using var linkedLocal = CancellationTokenSource.CreateLinkedTokenSource(ct, localCts?.Token ?? CancellationToken.None);
        try
        {
            await _restartDesktopAsync(note => _status.Restarting(true, note), linkedLocal.Token);
        }
        catch (OperationCanceledException) when (localCts?.IsCancellationRequested == true)
        {
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
        {
            restartEnding = $"Couldn't restart: {error.Message}";
        }
        catch (CallFailed error)
        {
            restartEnding = $"Couldn't restart: {error.Message}";
        }
        finally
        {
            _status.Restarting(false, restartEnding);
            _status.UpdateFigure(null, null, false);
        }
    }

    private void RestoreRemoteStageState(string machine)
    {
        string? stagedVersion;
        lock (_gate) stagedVersion = _stagedRemotes.TryGetValue(machine, out var s) ? s.Version : null;
        var stageState = stagedVersion is not null ? "staged" : "none";
        _status.PatchUpdates(machine, list => [.. list.Select(u => u.Kind == "backend" ? u with { StageState = stageState, StagedVersion = stagedVersion } : u)]);
    }
}
