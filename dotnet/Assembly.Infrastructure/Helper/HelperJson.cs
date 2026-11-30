using System.Text.Json.Serialization;

namespace Assembly.Infrastructure.Helper;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record HelperEmptyArgs;

internal sealed record HelperSettings(string? Vendor, string Model, string Route);

internal sealed record HelperSettingsView(
    string Route,
    string? Vendor,
    string Model,
    bool HasKey,
    IReadOnlyDictionary<string, IReadOnlyList<string>> ModelsByVendor);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record WriteHelperSettingsArgs(
    string? Vendor,
    [property: JsonRequired] string Model,
    [property: JsonRequired] string Route);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SetHelperKeyArgs(
    [property: JsonRequired] string Vendor,
    [property: JsonRequired] string Key);

internal sealed record SetHelperKeyResult(bool HasKey);

internal sealed record HelperTestResult(bool Ok, string Message);

internal sealed record HelperSecretsFile(Dictionary<string, string> Keys);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(HelperEmptyArgs))]
[JsonSerializable(typeof(HelperSettings))]
[JsonSerializable(typeof(HelperSettingsView))]
[JsonSerializable(typeof(WriteHelperSettingsArgs))]
[JsonSerializable(typeof(SetHelperKeyArgs))]
[JsonSerializable(typeof(SetHelperKeyResult))]
[JsonSerializable(typeof(HelperTestResult))]
[JsonSerializable(typeof(HelperSecretsFile))]
[JsonSerializable(typeof(string))]
internal sealed partial class HelperJson : JsonSerializerContext;
