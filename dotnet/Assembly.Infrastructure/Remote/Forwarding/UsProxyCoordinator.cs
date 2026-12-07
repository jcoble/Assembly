using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Preferences;
using Assembly.Infrastructure.Engine;

namespace Assembly.Infrastructure.Remote.Forwarding;

/// <summary>
/// Desktop-owned lifecycle coordinator for the opt-in in-app US proxy (<c>off | auto | ssh | tailscale</c>).
/// Persists only the per-(machine, provider) mode preference in <see cref="PreferenceStore"/> (never <c>agents.json</c>
/// and never ephemeral tokens/ports), binds loopback or Tailscale listeners on demand, pushes ephemeral leases to
/// connected remote machines, and tears everything down cleanly on disable, remote disconnect, or app shutdown.
/// </summary>
internal sealed partial class UsProxyCoordinator : IAsyncDisposable
{
    internal const string PreferenceKey = "providers.usProxy";
    private const string ProxyUsername = "assembly";
    private static readonly TimeSpan ReverseTunnelReadyTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RemoteCallTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ShutdownClearTimeout = TimeSpan.FromSeconds(3);

    internal sealed record ResolvedRemote(string EngineMachine, string RouteName, SavedMachine Profile, bool Connected);

    private readonly string _localMachine;
    private readonly PreferenceStore _preferences;
    private readonly RemoteConnections? _connections;
    private readonly IAppDatabase? _db;
    private readonly MachineForward? _forward;
    private readonly TextWriter _log;
    private readonly Func<string?, CancellationToken, Task<TailscaleProbe>> _probeTailscale;
    private readonly Func<string, int, TextWriter, RemoteTunnel> _createReverseTunnel;
    private readonly Func<string, CancellationToken, ResolvedRemote?> _resolveRemote;
    private readonly Func<string, string, string, string, bool, CancellationToken, Task<ProxyLeaseReply>> _pushRemoteLease;
    private readonly Func<string, string, CancellationToken, Task> _clearRemoteLease;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<(string EngineMachine, string Provider), ActiveLease> _active = [];
    private readonly Dictionary<(string EngineMachine, string Provider), (string Message, string Code)> _errors = [];
    private readonly Channel<CoordinatorEvent> _events = Channel.CreateUnbounded<CoordinatorEvent>();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _eventLoop;
    private int _disposed;

    public UsProxyCoordinator(
        string localMachine,
        PreferenceStore preferences,
        RemoteConnections? connections,
        IAppDatabase? db,
        MachineForward? forward,
        TextWriter log,
        Func<string?, CancellationToken, Task<TailscaleProbe>>? probeTailscale = null,
        Func<string, int, TextWriter, RemoteTunnel>? createReverseTunnel = null,
        Func<string, CancellationToken, ResolvedRemote?>? resolveRemote = null,
        Func<string, string, string, string, bool, CancellationToken, Task<ProxyLeaseReply>>? pushRemoteLease = null,
        Func<string, string, CancellationToken, Task>? clearRemoteLease = null)
    {
        _localMachine = localMachine;
        _preferences = preferences;
        _connections = connections;
        _db = db;
        _forward = forward;
        _log = log;
        _probeTailscale = probeTailscale ?? TailscaleDetector.ProbeAsync;
        _createReverseTunnel = createReverseTunnel ?? RemoteTunnel.ForReverseSsh;
        _resolveRemote = resolveRemote ?? ResolveRemoteDefault;
        _pushRemoteLease = pushRemoteLease ?? PushRemoteLeaseDefaultAsync;
        _clearRemoteLease = clearRemoteLease ?? ClearRemoteLeaseDefaultAsync;

        if (_connections is not null)
        {
            _connections.MachineDisconnected += OnMachineDisconnected;
            _connections.MachineReady += OnMachineReady;
            foreach (var (name, _) in _connections.ActiveMachines())
                _events.Writer.TryWrite(new MachineReadyEvent(name));
        }
        _eventLoop = RunEventLoopAsync(_stop.Token);
    }

    public async Task<ProxyStatusReply> GetStatusAsync(string machine, string provider, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(machine) || string.IsNullOrWhiteSpace(provider))
            throw new CallFailed("Machine and provider are required.", "bad_args");

