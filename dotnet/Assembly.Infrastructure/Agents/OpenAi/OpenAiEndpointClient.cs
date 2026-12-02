using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Assembly.Application.Common.Calls;

namespace Assembly.Infrastructure.Agents.OpenAi;

internal sealed record OpenAiUsage(
    long? InputTokens,
    long? OutputTokens,
    long? CachedReadTokens,
    long? TotalTokens);

internal sealed record OpenAiTurnStreamResult(
    string Content,
    IReadOnlyList<OpenAiStoredToolCall> ToolCalls,
    string? FinishReason,
    OpenAiUsage? Usage);

internal sealed class OpenAiEndpointException(HttpStatusCode? statusCode, bool authRequired, string message)
    : Exception(message)
{
    public HttpStatusCode? StatusCode { get; } = statusCode;
    public bool AuthRequired { get; } = authRequired;
}

/// <summary>
/// Strict HTTP client for OpenAI-compatible endpoints (OpenRouter, OpenScale, Ollama, vLLM, custom URLs).
/// Disables redirects and cookies so <c>Authorization: Bearer</c> can never leak across redirects,
/// bounds discovery responses to 10 s and 2 MB, and scrubs credentials from every error message.
/// </summary>
internal sealed partial class OpenAiEndpointClient
{
    private const int DiscoveryTimeoutSeconds = 10;
    private const int MaxDiscoveryBytes = 2 * 1024 * 1024;
    private const int MaxErrorSnippetChars = 240;

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    internal OpenAiEndpointClient(HttpClient? http = null)
    {
        if (http is not null)
        {
            _http = http;
            _ownsHttp = false;
        }
        else
        {
            _http = CreateSafeHttpClient();
            _ownsHttp = true;
        }
    }

