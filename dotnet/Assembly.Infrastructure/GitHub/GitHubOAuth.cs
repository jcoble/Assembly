using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Assembly.Application.Features.GitHub;

namespace Assembly.Infrastructure.GitHub;

/// <summary>One owned GitHub Device Flow attempt (RFC 8628); runs directly from this machine with no client secret.</summary>
public sealed class GitHubOAuth(
    HttpClient client,
    GitHubSettings settings,
    TimeProvider time,
    string? baseUrl = null,
    string? clientId = null) : IAsyncDisposable
{
    public const string DefaultGitHubBaseUrl = "https://github.com";
    public const string DefaultClientId = "Ov23liQCYM2kahz2H5KH";
    public const string DefaultScope = "repo read:user";

    private readonly string _baseUrl = ResolveBaseUrl(baseUrl);
    private readonly string _clientId = ResolveClientId(clientId);
    private readonly SemaphoreSlim _gate = new(1);
    private Attempt? _attempt;
    private bool _disposed;

    // Visible to Assembly.Tests for verifying device-code memory zeroing on dispose/replace/claim.
    internal byte[]? ActiveVerifier => _attempt?.DeviceCode;

    private sealed class Attempt(string userCode, string deviceCode, TimeSpan interval, TimeSpan lifetime, TimeProvider time) : IDisposable
    {
        public string Id { get; } = Guid.NewGuid().ToString("D");
        public string UserCode { get; } = userCode;
        public byte[] DeviceCode { get; } = Encoding.ASCII.GetBytes(deviceCode);
        public TimeSpan Interval { get; } = interval;
        public CancellationTokenSource Stop { get; } = new(lifetime, time);
        public bool Polling { get; set; }

        public void Dispose()
        {
            Stop.Cancel();
            Stop.Dispose();
            CryptographicOperations.ZeroMemory(DeviceCode);
        }
    }

    public async Task<GitHubOAuthStart> BeginAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _attempt?.Dispose();
            _attempt = null;

            var result = await PostFormAsync(
                "/login/device/code",
                [new("client_id", _clientId), new("scope", DefaultScope)],
                ct);

            var deviceCode = ReadString(result, "device_code");
            var userCode = ReadString(result, "user_code");
            var verificationUri = ReadString(result, "verification_uri");
            if (string.IsNullOrWhiteSpace(deviceCode) || string.IsNullOrWhiteSpace(userCode))
                throw new GitHubException("oauth_invalid_response");
            if (string.IsNullOrWhiteSpace(verificationUri) || !IsAllowedVerificationUri(verificationUri))
                throw new GitHubException("invalid_authorization_url");

            var expiresSeconds = ReadInt(result, "expires_in", fallback: 900);
            var intervalSeconds = ReadInt(result, "interval", fallback: 5);
            var lifetime = TimeSpan.FromSeconds(Math.Clamp(expiresSeconds, 30, 900));
            var interval = TimeSpan.FromSeconds(Math.Clamp(intervalSeconds, 0, 60));

            var attempt = _attempt = new Attempt(userCode, deviceCode, interval, lifetime, time);
            return new(attempt.Id, verificationUri, userCode, userCode, (int)interval.TotalSeconds);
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
        _ = claimCode;
        Attempt attempt;
        byte[] deviceCodeCopy;
        TimeSpan interval;

        await _gate.WaitAsync(ct);
        try
        {
            var current = _attempt;
            if (current is null || current.Id != operationId || current.UserCode != state || current.Stop.IsCancellationRequested || current.Polling)
                throw new GitHubException("stale_oauth");
            current.Polling = true;
            attempt = current;
            deviceCodeCopy = current.DeviceCode.ToArray();
            interval = current.Interval;
        }
        finally { _gate.Release(); }

        string? token = null;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, attempt.Stop.Token);
            while (true)
            {
                if (interval > TimeSpan.Zero)
                    await Task.Delay(interval, time, linked.Token);

                var deviceCodeText = Encoding.ASCII.GetString(deviceCodeCopy);
                var result = await PostFormAsync(
                    "/login/oauth/access_token",
                    [
                        new("client_id", _clientId),
                        new("device_code", deviceCodeText),
                        new("grant_type", "urn:ietf:params:oauth:grant-type:device_code")
                    ],
                    linked.Token);

                var accessToken = ReadString(result, "access_token");
                if (!string.IsNullOrWhiteSpace(accessToken))
                {
                    token = accessToken;
                    break;
                }

                var error = ReadString(result, "error");
                if (error == "authorization_pending")
                    continue;
                if (error == "slow_down")
                {
                    var nextSeconds = ReadInt(result, "interval", fallback: (int)interval.TotalSeconds + 5);
                    interval = TimeSpan.FromSeconds(Math.Clamp(nextSeconds, 1, 60));
                    continue;
                }
                if (error == "expired_token")
                    throw new GitHubException("oauth_expired");
                if (error == "access_denied")
                    throw new GitHubException("oauth_denied");
                throw new GitHubException("oauth_failed");
            }

            await _gate.WaitAsync(linked.Token);
            try
            {
                if (!ReferenceEquals(_attempt, attempt) || attempt.Stop.IsCancellationRequested)
                    throw new GitHubException("stale_oauth");
                var staged = await settings.StageAsync(token, linked.Token);
                attempt.Dispose();
                _attempt = null;
                return staged;
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) when (attempt.Stop.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new GitHubException("stale_oauth");
        }
        catch
        {
            await ClearIfCurrentAsync(attempt);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(deviceCodeCopy);
        }
    }

    public void Cancel(string operationId)
    {
        // Cancellation is synchronous and interrupts an in-flight device poll before it may commit.
        var a = _attempt;
        if (a?.Id == operationId) a.Stop.Cancel();
    }

    private async Task ClearIfCurrentAsync(Attempt attempt)
    {
        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            if (ReferenceEquals(_attempt, attempt))
            {
                attempt.Dispose();
                _attempt = null;
            }
        }
        finally { _gate.Release(); }
    }

    private async Task<JsonElement> PostFormAsync(string path, KeyValuePair<string, string>[] fields, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}{path}")
            {
                Content = new FormUrlEncodedContent(fields)
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd("Assembly");
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) throw new GitHubException("oauth_failed");
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length > 65536) throw new GitHubException("oauth_invalid_response");
            using var document = JsonDocument.Parse(bytes);
            return document.RootElement.Clone();
        }
        catch (HttpRequestException) { throw new GitHubException("oauth_transport"); }
        catch (JsonException) { throw new GitHubException("oauth_invalid_response"); }
    }

    private static bool IsAllowedVerificationUri(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var parsed)
        && parsed.Scheme == "https"
        && parsed.Host == "github.com"
        && (parsed.AbsolutePath == "/login/device" || parsed.AbsolutePath.StartsWith("/login/device/", StringComparison.Ordinal))
        && string.IsNullOrEmpty(parsed.UserInfo);

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static int ReadInt(JsonElement element, string name, int fallback) =>
        element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var value)
            ? value
            : fallback;

    private static string ResolveBaseUrl(string? explicitBaseUrl)
    {
        var raw = string.IsNullOrWhiteSpace(explicitBaseUrl)
            ? Environment.GetEnvironmentVariable("ASSEMBLY_GITHUB_OAUTH_BASE_URL")
            : explicitBaseUrl;
        if (string.IsNullOrWhiteSpace(raw)) return DefaultGitHubBaseUrl;
        var trimmed = raw.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            throw new ArgumentException("Invalid GitHub OAuth base URL.", nameof(explicitBaseUrl));
        var isHttps = uri.Scheme == "https";
        var isLoopbackHttp = uri.Scheme == "http" && uri.IsLoopback;
        if (!isHttps && !isLoopbackHttp)
            throw new ArgumentException("GitHub OAuth base URL must use https (or loopback http for local tests).", nameof(explicitBaseUrl));
        return trimmed;
    }

    private static string ResolveClientId(string? explicitClientId)
    {
        var raw = string.IsNullOrWhiteSpace(explicitClientId)
            ? Environment.GetEnvironmentVariable("ASSEMBLY_GITHUB_CLIENT_ID")
            : explicitClientId;
        return string.IsNullOrWhiteSpace(raw) ? DefaultClientId : raw.Trim();
    }

    public async ValueTask DisposeAsync()
    {
        _attempt?.Stop.Cancel();
        await _gate.WaitAsync();
        try { _disposed = true; _attempt?.Dispose(); _attempt = null; }
        finally { _gate.Release(); }
    }
}
