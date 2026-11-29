using System.Text.Json.Serialization;

namespace Assembly.Infrastructure.SourceIntelligence;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SetLanguageServersEnabledArgs([property: JsonRequired] bool Enabled);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SetLanguageServerEnabledArgs(
    [property: JsonRequired] string Language,
    [property: JsonRequired] bool Enabled);

internal sealed record LanguageServersToggleResult(bool Enabled, int StoppedServers, string Message);

internal sealed record LanguageServerToggleResult(string Language, bool Enabled, int StoppedServers, string Message);

internal sealed record LanguageServerSettingsSnapshot(bool Enabled, Dictionary<string, bool> Servers);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SetLanguageServersEnabledArgs))]
[JsonSerializable(typeof(SetLanguageServerEnabledArgs))]
[JsonSerializable(typeof(LanguageServersToggleResult))]
[JsonSerializable(typeof(LanguageServerToggleResult))]
[JsonSerializable(typeof(LanguageServerSettingsSnapshot))]
internal sealed partial class SourceIntelligenceJson : JsonSerializerContext;
