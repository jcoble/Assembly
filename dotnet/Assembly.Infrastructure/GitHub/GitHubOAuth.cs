using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Assembly.Application.Features.GitHub;

namespace Assembly.Infrastructure.GitHub;

/// <summary>One owned OAuth attempt; callbacks never receive or supply the PKCE verifier.</summary>
public sealed class GitHubOAuth(HttpClient client, GitHubSettings settings, TimeProvider time, string? brokerBaseUrl = null) : IAsyncDisposable
{
    public const string DefaultBrokerBaseUrl = "https://auth.coblesolutions.com";
    private readonly string _brokerBaseUrl = ResolveBrokerBaseUrl(brokerBaseUrl);
    private readonly SemaphoreSlim _gate = new(1);
    private Attempt? _attempt;
    private bool _disposed;

    // Visible to Assembly.Tests for verifying PKCE verifier zeroing on dispose.
    internal byte[]? ActiveVerifier => _attempt?.Verifier;

    private sealed class Attempt(TimeProvider time) : IDisposable
    {
        public string Id { get; } = Guid.NewGuid().ToString("D");
        public string State { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        public byte[] Verifier { get; } = Encoding.ASCII.GetBytes(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));
        public CancellationTokenSource Stop { get; } = new(TimeSpan.FromSeconds(300), time);
        public void Dispose()
        {
            Stop.Cancel();
            Stop.Dispose();
            CryptographicOperations.ZeroMemory(Verifier);
        }
    }

    public async Task<GitHubOAuthStart> BeginAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _attempt?.Dispose();
            var a = _attempt = new Attempt(time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, a.Stop.Token);
            var body = JsonSerializer.SerializeToElement(
                new Dictionary<string, string>
                {
                    ["state"] = a.State,
                    ["verifierHash"] = Convert.ToHexStringLower(SHA256.HashData(a.Verifier))
                },
                GitHubJson.Default.DictionaryStringString);
            var result = await PostAsync("start", body, linked.Token);
            if (!result.TryGetProperty("authorizationUrl", out var urlElement) || urlElement.ValueKind != JsonValueKind.String)
                throw new GitHubException("invalid_authorization_url");
            var url = urlElement.GetString()!;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)
                || parsed.Scheme != "https"
                || parsed.Host != "github.com"
                || parsed.AbsolutePath != "/login/oauth/authorize"
                || !string.IsNullOrEmpty(parsed.UserInfo))
                throw new GitHubException("invalid_authorization_url");
            return new(a.Id, url, a.State);
        }
        catch
        {
            _attempt?.Dispose();
            _attempt = null;
            throw;
        }
        finally { _gate.Release(); }
    }

    public async Task<GitHubSettingsView> ClaimAsync(string operationId, string state, string claimCode, CancellationToken ct)
    {
        var staged = await StageClaimAsync(operationId, state, claimCode, ct);
        try { return settings.Commit(staged); }
        finally { staged.Dispose(); await settings.ReconcileAsync(CancellationToken.None); }
    }

    public async Task<GitHubSettings.Change> StageClaimAsync(string operationId, string state, string claimCode, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var a = _attempt;
            if (a is null || a.Id != operationId || a.State != state || a.Stop.IsCancellationRequested)
                throw new GitHubException("stale_oauth");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, a.Stop.Token);
            var body = JsonSerializer.SerializeToElement(
                new Dictionary<string, string>
                {
                    ["state"] = state,
                    ["verifier"] = Encoding.ASCII.GetString(a.Verifier),
                    ["claimCode"] = claimCode
                },
                GitHubJson.Default.DictionaryStringString);
            var result = await PostAsync("claim", body, linked.Token);
            if (!result.TryGetProperty("accessToken", out var tokenElement) || tokenElement.ValueKind != JsonValueKind.String)
                throw new GitHubException("oauth_invalid_response");
            var token = tokenElement.GetString();
            var view = await settings.StageAsync(token, linked.Token);
            a.Dispose();
            _attempt = null;
            return view;
        }
        finally { _gate.Release(); }
    }

    public void Cancel(string operationId)
    {
        // Cancellation is synchronous and interrupts an in-flight claim before it may commit.
        var a = _attempt;
        if (a?.Id == operationId) a.Stop.Cancel();
    }

    private async Task<JsonElement> PostAsync(string action, JsonElement body, CancellationToken ct)
    {
        try
        {
            using var content = new StringContent(body.GetRawText(), Encoding.UTF8, "application/json");
            using var response = await client.PostAsync($"{_brokerBaseUrl}/github/{action}", content, ct);
            if (!response.IsSuccessStatusCode) throw new GitHubException("oauth_failed");
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length > 65536) throw new GitHubException("oauth_invalid_response");
            using var document = JsonDocument.Parse(bytes);
            return document.RootElement.Clone();
        }
        catch (HttpRequestException) { throw new GitHubException("oauth_transport"); }
        catch (JsonException) { throw new GitHubException("oauth_invalid_response"); }
    }

    private static string ResolveBrokerBaseUrl(string? explicitBaseUrl)
    {
        var raw = string.IsNullOrWhiteSpace(explicitBaseUrl)
            ? Environment.GetEnvironmentVariable("ASSEMBLY_OAUTH_BROKER_URL")
            : explicitBaseUrl;
        if (string.IsNullOrWhiteSpace(raw)) return DefaultBrokerBaseUrl;
        var trimmed = raw.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            throw new ArgumentException("Invalid OAuth broker URL.", nameof(explicitBaseUrl));
        var isHttps = uri.Scheme == "https";
        var isLoopbackHttp = uri.Scheme == "http" && uri.IsLoopback;
        if (!isHttps && !isLoopbackHttp)
            throw new ArgumentException("OAuth broker URL must use https (or loopback http for local tests).", nameof(explicitBaseUrl));
        return trimmed;
    }

    public async ValueTask DisposeAsync()
    {
        _attempt?.Stop.Cancel();
        await _gate.WaitAsync();
        try { _disposed = true; _attempt?.Dispose(); _attempt = null; }
        finally { _gate.Release(); }
    }
}
