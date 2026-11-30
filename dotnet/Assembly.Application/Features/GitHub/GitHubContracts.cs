namespace Assembly.Application.Features.GitHub;

public sealed class GitHubException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

// Infrastructure supplies the HTTP boundary; Application never depends on an infrastructure assembly.
public interface IGitHubAccountHttp
{
    Task<string> ReadLoginAsync(byte[] token, CancellationToken ct);
}

public sealed record GitHubSettingsView(string Login, bool HasToken, long Generation, string State, string? Error);
public sealed record GitHubOAuthStart(string OperationId, string AuthorizationUrl, string State, string? UserCode = null, int IntervalSeconds = 5);
public sealed record GitHubEmpty;
public sealed record GitHubClaim(string OperationId, string State, string ClaimCode);
public sealed record GitHubOperation(string OperationId);
