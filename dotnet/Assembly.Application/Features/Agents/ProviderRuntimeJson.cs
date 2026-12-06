using System.Text.Json.Serialization;
using Assembly.Application.Common.Agents;

namespace Assembly.Application.Features.Agents;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(ProviderRuntimeReadArgs))]
[JsonSerializable(typeof(ProviderRuntimeSaveArgs))]
[JsonSerializable(typeof(ProviderRuntimeSettings))]
[JsonSerializable(typeof(ProviderRuntimeReply))]
[JsonSerializable(typeof(ProviderRuntimeChanged))]
[JsonSerializable(typeof(ProviderProbeArgs))]
[JsonSerializable(typeof(ProviderProbeReply))]
[JsonSerializable(typeof(ProviderAddArgs))]
[JsonSerializable(typeof(ProviderUpdateArgs))]
[JsonSerializable(typeof(ProviderRemoveArgs))]
[JsonSerializable(typeof(ProviderRemoveReply))]
[JsonSerializable(typeof(ProviderSetKeyArgs))]
[JsonSerializable(typeof(ProviderSetKeyReply))]
[JsonSerializable(typeof(ProviderDiscoverModelsArgs))]
[JsonSerializable(typeof(ProviderDiscoverModelsReply))]
[JsonSerializable(typeof(OpenAiCompatibleConfig))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
public sealed partial class ProviderRuntimeJson : JsonSerializerContext;
