using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;

namespace Assembly.Application.Features.Chat.Sessions;

public sealed partial class SessionRegistry : IProviderAdapters
{
    internal SharedAdapter Adapter(string agentId) =>
        _adapters.GetOrAdd(agentId, id => new SharedAdapter(_launcher, id, _time, _log));

    Task<ProviderProbeResult> IProviderAdapters.ProbeAsync(AgentDescriptor descriptor, string configurationTargetId,
        string probeFolder, CancellationToken ct) => Adapter(descriptor.Id).ProbeAsync(descriptor, configurationTargetId, probeFolder, ct);

    async Task<ProviderAdapterCapture?> IProviderAdapters.CaptureAsync(string provider, string configurationTargetId, CancellationToken ct)
    {
        if (!_adapters.TryGetValue(provider, out var adapter)) return null;
        var running = await adapter.CaptureAsync(configurationTargetId, ct);
        return running is null ? null : new Capture(this, adapter, running);
    }

    void IProviderAdapters.InvalidateComposerCatalogue(string provider) => _discovery.Invalidate(provider);

    async Task IProviderAdapters.InvalidateAndStopAsync(string provider, CancellationToken ct)
    {
        _discovery.Invalidate(provider);
        if (_adapters.TryGetValue(provider, out var adapter))
            await adapter.RetireCurrentAsync(ct);
    }

    async Task IProviderAdapters.RetireAsync(ProviderAdapterCapture capture, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (capture is not Capture owned || owned.Owner != this)
            throw new CallFailed("The selected adapter is no longer available.");
        await owned.Adapter.RetireAsync(owned.Running, null);
    }

    public async Task<bool> RetireProviderIfIdleAsync(string provider, CancellationToken ct) =>
        !_adapters.TryGetValue(provider, out var adapter) || await adapter.RetireIfIdleAsync(ct);

    public bool HasLiveAdapterWork(string provider) =>
        _adapters.TryGetValue(provider, out var adapter) && adapter.HasLiveWork();

    public IReadOnlyList<string> PinnedAdapterPaths()
    {
        var paths = new List<string>();
        foreach (var adapter in _adapters.Values)
            paths.AddRange(adapter.ActiveBundlePaths());
        return paths;
    }

    private sealed class Capture(SessionRegistry owner, SharedAdapter adapter, RunningAdapter running) : ProviderAdapterCapture
    {
        public SessionRegistry Owner { get; } = owner;
        public SharedAdapter Adapter { get; } = adapter;
        public RunningAdapter Running { get; } = running;
    }
}
