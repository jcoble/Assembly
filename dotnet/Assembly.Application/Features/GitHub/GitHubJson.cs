using System.Text.Json;
using System.Text.Json.Serialization;

namespace Assembly.Application.Features.GitHub;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(GitHubSettingsView))]
[JsonSerializable(typeof(GitHubOAuthStart))]
[JsonSerializable(typeof(GitHubEmpty))]
[JsonSerializable(typeof(GitHubClaim))]
[JsonSerializable(typeof(GitHubOperation))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(JsonElement))]
public partial class GitHubJson : JsonSerializerContext;
