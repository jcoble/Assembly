using System.Text.Json;
using Assembly.Application.Common.Calls;

namespace Assembly.Application.Common.GitHub;

public static class GitHubApiErrors
{
    public const string NotSignedIn = "github_not_signed_in";
}

/// <summary>Hosted GitHub REST and GraphQL boundary authenticated by Desktop's OAuth token.</summary>
public interface IGitHubApi
{
    void RequireSignedIn();
    Task<JsonElement> PostGraphQlAsync(JsonElement body, CancellationToken ct);
    Task<JsonElement> GetJsonAsync(string path, CancellationToken ct);
    Task<ReadOnlyMemory<byte>> ReadRawAsync(string path, CancellationToken ct);
    Task<JsonElement> SendWriteAsync(HttpMethod method, string path, JsonElement body, CancellationToken ct);
}

/// <summary>Remote hosts never hold GitHub credentials or invoke the GitHub API directly.</summary>
public sealed class UnavailableGitHubApi : IGitHubApi
{
    public static UnavailableGitHubApi Instance { get; } = new();
    private UnavailableGitHubApi() { }
    private static CallFailed Refuse() => new("Sign in to GitHub on desktop to view and manage pull requests.", GitHubApiErrors.NotSignedIn);
    public void RequireSignedIn() => throw Refuse();
    public Task<JsonElement> PostGraphQlAsync(JsonElement body, CancellationToken ct) => throw Refuse();
    public Task<JsonElement> GetJsonAsync(string path, CancellationToken ct) => throw Refuse();
    public Task<ReadOnlyMemory<byte>> ReadRawAsync(string path, CancellationToken ct) => throw Refuse();
    public Task<JsonElement> SendWriteAsync(HttpMethod method, string path, JsonElement body, CancellationToken ct) => throw Refuse();
}
