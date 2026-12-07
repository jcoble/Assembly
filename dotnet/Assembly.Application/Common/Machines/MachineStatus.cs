using System.Text.Json;
using System.Text.Json.Serialization;
using Assembly.Application.Common.Topics;
using Assembly.Application.Features.Chat.Sessions;

namespace Assembly.Application.Common.Machines;

/// <summary>
/// One machine as the <c>machines</c> topic sends it, keyed by its name (<c>local</c> for this machine):
/// <paramref name="Name"/> is null for this machine, <paramref name="Kind"/> is <c>local</c> or <c>remote</c>,
/// <paramref name="Reason"/> describes connection warnings, and <paramref name="Checked"/> is false for a remote until its
/// first probe answers or fails (until then it's neither up nor down). <paramref name="Backend"/> is what a remote's
/// last welcome said it runs. <paramref name="Updates"/> is the update check's last answer; the one update's progress or
/// failure is <paramref name="UpdateNote"/>. <paramref name="OfflineSinceMs"/> is when a remote stopped answering, kept
/// through later failures and cleared when it answers. <paramref name="Restarting"/> and <paramref name="RestartNote"/> are
/// Restart to Update's own, apart from this machine's tools: what a press is doing or waiting for, or why it failed.
/// <paramref name="CantUpdate"/> is why this app won't install or update anything on this machine.
/// <paramref name="UpdatePercent"/> is the one figure across everything in the run, and <paramref name="UpdateCancellable"/>
/// whether it can still be called off: only until an install starts.
/// </summary>
public sealed record MachineItem(string? Name, string Kind, bool Reachable, string? Reason, bool Checked, string? Ssh = null, int? Port = null, string? TokenFile = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] RemoteBackend? Backend = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] IReadOnlyList<UpdateItem>? Updates = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Updating = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? UpdateNote = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Quit = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long? OfflineSinceMs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? RestartReady = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Restarting = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? RestartNote = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? CantUpdate = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int? UpdatePercent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool UpdateCancellable = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] AutoToolsStatus? AutoToolsStatus = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ApplyWaitingIdle = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int ApplyWaitingCount = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int? LocalActiveRuns = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int? LocalOpenTerminals = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long? BytesDownloaded = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long? BytesTotal = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? ReasonCode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? UpdateErrorReason = null);

public sealed record AutoToolsStatus(bool Running, int DeferredCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? CurrentLabel = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? Summary = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? Error = null);

/// <summary>One piece the update check looked at: <paramref name="Kind"/> is desktop, backend, adapter or cli.</summary>
public sealed record UpdateItem(string Kind, string Name, string? Current, string? Wanted, string State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? StageState = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? StagedVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? DeferReason = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int? ActiveCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? ManagedBy = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long? BytesDownloaded = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long? BytesTotal = null)
{
    public const string Behind = "behind", Unknown = "unknown", UpToDate = "current", Newer = "newer";
}

/// <summary>
/// Which backend a remote runs, compared with this desktop's. Information only. <paramref name="Differs"/> is any
/// difference in the backend's build inputs, what a check before a PR requires. <see cref="VersionDiffers"/> is the one
/// number: what makes a remote behind, in development and in production.
/// </summary>
public sealed record RemoteBackend(string? Commit, string? LocalCommit, bool Differs, string? Version, string? LocalVersion)
{
    public bool VersionDiffers => Version != LocalVersion;
}

/// <summary>
/// Whether each machine answered last time. This machine always has; a remote starts "not checked yet", and its
/// <c>RemoteMachine</c> records each answer and each failure. Writers swap the snapshot and publish the changed item
/// under the lock (status, then Topics); readers take the snapshot with none.
/// </summary>
public sealed class MachineStatus(ITopics topics, IEnumerable<string> remotes, TimeProvider? time = null)
{
    private readonly Lock _gate = new();
    private volatile MachineItem[] _items =
        [new(null, "local", true, null, true), .. remotes.Select(name => new MachineItem(name, "remote", false, "not checked yet", false))];

    private MachineStatus? _parent;
    private bool _active = true;
    private readonly Dictionary<string, MachineStatus> _scopes = [];
    public IReadOnlyList<MachineItem> Items => _items;

    // Each RemoteMachine gets a scope that stops forwarding callbacks before it is disposed.
    public MachineStatus Scope(string name)
    {
        lock (_gate)
        {
            Retire(name);
            return _scopes[name] = new(topics, [], time) { _parent = this };
        }
    }
    public MachineStatus ForProbe(string name)
    {
        lock (_gate) return _scopes.GetValueOrDefault(name) ?? Scope(name);
    }
    // Called inside the profile write, before commit: any old publication has finished before its removal/update.
    public void Retire(string name)
    {
        lock (_gate)
            if (_scopes.TryGetValue(name, out var scope)) scope._active = false;
    }
    public void Stop() { lock ((_parent ?? this)._gate) _active = false; }
    public void Profile(SavedMachine profile)
    {
        lock (_gate)
            _items = [.. _items.Where(item => item.Name != profile.Name), MachineStore.Item(profile) with
            {
                OfflineSinceMs = _items.FirstOrDefault(item => item.Name == profile.Name)?.OfflineSinceMs
            }];
    }
    public void Remove(string name)
    {
        lock (_gate)
        {
            _items = [.. _items.Where(item => item.Name != name)];
            _scopes.Remove(name);
        }
    }