        if (IsLocal(machine))
        {
            var localTs = await _probeTailscale(null, ct);
            return new ProxyStatusReply(
                Machine: _localMachine,
                Provider: provider,
                Mode: "off",
                ActiveTransport: "none",
                Active: false,
                IsRemote: false,
                TailscaleInstalled: localTs.Installed,
                TailscaleRunning: localTs.Running,
                TailscaleIp: localTs.LocalIp,
                TailscaleExitNode: localTs.ExitNodeOnline ? localTs.ExitNodeId : null,
                LastError: null,
                LastErrorCode: null);
        }

        if (_resolveRemote(machine, ct) is not { } resolved)
            throw new CallFailed("Unknown remote machine.", "wrong_machine");

        var probe = await _probeTailscale(resolved.Profile.Ssh, ct);
        await _gate.WaitAsync(ct);
        try
        {
            return BuildStatusLocked(resolved.EngineMachine, provider, probe);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ProxyStatusReply> SaveModeAsync(string machine, string provider, string mode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(machine) || string.IsNullOrWhiteSpace(provider))
            throw new CallFailed("Machine and provider are required.", "bad_args");

        var normalized = NormalizeMode(mode);
        if (normalized is null)
            throw new CallFailed("Proxy mode must be off, auto, ssh, or tailscale.", "bad_args");

        if (IsLocal(machine))
        {
            if (normalized == "off")
                return await GetStatusAsync(machine, provider, ct);
            throw new CallFailed("In-app US proxy only applies to remote machines.", "local_machine_unsupported");
        }

        if (_resolveRemote(machine, ct) is not { } resolved)
            throw new CallFailed("Unknown remote machine.", "wrong_machine");

        var key = (resolved.EngineMachine, provider);
        await _gate.WaitAsync(ct);
        try
        {
            if (normalized == "off")
            {
                await TeardownLeaseLockedAsync(key, notifyRemote: resolved.Connected, ct);
                SavePreferenceLocked(resolved.EngineMachine, provider, "off");
                _errors.Remove(key);
                var offProbe = await _probeTailscale(resolved.Profile.Ssh, ct);
                return BuildStatusLocked(resolved.EngineMachine, provider, offProbe);
            }

            if (!resolved.Connected)
            {
                var message = $"Remote machine {resolved.RouteName} is disconnected.";
                _errors[key] = (message, "us_proxy_unavailable");
                throw new CallFailed(message, "us_proxy_unavailable");
            }

            var probe = await _probeTailscale(resolved.Profile.Ssh, ct);
            _active.TryGetValue(key, out var prior);
            // Build and verify the replacement lease BEFORE persisting the preference or tearing down an existing
            // working lease, so a failed switch never persists a broken mode or drops a healthy tunnel.
            var replacement = await BuildLeaseAsync(resolved.EngineMachine, resolved.RouteName, resolved.Profile, provider, normalized, probe, prior, ct);
            _active[key] = replacement;
            SavePreferenceLocked(resolved.EngineMachine, provider, normalized);
            _errors.Remove(key);
            if (prior is not null)
                await DisposeLeaseLocalOnlyAsync(prior);
            return BuildStatusLocked(resolved.EngineMachine, provider, probe);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ActiveLease> BuildLeaseAsync(
        string engineMachine,
        string routeName,
        SavedMachine profile,
        string provider,
        string mode,
        TailscaleProbe probe,
        ActiveLease? prior,
        CancellationToken ct)
    {
        var key = (engineMachine, provider);
        if (mode is "auto" or "tailscale")
        {
            var (lease, failure) = await TryEstablishTailscaleAsync(engineMachine, routeName, provider, mode, probe, ct);
            if (lease is not null)
                return lease;
            if (mode == "tailscale")
            {
                var errorMessage = failure ?? "Tailscale proxy could not be reached by the remote machine.";
                _errors[key] = (errorMessage, "us_proxy_unavailable");
                throw new CallFailed(errorMessage, "us_proxy_unavailable");
            }
            if (failure is not null)
                _log.WriteLine($"us-proxy ({routeName}/{provider}): Tailscale unavailable ({failure}); falling back to SSH reverse tunnel");
        }

        try
        {
            return await EstablishReverseSshAsync(engineMachine, routeName, profile, provider, mode, prior, ct);
        }
        catch (CallFailed error)
        {
            var code = string.IsNullOrWhiteSpace(error.Reason) ? "us_proxy_unavailable" : error.Reason;
            _errors[key] = (error.Message, code);
            throw;
        }
    }

    private async Task<(ActiveLease? Lease, string? Error)> TryEstablishTailscaleAsync(
        string engineMachine,
        string routeName,
        string provider,
        string mode,
        TailscaleProbe probe,
        CancellationToken ct)
    {
        if (!probe.Running || probe.LocalIp is null || !IPAddress.TryParse(probe.LocalIp, out var localIp)
            || !TailscaleDetector.IsTailscaleIpv4(localIp))
            return (null, "Tailscale is not running on this computer.");

        IPAddress? allowedPeer = probe.PeerIp is not null && IPAddress.TryParse(probe.PeerIp, out var parsedPeer)
            && TailscaleDetector.IsTailscaleIpv4(parsedPeer)
            ? parsedPeer
            : null;

        var token = HttpConnectProxyServer.GenerateToken();
        HttpConnectProxyServer proxy;
        try
        {
            proxy = HttpConnectProxyServer.Start(localIp, ProxyUsername, token, allowedPeerAddress: allowedPeer, log: _log);
        }
        catch (Exception error)
        {
            return (null, $"Could not bind Tailscale proxy listener: {error.Message}");
        }

        try
        {
            var proxyUrl = $"http://{ProxyUsername}:{token}@{localIp}:{proxy.Port}";
            var reply = await PushRemoteLeaseAsync(engineMachine, provider, proxyUrl, "tailscale", probeReachability: true, ct);
            if (!reply.Active || !reply.Reachable)
            {
                await proxy.DisposeAsync();
                return (null, reply.Error ?? "Remote host could not connect to the local Tailscale proxy.");
            }
            var lease = new ActiveLease(engineMachine, routeName, provider, mode, "tailscale", token, proxy, reverseTunnel: null, leaseActive: true)
            {
                LastPushedProxyUrl = proxyUrl
            };
            return (lease, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await proxy.DisposeAsync();
            throw;
        }
        catch (Exception error)
        {
            await proxy.DisposeAsync();
            return (null, $"Tailscale proxy handoff failed: {error.Message}");
        }
    }

    private async Task<ActiveLease> EstablishReverseSshAsync(
        string engineMachine,
        string routeName,
        SavedMachine profile,
        string provider,
        string mode,
        ActiveLease? prior,
        CancellationToken ct)
    {
        var token = HttpConnectProxyServer.GenerateToken();
        var proxy = HttpConnectProxyServer.Start(IPAddress.Loopback, ProxyUsername, token, log: _log);
        RemoteTunnel? tunnel = null;
        var leasePushed = false;
        try
        {
            tunnel = _createReverseTunnel(profile.Ssh, proxy.Port, _log);
            var lease = new ActiveLease(engineMachine, routeName, provider, mode, "ssh", token, proxy, tunnel, leaseActive: false);
            // Subscribe BEFORE awaiting readiness or pushing the remote lease so a drop or port rotation during
            // setup is never missed; _eventLoop synchronizes on _gate before observing _active[key].
            tunnel.Exited += () => _events.Writer.TryWrite(new TunnelExitedEvent(lease));
            tunnel.ReverseForwarding += port => _events.Writer.TryWrite(new TunnelRotatedEvent(lease, port));

            int allocatedPort;
            using (var readyCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token))
            {
                readyCts.CancelAfter(ReverseTunnelReadyTimeout);
                try { allocatedPort = await tunnel.ReverseForwardReady.WaitAsync(readyCts.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new CallFailed($"Timed out establishing SSH reverse proxy tunnel to {routeName}.", "us_proxy_unavailable");
                }
            }
            if (allocatedPort <= 0)
                throw new CallFailed($"SSH reverse proxy tunnel to {routeName} exited before binding a remote port.", "us_proxy_unavailable");

            var portToPush = tunnel.ReversePort > 0 ? tunnel.ReversePort : allocatedPort;
            var proxyUrl = $"http://{ProxyUsername}:{token}@127.0.0.1:{portToPush}";
            var reply = await PushRemoteLeaseAsync(engineMachine, provider, proxyUrl, "ssh", probeReachability: true, ct);
            if (!reply.Active || !reply.Reachable)
                throw new CallFailed($"Remote machine {routeName} could not reach the SSH proxy tunnel.", "us_proxy_unavailable");
            leasePushed = true;

            var finalPort = portToPush;
            var finalProxyUrl = proxyUrl;
            // Reconcile if the tunnel dropped or rotated to a different remote port while PushRemoteLeaseAsync was in flight.
            var postPushPort = tunnel.ReversePort;
            if (postPushPort <= 0)
                throw new CallFailed($"SSH reverse proxy tunnel to {routeName} dropped during setup.", "us_proxy_unavailable");
            if (postPushPort != portToPush)
            {
                var rotatedUrl = $"http://{ProxyUsername}:{token}@127.0.0.1:{postPushPort}";
                var rotatedReply = await PushRemoteLeaseAsync(engineMachine, provider, rotatedUrl, "ssh", probeReachability: true, ct);
                if (!rotatedReply.Active || !rotatedReply.Reachable || tunnel.ReversePort <= 0)
                    throw new CallFailed($"Remote machine {routeName} could not reach the rotated SSH proxy tunnel.", "us_proxy_unavailable");
                finalPort = postPushPort;
                finalProxyUrl = rotatedUrl;
            }

            lease.LastPushedPort = finalPort;
            lease.LastPushedProxyUrl = finalProxyUrl;
            lease.LeaseActive = true;
            return lease;
        }
        catch
        {
            if (tunnel is not null) await tunnel.DisposeAsync();
            await proxy.DisposeAsync();
            if (leasePushed)
                await RestoreOrClearRemoteLeaseAsync(engineMachine, provider, prior, CancellationToken.None);
            throw;
        }
    }

    private async Task RestoreOrClearRemoteLeaseAsync(string engineMachine, string provider, ActiveLease? prior, CancellationToken ct)
    {
        if (prior is { LeaseActive: true })
        {
            var priorPort = prior.ActiveTransport == "ssh" ? prior.ReverseTunnel?.ReversePort ?? 0 : 0;
            var priorUrl = prior.ActiveTransport == "ssh"
                ? (priorPort > 0 ? $"http://{ProxyUsername}:{prior.Token}@127.0.0.1:{priorPort}" : null)
                : prior.LastPushedProxyUrl;
            if (!string.IsNullOrEmpty(priorUrl))
            {
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(ShutdownClearTimeout);
                    var restored = await PushRemoteLeaseAsync(engineMachine, provider, priorUrl, prior.ActiveTransport, probeReachability: true, deadline.Token);
                    if (restored.Active && restored.Reachable)
                    {
                        if (priorPort > 0) prior.LastPushedPort = priorPort;
                        prior.LastPushedProxyUrl = priorUrl;
                        return;
                    }
                }
                catch (Exception) { }
            }
            prior.LeaseActive = false;
            prior.LastPushedPort = 0;
            prior.LastPushedProxyUrl = null;
        }
        await TryClearRemoteLeaseAsync(engineMachine, provider, ct);
    }

    private ResolvedRemote? ResolveRemoteDefault(string machineOrName, CancellationToken ct)
    {
        if (_connections is null || _db is null) return null;
        if (!_connections.TryResolveRemote(_db, machineOrName, ct, out var engineMachine, out var routeName, out var profile, out var remote))
            return null;
        return new ResolvedRemote(engineMachine, routeName, profile, remote is not null);
    }

    private Task<ProxyLeaseReply> PushRemoteLeaseAsync(
        string engineMachine,
        string provider,
        string proxyUrl,
        string transportMode,
        bool probeReachability,
        CancellationToken ct) =>
        _pushRemoteLease(engineMachine, provider, proxyUrl, transportMode, probeReachability, ct);

    private async Task<ProxyLeaseReply> PushRemoteLeaseDefaultAsync(
        string engineMachine,
        string provider,
        string proxyUrl,
        string transportMode,
        bool probeReachability,
        CancellationToken ct)
    {
        if (_forward is null) throw new CallFailed("Remote forwarding is unavailable.", "us_proxy_unavailable");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        deadline.CancelAfter(RemoteCallTimeout);
        var payload = JsonSerializer.SerializeToElement(
            new SetProxyLeaseArgs(provider, proxyUrl, transportMode, probeReachability),
            ProxyJsonContext.Default.SetProxyLeaseArgs);
        var raw = await _forward.CallAsync(engineMachine, "providers", "setProxyLease", payload, bulk: false, deadline.Token);
        var reply = raw.Deserialize(ProxyJsonContext.Default.ProxyLeaseReply);
        return reply ?? throw new CallFailed("Invalid remote proxy lease reply.", "us_proxy_unavailable");
    }

    private async Task ClearRemoteLeaseDefaultAsync(string engineMachine, string provider, CancellationToken ct)
    {
        if (_forward is null) return;
        var payload = JsonSerializer.SerializeToElement(
            new ClearProxyLeaseArgs(provider),
            ProxyJsonContext.Default.ClearProxyLeaseArgs);
        await _forward.CallAsync(engineMachine, "providers", "clearProxyLease", payload, bulk: false, ct);
    }

    private async Task TryClearRemoteLeaseAsync(string engineMachine, string provider, CancellationToken ct)
    {
        try
        {
            // Never link _stop.Token here: DisposeAsync cancels _stop before clearing active remote leases,
            // so shutdown uses an independent bounded 3s deadline instead of an already-cancelled token.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(ShutdownClearTimeout);
            await _clearRemoteLease(engineMachine, provider, deadline.Token);
        }
        catch (Exception) { }
    }

    private async Task TeardownLeaseLockedAsync((string EngineMachine, string Provider) key, bool notifyRemote, CancellationToken ct)
    {
        if (!_active.Remove(key, out var existing))
        {
            if (notifyRemote) await TryClearRemoteLeaseAsync(key.EngineMachine, key.Provider, ct);
            return;
        }
        existing.LeaseActive = false;
        if (notifyRemote)
            await TryClearRemoteLeaseAsync(existing.EngineMachine, existing.Provider, ct);
        await DisposeLeaseLocalOnlyAsync(existing);
    }

    private static async Task DisposeLeaseLocalOnlyAsync(ActiveLease lease)
    {
        lease.LeaseActive = false;
        if (lease.ReverseTunnel is not null)
            await lease.ReverseTunnel.DisposeAsync();
        await lease.Proxy.DisposeAsync();
    }

    private ProxyStatusReply BuildStatusLocked(string engineMachine, string provider, TailscaleProbe probe)
    {
        var key = (engineMachine, provider);
        var savedMode = ReadModeLocked(engineMachine, provider);
        _active.TryGetValue(key, out var active);
        _errors.TryGetValue(key, out var err);
        var isActive = active is { LeaseActive: true };
        return new ProxyStatusReply(
            Machine: engineMachine,
            Provider: provider,
            Mode: savedMode,
            ActiveTransport: isActive ? active!.ActiveTransport : "none",
            Active: isActive,
            IsRemote: true,
            TailscaleInstalled: probe.Installed,
            TailscaleRunning: probe.Running,
            TailscaleIp: probe.LocalIp,
            TailscaleExitNode: probe.ExitNodeOnline ? probe.ExitNodeId : null,
            LastError: err.Message,
            LastErrorCode: err.Code);
    }

    /// <summary>Tears down active leases and clears persisted US proxy preferences for a retired/uninstalled remote machine.</summary>
    public async Task ClearMachineAsync(string routeName, string? engineMachine, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        await _gate.WaitAsync(ct);
        try
        {
            var activeKeys = _active
                .Where(pair => string.Equals(pair.Value.RouteName, routeName, StringComparison.Ordinal) ||
                               (!string.IsNullOrEmpty(engineMachine) && string.Equals(pair.Key.EngineMachine, engineMachine, StringComparison.Ordinal)))
                .Select(pair => pair.Key)
                .ToList();
            foreach (var key in activeKeys)
                await TeardownLeaseLockedAsync(key, notifyRemote: false, ct);

            var errorKeys = _errors.Keys
                .Where(k => string.Equals(k.EngineMachine, routeName, StringComparison.Ordinal) ||
                            (!string.IsNullOrEmpty(engineMachine) && string.Equals(k.EngineMachine, engineMachine, StringComparison.Ordinal)))
                .ToList();
            foreach (var key in errorKeys)
                _errors.Remove(key);

            RemoveMachinePreferencesLocked(routeName, engineMachine);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_connections is not null)
        {
            _connections.MachineDisconnected -= OnMachineDisconnected;
            _connections.MachineReady -= OnMachineReady;
        }
        _events.Writer.TryComplete();
        await _stop.CancelAsync();
        try { await _eventLoop; } catch (Exception) { }

        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            var keys = _active.Keys.ToList();
            foreach (var key in keys)
                await TeardownLeaseLockedAsync(key, notifyRemote: true, CancellationToken.None);
        }
        finally { _gate.Release(); }

        _stop.Dispose();
        _gate.Dispose();
    }
}