    internal static HttpClient CreateSafeHttpClient() =>
        new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });

    internal const string SubscriptionOnlyErrorMessage =
        "Anthropic and Google stay subscription sign-in only. Use the built-in Claude Code or Antigravity provider instead.";

    /// <summary>
    /// Returns true for Anthropic and Google Gemini / Vertex AI API hostnames, which Assembly keeps
    /// subscription sign-in only rather than API-key providers.
    /// </summary>
    public static bool IsSubscriptionOnlyHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var h = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (h.Length == 0) return false;
        if (h == "anthropic.com" || h.EndsWith(".anthropic.com", StringComparison.Ordinal))
            return true;
        if (h == "generativelanguage.googleapis.com"
            || h.EndsWith(".generativelanguage.googleapis.com", StringComparison.Ordinal))
            return true;
        if (h == "aiplatform.googleapis.com"
            || h.EndsWith("-aiplatform.googleapis.com", StringComparison.Ordinal)
            || h.EndsWith(".aiplatform.googleapis.com", StringComparison.Ordinal))
            return true;
        return false;
    }

    /// <summary>
    /// Validates and normalizes an OpenAI-compatible base URL: allows only <c>http://</c> and <c>https://</c>,
    /// rejects subscription-only Anthropic/Google hosts and embedded userinfo/query/fragment, collapses
    /// duplicate <c>/v1/v1</c>, and appends <c>/v1</c> when only an origin or bare <c>/api</c> path was supplied.
    /// </summary>
    public static string NormalizeBaseUrl(string? rawUrl)
    {
        var trimmed = rawUrl?.Trim();
        if (string.IsNullOrEmpty(trimmed) || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            throw new CallFailed("Base URL must be a valid http:// or https:// URL.", "invalid_url");
        if (uri.Scheme is not ("http" or "https"))
            throw new CallFailed("Base URL must use http:// or https://.", "invalid_url");
        if (string.IsNullOrWhiteSpace(uri.Host))
            throw new CallFailed("Base URL must include a host.", "invalid_url");
        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new CallFailed("Base URL must not include embedded credentials.", "invalid_url");
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new CallFailed("Base URL must not include query parameters or fragments.", "invalid_url");
        if (IsSubscriptionOnlyHost(uri.Host))
            throw new CallFailed(SubscriptionOnlyErrorMessage, "subscription_only_provider");

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            path = path[..^"/chat/completions".Length];
        else if (path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            path = path[..^"/models".Length];
        while (path.EndsWith("/v1/v1", StringComparison.OrdinalIgnoreCase))
            path = path[..^"/v1".Length];
        if (path.Length == 0 || path.Equals("/api", StringComparison.OrdinalIgnoreCase))
            path += "/v1";

        var authority = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        return $"{uri.Scheme}://{authority}{path}";
    }

    internal async Task<IReadOnlyList<string>> DiscoverModelsAsync(
        string baseUrl, string? apiKey, TimeProvider time, CancellationToken ct)
    {
        var normalized = NormalizeBaseUrl(baseUrl);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(DiscoveryTimeoutSeconds), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{normalized}/models");
        ApplyAuth(request, apiKey);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new OpenAiEndpointException(null, false, "Timed out waiting for the endpoint to return models.");
        }
        catch (HttpRequestException error)
        {
            throw new OpenAiEndpointException(null, false, SanitizeError($"Could not reach endpoint: {error.Message}", apiKey));
        }

        using (response)
        {
            ThrowIfRedirect(response);
            var body = await ReadBoundedBytesAsync(response.Content, MaxDiscoveryBytes, linked.Token);
            if (!response.IsSuccessStatusCode)
            {
                var auth = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
                var detail = ExtractErrorMessage(body, apiKey);
                throw new OpenAiEndpointException(response.StatusCode, auth,
                    auth ? $"Authentication failed ({(int)response.StatusCode}). Check your API key."
                         : $"Endpoint returned HTTP {(int)response.StatusCode}{(string.IsNullOrEmpty(detail) ? "." : $": {detail}")}");
            }

            try
            {
                using var doc = JsonDocument.Parse(body);
                return ParseModelIds(doc.RootElement);
            }
            catch (JsonException)
            {
                throw new OpenAiEndpointException(response.StatusCode, false, "Endpoint returned invalid JSON from /models.");
            }
        }
    }

    internal async Task<OpenAiTurnStreamResult> StreamChatAsync(
        string baseUrl,
        string? apiKey,
        OpenAiChatRequest payload,
        Func<string, Task> onMessageChunk,
        Func<string, Task> onThoughtChunk,
        CancellationToken ct)
    {
        var normalized = NormalizeBaseUrl(baseUrl);
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, OpenAiJson.Default.OpenAiChatRequest);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{normalized}/chat/completions")
        {
            Content = new ByteArrayContent(jsonBytes)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        ApplyAuth(request, apiKey);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException error)
        {
            throw new OpenAiEndpointException(null, false, SanitizeError($"Endpoint request failed: {error.Message}", apiKey));
        }

        using (response)
        {
            ThrowIfRedirect(response);
            if (!response.IsSuccessStatusCode)
            {
                var errBytes = await ReadBoundedBytesAsync(response.Content, 64 * 1024, ct);
                var auth = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
                var detail = ExtractErrorMessage(errBytes, apiKey);
                throw new OpenAiEndpointException(response.StatusCode, auth,
                    auth ? $"Authentication failed ({(int)response.StatusCode}). Check your API key."
                         : $"Endpoint returned HTTP {(int)response.StatusCode}{(string.IsNullOrEmpty(detail) ? "." : $": {detail}")}");
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                var body = await ReadBoundedBytesAsync(response.Content, MaxDiscoveryBytes, ct);
                return await ParseNonStreamingResponseAsync(body, onMessageChunk, onThoughtChunk);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var text = new StringBuilder();
            var toolAccumulators = new SortedDictionary<int, ToolCallAccumulator>();
            string? finishReason = null;
            OpenAiUsage? usage = null;

            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.Length == 0 || line[0] == ':') continue;
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var data = line["data:".Length..].Trim();
                if (data.Length == 0) continue;
                if (data == "[DONE]") break;

                JsonDocument chunk;
                try { chunk = JsonDocument.Parse(data); }
                catch (JsonException) { continue; }
                using (chunk)
                {
                    var root = chunk.RootElement;
                    if (TryReadUsage(root) is { } reported) usage = reported;
                    if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                        continue;
                    var first = choices[0];
                    if (first.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                        finishReason = reason.GetString();
                    if (!first.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                        continue;

                    var thought = StringProp(delta, "reasoning_content") ?? StringProp(delta, "reasoning");
                    if (!string.IsNullOrEmpty(thought))
                        await onThoughtChunk(thought);

                    var content = StringProp(delta, "content");
                    if (!string.IsNullOrEmpty(content))
                    {
                        text.Append(content);
                        await onMessageChunk(content);
                    }

                    if (delta.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                        AccumulateToolCalls(calls, toolAccumulators);
                }
            }

            var finalizedCalls = toolAccumulators.Values
                .Where(item => !string.IsNullOrEmpty(item.Name))
                .Select(item => item.Build())
                .ToArray();
            return new OpenAiTurnStreamResult(text.ToString(), finalizedCalls, finishReason, usage);
        }
    }

    internal static string SanitizeError(string message, string? apiKey)
    {
        if (string.IsNullOrEmpty(message)) return "Provider request failed.";
        var scrubbed = message;
        if (!string.IsNullOrEmpty(apiKey))
            scrubbed = scrubbed.Replace(apiKey, "[redacted]", StringComparison.Ordinal);
        scrubbed = BearerPattern().Replace(scrubbed, "Bearer [redacted]");
        scrubbed = KeyTokenPattern().Replace(scrubbed, "[redacted]");
        return scrubbed.Length > MaxErrorSnippetChars ? scrubbed[..MaxErrorSnippetChars] : scrubbed;
    }

    private static async Task<OpenAiTurnStreamResult> ParseNonStreamingResponseAsync(
        byte[] body, Func<string, Task> onMessageChunk, Func<string, Task> onThoughtChunk)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var usage = TryReadUsage(root);
        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            return new OpenAiTurnStreamResult("", [], null, usage);
        var first = choices[0];
        var finish = StringProp(first, "finish_reason");
        if (!first.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object)
            return new OpenAiTurnStreamResult("", [], finish, usage);

        var thought = StringProp(msg, "reasoning_content") ?? StringProp(msg, "reasoning");
        if (!string.IsNullOrEmpty(thought)) await onThoughtChunk(thought);
        var content = StringProp(msg, "content") ?? "";
        if (!string.IsNullOrEmpty(content)) await onMessageChunk(content);

        var toolCalls = new List<OpenAiStoredToolCall>();
        if (msg.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
        {
            var idx = 0;
            foreach (var call in calls.EnumerateArray())
            {
                var id = StringProp(call, "id") ?? $"call_{idx}";
                if (call.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object
                    && StringProp(fn, "name") is { Length: > 0 } name)
                    toolCalls.Add(new(id, "function", new(name, StringProp(fn, "arguments") ?? "{}")));
                idx++;
            }
        }
        return new OpenAiTurnStreamResult(content, toolCalls, finish, usage);
    }

    private static void AccumulateToolCalls(JsonElement calls, SortedDictionary<int, ToolCallAccumulator> map)
    {
        var fallbackIndex = 0;
        foreach (var entry in calls.EnumerateArray())
        {
            var index = entry.TryGetProperty("index", out var idxProp) && idxProp.ValueKind == JsonValueKind.Number && idxProp.TryGetInt32(out var parsed)
                ? parsed : fallbackIndex;
            fallbackIndex++;
            if (!map.TryGetValue(index, out var acc))
                map[index] = acc = new ToolCallAccumulator(index);
            if (StringProp(entry, "id") is { Length: > 0 } id) acc.Id = id;
            if (entry.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
            {
                if (StringProp(fn, "name") is { Length: > 0 } name) acc.Name += name;
                if (StringProp(fn, "arguments") is { Length: > 0 } args) acc.Arguments.Append(args);
            }
        }
    }

    private static IReadOnlyList<string> ParseModelIds(JsonElement root)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<string>();
        void ReadArray(JsonElement array)
        {
            foreach (var item in array.EnumerateArray())
            {
                var id = item.ValueKind == JsonValueKind.String ? item.GetString()
                    : StringProp(item, "id") ?? StringProp(item, "name");
                if (!string.IsNullOrWhiteSpace(id) && seen.Add(id.Trim()))
                    ordered.Add(id.Trim());
            }
        }
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            ReadArray(data);
        else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
            ReadArray(models);
        return ordered;
    }

    private static OpenAiUsage? TryReadUsage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            return null;
        var input = LongProp(usage, "prompt_tokens") ?? LongProp(usage, "input_tokens");
        var output = LongProp(usage, "completion_tokens") ?? LongProp(usage, "output_tokens");
        var total = LongProp(usage, "total_tokens");
        long? cached = null;
        if (usage.TryGetProperty("prompt_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object)
            cached = LongProp(details, "cached_tokens");
        if (input is null && output is null && total is null) return null;
        return new OpenAiUsage(input, output, cached, total);
    }

    private static void ThrowIfRedirect(HttpResponseMessage response)
    {
        var code = (int)response.StatusCode;
        if (code is >= 300 and < 400)
            throw new OpenAiEndpointException(response.StatusCode, false,
                "Endpoint attempted an HTTP redirect, which is disabled to protect API keys.");
    }

    private static void ApplyAuth(HttpRequestMessage request, string? apiKey)
    {
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0) break;
            if (output.Length + read > maxBytes)
                throw new OpenAiEndpointException(null, false, $"Endpoint response exceeded the {maxBytes / (1024 * 1024)} MB limit.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static string ExtractErrorMessage(byte[] body, string? apiKey)
    {
        if (body.Length == 0) return "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String) return SanitizeError(error.GetString() ?? "", apiKey);
                if (error.ValueKind == JsonValueKind.Object && StringProp(error, "message") is { } message)
                    return SanitizeError(message, apiKey);
            }
        }
        catch (JsonException) { }
        return SanitizeError(Encoding.UTF8.GetString(body).Trim(), apiKey);
    }

    private static string? StringProp(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static long? LongProp(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number : null;

    internal void DisposeIfOwned()
    {
        if (_ownsHttp) _http.Dispose();
    }

    private sealed class ToolCallAccumulator(int index)
    {
        public string Id { get; set; } = $"call_{index}";
        public string Name { get; set; } = "";
        public StringBuilder Arguments { get; } = new();
        public OpenAiStoredToolCall Build() =>
            new(Id, "function", new(Name, Arguments.Length == 0 ? "{}" : Arguments.ToString()));
    }

    [GeneratedRegex(@"Bearer\s+\S+", RegexOptions.IgnoreCase)]
    private static partial Regex BearerPattern();

    [GeneratedRegex(@"\b(sk-[A-Za-z0-9_-]{8,}|or-[A-Za-z0-9_-]{8,})\b", RegexOptions.IgnoreCase)]
    private static partial Regex KeyTokenPattern();
}
