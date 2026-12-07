using System.Text.Json;
using Assembly.Application.Common.Calls;

namespace Assembly.Infrastructure.Remote.Forwarding;

internal sealed partial class UsProxyCoordinator
{
    private void OnMachineDisconnected(string routeName) =>
        _events.Writer.TryWrite(new MachineDisconnectedEvent(routeName));

    private void OnMachineReady(string routeName) =>
        _events.Writer.TryWrite(new MachineReadyEvent(routeName));

    private async Task RunEventLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var item in _events.Reader.ReadAllAsync(ct))
            {
                try
                {
                    switch (item)
                    {
                        case MachineDisconnectedEvent disconnected:
                            await HandleMachineDisconnectedAsync(disconnected.RouteName, ct);
                            break;
                        case MachineReadyEvent ready:
                            await HandleMachineReadyAsync(ready.RouteName, ct);
                            break;
                        case TunnelExitedEvent exited:
                            await HandleTunnelExitedAsync(exited.Lease, ct);
                            break;
                        case TunnelRotatedEvent rotated:
                            await HandleTunnelRotatedAsync(rotated.Lease, rotated.AllocatedPort, ct);
                            break;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception error)
                {
                    _log.WriteLine($"us-proxy background event error: {error.Message}");
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task HandleMachineDisconnectedAsync(string routeName, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var keys = _active.Where(pair => string.Equals(pair.Value.RouteName, routeName, StringComparison.Ordinal))
                .Select(pair => pair.Key).ToList();
            foreach (var key in keys)
                await TeardownLeaseLockedAsync(key, notifyRemote: false, ct);
        }
        finally { _gate.Release(); }
    }

    private async Task HandleMachineReadyAsync(string routeName, CancellationToken ct)
    {
        if (_resolveRemote(routeName, ct) is not { Connected: true } resolved)
            return;

        List<(string Provider, string Mode)> wanted;
        await _gate.WaitAsync(ct);
        try
        {
            wanted = ReadSavedProvidersForMachineLocked(resolved.EngineMachine);
        }
        finally { _gate.Release(); }
        if (wanted.Count == 0) return;

        var probe = await _probeTailscale(resolved.Profile.Ssh, ct);
        await _gate.WaitAsync(ct);
        try
        {
            foreach (var (provider, mode) in wanted)
            {
                var key = (resolved.EngineMachine, provider);
                if (_active.TryGetValue(key, out var current) && current.LeaseActive) continue;
                try
                {
                    var restored = await BuildLeaseAsync(resolved.EngineMachine, resolved.RouteName, resolved.Profile, provider, mode, probe, prior: null, ct);
                    _active[key] = restored;
                    _errors.Remove(key);
                    if (current is not null)
                        await DisposeLeaseLocalOnlyAsync(current);
                }
                catch (CallFailed error)
                {
                    _log.WriteLine($"us-proxy restore failed ({resolved.RouteName}/{provider}): {error.Message}");
                }
            }
        }
        finally { _gate.Release(); }
    }

    private async Task HandleTunnelExitedAsync(ActiveLease lease, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var key = (lease.EngineMachine, lease.Provider);
            if (!_active.TryGetValue(key, out var current) || !ReferenceEquals(current, lease)) return;
            // Ignore stale exit events when the tunnel has already reconnected with a live reverse port.
            if (lease.ReverseTunnel is { ReversePort: > 0 }) return;
            lease.LeaseActive = false;
            lease.LastPushedPort = 0;
            lease.LastPushedProxyUrl = null;
            await TryClearRemoteLeaseAsync(lease.EngineMachine, lease.Provider, ct);
        }
        finally { _gate.Release(); }
    }

    private async Task HandleTunnelRotatedAsync(ActiveLease lease, int allocatedPort, CancellationToken ct)
    {
        if (allocatedPort <= 0) return;
        await _gate.WaitAsync(ct);
        try
        {
            var key = (lease.EngineMachine, lease.Provider);
            if (!_active.TryGetValue(key, out var current) || !ReferenceEquals(current, lease)) return;
            // Ignore stale queued port events if the tunnel has moved on or if this exact port is already live.
            if (lease.ReverseTunnel is { } tunnel && tunnel.ReversePort != allocatedPort) return;
            if (lease.LeaseActive && lease.LastPushedPort == allocatedPort) return;
            var proxyUrl = $"http://{ProxyUsername}:{lease.Token}@127.0.0.1:{allocatedPort}";
            try
            {
                var reply = await PushRemoteLeaseAsync(lease.EngineMachine, lease.Provider, proxyUrl, "ssh", probeReachability: true, ct);
                lease.LeaseActive = reply.Active && reply.Reachable;
                if (lease.LeaseActive)
                {
                    lease.LastPushedPort = allocatedPort;
                    lease.LastPushedProxyUrl = proxyUrl;
                    _errors.Remove(key);
                }
                else
                {
                    lease.LastPushedPort = 0;
                    lease.LastPushedProxyUrl = null;
                    _errors[key] = (reply.Error ?? "Remote proxy rotation probe failed.", "us_proxy_unavailable");
                }
            }
            catch (Exception error)
            {
                lease.LeaseActive = false;
                lease.LastPushedPort = 0;
                lease.LastPushedProxyUrl = null;
                _errors[key] = (error.Message, "us_proxy_unavailable");
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Reads the nested <c>machine -&gt; provider -&gt; mode</c> preference map so machine IDs containing
    /// colons or special characters never collide with prefix/delimiter scans.
    /// </summary>
    internal Dictionary<string, Dictionary<string, string>> ReadAllPreferencesLocked()
    {
        var raw = _preferences.Read(PreferenceKey);
        if (string.IsNullOrWhiteSpace(raw)) return new(StringComparer.Ordinal);
        try
        {
            var parsed = JsonSerializer.Deserialize(raw, ProxyJsonContext.Default.DictionaryStringDictionaryStringString);
            if (parsed is null) return new(StringComparer.Ordinal);
            var copy = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            foreach (var (machine, providers) in parsed)
            {
                if (providers is null) continue;
                copy[machine] = new Dictionary<string, string>(providers, StringComparer.Ordinal);
            }
            return copy;
        }
        catch (JsonException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    private string ReadModeLocked(string engineMachine, string provider)
    {
        var map = ReadAllPreferencesLocked();
        if (map.TryGetValue(engineMachine, out var providers)
            && providers.TryGetValue(provider, out var mode)
            && NormalizeMode(mode) is { } valid)
            return valid;
        return "off";
    }

    internal List<(string Provider, string Mode)> ReadSavedProvidersForMachineLocked(string engineMachine)
    {
        var result = new List<(string Provider, string Mode)>();
        var map = ReadAllPreferencesLocked();
        if (!map.TryGetValue(engineMachine, out var providers)) return result;
        foreach (var (provider, value) in providers)
        {
            var mode = NormalizeMode(value);
            if (!string.IsNullOrWhiteSpace(provider) && mode is not null and not "off")
                result.Add((provider, mode));
        }
        return result;
    }

    private void SavePreferenceLocked(string engineMachine, string provider, string mode)
    {
        var map = ReadAllPreferencesLocked();
        if (mode == "off")
        {
            if (map.TryGetValue(engineMachine, out var existing))
            {
                existing.Remove(provider);
                if (existing.Count == 0) map.Remove(engineMachine);
            }
        }
        else
        {
            if (!map.TryGetValue(engineMachine, out var existing))
                map[engineMachine] = existing = new Dictionary<string, string>(StringComparer.Ordinal);
            existing[provider] = mode;
        }

        WritePreferencesMapLocked(map);
    }

    private void RemoveMachinePreferencesLocked(string routeName, string? engineMachine)
    {
        var map = ReadAllPreferencesLocked();
        var changed = !string.IsNullOrEmpty(routeName) && map.Remove(routeName);
        if (!string.IsNullOrEmpty(engineMachine))
            changed |= map.Remove(engineMachine);
        if (changed)
            WritePreferencesMapLocked(map);
    }

    private void WritePreferencesMapLocked(Dictionary<string, Dictionary<string, string>> map)
    {
        var wrapper = new Dictionary<string, Dictionary<string, Dictionary<string, string>>>(StringComparer.Ordinal)
        {
            [PreferenceKey] = map,
        };
        var element = JsonSerializer.SerializeToElement(wrapper, ProxyJsonContext.Default.DictionaryStringDictionaryStringDictionaryStringString);
        _preferences.Save(element);
    }

    private bool IsLocal(string machine) =>
        string.Equals(machine, _localMachine, StringComparison.Ordinal)
        || string.Equals(machine, "local", StringComparison.OrdinalIgnoreCase);

    internal static string? NormalizeMode(string? mode) =>
        mode?.Trim().ToLowerInvariant() switch
        {
            "off" => "off",
            "auto" => "auto",
            "ssh" => "ssh",
            "tailscale" => "tailscale",
            _ => null,
        };

    private sealed class ActiveLease(
        string engineMachine,
        string routeName,
        string provider,
        string mode,
        string activeTransport,
        string token,
        HttpConnectProxyServer proxy,
        RemoteTunnel? reverseTunnel,
        bool leaseActive)
    {
        public string EngineMachine { get; } = engineMachine;
        public string RouteName { get; } = routeName;
        public string Provider { get; } = provider;
        public string Mode { get; } = mode;
        public string ActiveTransport { get; } = activeTransport;
        public string Token { get; } = token;
        public HttpConnectProxyServer Proxy { get; } = proxy;
        public RemoteTunnel? ReverseTunnel { get; } = reverseTunnel;
        public bool LeaseActive { get; set; } = leaseActive;
        public int LastPushedPort { get; set; }
        public string? LastPushedProxyUrl { get; set; }
    }

    private abstract record CoordinatorEvent;
    private sealed record MachineDisconnectedEvent(string RouteName) : CoordinatorEvent;
    private sealed record MachineReadyEvent(string RouteName) : CoordinatorEvent;
    private sealed record TunnelExitedEvent(ActiveLease Lease) : CoordinatorEvent;
    private sealed record TunnelRotatedEvent(ActiveLease Lease, int AllocatedPort) : CoordinatorEvent;
}
