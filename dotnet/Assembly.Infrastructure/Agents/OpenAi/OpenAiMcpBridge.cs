using System.Text;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Assembly.Infrastructure.Agents.OpenAi;

internal sealed record BoundMcpTool(
    string QualifiedName,
    string ServerName,
    string ToolName,
    McpClient Client,
    OpenAiToolSpec OpenAiSpec);

/// <summary>
/// Connects HTTP MCP servers advertised in ACP <c>session/new</c> / <c>session/resume</c>, maps their tools to
/// OpenAI function definitions, invokes approved calls, and disposes every <see cref="McpClient"/> cleanly.
/// </summary>
internal sealed class OpenAiMcpBridge : IAsyncDisposable
{
    private static readonly JsonElement EmptyObjectSchema = ParseEmptyObjectSchema();

    private readonly List<McpClient> _clients;
    private readonly Dictionary<string, BoundMcpTool> _byName;
    private readonly IReadOnlyList<OpenAiToolSpec> _specs;

    private OpenAiMcpBridge(List<McpClient> clients, Dictionary<string, BoundMcpTool> byName, IReadOnlyList<OpenAiToolSpec> specs)
    {
        _clients = clients;
        _byName = byName;
        _specs = specs;
    }

    internal static OpenAiMcpBridge Empty { get; } = new([], new(StringComparer.Ordinal), []);

    internal IReadOnlyList<OpenAiToolSpec> ToolSpecs => _specs;

    internal BoundMcpTool? FindTool(string qualifiedName) =>
        _byName.TryGetValue(qualifiedName, out var found) ? found : null;

    internal static async Task<OpenAiMcpBridge> ConnectAsync(IReadOnlyList<JsonElement>? mcpServers, CancellationToken ct)
    {
        if (mcpServers is null || mcpServers.Count == 0) return Empty;
        var clients = new List<McpClient>();
        var byName = new Dictionary<string, BoundMcpTool>(StringComparer.Ordinal);
        var specs = new List<OpenAiToolSpec>();
        try
        {
            foreach (var entry in mcpServers)
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var type = StringProp(entry, "type");
                if (!string.Equals(type, "http", StringComparison.OrdinalIgnoreCase)) continue;
                var urlText = StringProp(entry, "url");
                if (string.IsNullOrWhiteSpace(urlText) || !Uri.TryCreate(urlText, UriKind.Absolute, out var endpoint)) continue;
                if (endpoint.Scheme is not ("http" or "https")) continue;
                var serverName = SanitizeSegment(StringProp(entry, "name") ?? "mcp");
                var headers = ReadHeaders(entry);

                var transport = new HttpClientTransport(new HttpClientTransportOptions
                {
                    Endpoint = endpoint,
                    AdditionalHeaders = headers.Count > 0 ? headers : null
                });
                var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
                clients.Add(client);

                var tools = await client.ListToolsAsync(cancellationToken: ct);
                foreach (var tool in tools)
                {
                    var qualified = $"mcp__{serverName}__{tool.Name}";
                    if (byName.ContainsKey(qualified)) continue;
                    var schema = tool.JsonSchema.ValueKind == JsonValueKind.Object ? tool.JsonSchema.Clone() : EmptyObjectSchema;
                    var spec = new OpenAiToolSpec("function", new OpenAiToolFunctionSpec(qualified, tool.Description, schema));
                    var bound = new BoundMcpTool(qualified, serverName, tool.Name, client, spec);
                    byName[qualified] = bound;
                    specs.Add(spec);
                }
            }
            return new OpenAiMcpBridge(clients, byName, specs);
        }
        catch
        {
            foreach (var client in clients)
                await client.DisposeAsync();
            throw;
        }
    }

    internal async Task<(bool IsError, string Text)> CallAsync(BoundMcpTool tool, string argumentsJson, CancellationToken ct)
    {
        var arguments = ParseArguments(argumentsJson);
        var result = await tool.Client.CallToolAsync(tool.ToolName, arguments, cancellationToken: ct);
        var sb = new StringBuilder();
        foreach (var block in result.Content)
        {
            if (block is TextContentBlock text && !string.IsNullOrEmpty(text.Text))
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(text.Text);
            }
        }
        return (result.IsError == true, sb.ToString());
    }

    private static Dictionary<string, object?> ParseArguments(string argumentsJson)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(argumentsJson)) return map;
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return map;
            foreach (var prop in doc.RootElement.EnumerateObject())
                map[prop.Name] = prop.Value.Clone();
        }
        catch (JsonException) { }
        return map;
    }

    private static Dictionary<string, string> ReadHeaders(JsonElement entry)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!entry.TryGetProperty("headers", out var headers)) return map;
        if (headers.ValueKind == JsonValueKind.Array)
        {
            foreach (var header in headers.EnumerateArray())
            {
                var name = StringProp(header, "name");
                var value = StringProp(header, "value");
                if (!string.IsNullOrWhiteSpace(name) && value is not null)
                    map[name] = value;
            }
        }
        else if (headers.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in headers.EnumerateObject())
                if (prop.Value.ValueKind == JsonValueKind.String)
                    map[prop.Name] = prop.Value.GetString()!;
        }
        return map;
    }

    private static string SanitizeSegment(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
            sb.Append(char.IsLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_');
        return sb.Length > 0 ? sb.ToString() : "mcp";
    }

    private static string? StringProp(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static JsonElement ParseEmptyObjectSchema()
    {
        using var doc = JsonDocument.Parse("""{"type":"object","properties":{}}""");
        return doc.RootElement.Clone();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients)
        {
            try { await client.DisposeAsync(); }
            catch (Exception) { }
        }
    }
}
