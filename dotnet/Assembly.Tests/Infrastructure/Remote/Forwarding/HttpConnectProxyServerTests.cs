using System.Net;
using System.Net.Sockets;
using System.Text;
using Assembly.Infrastructure.Remote.Forwarding;

namespace Assembly.Tests.Infrastructure.Remote.Forwarding;

public sealed class HttpConnectProxyServerTests
{
    private static readonly TimeSpan Bounded = TimeSpan.FromSeconds(5);

    [Fact]
    public void Refuses_wildcard_and_non_tailscale_bind_addresses()
    {
        Assert.Throws<ArgumentException>(() => HttpConnectProxyServer.Start(IPAddress.Any, "assembly", "secret"));
        Assert.Throws<ArgumentException>(() => HttpConnectProxyServer.Start(IPAddress.IPv6Any, "assembly", "secret"));
        Assert.Throws<ArgumentException>(() => HttpConnectProxyServer.Start(IPAddress.Parse("192.168.1.5"), "assembly", "secret"));
        Assert.Throws<ArgumentException>(() => HttpConnectProxyServer.Start(IPAddress.Parse("8.8.8.8"), "assembly", "secret"));

        Assert.True(HttpConnectProxyServer.IsPermittedBindAddress(IPAddress.Loopback));
        Assert.True(HttpConnectProxyServer.IsPermittedBindAddress(IPAddress.Parse("100.64.0.1")));
        Assert.True(HttpConnectProxyServer.IsPermittedBindAddress(IPAddress.Parse("100.127.255.254")));
        Assert.False(HttpConnectProxyServer.IsPermittedBindAddress(IPAddress.Parse("100.128.0.1")));
    }

