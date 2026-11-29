using System.Text.Json.Serialization;

namespace Assembly.Infrastructure.Fonts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ListInstalledFontsArgs;

internal sealed record InstalledFontsResult(
    IReadOnlyList<string> Families,
    IReadOnlyList<string> MonospacedFamilies);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ListInstalledFontsArgs))]
[JsonSerializable(typeof(InstalledFontsResult))]
internal sealed partial class FontsJson : JsonSerializerContext;