    public void Backend(string machine, RemoteBackend backend)
    {
        if (_parent is { } parent)
        {
            lock (parent._gate) if (_active) parent.Backend(machine, backend);
            return;
        }
        // Comes just before the reachable it's part of: one change, not two.
        lock (_gate)
        {
            var index = Array.FindIndex(_items, item => item.Name == machine);
            if (index < 0 || _items[index].Reachable) Change(machine, item => item with { Backend = backend });
            else
            {
                var next = (MachineItem[])_items.Clone();
                next[index] = next[index] with { Backend = backend };
                _items = next;
            }
        }
        Welcomed?.Invoke(machine);
    }

    /// <summary>Each time a remote says hello: a good moment to check it, with no timer. Set once, on the root.</summary>
    public Action<string>? Welcomed { get; set; }

    /// <summary>The update check's latest answer for a machine; a null name is this machine.</summary>
    public void Updates(string? machine, IReadOnlyList<UpdateItem> updates)
    {
        lock (_gate)
            if (_items.FirstOrDefault(item => item.Name == machine) is not { } held || (held.Updates?.SequenceEqual(updates) ?? false)) return;
        Change(machine, item => item with { Updates = updates });
    }

    /// <summary>Whether the one update is running, and what it's doing or why it failed.</summary>
    public void Updating(string? machine, bool updating, string? note, string? errorReason = null) => Change(machine, item => updating
        ? item with { Updating = true, UpdateNote = note, UpdateErrorReason = null }
        : item with { Updating = false, UpdateNote = note, UpdateErrorReason = errorReason, UpdatePercent = null, UpdateCancellable = false, BytesDownloaded = null, BytesTotal = null });

    /// <summary>The run's one figure on a machine that's part of it.</summary>
    public void UpdateFigure(string? machine, int? percent, bool cancellable) => Change(machine, item => item with { UpdatePercent = percent, UpdateCancellable = cancellable });

    /// <summary>Tracks cumulative download bytes on one machine during staging or tool updates.</summary>
    public void DownloadBytes(string? machine, long? downloaded, long? total) =>
        Change(machine, item => item with { BytesDownloaded = downloaded, BytesTotal = total });

    /// <summary>Track 1 background tool-update summary on one machine.</summary>
    public void SetAutoToolsStatus(string? machine, AutoToolsStatus? status) =>
        Change(machine, item => item with { AutoToolsStatus = status });

    /// <summary>Track 2 apply wait state when user chooses "Wait until idle & update".</summary>
    public void SetApplyWaiting(string? machine, bool waiting, int count) =>
        Change(machine, item => item with { ApplyWaitingIdle = waiting, ApplyWaitingCount = count });

    /// <summary>Local active runs and open terminals for safety display without polling.</summary>
    public void SetLocalActivity(int? activeRuns, int? openTerminals) =>
        Change(null, item => item with { LocalActiveRuns = activeRuns, LocalOpenTerminals = openTerminals });

    /// <summary>Updates or annotates existing <see cref="UpdateItem"/> entries for one machine.</summary>
    public void PatchUpdates(string? machine, Func<IReadOnlyList<UpdateItem>, IReadOnlyList<UpdateItem>> patch) =>
        Change(machine, item =>
        {
            if (item.Updates is not { } current) return item;
            var next = patch(current);
            return current.SequenceEqual(next) ? item : item with { Updates = next };
        });

    /// <summary>Which new version of the app is waiting for someone to press Restart to Update.</summary>
    public void RestartReady(string? version) => Change(null, item => item with { RestartReady = version });

    /// <summary>Whether a press of Restart to Update is under way, and what it's doing or why it failed.</summary>
    public void Restarting(bool restarting, string? note) => Change(null, item => item with { Restarting = restarting, RestartNote = note });

    /// <summary>A machine this app does update after all, whatever it's saved with.</summary>
    public void MayUpdate(string machine) => Change(machine, item => item with { CantUpdate = null });

    /// <summary>Asks the window to quit: a new version of the app is ready to take over.</summary>
    public void QuitWindow() => Change(null, item => item with { Quit = true });

    private void Change(string? machine, Func<MachineItem, MachineItem> change)
    {
        lock (_gate)
        {
            var items = _items;
            var index = Array.FindIndex(items, item => item.Name == machine);
            if (index < 0) return;
            var changed = change(items[index]);
            if (changed == items[index]) return;
            var next = (MachineItem[])items.Clone();
            next[index] = changed;
            _items = next;
            topics.Publish(MachinesFeature.Topic, machine ?? "local", JsonSerializer.Serialize(changed, SessionsJson.Default.MachineItem));
        }
    }

    public void Reachable(string machine) => Set(machine, true, null, reasonCode: null);

    public void Unreachable(string machine, string reason, string? reasonCode = null) => Set(machine, false, reason, reasonCode: reasonCode);

    // A name it doesn't hold is ignored, and an unchanged item isn't swapped.
    private void Set(string machine, bool reachable, string? reason, bool checkedState = true, string? reasonCode = null)
    {
        if (_parent is { } parent)
        {
            lock (parent._gate)
                if (_active) parent.Set(machine, reachable, reason, checkedState, reasonCode);
            return;
        }
        lock (_gate)
        {
            var items = _items;
            var index = Array.FindIndex(items, item => item.Name == machine);
            if (index < 0 || (items[index].Checked == checkedState && items[index].Reachable == reachable && items[index].Reason == reason && items[index].ReasonCode == reasonCode))
                return;
            var next = (MachineItem[])items.Clone();
            next[index] = items[index] with
            {
                Reachable = reachable,
                Checked = checkedState,
                Reason = reason,
                ReasonCode = reasonCode,
                OfflineSinceMs = reachable ? null : items[index].OfflineSinceMs ?? (time ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds()
            };
            _items = next;
            topics.Publish(MachinesFeature.Topic, machine, JsonSerializer.Serialize(next[index], SessionsJson.Default.MachineItem));
        }
    }
}
