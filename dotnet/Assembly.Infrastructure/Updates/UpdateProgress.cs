using Assembly.Application.Common.Machines;

namespace Assembly.Infrastructure.Updates;

/// <summary>
/// Per-machine progress figure and cancellation control. Each machine computes its own percentage independently from its
/// own downloads and items, capped at 99 until its run ends. <see cref="Installing"/> and cancellation are scoped per-place
/// so one machine entering install does not block cancelling another machine still downloading or waiting.
/// </summary>
internal sealed class UpdateProgress(MachineStatus status)
{
    /// <summary>This computer's place: the empty SSH target the release shell runs it with.</summary>
    internal const string ThisMachine = "";

    private sealed class Place(string? machine, int pieces, bool downloads, CancellationTokenSource cancel)
    {
        internal readonly string? Machine = machine;
        internal readonly int Pieces = pieces;
        internal readonly bool Downloads = downloads;
        internal readonly CancellationTokenSource Cancel = cancel;
        internal int Done;
        internal int Percent;
        internal bool Cancellable;
        internal bool HasPublished;
        internal bool Installing;
        internal bool Cancelled;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Place> _places = [];
    private readonly Dictionary<(string Place, string Name), (long Done, long Total)> _downloads = [];

    /// <param name="machine">Null is this app.</param>
    /// <param name="place">Its SSH target, which is how the steps further down know it.</param>
    /// <param name="pieces">What it updates that has no size of its own.</param>
    /// <param name="downloads">Whether anything it brings is downloaded before it installs.</param>
    internal CancellationToken Begin(string? machine, string place, int pieces, bool downloads)
    {
        lock (_gate)
        {
            ClearDownloads(place);
            if (_places.Remove(place, out var previous)) previous.Cancel.Dispose();
            var entry = new Place(machine, pieces, downloads, new CancellationTokenSource());
            _places[place] = entry;
            PublishPlace(place, entry, always: true);
            return entry.Cancel.Token;
        }
    }

    internal void Download(string place, string name, long done, long total)
    {
        string? machine;
        lock (_gate)
        {
            if (!_places.TryGetValue(place, out var entry)) return;
            _downloads[(place, name)] = (done, total);
            machine = entry.Machine;
            PublishPlace(place, entry);
        }
        status.DownloadBytes(machine, done, total);
    }

    /// <summary>One item with no size finished.</summary>
    internal void Piece(string place)
    {
        lock (_gate)
        {
            if (!_places.TryGetValue(place, out var found)) return;
            found.Done = Math.Min(found.Done + 1, found.Pieces);
            PublishPlace(place, found);
        }
    }

    /// <summary>
    /// An install is about to change this machine, taking Cancel away from this place alone. A Cancel that got here first
    /// stops it. A machine that isn't in a run, like a standalone install without a progress slot, changes nothing.
    /// </summary>
    internal void Installing(string place)
    {
        lock (_gate)
        {
            if (!_places.TryGetValue(place, out var entry)) return;
            if (entry.Cancelled || entry.Cancel.IsCancellationRequested) throw new OperationCanceledException(entry.Cancel.Token);
            entry.Installing = true;
            PublishPlace(place, entry);
        }
    }

    /// <summary>Restores cancellability for <paramref name="place"/> when a pre-commit check returns to waiting.</summary>
    internal void ClearInstalling(string place)
    {
        lock (_gate)
        {
            if (!_places.TryGetValue(place, out var entry)) return;
            entry.Installing = false;
            PublishPlace(place, entry, always: true);
        }
    }

    internal bool IsInstalling(string place)
    {
        lock (_gate) return _places.TryGetValue(place, out var entry) && entry.Installing;
    }

    internal void Republish(string place)
    {
        lock (_gate)
        {
            if (_places.TryGetValue(place, out var entry)) PublishPlace(place, entry, always: true);
        }
    }

    /// <summary>This machine has nothing left to do, however it went.</summary>
    internal void End(string place)
    {
        lock (_gate)
        {
            ClearDownloads(place);
            if (!_places.Remove(place, out var found)) return;
            found.Cancel.Dispose();
        }
    }

    /// <summary>Cancels one specific machine if its download/waiting is still cancellable, without interrupting others.</summary>
    internal bool CancelMachine(string? machine)
    {
        CancellationTokenSource? target = null;
        lock (_gate)
        {
            var pair = _places.FirstOrDefault(kv => kv.Value.Machine == machine);
            if (pair.Value is not { } entry || entry.Installing || entry.Cancelled || !entry.Downloads) return false;
            entry.Cancelled = true;
            target = entry.Cancel;
            PublishPlace(pair.Key, entry, always: true);
        }
        CancelSafe(target);
        return true;
    }

    /// <summary>Cancels every non-installing active place and returns true if at least one place was cancelled.</summary>
    internal bool Cancel()
    {
        List<CancellationTokenSource> targets = [];
        lock (_gate)
        {
            foreach (var (place, entry) in _places)
            {
                if (entry.Installing || entry.Cancelled || !entry.Downloads) continue;
                entry.Cancelled = true;
                targets.Add(entry.Cancel);
                PublishPlace(place, entry, always: true);
            }
        }
        foreach (var target in targets) CancelSafe(target);
        return targets.Count > 0;
    }

    private static void CancelSafe(CancellationTokenSource target)
    {
        try { target.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void ClearDownloads(string place)
    {
        foreach (var key in _downloads.Keys.Where(k => k.Place == place).ToArray())
            _downloads.Remove(key);
    }

    private void PublishPlace(string place, Place entry, bool always = false)
    {
        var percent = Math.Max(entry.Percent, PlacePercent(place, entry));
        var cancellable = entry.Downloads && !entry.Installing && !entry.Cancelled;
        if (!always && entry.HasPublished && percent == entry.Percent && cancellable == entry.Cancellable) return;
        entry.Percent = percent;
        entry.Cancellable = cancellable;
        entry.HasPublished = true;
        status.UpdateFigure(entry.Machine, percent, cancellable);
    }

    private int PlacePercent(string place, Place entry)
    {
        var placeDownloads = _downloads.Where(kv => kv.Key.Place == place).Select(kv => kv.Value).ToArray();
        var sizes = placeDownloads.Sum(item => item.Total);
        var worth = placeDownloads.Length == 0 ? 1 : (double)sizes / placeDownloads.Length;
        var whole = sizes + (entry.Pieces * worth);
        if (whole <= 0) return 0;
        var done = placeDownloads.Sum(item => item.Done) + (entry.Done * worth);
        return Math.Min(99, (int)(done * 100 / whole));
    }
}
