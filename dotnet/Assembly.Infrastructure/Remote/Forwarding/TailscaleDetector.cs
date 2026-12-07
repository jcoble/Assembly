using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Assembly.Infrastructure.Remote.Forwarding;

/// <summary>Snapshot of read-only local Tailscale state returned by <see cref="TailscaleDetector"/>.</summary>
public sealed record TailscaleProbe(
    bool Installed,
    bool Running,
    string? LocalIp,
    string? PeerIp,
    string? ExitNodeId,
    bool ExitNodeOnline,
    string? BackendState);

/// <summary>
/// On-demand, read-only Tailscale CLI probe. Never polls on a timer and never mutates Tailscale or OS networking.
/// </summary>
public static class TailscaleDetector
{
    private const int MaxOutputBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);
    private static readonly string[] KnownPaths =
    [
        "/opt/homebrew/bin/tailscale",
        "/usr/local/bin/tailscale",
        "/usr/bin/tailscale",
        "/Applications/Tailscale.app/Contents/MacOS/Tailscale",
    ];

    /// <summary>True when <paramref name="address"/> is an IPv4 address in Tailscale's CGNAT range (<c>100.64.0.0/10</c>).</summary>
    public static bool IsTailscaleIpv4(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        Span<byte> bytes = stackalloc byte[4];
        return address.TryWriteBytes(bytes, out var written) && written == 4
            && bytes[0] == 100 && (bytes[1] & 0xC0) == 64;
    }

    /// <summary>Probes local Tailscale status once on demand without modifying any Tailscale state.</summary>
    public static async Task<TailscaleProbe> ProbeAsync(string? matchHost = null, CancellationToken ct = default)
    {
        var cli = FindExecutable();
        if (cli is null)
            return new TailscaleProbe(false, false, null, null, null, false, null);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ProbeTimeout);

        var start = new ProcessStartInfo(cli)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("status");
        start.ArgumentList.Add("--json");

        Process? process;
        try { process = Process.Start(start); }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException)
        {
            return new TailscaleProbe(false, false, null, null, null, false, null);
        }
        if (process is null)
            return new TailscaleProbe(false, false, null, null, null, false, null);

        using (process)
        {
            process.StandardInput.Close();
            using var overflow = new CancellationTokenSource();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, overflow.Token);
            var stdout = DrainAsync(process.StandardOutput.BaseStream, MaxOutputBytes, overflow, stop.Token);
            var stderr = DrainAsync(process.StandardError.BaseStream, 32 * 1024, overflow, stop.Token);
            try
            {
                await process.WaitForExitAsync(stop.Token);
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync(CancellationToken.None);
                await Task.WhenAll(stdout, stderr);
                ct.ThrowIfCancellationRequested();
                return new TailscaleProbe(true, false, null, null, null, false, "Timeout");
            }

            var outputBytes = await stdout;
            await stderr;
            if (overflow.IsCancellationRequested || process.ExitCode != 0 || outputBytes.Length == 0)
                return new TailscaleProbe(true, false, null, null, null, false, null);

            try
            {
                var json = Encoding.UTF8.GetString(outputBytes);
                return ParseStatusJson(json, matchHost);
            }
            catch (JsonException)
            {
                return new TailscaleProbe(true, false, null, null, null, false, null);
            }
        }
    }

    internal static TailscaleProbe ParseStatusJson(string json, string? matchHost = null)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return new TailscaleProbe(true, false, null, null, null, false, null);

        var state = ReadString(root, "BackendState");
        var running = string.Equals(state, "Running", StringComparison.OrdinalIgnoreCase);

        string? localIp = null;
        if (root.TryGetProperty("Self", out var self) && self.ValueKind == JsonValueKind.Object)
            localIp = FirstTailscaleIpv4(self);

        string? exitNodeId = null;
        var exitNodeOnline = false;
        if (root.TryGetProperty("ExitNodeStatus", out var exitNode) && exitNode.ValueKind == JsonValueKind.Object)
        {
            exitNodeId = ReadString(exitNode, "ID");
            if (exitNode.TryGetProperty("Online", out var online) && online.ValueKind is JsonValueKind.True or JsonValueKind.False)
                exitNodeOnline = online.GetBoolean();
        }

        string? peerIp = null;
        var hostTarget = NormalizeMatchHost(matchHost);
        if (hostTarget is not null && root.TryGetProperty("Peer", out var peers) && peers.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in peers.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object) continue;
                if (!PeerMatchesHost(entry.Value, hostTarget)) continue;
                peerIp = FirstTailscaleIpv4(entry.Value);
                if (peerIp is not null) break;
            }
        }

        return new TailscaleProbe(
            Installed: true,
            Running: running && localIp is not null,
            LocalIp: localIp,
            PeerIp: peerIp,
            ExitNodeId: exitNodeId,
            ExitNodeOnline: exitNodeOnline,
            BackendState: state);
    }

    private static string? FindExecutable()
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var folder in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(folder, "tailscale");
            if (IsExecutable(candidate)) return candidate;
        }
        foreach (var candidate in KnownPaths)
            if (IsExecutable(candidate)) return candidate;
        return null;
    }

    private static bool IsExecutable(string path) =>
        File.Exists(path) && (OperatingSystem.IsWindows() ||
            (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0);

    private static string? NormalizeMatchHost(string? sshHost)
    {
        if (string.IsNullOrWhiteSpace(sshHost)) return null;
        var value = sshHost.Trim();
        var at = value.LastIndexOf('@');
        if (at >= 0 && at < value.Length - 1) value = value[(at + 1)..];
        var colon = value.IndexOf(':');
        if (colon > 0 && !value.Contains('[')) value = value[..colon];
        return value.Trim().TrimEnd('.').ToLowerInvariant();
    }

    private static bool PeerMatchesHost(JsonElement peer, string target)
    {
        var hostName = ReadString(peer, "HostName")?.Trim().TrimEnd('.').ToLowerInvariant();
        if (hostName == target) return true;
        var dnsName = ReadString(peer, "DNSName")?.Trim().TrimEnd('.').ToLowerInvariant();
        if (dnsName is not null)
        {
            if (dnsName == target) return true;
            var dot = dnsName.IndexOf('.');
            if (dot > 0 && dnsName[..dot] == target) return true;
        }
        if (peer.TryGetProperty("TailscaleIPs", out var ips) && ips.ValueKind == JsonValueKind.Array)
        {
            foreach (var ip in ips.EnumerateArray())
                if (ip.ValueKind == JsonValueKind.String && string.Equals(ip.GetString(), target, StringComparison.OrdinalIgnoreCase))
                    return true;
        }
        return false;
    }

    private static string? FirstTailscaleIpv4(JsonElement node)
    {
        if (!node.TryGetProperty("TailscaleIPs", out var ips) || ips.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var item in ips.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            var text = item.GetString();
            if (text is not null && IPAddress.TryParse(text, out var parsed) && IsTailscaleIpv4(parsed))
                return parsed.ToString();
        }
        return null;
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static async Task<byte[]> DrainAsync(Stream stream, int limit, CancellationTokenSource overflow, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        try
        {
            while (await stream.ReadAsync(buffer, ct) is var count && count > 0)
            {
                if (output.Length + count > limit)
                {
                    await overflow.CancelAsync();
                    return [];
                }
                output.Write(buffer, 0, count);
            }
        }
        catch (OperationCanceledException) { }
        return output.ToArray();
    }
}
