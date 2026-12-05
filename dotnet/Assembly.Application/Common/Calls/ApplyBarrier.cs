namespace Assembly.Application.Common.Calls;

/// <summary>
/// Brief turn-admission guard held while a machine is atomically swapping its desktop app or remote host backend.
/// Prevents new chat turns from sneaking in during the handover window.
/// </summary>
public sealed class ApplyBarrier
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _held = new(StringComparer.Ordinal);

    private static string Key(string? machine) => string.IsNullOrEmpty(machine) ? "local" : machine;

    public bool IsBlocked(string? machine)
    {
        lock (_gate) return _held.TryGetValue(Key(machine), out var count) && count > 0;
    }

    public IDisposable Acquire(string? machine)
    {
        var key = Key(machine);
        lock (_gate) _held[key] = _held.GetValueOrDefault(key) + 1;
        return new Release(this, key);
    }

    public string? RejectionReason(string? machine) =>
        IsBlocked(machine) ? "updating_restart" : null;

    private void ReleaseKey(string key)
    {
        lock (_gate)
        {
            if (!_held.TryGetValue(key, out var count)) return;
            if (count <= 1) _held.Remove(key);
            else _held[key] = count - 1;
        }
    }

    private sealed class Release(ApplyBarrier owner, string key) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) owner.ReleaseKey(key);
        }
    }
}
