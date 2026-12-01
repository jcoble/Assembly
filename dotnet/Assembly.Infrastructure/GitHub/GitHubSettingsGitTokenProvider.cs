using System.Security.Cryptography;
using System.Text;
using Assembly.Application.Common.GitHub;
using Assembly.Application.Features.GitHub;

namespace Assembly.Infrastructure.GitHub;

/// <summary>Reads Desktop's stored GitHub OAuth token for Git network operations, returning null quietly when unavailable.</summary>
public sealed class GitHubSettingsGitTokenProvider(GitHubSettings settings) : IGitHubGitTokenProvider
{
    public async Task<string?> TryGetTokenAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var view = settings.Read();
        if (!view.HasToken || view.State != "connected") return null;
        byte[]? bytes = null;
        try
        {
            bytes = await settings.TokenAsync(view.Generation, ct);
            if (bytes.Length is 0 or > 65536 || bytes.Any(b => b is < 0x21 or > 0x7e))
                return null;
            return Encoding.ASCII.GetString(bytes);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is GitHubException or OperationCanceledException)
        {
            return null;
        }
        finally
        {
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
