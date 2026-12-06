using System.Text.Json.Serialization;

namespace Assembly.Infrastructure.Security;

internal sealed record SecretsFile(Dictionary<string, string> Keys);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SecretsFile))]
internal sealed partial class SecurityJson : JsonSerializerContext;