    [Fact]
    public async Task Rejects_missing_or_wrong_auth_non_connect_non_443_non_allowlisted_and_ssrf_ips()
    {
        var token = HttpConnectProxyServer.GenerateToken();
        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"assembly:{token}"));

        await using var proxy = HttpConnectProxyServer.StartInternal(
            IPAddress.Loopback,
            "assembly",
            token,
            resolveHostAsync: (host, _) => Task.FromResult<IPAddress[]>(host switch
            {
                "ssrf.meta.ai" => [IPAddress.Loopback],
                "rfc1918.meta.ai" => [IPAddress.Parse("10.0.0.5")],
                "linklocal.meta.ai" => [IPAddress.Parse("169.254.169.254")],
                "ula.meta.ai" => [IPAddress.Parse("fd00::1")],
                _ => [IPAddress.Parse("93.184.216.34")],
            }));

        Assert.StartsWith("HTTP/1.1 405 ", await SendRawAsync(proxy.Port,
            $"GET http://api.meta.ai/ HTTP/1.1\r\nHost: api.meta.ai\r\nProxy-Authorization: Basic {auth}\r\n\r\n"));

        Assert.StartsWith("HTTP/1.1 407 ", await SendRawAsync(proxy.Port,
            "CONNECT api.meta.ai:443 HTTP/1.1\r\nHost: api.meta.ai:443\r\n\r\n"));

        Assert.StartsWith("HTTP/1.1 407 ", await SendRawAsync(proxy.Port,
            $"CONNECT api.meta.ai:443 HTTP/1.1\r\nHost: api.meta.ai:443\r\nProxy-Authorization: Basic {Convert.ToBase64String("assembly:wrong"u8)}\r\n\r\n"));

        Assert.StartsWith("HTTP/1.1 403 ", await SendRawAsync(proxy.Port,
            $"CONNECT api.meta.ai:80 HTTP/1.1\r\nHost: api.meta.ai:80\r\nProxy-Authorization: Basic {auth}\r\n\r\n"));

        Assert.StartsWith("HTTP/1.1 403 ", await SendRawAsync(proxy.Port,
            $"CONNECT evil.example.com:443 HTTP/1.1\r\nHost: evil.example.com:443\r\nProxy-Authorization: Basic {auth}\r\n\r\n"));

        // SSRF defense: even allowlisted domains resolving to loopback, RFC1918, link-local, or ULA are blocked with 403.
        Assert.StartsWith("HTTP/1.1 403 ", await SendRawAsync(proxy.Port,
            $"CONNECT ssrf.meta.ai:443 HTTP/1.1\r\nHost: ssrf.meta.ai:443\r\nProxy-Authorization: Basic {auth}\r\n\r\n"));
        Assert.StartsWith("HTTP/1.1 403 ", await SendRawAsync(proxy.Port,
            $"CONNECT rfc1918.meta.ai:443 HTTP/1.1\r\nHost: rfc1918.meta.ai:443\r\nProxy-Authorization: Basic {auth}\r\n\r\n"));
        Assert.StartsWith("HTTP/1.1 403 ", await SendRawAsync(proxy.Port,
            $"CONNECT linklocal.meta.ai:443 HTTP/1.1\r\nHost: linklocal.meta.ai:443\r\nProxy-Authorization: Basic {auth}\r\n\r\n"));
        Assert.StartsWith("HTTP/1.1 403 ", await SendRawAsync(proxy.Port,
            $"CONNECT ula.meta.ai:443 HTTP/1.1\r\nHost: ula.meta.ai:443\r\nProxy-Authorization: Basic {auth}\r\n\r\n"));
    }

    [Fact]
    public async Task Tunnels_bidirectional_connect_traffic_with_lowercase_auth_header_and_cleans_up_on_dispose()
    {
        var token = HttpConnectProxyServer.GenerateToken();
        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"assembly:{token}"));

        using var echoListener = new TcpListener(IPAddress.Loopback, 0);
        echoListener.Start();
        var echoPort = ((IPEndPoint)echoListener.LocalEndpoint).Port;
        using var echoCts = new CancellationTokenSource(Bounded);
        var echoTask = RunSingleEchoAsync(echoListener, echoCts.Token);

        var proxy = HttpConnectProxyServer.StartInternal(
            IPAddress.Loopback,
            "assembly",
            token,
            resolveHostAsync: (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Parse("93.184.216.34")]),
            connectOutboundAsync: async (_, _, ct) =>
            {
                var tcp = new TcpClient(AddressFamily.InterNetwork);
                await tcp.ConnectAsync(IPAddress.Loopback, echoPort, ct);
                return tcp;
            },
            skipTargetIpGuardForTests: false);

        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, proxy.Port, echoCts.Token);
            await using var stream = client.GetStream();
            // Lowercase header name matches live muse-bin wire behavior.
            var connectBytes = Encoding.ASCII.GetBytes(
                $"CONNECT api.meta.ai:443 HTTP/1.1\r\nHost: api.meta.ai:443\r\nproxy-authorization: Basic {auth}\r\n\r\nping-");
            await stream.WriteAsync(connectBytes, echoCts.Token);

            var responseHead = await ReadUntilAsync(stream, "\r\n\r\n", echoCts.Token);
            Assert.StartsWith("HTTP/1.1 200 ", responseHead);

            await stream.WriteAsync("pong"u8.ToArray(), echoCts.Token);
            client.Client.Shutdown(SocketShutdown.Send);

            var echoed = await ReadAllTextAsync(stream, echoCts.Token);
            Assert.Equal("echo:ping-pong", echoed);
        }

        await echoTask.WaitAsync(Bounded);
        await proxy.DisposeAsync();

        // After disposal, the listener is closed and rejects new connections immediately.
        using var afterClient = new TcpClient();
        await Assert.ThrowsAnyAsync<SocketException>(() => afterClient.ConnectAsync(IPAddress.Loopback, proxy.Port));
    }

    [Fact]
    public void Parses_read_only_tailscale_status_json_including_peer_and_exit_node()
    {
        const string json = """
            {
              "BackendState": "Running",
              "Self": { "TailscaleIPs": ["fd7a:115c:a1e0::1", "100.88.12.34"] },
              "ExitNodeStatus": { "ID": "exit-us-east", "Online": true },
              "Peer": {
                "node-1": {
                  "HostName": "workbox-test",
                  "DNSName": "workbox-test.tailnet.ts.net.",
                  "TailscaleIPs": ["100.99.45.67"]
                }
              }
            }
            """;

        var probe = TailscaleDetector.ParseStatusJson(json, "blackcolours@workbox-test");
        Assert.True(probe.Installed);
        Assert.True(probe.Running);
        Assert.Equal("100.88.12.34", probe.LocalIp);
        Assert.Equal("100.99.45.67", probe.PeerIp);
        Assert.Equal("exit-us-east", probe.ExitNodeId);
        Assert.True(probe.ExitNodeOnline);
    }

    private static async Task<string> SendRawAsync(int port, string payload)
    {
        using var cts = new CancellationTokenSource(Bounded);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, cts.Token);
        await using var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(payload), cts.Token);
        return await ReadAllTextAsync(stream, cts.Token);
    }

    private static async Task RunSingleEchoAsync(TcpListener listener, CancellationToken ct)
    {
        using var peer = await listener.AcceptTcpClientAsync(ct);
        await using var stream = peer.GetStream();
        var received = await ReadAllTextAsync(stream, ct);
        await stream.WriteAsync(Encoding.UTF8.GetBytes("echo:" + received), ct);
        await stream.FlushAsync(ct);
        peer.Client.Shutdown(SocketShutdown.Send);
    }

    private static async Task<string> ReadUntilAsync(NetworkStream stream, string marker, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buf = new byte[1];
        while (await stream.ReadAsync(buf, ct) == 1)
        {
            sb.Append((char)buf[0]);
            if (sb.Length >= marker.Length && sb.ToString(sb.Length - marker.Length, marker.Length) == marker)
                return sb.ToString();
        }
        return sb.ToString();
    }

    private static async Task<string> ReadAllTextAsync(NetworkStream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct);
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
