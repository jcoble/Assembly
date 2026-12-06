using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Assembly.Application.Features.GitHub;

namespace Assembly.Infrastructure.GitHub;

/// <summary>
/// One owned GitHub Device Flow attempt (RFC 8628); runs directly from this machine with no client secret.
/// <see cref="BeginAsync"/> returns immediately (well under SocketDispatcher's 30 s RPC limit) and starts
/// a tracked, cancellable background polling task that publishes completion or failure on <c>github-settings</c>.
/// </summary>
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
    private readonly SemaphoreSlim _lifecycle = new(1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Lock _lock = new();
    private Attempt? _attempt;
    private Task _activePoll = Task.CompletedTask;
    private bool _disposed;

    // Visible to Assembly.Tests for verifying device-code memory zeroing and deterministic poll completion.
    internal byte[]? ActiveVerifier
    {
        get { lock (_lock) return _attempt?.DeviceCode; }
    }

    internal Task ActivePollTask
    {
        get { lock (_lock) return _activePoll; }
    }

    private sealed class Attempt(string userCode, string deviceCode, TimeSpan interval, TimeSpan lifetime, TimeProvider time) : IDisposable
    {
        private int _disposed;
        public string Id { get; } = Guid.NewGuid().ToString("D");
        public string UserCode { get; } = userCode;
        public byte[] DeviceCode { get; } = Encoding.ASCII.GetBytes(deviceCode);
        public TimeSpan Interval { get; } = interval;
        public CancellationTokenSource Stop { get; } = new(lifetime, time);
        public Task PollTask { get; set; } = Task.CompletedTask;
        public bool ExplicitlyCancelled;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { Stop.Cancel(); } catch (ObjectDisposedException) { }
            Stop.Dispose();
            CryptographicOperations.ZeroMemory(DeviceCode);
        }
    }

    public async Task<GitHubOAuthStart> BeginAsync(CancellationToken ct)
    {
        await _lifecycle.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var hadPrior = await StopAttemptLockedAsync(expectedOperationId: null, publishIdle: false);
            if (hadPrior)
                settings.PublishOAuthState(pendingAttemptId: null, oauthError: null);

            using var beginCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
            var result = await PostFormAsync(
                "/login/device/code",
                [new("client_id", _clientId), new("scope", DefaultScope)],
                allowBadRequestErrorJson: false,
                beginCts.Token);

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
            var interval = TimeSpan.FromSeconds(Math.Clamp(intervalSeconds, 1, 60));

            var attempt = new Attempt(userCode, deviceCode, interval, lifetime, time);
            lock (_lock)
            {
                _attempt = attempt;
            }
            settings.PublishOAuthState(pendingAttemptId: attempt.Id, oauthError: null);

            // Start inline so the first Task.Delay timer registers synchronously on TimeProvider before BeginAsync returns.
            var pollTask = PollAttemptAsync(attempt);
            lock (_lock)
            {
                attempt.PollTask = pollTask;
                _activePoll = pollTask;
            }

            return new(attempt.Id, verificationUri, userCode, userCode, (int)interval.TotalSeconds);
        }
        finally { _lifecycle.Release(); }
    }

    public async Task CancelAsync(string operationId)
    {
        await _lifecycle.WaitAsync(CancellationToken.None);
        try
        {
            if (_disposed) return;
            await StopAttemptLockedAsync(expectedOperationId: operationId, publishIdle: true);
        }
        finally { _lifecycle.Release(); }
    }

    public async Task CancelAllAsync()
    {
        await _lifecycle.WaitAsync(CancellationToken.None);
        try
        {
            if (_disposed) return;
            await StopAttemptLockedAsync(expectedOperationId: null, publishIdle: false);
        }
        finally { _lifecycle.Release(); }
    }

    private async Task<bool> StopAttemptLockedAsync(string? expectedOperationId, bool publishIdle)
    {
        Attempt? current;
        Task pollTask;
        lock (_lock)
        {
            current = _attempt;
            if (current is null || (expectedOperationId is not null && current.Id != expectedOperationId))
                return false;
            Volatile.Write(ref current.ExplicitlyCancelled, true);
            _attempt = null;
            pollTask = current.PollTask;
            try { current.Stop.Cancel(); } catch (ObjectDisposedException) { }
        }

        try { await pollTask; }
        catch { /* PollAttemptAsync traps all failures; cancellation must not throw. */ }
        current.Dispose();

        if (publishIdle)
        {
            bool stillIdle;
            lock (_lock) stillIdle = _attempt is null;
            if (stillIdle)
                settings.PublishOAuthState(pendingAttemptId: null, oauthError: null);
        }
        return true;
    }

    private async Task PollAttemptAsync(Attempt attempt)
    {
        var deviceCodeCopy = attempt.DeviceCode.ToArray();
        var interval = attempt.Interval;
        string? failureCode = null;
        var succeeded = false;
        var detachedForCommit = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(attempt.Stop.Token, _disposeCts.Token);
            var token = linked.Token;
            string accessToken;

            while (true)
            {
                if (interval > TimeSpan.Zero)
                    await Task.Delay(interval, time, token);

                var deviceCodeText = Encoding.ASCII.GetString(deviceCodeCopy);
                var result = await PostFormAsync(
                    "/login/oauth/access_token",
                    [
                        new("client_id", _clientId),
                        new("device_code", deviceCodeText),
                        new("grant_type", "urn:ietf:params:oauth:grant-type:device_code")
                    ],
                    allowBadRequestErrorJson: true,
                    token);

                var parsedToken = ReadString(result, "access_token");
                if (!string.IsNullOrWhiteSpace(parsedToken))
                {
                    accessToken = parsedToken;
                    break;
                }

                var error = ReadString(result, "error");
                if (error == "authorization_pending")
                    continue;
                if (error == "slow_down")
                {
                    var minNext = (int)interval.TotalSeconds + 5;
                    var returned = ReadInt(result, "interval", fallback: minNext);
                    interval = TimeSpan.FromSeconds(Math.Clamp(Math.Max(minNext, returned), 1, 60));
                    continue;
                }
                if (error == "expired_token")
                    throw new GitHubException("oauth_expired");
                if (error == "access_denied")
                    throw new GitHubException("oauth_denied");
                throw new GitHubException("oauth_failed");
            }

            var staged = await settings.StageAsync(accessToken, token);
            try
            {
                lock (_lock)
                {
                    if (!ReferenceEquals(_attempt, attempt)
                        || Volatile.Read(ref attempt.ExplicitlyCancelled)
                        || token.IsCancellationRequested)
                        return;
                    _attempt = null;
                    detachedForCommit = true;
                }
                settings.Commit(staged);
                succeeded = true;
            }
            finally
            {
                staged.Dispose();
                await settings.ReconcileAsync(CancellationToken.None);
            }
        }
        catch (OperationCanceledException)
        {
            if (!Volatile.Read(ref attempt.ExplicitlyCancelled) && !_disposeCts.IsCancellationRequested)
                failureCode = "oauth_expired";
        }
        catch (GitHubException error)
        {
            failureCode = error.Code;
        }
        catch (Exception)
        {
            failureCode = "oauth_failed";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(deviceCodeCopy);

            bool shouldPublishFailure;
            lock (_lock)
            {
                if (ReferenceEquals(_attempt, attempt))
                {
                    _attempt = null;
                    shouldPublishFailure = !succeeded
                        && !Volatile.Read(ref attempt.ExplicitlyCancelled)
                        && !_disposeCts.IsCancellationRequested;
                }
                else
                {
                    shouldPublishFailure = detachedForCommit
                        && !succeeded
                        && !Volatile.Read(ref attempt.ExplicitlyCancelled)
                        && !_disposeCts.IsCancellationRequested;
                }
            }

            attempt.Dispose();

            if (shouldPublishFailure)
                settings.PublishOAuthState(pendingAttemptId: null, oauthError: failureCode ?? "oauth_failed");
        }
    }

    private async Task<JsonElement> PostFormAsync(
        string path,
        KeyValuePair<string, string>[] fields,
        bool allowBadRequestErrorJson,
        CancellationToken ct)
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
            var isAllowedBadRequest = allowBadRequestErrorJson && response.StatusCode == HttpStatusCode.BadRequest;
            if (!response.IsSuccessStatusCode && !isAllowedBadRequest)
                throw new GitHubException("oauth_failed");
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length > 65536) throw new GitHubException("oauth_invalid_response");
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new GitHubException("oauth_invalid_response");
            if (isAllowedBadRequest && string.IsNullOrWhiteSpace(ReadString(document.RootElement, "error")))
                throw new GitHubException("oauth_failed");
            return document.RootElement.Clone();
        }
        catch (GitHubException) { throw; }
        catch (HttpRequestException) { throw new GitHubException("oauth_transport"); }
        catch (IOException) { throw new GitHubException("oauth_transport"); }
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
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        await _lifecycle.WaitAsync();
        Task lingeringPoll;
        try
        {
            _disposed = true;
            await StopAttemptLockedAsync(expectedOperationId: null, publishIdle: false);
            lock (_lock) lingeringPoll = _activePoll;
        }
        finally { _lifecycle.Release(); }

        try { await lingeringPoll; }
        catch { /* Shutdown must not fault on background poll teardown. */ }
        _disposeCts.Dispose();
    }
}
