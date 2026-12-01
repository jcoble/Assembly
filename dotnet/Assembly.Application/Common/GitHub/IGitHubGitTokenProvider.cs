namespace Assembly.Application.Common.GitHub;

/// <summary>Supplies Desktop's GitHub OAuth access token for Git HTTPS network operations, returning null when unavailable.</summary>
public interface IGitHubGitTokenProvider
{
    Task<string?> TryGetTokenAsync(CancellationToken ct);
}
