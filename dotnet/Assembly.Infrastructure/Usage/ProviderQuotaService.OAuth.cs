using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Assembly.Application.Common.Agents;

namespace Assembly.Infrastructure.Usage;

internal sealed partial class ProviderQuotaService
{
    private const string OAuthUsageEndpoint = "https://api.anthropic.com/api/oauth/usage";
    private const string OAuthTokenEndpoint = "https://platform.claude.com/v1/oauth/token";
    private const string OAuthBetaHeader = "oauth-2025-04-20";
    private const string OAuthClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";
    private const string KeychainService = "Claude Code-credentials";
    private static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan OAuthCacheTtl = TimeSpan.FromMinutes(5);

    private sealed record OAuthCredential(
        string AccessToken,
        string? RefreshToken,
        long ExpiresAtMs,
        string? SubscriptionType,
        string? RateLimitTier,
        string? FilePath)
    {
        public bool CanRenew => !string.IsNullOrWhiteSpace(RefreshToken) && !string.IsNullOrWhiteSpace(FilePath);
    }

    private sealed record FetchOutcome(HttpStatusCode StatusCode, string? Body, int? RetryAfterSeconds, string? Error);

    private static async Task<ProviderUsageSnapshotDto> ReadAnthropicOAuthQuotaAsync(
        ProviderQuotaService service,
        string provider,
        string instanceId,
        AgentDescriptor? agent,
        CancellationToken ct)
    {
        if (!service.TryEnterOAuthScope())
            throw new OperationCanceledException("Provider quota service has been disposed.", ct);

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, service._disposeCts.Token);
            var opCt = linked.Token;
            await service._oauthGate.WaitAsync(opCt);
            try
            {
                var now = service._time.GetUtcNow();
                var nowMs = now.ToUnixTimeMilliseconds();

                if (now < service._retryAfterUntil)
                {
                    var remaining = Math.Max(1, (int)Math.Ceiling((service._retryAfterUntil - now).TotalSeconds));
                    return OAuthError(provider, instanceId, nowMs, $"Quota endpoint rate-limited. Retry in {remaining}s.");
                }

                if (service._cachedOAuth is not null && now < service._cachedOAuthUntil)
                    return service._cachedOAuth with { Provider = provider, InstanceId = instanceId };

                var credential = await service.DiscoverOAuthCredentialAsync(agent, opCt);
                if (credential is null)
                    return Unavailable(provider, instanceId, nowMs, "No usable provider subscription credential was found.");

                var refreshed = false;
                if (credential.ExpiresAtMs <= nowMs + 30_000)
                {
                    if (!credential.CanRenew)
                        return OAuthError(provider, instanceId, nowMs, "Provider sign-in expired. Re-authenticate in your CLI.");
                    var renewed = await service.RefreshOAuthTokenAsync(credential, opCt);
                    if (renewed is null)
                        return OAuthError(provider, instanceId, nowMs, "Could not renew expired provider session.");
                    credential = renewed;
                    refreshed = true;
                }

                var fetch = await service.FetchOAuthUsageAsync(credential.AccessToken, opCt);
                if (fetch.StatusCode == HttpStatusCode.Unauthorized && !refreshed)
                {
                    if (!credential.CanRenew)
                        return OAuthError(provider, instanceId, nowMs, "Provider sign-in expired. Re-authenticate in your CLI.");
                    var renewed = await service.RefreshOAuthTokenAsync(credential, opCt);
                    if (renewed is null)
                        return OAuthError(provider, instanceId, nowMs, "Could not renew expired provider session.");
                    credential = renewed;
                    fetch = await service.FetchOAuthUsageAsync(credential.AccessToken, opCt);
                }

                if (fetch.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var retryAfter = fetch.RetryAfterSeconds is > 0 ? fetch.RetryAfterSeconds.Value : 60;
                    service._retryAfterUntil = service._time.GetUtcNow().AddSeconds(retryAfter);
                    return OAuthError(provider, instanceId, nowMs, $"Quota endpoint rate-limited. Retry in {retryAfter}s.");
                }

                if (fetch.Error is not null || fetch.Body is null)
                    return OAuthError(provider, instanceId, nowMs, fetch.Error ?? "Could not read provider quota.");

                var windows = ParseOAuthQuotaWindows(fetch.Body);
                if (windows.Count == 0)
                    return Unavailable(provider, instanceId, nowMs, "The provider returned no quota windows.");

                var plan = DerivePlanLabel(credential.SubscriptionType ?? credential.RateLimitTier);
                var snapshot = new ProviderUsageSnapshotDto(
                    Provider: provider,
                    Account: plan,
                    InstanceId: instanceId,
                    State: "available",
                    Windows: windows,
                    CapturedAt: service._time.GetUtcNow().ToUnixTimeMilliseconds(),
                    Source: "anthropic-oauth-usage",
                    SourceVersion: OAuthBetaHeader,
                    UnavailableReason: null);
                service._cachedOAuth = snapshot;
                service._cachedOAuthUntil = service._time.GetUtcNow().Add(OAuthCacheTtl);
                return snapshot;
            }
            finally
            {
                service._oauthGate.Release();
            }
        }
        finally
        {
            service.ExitOAuthScope();
        }
    }

    private async Task<OAuthCredential?> DiscoverOAuthCredentialAsync(AgentDescriptor? agent, CancellationToken ct)
    {
        var candidates = new List<OAuthCredential>();

        var filePath = ResolveOAuthCredentialFilePath(agent);
        if (filePath is not null && File.Exists(filePath))
        {
            try
            {
                var json = await File.ReadAllTextAsync(filePath, ct);
                if (ParseOAuthCredential(json, filePath) is { } parsed)
                    candidates.Add(parsed);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        }

        if (OperatingSystem.IsMacOS())
        {
            var rawKeychain = await TryReadMacKeychainCredentialAsync(ct);
            if (!string.IsNullOrWhiteSpace(rawKeychain) && ParseOAuthCredential(rawKeychain, filePath: null) is { } kc)
                candidates.Add(kc);
        }

        OAuthCredential? best = null;
        foreach (var candidate in candidates)
            if (best is null || candidate.ExpiresAtMs > best.ExpiresAtMs)
                best = candidate;
        return best;
    }

    private string? ResolveOAuthCredentialFilePath(AgentDescriptor? agent)
    {
        string? Lookup(string key) =>
            agent?.Env?.TryGetValue(key, out var v) == true && !string.IsNullOrWhiteSpace(v) ? v : _env(key);

        foreach (var key in new[] { "CLAUDE_SECURESTORAGE_CONFIG_DIR", "CLAUDE_CONFIG_DIR" })
        {
            var dir = Lookup(key)?.Trim();
            if (!string.IsNullOrWhiteSpace(dir))
                return Path.Combine(dir, ".credentials.json");
        }
        if (string.IsNullOrWhiteSpace(_userHome)) return null;
        return Path.Combine(_userHome, ".claude", ".credentials.json");
    }

    private static OAuthCredential? ParseOAuthCredential(string json, string? filePath)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("claudeAiOauth", out var oauth) || oauth.ValueKind != JsonValueKind.Object)
                return null;
            var access = ReadNonEmptyString(oauth, "accessToken");
            if (access is null) return null;
            if (!oauth.TryGetProperty("scopes", out var scopes) || scopes.ValueKind != JsonValueKind.Array)
                return null;
            var hasProfileScope = false;
            foreach (var s in scopes.EnumerateArray())
                if (s.ValueKind == JsonValueKind.String && string.Equals(s.GetString(), "user:profile", StringComparison.Ordinal))
                    hasProfileScope = true;
            if (!hasProfileScope) return null;
            if (!TryReadEpochMs(oauth, "expiresAt", out var expiresAtMs))
                return null;

            return new OAuthCredential(
                access,
                ReadNonEmptyString(oauth, "refreshToken"),
                expiresAtMs,
                ReadNonEmptyString(oauth, "subscriptionType"),
                ReadNonEmptyString(oauth, "rateLimitTier"),
                filePath);
        }
        catch (JsonException) { return null; }
    }

    private async Task<OAuthCredential?> RefreshOAuthTokenAsync(OAuthCredential current, CancellationToken ct)
    {
        if (!current.CanRenew || current.FilePath is null || current.RefreshToken is null) return null;
        using var deadline = new CancellationTokenSource(HttpTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        using var request = new HttpRequestMessage(HttpMethod.Post, OAuthTokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = current.RefreshToken,
                ["client_id"] = OAuthClientId
            })
        };
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (!response.IsSuccessStatusCode) return null;
            var body = await response.Content.ReadAsStringAsync(linked.Token);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var nextAccess = ReadNonEmptyString(root, "access_token");
            if (nextAccess is null) return null;
            var nextRefresh = ReadNonEmptyString(root, "refresh_token") ?? current.RefreshToken;
            var expiresInSec = root.TryGetProperty("expires_in", out var exp) && exp.TryGetInt64(out var s) && s > 0 ? s : 3600;
            var nextExpiresMs = _time.GetUtcNow().ToUnixTimeMilliseconds() + expiresInSec * 1000L;

            await PersistRefreshedCredentialAsync(current.FilePath, nextAccess, nextRefresh, nextExpiresMs, ct);
            return current with { AccessToken = nextAccess, RefreshToken = nextRefresh, ExpiresAtMs = nextExpiresMs };
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task PersistRefreshedCredentialAsync(
        string filePath,
        string accessToken,
        string refreshToken,
        long expiresAtMs,
        CancellationToken ct)
    {
        var original = await File.ReadAllTextAsync(filePath, ct);
        var rootNode = JsonNode.Parse(original) as JsonObject ?? new JsonObject();
        var oauthNode = rootNode["claudeAiOauth"] as JsonObject ?? new JsonObject();
        oauthNode["accessToken"] = accessToken;
        oauthNode["refreshToken"] = refreshToken;
        oauthNode["expiresAt"] = expiresAtMs;
        rootNode["claudeAiOauth"] = oauthNode;

        var tempPath = $"{filePath}.tmp-{Guid.NewGuid():N}";
        try
        {
            await File.WriteAllTextAsync(tempPath, rootNode.ToJsonString(), Encoding.UTF8, ct);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tempPath, filePath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tempPath); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private async Task<FetchOutcome> FetchOAuthUsageAsync(string accessToken, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(HttpTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        using var request = new HttpRequestMessage(HttpMethod.Get, OAuthUsageEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("anthropic-beta", OAuthBetaHeader);
        request.Headers.TryAddWithoutValidation("User-Agent", ResolveClaudeUserAgent());

        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                int? retrySec = null;
                if (response.Headers.RetryAfter?.Delta is { } delta)
                    retrySec = Math.Max(1, (int)Math.Ceiling(delta.TotalSeconds));
                else if (response.Headers.RetryAfter?.Date is { } date)
                    retrySec = Math.Max(1, (int)Math.Ceiling((date - _time.GetUtcNow()).TotalSeconds));
                return new(HttpStatusCode.TooManyRequests, null, retrySec, null);
            }
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return new(HttpStatusCode.Unauthorized, null, null, "Provider sign-in expired.");
            if (!response.IsSuccessStatusCode)
                return new(response.StatusCode, null, null, $"Provider quota request failed (HTTP {(int)response.StatusCode}).");

            var body = await response.Content.ReadAsStringAsync(linked.Token);
            return new(response.StatusCode, body, null, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(HttpStatusCode.RequestTimeout, null, null, "Provider quota request timed out.");
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            return new(0, null, null, "Could not reach provider quota endpoint.");
        }
    }

    private string ResolveClaudeUserAgent()
    {
        if (string.IsNullOrWhiteSpace(_userHome)) return "claude-code";
        var versionsDir = Path.Combine(_userHome, ".local", "share", "claude", "versions");
        if (!Directory.Exists(versionsDir)) return "claude-code";
        Version? highest = null;
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(versionsDir))
            {
                var leaf = Path.GetFileName(entry);
                if (Version.TryParse(leaf, out var parsed) && (highest is null || parsed > highest))
                    highest = parsed;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return highest is null ? "claude-code" : $"claude-code/{highest.Major}.{highest.Minor}.{Math.Max(0, highest.Build)}";
    }

    internal static IReadOnlyList<ProviderUsageWindowDto> ParseOAuthQuotaWindows(string body)
    {
        var windows = new List<ProviderUsageWindowDto>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return windows;

            (string Key, string Label, long Minutes)[] fixedWindows =
            [
                ("five_hour", "Session", 300),
                ("seven_day", "Weekly", 10_080),
                ("seven_day_opus", "Opus weekly", 10_080),
                ("seven_day_sonnet", "Sonnet weekly", 10_080)
            ];

            string? opusResetsAt = null;
            string? sonnetResetsAt = null;
            foreach (var (key, label, minutes) in fixedWindows)
            {
                if (!root.TryGetProperty(key, out var item) || item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("utilization", out var util) || util.ValueKind != JsonValueKind.Number || !util.TryGetDouble(out var pct))
                    continue;
                var resetsAt = ReadNonEmptyString(item, "resets_at");
                if (key == "seven_day_opus") opusResetsAt = resetsAt;
                if (key == "seven_day_sonnet") sonnetResetsAt = resetsAt;
                windows.Add(new ProviderUsageWindowDto(label, Math.Clamp(pct, 0, 100), resetsAt, minutes));
            }

            if (root.TryGetProperty("limits", out var limits) && limits.ValueKind == JsonValueKind.Array)
            {
                foreach (var limit in limits.EnumerateArray())
                {
                    if (limit.ValueKind != JsonValueKind.Object) continue;
                    if (!limit.TryGetProperty("percent", out var pctEl) || pctEl.ValueKind != JsonValueKind.Number || !pctEl.TryGetDouble(out var pct))
                        continue;
                    if (!limit.TryGetProperty("scope", out var scope) || scope.ValueKind != JsonValueKind.Object ||
                        !scope.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.Object)
                        continue;
                    var display = ReadNonEmptyString(model, "display_name");
                    if (display is null) continue;
                    var resetsAt = ReadNonEmptyString(limit, "resets_at");
                    var lowerDisplay = display.ToLowerInvariant();
                    if (lowerDisplay.Contains("opus", StringComparison.Ordinal) && opusResetsAt is not null && opusResetsAt == resetsAt)
                        continue;
                    if (lowerDisplay.Contains("sonnet", StringComparison.Ordinal) && sonnetResetsAt is not null && sonnetResetsAt == resetsAt)
                        continue;
                    var kind = ReadNonEmptyString(limit, "kind");
                    long? minutes = string.Equals(kind, "weekly_scoped", StringComparison.Ordinal) ? 10_080 : null;
                    windows.Add(new ProviderUsageWindowDto($"Weekly ({display})", Math.Clamp(pct, 0, 100), resetsAt, minutes));
                }
            }
        }
        catch (JsonException) { }
        return windows;
    }

    private static async Task<string?> TryReadMacKeychainCredentialAsync(CancellationToken ct)
    {
        Process? proc = null;
        try
        {
            var info = new ProcessStartInfo("/usr/bin/security")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            info.ArgumentList.Add("find-generic-password");
            info.ArgumentList.Add("-s");
            info.ArgumentList.Add(KeychainService);
            info.ArgumentList.Add("-w");
            proc = Process.Start(info);
            if (proc is null) return null;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(linked.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(linked.Token);
            await Task.WhenAll(stdoutTask, stderrTask);
            await proc.WaitForExitAsync(linked.Token);
            return proc.ExitCode == 0 ? stdoutTask.Result.Trim() : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            KillProcessQuietly(proc);
            throw;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or OperationCanceledException)
        {
            KillProcessQuietly(proc);
            return null;
        }
        finally
        {
            if (proc is not null)
            {
                KillProcessQuietly(proc);
                proc.Dispose();
            }
        }
    }

    private static void KillProcessQuietly(Process? proc)
    {
        if (proc is null) return;
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }
    }

    private static ProviderUsageSnapshotDto OAuthError(string provider, string instanceId, long nowMs, string reason) =>
        new(provider, null, instanceId, "error", [], nowMs, "anthropic-oauth-usage", OAuthBetaHeader, reason);

    private static bool TryReadEpochMs(JsonElement obj, string property, out long value)
    {
        value = 0;
        if (!obj.TryGetProperty(property, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d) && double.IsFinite(d) && d >= 0)
        {
            value = (long)Math.Floor(d);
            return true;
        }
        if (el.ValueKind == JsonValueKind.String &&
            double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
            double.IsFinite(parsed) && parsed >= 0)
        {
            value = (long)Math.Floor(parsed);
            return true;
        }
        return false;
    }
}
