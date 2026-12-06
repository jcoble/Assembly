using System.Text.Json;
using System.Text.Json.Serialization;

namespace Assembly.Application.Common.Acp.Messages;

/// <summary>The initialized capabilities and normalized, supported authentication descriptors.</summary>
public sealed record InitializeResponse(
    int ProtocolVersion,
    Implementation? Info,
    JsonElement Capabilities,
    IReadOnlyList<AuthMethod>? AuthMethods,
    [property: JsonPropertyName("_meta")] JsonElement? Meta)
{
    [JsonConverter(typeof(AuthMethodsConverter))]
    public IReadOnlyList<AuthMethod> AuthMethods { get; init; } = AuthMethods ?? [];

    /// <summary>
    /// How a message reaches a running turn, from canonical <c>_meta.steering</c>:
    /// <c>supported: true</c> with <c>route: "promptQueue"</c> queues a mid-turn <c>session/prompt</c>;
    /// <c>supported: true</c> otherwise uses <c>_session/steering</c>; else not supported.
    /// </summary>
    [JsonIgnore]
    public SteerRoute Steering =>
        !IsTrue(Meta, "steering", "supported") ? SteerRoute.None
        : string.Equals(FindString(Meta, "steering", "route"), "promptQueue", StringComparison.Ordinal)
            ? SteerRoute.PromptQueue
        : SteerRoute.SteeringCall;

    [JsonIgnore]
    public bool CanSteer => Steering != SteerRoute.None;

    [JsonIgnore]
    public bool CanDelete => Capabilities.ValueKind == JsonValueKind.Object
        && Capabilities.TryGetProperty("session", out var session) && session.ValueKind == JsonValueKind.Object
        && session.TryGetProperty("delete", out var delete) && delete.ValueKind == JsonValueKind.Object;

    /// <summary>Whether the agent signs out on request: <c>capabilities.auth.logout</c> is present.</summary>
    [JsonIgnore]
    public bool CanLogout => Find(Capabilities, "auth", "logout") is { ValueKind: JsonValueKind.Object };

    /// <summary>Whether prompts may carry image blocks: <c>capabilities.session.prompt.image</c> is present.</summary>
    [JsonIgnore]
    public bool AcceptsImages => Find(Capabilities, "session", "prompt", "image") is { ValueKind: JsonValueKind.Object };

    private static JsonElement? Find(JsonElement node, params string[] path)
    {
        foreach (var name in path)
            if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out node)) return null;
        return node;
    }

    private static string? FindString(JsonElement? root, params string[] path) =>
        root is { } node && Find(node, path) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static bool IsTrue(JsonElement? root, params string[] path)
    {
        if (root is not { } node) return false;
        foreach (var name in path)
            if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out node)) return false;
        return node.ValueKind == JsonValueKind.True;
    }
}
