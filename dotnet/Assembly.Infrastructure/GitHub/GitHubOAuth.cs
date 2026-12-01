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
        public TaskCompletionSource<(GitHubSettingsView? View, GitHubException? Error)> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? PollTask { get; set; }

        public void Dispose()
        {
            Stop.Cancel();
            Stop.Dispose();
            CryptographicOperations.ZeroMemory(DeviceCode);
        }
    }

    public async Task<GitHubOAuthStart> BeginAsync(CancellationToken ct)
    {
        Task? priorPoll = null;
        Attempt? priorAttempt = null;
        await _gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_attempt is { } existing)
            {
                existing.Stop.Cancel();
                priorPoll = existing.PollTask;
                priorAttempt = existing;
                _attempt = null;
                if (priorPoll is null)
                {
                    existing.Dispose();
                    priorAttempt = null;
                }
            }
        }
        finally { _gate.Release(); }

        if (priorPoll is not null)
        {
            try { await priorPoll; } catch { /* Cancelled prior attempt. */ }
            priorAttempt?.Dispose();
        }

        await _gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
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

    public Task<GitHubSettingsView> ClaimAsync(string operationId, string state, string claimCode, CancellationToken ct) =>
        StartOrAwaitClaimAsync(operationId, state, claimCode, Timeout.InfiniteTimeSpan, ct);

    /// <summary>
    /// Starts (or joins) the attempt's owned background device poll and waits up to <paramref name="waitBudget"/>
    /// for completion. If the user has not yet approved on GitHub, returns a pending view while the background
    /// poll continues independently of the socket call lifetime and publishes completion on <c>github-settings</c>.
    /// </summary>
    public async Task<GitHubSettingsView> StartOrAwaitClaimAsync(
        string operationId,
        string state,
        string claimCode,
        TimeSpan waitBudget,
        CancellationToken ct)
    {
        _ = claimCode;
        Attempt attempt;
        Task<(GitHubSettingsView? View, GitHubException? Error)> completion;

        await _gate.WaitAsync(ct);
        try
        {
            var current = _attempt;
            if (current is null || current.Id != operationId || current.UserCode != state || current.Stop.IsCancellationRequested)
                throw new GitHubException("stale_oauth");
            current.PollTask ??= RunDevicePollAsync(current);
            attempt = current;
            completion = current.Completion.Task;
        }
        finally { _gate.Release(); }

        if (waitBudget == Timeout.InfiniteTimeSpan)
        {
            var outcome = await completion.WaitAsync(ct);
            if (outcome.Error is not null) throw outcome.Error;
            return outcome.View!;
        }

        using var budget = new CancellationTokenSource(waitBudget, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        try
        {
            var outcome = await completion.WaitAsync(linked.Token);
            if (outcome.Error is not null) throw outcome.Error;
            return outcome.View!;
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !ct.IsCancellationRequested && !attempt.Stop.IsCancellationRequested)
        {
            // Device poll remains owned by GitHubOAuth for the full RFC 8628 lifetime; completion publishes on github-settings.
            return settings.Read() with { State = "pending", Error = null };
        }
    }

    private async Task RunDevicePollAsync(Attempt attempt)
    {
        var deviceCodeCopy = attempt.DeviceCode.ToArray();
        var interval = attempt.Interval;
        var stop = attempt.Stop.Token;
        try
        {
            string token;
            while (true)
            {
                if (interval > TimeSpan.Zero)
                    await Task.Delay(interval, time, stop);

                var deviceCodeText = Encoding.ASCII.GetString(deviceCodeCopy);
                var result = await PostFormAsync(
                    "/login/oauth/access_token",
                    [
                        new("client_id", _clientId),
                        new("device_code", deviceCodeText),
                        new("grant_type", "urn:ietf:params:oauth:grant-type:device_code")
                    ],
                    stop);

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

            GitHubSettings.Change? staged = null;
            GitHubSettingsView committed;
            await _gate.WaitAsync(stop);
            try
            {
                if (!ReferenceEquals(_attempt, attempt) || stop.IsCancellationRequested)
                    throw new GitHubException("stale_oauth");
                staged = await settings.StageAsync(token, stop);
                committed = settings.Commit(staged);
                attempt.Dispose();
                _attempt = null;
            }
            finally
            {
                staged?.Dispose();
                _gate.Release();
            }

            await settings.ReconcileAsync(CancellationToken.None);
            attempt.Completion.TrySetResult((committed, null));
        }
        catch (OperationCanceledException)
        {
            await ClearIfCurrentAsync(attempt);
            attempt.Completion.TrySetResult((null, new GitHubException("stale_oauth")));
        }
        catch (GitHubException error)
        {
            await ClearIfCurrentAsync(attempt);
            if (error.Code != "stale_oauth")
                settings.PublishOAuthError(error.Code);
            attempt.Completion.TrySetResult((null, error));
        }
        catch
        {
            await ClearIfCurrentAsync(attempt);
            settings.PublishOAuthError("oauth_failed");
            attempt.Completion.TrySetResult((null, new GitHubException("oauth_failed")));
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
        Task? poll = null;
        await _gate.WaitAsync();
        try
        {
            _disposed = true;
            if (_attempt is { } existing)
            {
                existing.Stop.Cancel();
                poll = existing.PollTask;
                if (poll is null)
                {
                    existing.Dispose();
                    _attempt = null;
                }
            }
        }
        finally { _gate.Release(); }

        if (poll is not null)
        {
            try { await poll; } catch { /* Cancelled on dispose. */ }
            await _gate.WaitAsync();
            try { _attempt?.Dispose(); _attempt = null; }
            finally { _gate.Release(); }
        }
    }
}
