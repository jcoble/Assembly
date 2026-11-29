using System.Buffers;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Assembly.Infrastructure.Helper;

internal sealed record HelperApiCompletion(string Text, long InputTokens, long OutputTokens);

internal sealed record HelperApiOutcome(HelperApiCompletion? Completion, string? ErrorMessage);

/// <summary>
/// Direct HTTP API client for the optional Utility Model API-key route (explicitly kept alongside Signed-in CLI).
/// Data-driven endpoint registry with zero provider-name branches; never logs or echoes API keys.
/// </summary>
internal static class HelperApiClient
{
    private const int ResponseLimit = 256 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private static readonly ApiSpec AnthropicSpec = new(
        CanonicalAccount: "anthropic",
        Protocol: ApiProtocol.AnthropicMessages,
        Endpoint: "https://api.anthropic.com/v1/messages",
        Models: ["claude-haiku-4-5", "claude-sonnet-5", "claude-opus-5"]);

    private static readonly ApiSpec OpenAiSpec = new(
        CanonicalAccount: "openai",
        Protocol: ApiProtocol.OpenAiResponses,
        Endpoint: "https://api.openai.com/v1/responses",
        Models: ["gpt-5.6-luna", "gpt-5.6-terra", "gpt-5.6-sol"]);

    private static readonly IReadOnlyDictionary<string, ApiSpec> Specs = new Dictionary<string, ApiSpec>(StringComparer.OrdinalIgnoreCase)
    {
        ["anthropic"] = AnthropicSpec,
        ["claude"] = AnthropicSpec,
        ["openai"] = OpenAiSpec,
        ["codex"] = OpenAiSpec
    };

    internal static IReadOnlyList<string> ModelsFor(string? vendorOrFamily) =>
        vendorOrFamily is not null && Specs.TryGetValue(vendorOrFamily, out var spec) ? spec.Models : [];

    internal static string CanonicalAccount(string vendor, string? vendorFamily)
    {
        if (vendorFamily is not null && Specs.TryGetValue(vendorFamily, out var familySpec))
            return familySpec.CanonicalAccount;
        if (Specs.TryGetValue(vendor, out var vendorSpec))
            return vendorSpec.CanonicalAccount;
        return vendor.Trim().ToLowerInvariant();
    }

    internal static async Task<HelperApiOutcome> CompleteAsync(
        HttpClient http, TimeProvider time, string vendorKey, string? vendorFamily, string model,
        string apiKey, string systemPrompt, string input, int maxOutputTokens, CancellationToken ct)
    {
        if (!TryResolve(vendorKey, vendorFamily, out var spec))
            return new(null, $"Direct API key access is not configured for '{vendorKey}'. Use Signed-in CLI instead.");
        var chosenModel = string.IsNullOrWhiteSpace(model) ? spec.Models[0] : model.Trim();
        var bodyBytes = BuildBody(spec.Protocol, chosenModel, systemPrompt, input, maxOutputTokens);

        using var deadline = new CancellationTokenSource(RequestTimeout, time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);

        var response = await SendOnceAsync(http, spec, apiKey, bodyBytes, ct, stop.Token);
        if (response.RetryableTransportError)
            response = await SendOnceAsync(http, spec, apiKey, bodyBytes, ct, stop.Token);

        if (response.ErrorMessage is not null)
            return new(null, response.ErrorMessage);

        return ParseResponse(spec.Protocol, response.StatusCode, response.Body!);
    }

    private static bool TryResolve(string vendorKey, string? vendorFamily, out ApiSpec spec)
    {
        if (vendorFamily is not null && Specs.TryGetValue(vendorFamily, out spec!)) return true;
        return Specs.TryGetValue(vendorKey, out spec!);
    }

