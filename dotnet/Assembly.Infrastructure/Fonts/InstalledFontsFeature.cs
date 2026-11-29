using Assembly.Application.Common.Calls;

namespace Assembly.Infrastructure.Fonts;

/// <summary>Owner-only host font enumeration (<c>fonts/listInstalledFamilies</c>) with bounded in-memory caching.</summary>
internal sealed class InstalledFontsFeature(
    TimeProvider time,
    Func<CancellationToken, Task<InstalledFontsResult>>? enumerate = null,
    TimeSpan? cacheDuration = null) : IFeature, IDisposable
{
    private readonly Func<CancellationToken, Task<InstalledFontsResult>> _enumerate =
        enumerate ?? (ct => InstalledFonts.EnumerateAsync(time, ct));
    private readonly TimeSpan _cacheDuration = cacheDuration ?? TimeSpan.FromMinutes(5);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (InstalledFontsResult Result, DateTimeOffset At)? _cached;

    public void Register(ICallRegistry calls) =>
        calls.Read("fonts", "listInstalledFamilies", FontsJson.Default.ListInstalledFontsArgs,
            FontsJson.Default.InstalledFontsResult, ListAsync);

    internal async Task<InstalledFontsResult> ListAsync(ListInstalledFontsArgs _, CallContext call)
    {
        if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
        call.Cancellation.ThrowIfCancellationRequested();
        var now = time.GetUtcNow();
        if (_cached is { } existing && now - existing.At < _cacheDuration)
            return existing.Result;

        await _gate.WaitAsync(call.Cancellation);
        try
        {
            now = time.GetUtcNow();
            if (_cached is { } warm && now - warm.At < _cacheDuration)
                return warm.Result;
            var result = await _enumerate(call.Cancellation);
            _cached = (result, time.GetUtcNow());
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
