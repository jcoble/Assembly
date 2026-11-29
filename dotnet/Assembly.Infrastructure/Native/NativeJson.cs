using System.Text.Json.Serialization;

namespace Assembly.Infrastructure.Native;

internal sealed record RevealInFinderArgs([property: JsonRequired] string Path, string? Machine = null);

internal sealed record RevealInFinderResult(bool Revealed, string Path);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(RevealInFinderArgs))]
[JsonSerializable(typeof(RevealInFinderResult))]
internal sealed partial class NativeJson : JsonSerializerContext;