    private static async Task<HttpAttempt> SendOnceAsync(
        HttpClient http, ApiSpec spec, string apiKey, byte[] bodyBytes, CancellationToken caller, CancellationToken linked)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, spec.Endpoint)
        {
            Content = new ByteArrayContent(bodyBytes)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (spec.Protocol == ApiProtocol.AnthropicMessages)
        {
            request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
            request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        }
        else
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
        try
        {
            using var reply = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked);
            await using var stream = await reply.Content.ReadAsStreamAsync(linked);
            var buffer = new byte[ResponseLimit + 1];
            var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, linked);
            if (count > ResponseLimit)
                return new(0, null, "The utility model's answer was too large.", false);
            var body = Utf8.GetString(buffer, 0, count);
            return new((int)reply.StatusCode, body, null, false);
        }
        catch (OperationCanceledException)
        {
            caller.ThrowIfCancellationRequested();
            return new(0, null, "The utility model did not answer in time.", false);
        }
        catch (HttpRequestException error)
        {
            return new(0, null, $"The utility model could not be reached: {error.Message}", true);
        }
        catch (IOException error)
        {
            return new(0, null, $"The utility model could not be reached: {error.Message}", true);
        }
        catch (DecoderFallbackException)
        {
            return new(0, null, "The utility model's answer could not be read: invalid UTF-8.", false);
        }
    }

    private static byte[] BuildBody(ApiProtocol protocol, string model, string systemPrompt, string input, int maxOutputTokens)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("model", model);
            if (protocol == ApiProtocol.AnthropicMessages)
            {
                writer.WriteNumber("max_tokens", maxOutputTokens);
                writer.WriteString("system", systemPrompt);
                writer.WriteStartArray("messages");
                writer.WriteStartObject();
                writer.WriteString("role", "user");
                writer.WriteString("content", input);
                writer.WriteEndObject();
                writer.WriteEndArray();
            }
            else
            {
                writer.WriteString("instructions", systemPrompt);
                writer.WriteString("input", input);
                writer.WriteNumber("max_output_tokens", maxOutputTokens);
            }
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static HelperApiOutcome ParseResponse(ApiProtocol protocol, int statusCode, string body)
    {
        if (statusCode is < 200 or >= 300)
            return new(null, FormatVendorError(statusCode, body));
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var text = protocol == ApiProtocol.AnthropicMessages
                ? ExtractAnthropicText(root)
                : ExtractOpenAiText(root);
            if (string.IsNullOrWhiteSpace(text))
                return new(null, "The utility model's answer could not be read: the answer held no text.");
            long inputTokens = 0, outputTokens = 0;
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (usage.TryGetProperty("input_tokens", out var inp) && inp.TryGetInt64(out var i)) inputTokens = i;
                if (usage.TryGetProperty("output_tokens", out var outp) && outp.TryGetInt64(out var o)) outputTokens = o;
            }
            return new(new(text.Trim(), inputTokens, outputTokens), null);
        }
        catch (JsonException error)
        {
            return new(null, $"The utility model's answer could not be read: {error.Message}");
        }
    }

    private static string ExtractAnthropicText(JsonElement root)
    {
        if (!root.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return "";
        var sb = new StringBuilder();
        foreach (var block in content.EnumerateArray())
            if (block.ValueKind == JsonValueKind.Object &&
                block.TryGetProperty("type", out var type) && type.GetString() == "text" &&
                block.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                sb.Append(text.GetString());
        return sb.ToString();
    }

    private static string ExtractOpenAiText(JsonElement root)
    {
        if (!root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
            return "";
        var sb = new StringBuilder();
        foreach (var item in output.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("content", out var parts) || parts.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var part in parts.EnumerateArray())
                if (part.ValueKind == JsonValueKind.Object &&
                    part.TryGetProperty("type", out var type) && type.GetString() == "output_text" &&
                    part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                    sb.Append(text.GetString());
        }
        return sb.ToString();
    }

    private static string FormatVendorError(int statusCode, string body)
    {
        string? message = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err) &&
                err.ValueKind == JsonValueKind.Object &&
                err.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
                message = msg.GetString();
        }
        catch (JsonException) { }
        message ??= body.Length > 200 ? body[..200] : body;
        return $"The utility model refused the call ({statusCode}): {message.Trim()}";
    }

    private enum ApiProtocol { AnthropicMessages, OpenAiResponses }
    private sealed record ApiSpec(string CanonicalAccount, ApiProtocol Protocol, string Endpoint, IReadOnlyList<string> Models);
    private sealed record HttpAttempt(int StatusCode, string? Body, string? ErrorMessage, bool RetryableTransportError);
}
