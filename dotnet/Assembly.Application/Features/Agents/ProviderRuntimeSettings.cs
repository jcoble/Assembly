using System.Text.Json.Serialization;
using Assembly.Application.Common.Agents;

namespace Assembly.Application.Features.Agents;

/// <summary>Selected provider settings for its owning machine; not a public provider-discovery record.</summary>
public sealed record ProviderRuntimeSettings(string? BinaryPath, string? ConfigHome, string? ShadowHome,
    IReadOnlyList<string> LaunchArguments);

public sealed record ProviderRuntimeReadArgs(string Machine, string Provider);

public sealed record ProviderRuntimeSaveArgs(string Machine, string Provider, string ExpectedRevision,
    ProviderRuntimeSettings Settings);

public sealed record ProviderRuntimeReply(
    string Machine,
    string Provider,
    string Revision,
    string ConfigurationTargetId,
    string AccountContext,
    ProviderRuntimeSettings Settings,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Origin = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Command = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Args = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string>? Env = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IsApiKey = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? HasKey = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? AcpVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OpenAiCompatibleConfig? Api = null);

public sealed record ProviderRuntimeChanged(string Machine, string Revision);

public sealed record ProviderProbeArgs(
    string Machine,
    string Command,
    IReadOnlyList<string>? Args = null,
    IReadOnlyDictionary<string, string>? Env = null);

public sealed record ProviderProbeReply(
    bool Ok,
    int? ProtocolVersion = null,
    string? AdapterName = null,
    string? AdapterVersion = null,
    IReadOnlyList<string>? Models = null,
    IReadOnlyList<string>? AuthMethods = null,
    bool AuthRequired = false,
    string? Error = null);

public sealed record ProviderAddArgs(
    string Machine,
    string Id,
    string Name,
    string Origin,
    string? Command = null,
    IReadOnlyList<string>? Args = null,
    IReadOnlyDictionary<string, string>? Env = null,
    string? Cli = null,
    int? ProtocolVersion = null,
    OpenAiCompatibleConfig? Api = null,
    string? ApiKey = null);

public sealed record ProviderUpdateArgs(
    string Machine,
    string Provider,
    string ExpectedRevision,
    string? Name = null,
    string? Command = null,
    IReadOnlyList<string>? Args = null,
    IReadOnlyDictionary<string, string>? Env = null,
    string? Cli = null,
    int? ProtocolVersion = null,
    OpenAiCompatibleConfig? Api = null,
    string? ApiKey = null,
    bool ClearKey = false);

public sealed record ProviderRemoveArgs(string Machine, string Provider, string ExpectedRevision);

public sealed record ProviderRemoveReply(string Machine, string Provider, string Revision, bool Removed);

public sealed record ProviderSetKeyArgs(string Machine, string Provider, string? Key = null);

public sealed record ProviderSetKeyReply(string Machine, string Provider, string Revision, bool HasKey);

public sealed record ProviderDiscoverModelsArgs(
    string Machine,
    string BaseUrl,
    string? ApiKey = null,
    string? ExistingProvider = null);

public sealed record ProviderDiscoverModelsReply(IReadOnlyList<string> Models, string NormalizedBaseUrl);
