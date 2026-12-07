using System.Net;
using Assembly.Application.Common.Calls;

namespace Assembly.Infrastructure.Remote.Forwarding;

/// <summary>An in-memory ephemeral proxy lease bound to one Desktop connection and one provider ID.</summary>
public sealed record RuntimeProxyLease(
    string ProviderId,
    string ConnectionId,
    string ProxyUrl,
    string Mode,
    long Revision);

/// <summary>
/// Ephemeral in-memory proxy lease registry hosted on the machine that launches provider adapters.
/// Leases are scoped to <c>(providerId, call.Connection)</c>, never persisted to SQLite or <c>agents.json</c>,
/// and automatically cleared when the owning Desktop connection closes.
/// </summary>
public sealed class RuntimeProxyRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string ProviderId, string ConnectionId), RuntimeProxyLease> _leases = [];
    private readonly Dictionary<string, CancellationTokenRegistration> _connectionCleanups = new(StringComparer.Ordinal);
    private long _nextRevision;

    /// <summary>Validates and validates a proxy URL pointing strictly to loopback (<c>127.0.0.1</c>) or Tailscale (<c>100.64.0.0/10</c>).</summary>
    public static bool TryParseEndpoint(string proxyUrl, out IPAddress address, out int port)
    {
        address = IPAddress.None;
        port = 0;
        if (string.IsNullOrWhiteSpace(proxyUrl)) return false;
        if (!Uri.TryCreate(proxyUrl, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase)) return false;
        if (uri.Port is <= 0 or > 65535) return false;
        if (!IPAddress.TryParse(uri.Host, out var parsed)) return false;
        if (!HttpConnectProxyServer.IsPermittedBindAddress(parsed)) return false;
        address = parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4() : parsed;
        port = uri.Port;
        return true;
    }

    /// <summary>
    /// Stores or replaces the proxy lease for <paramref name="providerId"/> owned by <paramref name="connectionId"/>
    /// and binds cleanup to <paramref name="connectionClosed"/>.
    /// </summary>
    public RuntimeProxyLease SetLease(
        string providerId,
        string connectionId,
        string proxyUrl,
        string mode,
        CancellationToken connectionClosed)
    {
        if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(connectionId))
            throw new CallFailed("Proxy lease requires a provider and connection.", "bad_args");
        if (!TryParseEndpoint(proxyUrl, out _, out _))
            throw new CallFailed("Proxy lease URL must target loopback or Tailscale IPv4 over HTTP.", "bad_args");

        lock (_gate)
        {
            if (connectionClosed.IsCancellationRequested)
                throw new CallFailed("Connection closed before proxy lease could be registered.", "connection_closed");

            var revision = Interlocked.Increment(ref _nextRevision);
            var lease = new RuntimeProxyLease(providerId, connectionId, proxyUrl, mode, revision);
            _leases[(providerId, connectionId)] = lease;
            if (connectionClosed.CanBeCanceled && !_connectionCleanups.ContainsKey(connectionId))
            {
                _connectionCleanups[connectionId] = connectionClosed.Register(
                    static state =>
                    {
                        var (registry, conn) = ((RuntimeProxyRegistry, string))state!;
                        registry.RemoveConnection(conn);
                    },
                    (this, connectionId));
            }
            return lease;
        }
    }

    /// <summary>Clears the lease for <paramref name="providerId"/> owned by <paramref name="connectionId"/>.</summary>
    public bool ClearLease(string providerId, string connectionId)
    {
        CancellationTokenRegistration? toDispose = null;
        bool removed;
        lock (_gate)
        {
            removed = _leases.Remove((providerId, connectionId));
            if (removed && !_leases.Keys.Any(k => string.Equals(k.ConnectionId, connectionId, StringComparison.Ordinal))
                && _connectionCleanups.Remove(connectionId, out var registration))
            {
                toDispose = registration;
            }
        }
        toDispose?.Dispose();
        return removed;
    }

    /// <summary>Clears every lease owned by <paramref name="connectionId"/> when that client connection closes.</summary>
    public int RemoveConnection(string connectionId)
    {
        CancellationTokenRegistration? toDispose = null;
        int removed = 0;
        lock (_gate)
        {
            var keys = _leases.Keys.Where(k => string.Equals(k.ConnectionId, connectionId, StringComparison.Ordinal)).ToList();
            foreach (var key in keys)
            {
                if (_leases.Remove(key)) removed++;
            }
            if (_connectionCleanups.Remove(connectionId, out var registration))
                toDispose = registration;
        }
        toDispose?.Dispose();
        return removed;
    }

    /// <summary>Returns the newest active lease for <paramref name="providerId"/>, or null when unproxied.</summary>
    public RuntimeProxyLease? GetActiveLease(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return null;
        lock (_gate)
        {
            RuntimeProxyLease? best = null;
            foreach (var lease in _leases.Values)
            {
                if (!string.Equals(lease.ProviderId, providerId, StringComparison.Ordinal)) continue;
                if (best is null || lease.Revision > best.Revision) best = lease;
            }
            return best;
        }
    }

    /// <summary>
    /// Returns a secret-free tag that changes whenever the active lease for <paramref name="providerId"/> is added,
    /// rotated, or cleared so <c>SharedAdapter</c> retires warm idle adapters immediately.
    /// </summary>
    public string RuntimeTag(string providerId) =>
        GetActiveLease(providerId) is { } lease ? $"proxy:{lease.Revision}" : "";
}
