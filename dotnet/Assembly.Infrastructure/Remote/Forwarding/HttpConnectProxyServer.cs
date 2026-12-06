using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Assembly.Infrastructure.Remote.Forwarding;

/// <summary>
/// Ephemeral, authenticated HTTP <c>CONNECT</c> proxy restricted to port 443 and an explicit domain allowlist
/// with anti-SSRF IP validation. Never binds <see cref="IPAddress.Any"/>; accepts only <c>127.0.0.1</c> or a
/// verified local Tailscale <c>100.64.0.0/10</c> interface.
/// </summary>
public sealed class HttpConnectProxyServer : IAsyncDisposable
{
    private const int MaxHeaderBytes = 16 * 1024;
    private static readonly TimeSpan HeaderReadTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly string[] DefaultAllowedSuffixes = ["meta.ai", "meta.com", "facebook.com", "fbcdn.net"];

    private readonly TcpListener _listener;
    private readonly IPAddress _bindAddress;
    private readonly byte[] _expectedBasicTokenBytes;
    private readonly IPAddress? _allowedPeerAddress;
    private readonly Func<string, bool> _isAllowedHost;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolveHostAsync;
    private readonly Func<IPAddress, int, CancellationToken, Task<TcpClient>> _connectOutboundAsync;
    private readonly bool _skipTargetIpGuardForTests;
    private readonly TextWriter? _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private readonly HashSet<TcpClient> _clients = [];
    private readonly HashSet<Task> _tasks = [];
    private readonly Task _acceptLoop;
    private int _disposed;

