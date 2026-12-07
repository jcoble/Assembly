using Assembly.Application.Common;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Infrastructure.Socket;

namespace Assembly.Infrastructure.Updates;

/// <summary>
/// Owns the check and the updates. The check runs when this app starts, each time a remote says hello, and after an
/// update; there's no timer. Results go out on the machines topic. A failure to read shows as unknown, never as behind, and a
/// machine that isn't answering has nothing known about it. Each machine updates by itself, so one waiting on its sessions
/// holds up nothing else, and says so on its own card. A remote on an older version starts its update by itself, once per run
/// of the app so a failure can't repeat forever; the button can always try again. An app that's behind gets ready the same
/// way, and restarts only when someone says so. A machine this app can't update has nothing behind and no update of its own.
/// </summary>
internal sealed partial class MachineUpdates(IUpdateSource source, MachineStatus status, InstalledCalls local,
    Func<string, CancellationToken, Task<InstalledTools?>> remote, Action? reload, BackgroundWork work, TextWriter log, UpdateProgress? progress = null) : IFeature
{
    private readonly UpdateProgress _progress = progress ?? new(status);
    private TwoTrackUpdateCoordinator? _twoTrack;
    private const string ThisApp = "";
    private readonly HashSet<string> _updating = [];
    private readonly HashSet<string> _started = [];
    private readonly Dictionary<string, (string Place, CancellationTokenSource Cts)> _installCancels = new(StringComparer.Ordinal);
    private CancellationTokenSource? _restartCts;
    private TaskCompletionSource _freed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _restarting;

    private static string Slot(string? machine) => machine ?? ThisApp;

    private bool Take(string? machine) { lock (_updating) return _updating.Add(Slot(machine)); }
    private void Free(string? machine)
    {
        lock (_updating)
        {
            _updating.Remove(Slot(machine));
            _freed.TrySetResult();
            _freed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
    private bool Updating(string? machine) { lock (_updating) return _updating.Contains(Slot(machine)); }

    public void Register(ICallRegistry calls)
    {
        calls.Read("updates", "start", UpdatesJson.Default.StartArgs, UpdatesJson.Default.UpdateStarted, (args, call) =>
        {
            if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
            return Task.FromResult(new UpdateStarted(Start(args.Machine)));
        });
        calls.Read("updates", "cancel", UpdatesJson.Default.CancelArgs, UpdatesJson.Default.UpdateStarted, (args, call) =>
        {
            if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
            return Task.FromResult(new UpdateStarted(Cancel(args.Machine)));
        });
        calls.Read("updates", "install", UpdatesJson.Default.InstallArgs, UpdatesJson.Default.UpdateStarted, (args, call) =>
        {
            if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
            return Task.FromResult(new UpdateStarted(Install(args.Machine, args.ResetUnrecognized)));
        });
        calls.Read("updates", "restart", UpdatesJson.Default.InstalledArgs, UpdatesJson.Default.UpdateStarted, (_, call) =>
        {
            if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
            return Task.FromResult(new UpdateStarted(RestartApp()));
        });
        calls.Read("updates", "appStarted", UpdatesJson.Default.InstalledArgs, UpdatesJson.Default.UpdateChecked, (_, call) =>
        {
            if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
            source.AppStarted();
            return Task.FromResult(new UpdateChecked(true));
        });
        calls.Read("updates", "check", UpdatesJson.Default.CheckArgs, UpdatesJson.Default.UpdateChecked, async (args, call) =>
        {
            if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
            await CheckNowAsync(args.Machine, call.Cancellation);
            return new UpdateChecked(true);
        });
        calls.Read("updates", "checkLocal", UpdatesJson.Default.InstalledArgs, UpdatesJson.Default.UpdateChecked, async (_, call) =>
        {
            if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
            await CheckNowAsync(null, call.Cancellation);
            return new UpdateChecked(true);
        });
        calls.Read("updates", "applyPreview", UpdatesJson.Default.ApplyPreviewArgs, UpdatesJson.Default.ApplyPreviewReply, async (args, call) =>
        {
            if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
            return _twoTrack is { } coordinator
                ? await coordinator.ApplyPreviewAsync(args.Machine, call.Cancellation)
                : new ApplyPreviewReply(source.AppReady, source.AppReady is not null, [], [], [], []);
        });
        calls.Read("updates", "applyAll", UpdatesJson.Default.ApplyAllArgs, UpdatesJson.Default.ApplyAllReply, async (args, call) =>
        {
            if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
            if (_twoTrack is { } coordinator)
                return await coordinator.ApplyAllAsync(args, call.Cancellation);
            return new ApplyAllReply(RestartApp());
        });
        calls.Read("updates", "cancelApplyWait", UpdatesJson.Default.CancelApplyWaitArgs, UpdatesJson.Default.CancelApplyWaitReply, (args, call) =>
        {
            if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
            return Task.FromResult(new CancelApplyWaitReply(_twoTrack?.CancelApplyWait(args.Machine) ?? false));
        });
    }

    internal void EnableTwoTrack(TwoTrackUpdateCoordinator coordinator) => _twoTrack = coordinator;

    internal void NotifyActivityChanged() => _twoTrack?.NotifyActivityChanged();

    /// <summary>Calls off everything pre-commit in the run or on a specific machine. False once commit/install has started, or with nothing to call off.</summary>
    internal bool Cancel(string? machine = null)
    {
        var isGlobal = string.IsNullOrEmpty(machine);
        var normalized = isGlobal || machine == "local" ? null : machine;
        var applyScope = isGlobal ? null : machine;

        var progressCancelled = isGlobal ? _progress.Cancel() : _progress.CancelMachine(normalized);

        List<CancellationTokenSource> opCancels = [];
        lock (_updating)
        {
            foreach (var (name, entry) in _installCancels)
            {
                if ((isGlobal || string.Equals(name, normalized, StringComparison.Ordinal)) && !_progress.IsInstalling(entry.Place))
                    opCancels.Add(entry.Cts);
            }
            if ((isGlobal || normalized is null) && _restartCts is not null)
                opCancels.Add(_restartCts);
        }
        foreach (var cts in opCancels)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        var applyCancelled = _twoTrack?.CancelApplyWait(applyScope) ?? false;
        var stageCancelled = isGlobal
            ? (_twoTrack?.CancelAllStages() ?? false)
            : (_twoTrack?.CancelStage(normalized) ?? false);

        return progressCancelled || opCancels.Count > 0 || applyCancelled || stageCancelled;
    }

    /// <summary>
    /// The same check, because someone asked: it reads the release again rather than what was kept, and an old failure gives
    /// way to the answer. It installs nothing itself; a remote on an older version updates by itself, as after any check.
    /// Null, empty, or "local" checks this machine.
    /// </summary>
    internal async Task CheckNowAsync(string? machine, CancellationToken stop)
    {
        var target = string.IsNullOrEmpty(machine) || machine == "local" ? null : machine;
        if (target is not null && status.Items.All(item => item.Name != target)) throw new CallFailed("Unknown remote machine.", "unknown_machine");
        await CheckAsync(target, stop, fresh: true);
        if (!Updating(target)) status.Updating(target, false, null);
    }

    /// <summary>Calls off everything downloading in the run. False once an install has started, or with nothing to call off.</summary>
    internal bool Cancel() => Cancel(null);

    /// <summary>The first check, and every remote's check from here on.</summary>
    internal void Begin()
    {
        status.Welcomed = machine => Check(machine, answered: true);
        if (source.AppNote is { } note) status.Updating(null, false, note);
        // app-dev runs the launch's update itself, so it can start before the desktop is built, and tells this app how it goes.
        if (Environment.GetEnvironmentVariable(DevRemoteSyncStatus.Variable) is { Length: > 0 } path) work.Start("launch update status", async stop =>
        {
            using var watcher = new DevRemoteSyncStatus(path, status, Updated);
            await Task.Delay(Timeout.Infinite, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        });
        Check(null);
        foreach (var item in status.Items.Where(item => item.Name is not null && item.Backend is not null)) Check(item.Name);
    }

    internal void Check(string? machine, bool answered = false) => work.Start("update check", async stop =>
    {
        // Welcomes arrive under the status lock, and the check reads the network.
        await Task.Yield();
        await CheckAsync(machine, stop, answered: answered);
    });

    /// <param name="machine">Null is this app.</param>
    /// <param name="stop">Stops the reads.</param>
    /// <param name="fresh">Someone asked, so nothing kept answers for the release.</param>
    /// <param name="answered">It just said hello, which comes before its status says it's reachable.</param>
    internal async Task CheckAsync(string? machine, CancellationToken stop, bool fresh = false, bool answered = false)
    {
        var wanted = await source.WantedAsync(stop, fresh);
        if (machine is null)
        {
            var here = UpdateCheck.Local(BackendBuild.Version, await TryRead(async () => await local.ReadAsync(stop)), wanted);
            if (_twoTrack is { } coordinator)
            {
                if (fresh) coordinator.ClearStageSuppression(null);
                coordinator.AfterCheck(null, true, here);
                return;
            }
            status.Updates(null, here);
            if (here.Any(item => item.Kind == "desktop" && item.State == UpdateItem.Behind && item.Wanted is not null && source.StartsAppUpdate(item.Wanted))) StartBy(ThisApp);
            return;
        }
        var saved = status.Items.FirstOrDefault(item => item.Name == machine);
        // What an unreachable machine last said is old news: a decision from it could install over a newer backend.
        var reachable = answered || saved?.Reachable == true;
        var items = UpdateCheck.Remote(reachable ? saved?.Backend : null, await TryRead(() => remote(machine, stop)), wanted);
        if (saved?.CantUpdate is not null && source.IgnoresTokenFile(machine)) status.MayUpdate(machine);
        else if (saved?.CantUpdate is not null)
        {
            // Offered nothing and started by nothing: pressing it could only fail. The reason is on the card.
            status.Updates(machine, [.. items.Select(item => item.State == UpdateItem.Behind ? item with { State = UpdateItem.Unknown } : item)]);
            return;
        }
        if (_twoTrack is { } remoteCoordinator)
        {
            if (fresh) remoteCoordinator.ClearStageSuppression(machine);
            remoteCoordinator.AfterCheck(machine, reachable, items);
            return;
        }
        status.Updates(machine, items);
        if (reachable && source.StartsRemoteUpdates(machine) && items.Any(item => item.Kind == "backend" && item.State == UpdateItem.Behind)) StartBy(machine);
    }

    // A check that arrives during an update starts nothing: the end of that update checks every machine again.
    private void StartBy(string machine)
    {
        lock (_started)
        {
            if (_started.Contains(machine) || status.Items.FirstOrDefault(item => item.Name == (machine == ThisApp ? null : machine)) is not { } item || !Begin(item, automatic: true)) return;
            _started.Add(machine);
        }
    }

    private async Task<InstalledTools?> TryRead(Func<Task<InstalledTools?>> read)
    {
        try { return await read(); }
        catch (Exception error) when (error is CallFailed or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { log.WriteLine($"update check: {error.Message}"); return null; }
    }

    /// <summary>
    /// A saved machine with no remote gets one, and then it's in the normal rule: its hello is checked like any other's.
    /// Takes the same place as that machine's update.
    /// </summary>
    internal bool Install(string machine, bool resetUnrecognized = false)
    {
        var item = status.Items.FirstOrDefault(i => i.Name == machine) ?? throw new CallFailed("Unknown remote machine.", "unknown_machine");
        if (!Take(machine)) return false;
        var place = item.Ssh ?? machine;
        var opCts = new CancellationTokenSource();
        lock (_updating) _installCancels[machine] = (place, opCts);
        status.Updating(machine, true, null);
        var run = _progress.Begin(machine, place, 0, downloads: true);
        work.Start("remote install", async stop =>
        {
            string? ending = null;
            string? errorReason = null;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, opCts.Token, run);
            try
            {
                await source.InstallAsync(machine, note => status.Updating(machine, true, note), linked.Token, resetUnrecognized);
                run.ThrowIfCancellationRequested();
                opCts.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (opCts.IsCancellationRequested || run.IsCancellationRequested)
            {
            }
            catch (OperationCanceledException error) when (!stop.IsCancellationRequested)
            {
                ending = "Install failed: " + error.Message;
                errorReason = "cancelled";
            }
            catch (CallFailed error) { ending = "Install failed: " + error.Message; errorReason = error.Reason; }
            catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception) { ending = "Install failed: " + error.Message; errorReason = "io_error"; }
            finally
            {
                _progress.End(place);
                lock (_updating) _installCancels.Remove(machine);
                opCts.Dispose();
                Free(machine);
                status.Updating(machine, false, ending, errorReason);
            }
        });
        return true;
    }

    /// <summary>
    /// The only thing that restarts this app. A remote waiting on its sessions doesn't hold it up. It waits for this computer's
    /// tools update, then this app's sessions, saying so on its button. False only while a press is already under way; a failure
    /// leaves the update ready to press again.
    /// </summary>
    internal bool RestartApp()
    {
        if (source.AppReady is null) throw new CallFailed("No update is ready to restart into.", "no_update");
        CancellationTokenSource opCts;
        lock (_updating)
        {
            if (_restarting) return false;
            _restarting = true;
            _restartCts = opCts = new CancellationTokenSource();
        }
        status.Restarting(true, null);
        status.UpdateFigure(null, status.Items.FirstOrDefault(i => i.Name is null)?.UpdatePercent, true);
        work.Start("restart to update", async stop =>
        {
            string? ending = null;
            var taken = false;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, opCts.Token);
            try
            {
                await TakeWhenFreeAsync(ThisApp, () => status.Restarting(true, WaitingForTools), linked.Token);
                taken = true;
                await source.RestartAppAsync(note => status.Restarting(true, note), linked.Token);
                opCts.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (opCts.IsCancellationRequested)
            {
            }
            catch (OperationCanceledException error) when (!stop.IsCancellationRequested)
            {
                ending = "Couldn't restart: " + error.Message;
            }
            catch (CallFailed error) { ending = "Couldn't restart: " + error.Message; }
            catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception) { ending = "Couldn't restart: " + error.Message; }
            finally
            {
                if (taken) Free(null);
                lock (_updating)
                {
                    _restarting = false;
                    if (ReferenceEquals(_restartCts, opCts)) _restartCts = null;
                }
                opCts.Dispose();
                status.Restarting(false, ending);
                if (Updating(null)) _progress.Republish(UpdateProgress.ThisMachine);
                else status.UpdateFigure(null, null, false);
            }
        });
        return true;
    }

    internal const string WaitingForTools = "Waiting for this computer's update to finish…";

    private async Task TakeWhenFreeAsync(string slot, Action waiting, CancellationToken stop)
    {
        for (; ; )
        {
            Task freed;
            lock (_updating)
            {
                if (_updating.Add(slot)) return;
                freed = _freed.Task;
            }
            waiting();
            await freed.WaitAsync(stop);
        }
    }

    /// <summary>
    /// Everything behind on every machine that's answering, or only the named machine when <paramref name="machine"/>
    /// is specified. False when there was nothing to start: what's running already is the same update, so the button joins it.
    /// </summary>
    internal bool Start(string? machine = null)
    {
        var localOnly = string.Equals(machine, "local", StringComparison.Ordinal);
        var target = string.IsNullOrEmpty(machine) || localOnly ? null : machine;
        if (target is not null && status.Items.All(item => item.Name != target))
            throw new CallFailed("Unknown remote machine.", "unknown_machine");
        var started = false;
        foreach (var item in status.Items.Where(item =>
            (localOnly
                ? item.Name is null
                : target is null
                    ? (item.Name is null || item.Reachable)
                    : (item.Name == target && item.Reachable)) &&
            (item.Updates ?? []).Any(update => update.State == UpdateItem.Behind)))
            started |= Begin(item, automatic: false);
        return started;
    }

    private bool Begin(MachineItem item, bool automatic)
    {
        if (!Take(item.Name)) return false;
        work.Start("update", stop => RunAsync(item, automatic, stop));
        return true;
    }

    private async Task RunAsync(MachineItem item, bool automatic, CancellationToken stop)
    {
        var machine = item.Name;
        string? ending = null;
        string? errorReason = null;
        var cancelled = false;
        var place = machine is null ? UpdateProgress.ThisMachine : item.Ssh ?? machine;
        var downloaded = (item.Updates ?? []).Count(update => update.State == UpdateItem.Behind && update.Kind is "desktop" or "backend");
        var pieces = (item.Updates ?? []).Count(update => update.State == UpdateItem.Behind) - downloaded;
        var readyBefore = source.AppReady;
        status.Updating(machine, true, null);
        var run = _progress.Begin(machine, place, pieces, downloaded > 0);
        try
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(stop, run);
            MachineBehind behind = new(machine, [.. (item.Updates ?? []).Where(update => update.State == UpdateItem.Behind)],
                (item.Updates ?? []).Any(update => update.Kind == "adapter" && update.State == UpdateItem.Newer));
            await source.UpdateAsync([behind], automatic, note => status.Updating(machine, true, note), either.Token);
            // A cancel that came as the last piece finished still counts: nothing installed, as the button said.
            run.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            // Someone called it off: a later check doesn't start it again, and the button can.
            cancelled = true;
            lock (_started) _started.Add(Slot(machine));
            // What this run got ready goes with it, so there's no Restart to Update for an update someone called off.
            if (machine is null && source.AppReady != readyBefore) source.DropAppReady();
        }
        catch (CallFailed error) { ending = "Update failed: " + error.Message; errorReason = error.Reason; }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception) { ending = "Update failed: " + error.Message; errorReason = "io_error"; }
        finally
        {
            _progress.End(place);
            Free(machine);
            if (machine is null) status.RestartReady(source.AppReady);
            status.Updating(machine, false, ending, errorReason);
        }
        if (cancelled) return;
        if (ending is null) Updated();
        else Check(machine);
    }

    /// <summary>Adapters may be new: agents are read again, and every machine checked again.</summary>
    private void Updated()
    {
        reload?.Invoke();
        foreach (var machine in status.Items.Select(item => item.Name)) Check(machine);
    }
}
