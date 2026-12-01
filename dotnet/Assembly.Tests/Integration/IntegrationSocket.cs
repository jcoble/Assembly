using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Assembly.Tests.Integration;

/// <summary>
/// Stateless JSON-over-WebSocket, MCP HTTP, and git repo helpers shared by the parallel
/// end-to-end flow classes in <c>Assembly.Tests.Integration</c>. Tests still host real
/// <see cref="Assembly.Desktop.Serve.DesktopBackend"/>, <see cref="Assembly.Remote.Serve.ServeRun"/>,
/// and <see cref="Assembly.Tests.Infrastructure.Remote.TwoHosts"/> instances directly.
/// </summary>
internal static class IntegrationSocket
{
    internal static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    internal static async Task<ClientWebSocket> ConnectAsync(Uri address, string path, string token, CancellationToken ct = default)
    {
        var ws = new ClientWebSocket();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Wait);
        await ws.ConnectAsync(new Uri($"ws://{address.Authority}{path}"), limit.Token);
        await SendAsync(ws, new { t = "hello", protocol = 1, token }, limit.Token);
        var welcome = await ReceiveAsync(ws, limit.Token);
        Assert.Equal("welcome", welcome.GetProperty("t").GetString());
        return ws;
    }

    internal static async Task<JsonElement> CallAsync(ClientWebSocket ws, int id, string feature, string method, object args, CancellationToken ct = default)
    {
        var frame = await CallRawAsync(ws, id, feature, method, args, ct);
        Assert.True(
            frame.GetProperty("t").GetString() == "result",
            $"Expected result for {feature}/{method} (#{id}), got {frame.GetRawText()}");
        return frame.GetProperty("result").Clone();
    }

    internal static async Task<JsonElement> CallRawAsync(ClientWebSocket ws, int id, string feature, string method, object args, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Wait);
        await SendAsync(ws, new { t = "call", id, feature, method, args }, limit.Token);
        while (true)
        {
            var frame = await ReceiveAsync(ws, limit.Token);
            if (frame.TryGetProperty("id", out var frameId) && frameId.ValueKind == JsonValueKind.Number && frameId.GetInt32() == id)
                return frame;
        }
    }

    internal static async Task<JsonElement> SubscribeStateAsync(ClientWebSocket ws, int id, string topic, string? key = null, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Wait);
        object frame = key is null ? new { t = "sub", id, topic } : new { t = "sub", id, topic, key };
        await SendAsync(ws, frame, limit.Token);
        while (true)
        {
            var received = await ReceiveAsync(ws, limit.Token);
            if (received.GetProperty("t").GetString() == "state" && received.GetProperty("sub").GetInt32() == id)
                return received;
        }
    }

    internal static Task SendAsync(ClientWebSocket ws, object payload, CancellationToken ct) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)), WebSocketMessageType.Text, endOfMessage: true, ct);

    internal static async Task<JsonElement> ReceiveAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buffer, ct);
            Assert.NotEqual(WebSocketMessageType.Close, result.MessageType);
            ms.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        using var doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }

    internal static async Task<string> QueueTurnAsync(ClientWebSocket control, int id, string sessionId, string text, CancellationToken ct = default)
    {
        var clientId = Guid.NewGuid().ToString("N");
        var reply = await CallAsync(control, id, "send", "send", new { session = sessionId, text, clientId }, ct);
        Assert.Equal(clientId, reply.GetProperty("clientId").GetString());
        return clientId;
    }

    internal static async Task<JsonElement> CallMcpToolAsync(HttpClient http, string bearerToken, int id, string tool, object arguments, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Wait);
        var payload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method = "tools/call",
            @params = new { name = tool, arguments }
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        using var response = await http.SendAsync(request, limit.Token);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(limit.Token);
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            body = body.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..];
        using var doc = JsonDocument.Parse(body);
        var result = doc.RootElement.GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean(), result.GetRawText());
        using var content = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
        return content.RootElement.Clone();
    }

    internal static string ExtractMcpBearerToken(JsonElement sessionOpenRequest)
    {
        var server = Assert.Single(sessionOpenRequest.GetProperty("params").GetProperty("mcpServers").EnumerateArray());
        var header = Assert.Single(server.GetProperty("headers").EnumerateArray());
        return header.GetProperty("value").GetString()!["Bearer ".Length..];
    }

    internal static async Task InitGitRepoAsync(string root, CancellationToken ct = default)
    {
        Directory.CreateDirectory(root);
        await RunGitAsync(root, ["init", "-b", "main"], ct);
        await RunGitAsync(root, ["config", "user.name", "Integration Test"], ct);
        await RunGitAsync(root, ["config", "user.email", "integration@example.invalid"], ct);
        await RunGitAsync(root, ["config", "commit.gpgsign", "false"], ct);
        await File.WriteAllTextAsync(Path.Combine(root, "README.md"), "# Integration Repo\n", ct);
        await RunGitAsync(root, ["add", "-A"], ct);
        await RunGitAsync(root, ["commit", "-m", "initial"], ct);
    }

    internal static async Task RunGitAsync(string root, IReadOnlyList<string> args, CancellationToken ct = default)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Wait);
        var stderr = process.StandardError.ReadToEndAsync(limit.Token);
        await process.WaitForExitAsync(limit.Token);
        var errText = await stderr;
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)} failed ({process.ExitCode}): {errText}");
    }
}