    private HttpConnectProxyServer(
        TcpListener listener,
        IPAddress bindAddress,
        string username,
        string password,
        IPAddress? allowedPeerAddress,
        Func<string, bool> isAllowedHost,
        Func<string, CancellationToken, Task<IPAddress[]>> resolveHostAsync,
        Func<IPAddress, int, CancellationToken, Task<TcpClient>> connectOutboundAsync,
        bool skipTargetIpGuardForTests,
        TextWriter? log)
    {
        _listener = listener;
        _bindAddress = bindAddress;
        _expectedBasicTokenBytes = Encoding.ASCII.GetBytes(
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));
        _allowedPeerAddress = allowedPeerAddress is { IsIPv4MappedToIPv6: true } mapped
            ? mapped.MapToIPv4()
            : allowedPeerAddress;
        _isAllowedHost = isAllowedHost;
        _resolveHostAsync = resolveHostAsync;
        _connectOutboundAsync = connectOutboundAsync;
        _skipTargetIpGuardForTests = skipTargetIpGuardForTests;
        _log = log;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync(_stop.Token);
    }

    public IPAddress BindAddress => _bindAddress;

    public int Port { get; }

    /// <summary>Generates a 256-bit cryptographically random hex token for per-lease proxy authentication.</summary>
    public static string GenerateToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    /// <summary>Starts the proxy strictly on <c>127.0.0.1:0</c> or a verified Tailscale <c>100.64.0.0/10</c> address.</summary>
    public static HttpConnectProxyServer Start(
        IPAddress bindAddress,
        string username,
        string password,
        IPAddress? allowedPeerAddress = null,
        TextWriter? log = null) =>
        StartInternal(
            bindAddress,
            username,
            password,
            allowedPeerAddress,
            IsAllowedMuseHost,
            Dns.GetHostAddressesAsync,
            ConnectTcpAsync,
            skipTargetIpGuardForTests: false,
            log);

    internal static HttpConnectProxyServer StartInternal(
        IPAddress bindAddress,
        string username,
        string password,
        IPAddress? allowedPeerAddress = null,
        Func<string, bool>? isAllowedHost = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolveHostAsync = null,
        Func<IPAddress, int, CancellationToken, Task<TcpClient>>? connectOutboundAsync = null,
        bool skipTargetIpGuardForTests = false,
        TextWriter? log = null)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        if (string.IsNullOrEmpty(username)) throw new ArgumentException("Proxy username is required.", nameof(username));
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("Proxy password is required.", nameof(password));

        var normalizedBind = bindAddress.IsIPv4MappedToIPv6 ? bindAddress.MapToIPv4() : bindAddress;
        if (!IsPermittedBindAddress(normalizedBind))
            throw new ArgumentException($"Refusing to bind proxy on non-loopback, non-Tailscale address: {bindAddress}", nameof(bindAddress));

        var listener = new TcpListener(normalizedBind, 0);
        listener.Start();
        try
        {
            return new HttpConnectProxyServer(
                listener,
                normalizedBind,
                username,
                password,
                allowedPeerAddress,
                isAllowedHost ?? IsAllowedMuseHost,
                resolveHostAsync ?? Dns.GetHostAddressesAsync,
                connectOutboundAsync ?? ConnectTcpAsync,
                skipTargetIpGuardForTests,
                log);
        }
        catch
        {
            listener.Stop();
            throw;
        }
    }

    public static bool IsPermittedBindAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return address.Equals(IPAddress.Loopback) || TailscaleDetector.IsTailscaleIpv4(address);
    }

    /// <summary>True only for exact or subdomain matches of the Muse/Meta HTTPS endpoints.</summary>
    public static bool IsAllowedMuseHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (normalized.Length == 0 || IPAddress.TryParse(normalized, out _)) return false;
        foreach (var ch in normalized)
            if (ch is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.'))
                return false;

        foreach (var suffix in DefaultAllowedSuffixes)
        {
            if (normalized == suffix || normalized.EndsWith("." + suffix, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Rejects loopback, RFC1918 private, link-local, ULA, CGNAT, unspecified, multicast, and reserved ranges
    /// to prevent SSRF even if a DNS record on an allowlisted domain resolves to an internal address.
    /// </summary>
    public static bool IsForbiddenTargetAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            if (!address.TryWriteBytes(b, out var written) || written != 4) return true;
            return b[0] switch
            {
                0 => true,                                           // 0.0.0.0/8 (unspecified)
                10 => true,                                          // 10.0.0.0/8 (RFC1918)
                100 when (b[1] & 0xC0) == 64 => true,                // 100.64.0.0/10 (CGNAT / Tailscale)
                127 => true,                                         // 127.0.0.0/8 (loopback)
                169 when b[1] == 254 => true,                        // 169.254.0.0/16 (link-local / metadata)
                172 when b[1] is >= 16 and <= 31 => true,            // 172.16.0.0/12 (RFC1918)
                192 when b[1] == 168 => true,                        // 192.168.0.0/16 (RFC1918)
                192 when b[1] == 0 && b[2] is 0 or 2 => true,        // 192.0.0.0/24, 192.0.2.0/24
                198 when b[1] is 18 or 19 => true,                   // 198.18.0.0/15 (benchmarking)
                >= 224 => true,                                      // multicast + reserved + broadcast
                _ => false,
            };
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Any) || address.IsIPv6LinkLocal || address.IsIPv6Multicast || address.IsIPv6SiteLocal)
                return true;
            Span<byte> b = stackalloc byte[16];
            if (!address.TryWriteBytes(b, out var written) || written != 16) return true;
            // fc00::/7 (Unique Local Addresses)
            if ((b[0] & 0xFE) == 0xFC) return true;
            // fe80::/10 (link-local)
            if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return true;
            // ::ffff:0:0/96 handled above via MapToIPv4; reject ::/96 (IPv4-compatible deprecated) too.
            var first12Zero = true;
            for (var i = 0; i < 12; i++)
                if (b[i] != 0) { first12Zero = false; break; }
            if (first12Zero) return true;
            return false;
        }

        return true;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(ct); }
                catch (OperationCanceledException) { break; }
                catch (SocketException) when (ct.IsCancellationRequested) { break; }
                catch (ObjectDisposedException) { break; }

                if (!IsPeerPermitted(client))
                {
                    client.Dispose();
                    continue;
                }

                TrackClient(client);
            }
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            SafeLog($"us-proxy accept error: {error.Message}");
        }
    }

    private bool IsPeerPermitted(TcpClient client)
    {
        if (client.Client.RemoteEndPoint is not IPEndPoint remote) return false;
        var peer = remote.Address.IsIPv4MappedToIPv6 ? remote.Address.MapToIPv4() : remote.Address;
        if (_allowedPeerAddress is not null)
            return peer.Equals(_allowedPeerAddress);
        if (_bindAddress.Equals(IPAddress.Loopback))
            return IPAddress.IsLoopback(peer);
        return TailscaleDetector.IsTailscaleIpv4(peer);
    }

    private void TrackClient(TcpClient client)
    {
        Task? task = null;
        lock (_gate)
        {
            if (_stop.IsCancellationRequested)
            {
                client.Dispose();
                return;
            }
            _clients.Add(client);
            task = HandleClientAsync(client, _stop.Token);
            _tasks.Add(task);
        }
        // Clean up completed task references lazily on the next connection or on dispose;
        // no bare continuation needed.
        lock (_gate)
        {
            if (task.IsCompleted) _tasks.Remove(task);
            else _tasks.RemoveWhere(t => t.IsCompleted);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            client.NoDelay = true;
            await using var clientStream = client.GetStream();
            var request = await ReadConnectRequestAsync(clientStream, ct);
            if (request is null) return;

            if (!string.Equals(request.Method, "CONNECT", StringComparison.Ordinal))
            {
                await WriteStatusAsync(clientStream, "405 Method Not Allowed", "Allow: CONNECT\r\n", ct);
                return;
            }

            if (!IsAuthorized(request.ProxyAuthorization))
            {
                await WriteStatusAsync(clientStream, "407 Proxy Authentication Required",
                    "Proxy-Authenticate: Basic realm=\"Assembly\"\r\n", ct);
                return;
            }

            if (!TryParseTarget(request.Target, out var host, out var port) || port != 443 || !_isAllowedHost(host))
            {
                await WriteStatusAsync(clientStream, "403 Forbidden", "", ct);
                return;
            }

            IPAddress[] addresses;
            try
            {
                using var resolveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                resolveCts.CancelAfter(ConnectTimeout);
                addresses = await _resolveHostAsync(host, resolveCts.Token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception)
            {
                await WriteStatusAsync(clientStream, "502 Bad Gateway", "", ct);
                return;
            }

            if (addresses.Length == 0)
            {
                await WriteStatusAsync(clientStream, "502 Bad Gateway", "", ct);
                return;
            }

            if (!_skipTargetIpGuardForTests && addresses.Any(IsForbiddenTargetAddress))
            {
                await WriteStatusAsync(clientStream, "403 Forbidden", "", ct);
                return;
            }

            using var outbound = await ConnectAnyAsync(addresses, port, ct);
            if (outbound is null)
            {
                await WriteStatusAsync(clientStream, "502 Bad Gateway", "", ct);
                return;
            }

            outbound.NoDelay = true;
            await using var outboundStream = outbound.GetStream();
            await clientStream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), ct);
            await clientStream.FlushAsync(ct);

            if (request.TrailingBytes.Length > 0)
            {
                await outboundStream.WriteAsync(request.TrailingBytes, ct);
                await outboundStream.FlushAsync(ct);
            }

            using var tunnelStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var up = PumpAsync(clientStream, outboundStream, tunnelStop);
            var down = PumpAsync(outboundStream, clientStream, tunnelStop);
            await Task.WhenAll(up, down);
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            lock (_gate) _clients.Remove(client);
            client.Dispose();
        }
    }

    private async Task<TcpClient?> ConnectAnyAsync(IPAddress[] addresses, int port, CancellationToken ct)
    {
        foreach (var address in addresses)
        {
            if (!_skipTargetIpGuardForTests && IsForbiddenTargetAddress(address)) continue;
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(ConnectTimeout);
                return await _connectOutboundAsync(address, port, attempt.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
            catch (Exception) { }
        }
        return null;
    }

    private static async Task<TcpClient> ConnectTcpAsync(IPAddress address, int port, CancellationToken ct)
    {
        var tcp = new TcpClient(address.AddressFamily);
        try
        {
            await tcp.ConnectAsync(address, port, ct);
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private static async Task PumpAsync(NetworkStream source, NetworkStream destination, CancellationTokenSource tunnelStop)
    {
        var faulted = false;
        try
        {
            await source.CopyToAsync(destination, 16 * 1024, tunnelStop.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException)
        {
            faulted = true;
        }
        finally
        {
            try { destination.Socket.Shutdown(SocketShutdown.Send); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            // Preserve clean TCP half-close: only abort the opposite direction on error or server shutdown.
            if (faulted && !tunnelStop.IsCancellationRequested)
                try { await tunnelStop.CancelAsync(); } catch (ObjectDisposedException) { }
        }
    }

    private bool IsAuthorized(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue)) return false;
        var span = headerValue.AsSpan().Trim();
        const string scheme = "Basic ";
        if (!span.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return false;
        var provided = Encoding.ASCII.GetBytes(span[scheme.Length..].Trim().ToString());
        return provided.Length == _expectedBasicTokenBytes.Length
            && CryptographicOperations.FixedTimeEquals(provided, _expectedBasicTokenBytes);
    }

    private static bool TryParseTarget(string target, out string host, out int port)
    {
        host = "";
        port = 0;
        if (string.IsNullOrWhiteSpace(target) || target.Contains('[') || target.Contains(']')) return false;
        var colon = target.LastIndexOf(':');
        if (colon <= 0 || colon >= target.Length - 1) return false;
        host = target[..colon];
        return int.TryParse(target[(colon + 1)..], System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out port)
            && port is > 0 and <= 65535;
    }

    private static async Task<ParsedRequest?> ReadConnectRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(HeaderReadTimeout);

        var buffer = new byte[MaxHeaderBytes];
        var total = 0;
        var headerEnd = -1;
        while (total < buffer.Length)
        {
            int read;
            try { read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), headerCts.Token); }
            catch (OperationCanceledException) { return null; }
            if (read == 0) return null;
            total += read;
            headerEnd = FindHeaderTerminator(buffer.AsSpan(0, total));
            if (headerEnd >= 0) break;
        }
        if (headerEnd < 0)
        {
            await WriteStatusAsync(stream, "431 Request Header Fields Too Large", "", ct);
            return null;
        }

        var headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        var lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0) return null;
        var parts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
        {
            await WriteStatusAsync(stream, "400 Bad Request", "", ct);
            return null;
        }

        string? proxyAuth = null;
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            var name = lines[i].AsSpan(0, colon).Trim();
            if (name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase))
                proxyAuth = lines[i][(colon + 1)..].Trim();
        }

        var trailingStart = headerEnd + 4;
        var trailing = trailingStart < total ? buffer[trailingStart..total] : [];
        return new ParsedRequest(parts[0], parts[1], proxyAuth, trailing);
    }

    private static int FindHeaderTerminator(ReadOnlySpan<byte> span)
    {
        for (var i = 0; i <= span.Length - 4; i++)
        {
            if (span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static async Task WriteStatusAsync(NetworkStream stream, string status, string extraHeaders, CancellationToken ct)
    {
        var response = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\n{extraHeaders}Content-Length: 0\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(response, ct);
        await stream.FlushAsync(ct);
    }

    private void SafeLog(string message)
    {
        try { _log?.WriteLine(message); }
        catch (Exception) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _stop.CancelAsync();
        _listener.Stop();

        TcpClient[] activeClients;
        Task[] activeTasks;
        lock (_gate)
        {
            activeClients = [.. _clients];
            activeTasks = [.. _tasks];
        }
        foreach (var client in activeClients)
        {
            try { client.Dispose(); } catch (Exception) { }
        }
        try { await _acceptLoop; } catch (Exception) { }
        if (activeTasks.Length > 0)
        {
            try { await Task.WhenAll(activeTasks); } catch (Exception) { }
        }
        _stop.Dispose();
    }

    private sealed record ParsedRequest(string Method, string Target, string? ProxyAuthorization, byte[] TrailingBytes);
}
