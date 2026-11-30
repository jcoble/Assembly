using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.GitHub;
using Assembly.Application.Features.GitHub;

namespace Assembly.Infrastructure.GitHub;

/// <summary>Direct GitHub REST and GraphQL client authenticated by the local OAuth token.</summary>
public sealed partial class GitHubHttpClient(HttpClient client, string? apiBaseUrl = null) : IGitHubApi, IGitHubAccountHttp
{
    public const string DefaultApiBaseUrl = "https://api.github.com";
    private const int ResponseLimitBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(120);
    private readonly string _apiBaseUrl = ResolveApiBaseUrl(apiBaseUrl);
    private GitHubSettings? _settings;

    public void Bind(GitHubSettings settings) => _settings = settings;

    [GeneratedRegex(@"^/(user|graphql|repos/[A-Za-z0-9-]+/[A-Za-z0-9._-]+/(pulls(/[1-9][0-9]*(/(files|comments|reviews|merge|comments/[1-9][0-9]*/replies))?)?|issues/[1-9][0-9]*/comments|contents/[^\s#?]+))(\?[^\s#]*)?$")]
    private static partial Regex ApiPath();

    public void RequireSignedIn()
    {
        var settings = _settings ?? throw NotSignedIn();
        var view = settings.Read();
        if (!view.HasToken || view.State != "connected") throw NotSignedIn();
    }

    public async Task<string> ReadLoginAsync(byte[] token, CancellationToken ct)
    {
        ValidateToken(token);
        using var deadline = new CancellationTokenSource(RequestTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        using var request = BuildRequest(HttpMethod.Get, "/user", "application/vnd.github+json", null, token);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (!response.IsSuccessStatusCode) throw new GitHubException("github_http_" + (int)response.StatusCode);
            var bytes = await ReadBoundedAsync(response, linked.Token, tooLargeCode: "github_too_large");
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("login", out var login)
                || login.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(login.GetString()))
                throw new GitHubException("github_invalid_response");
            return login.GetString()!;
        }
        catch (GitHubException) { throw; }
        catch (HttpRequestException) { throw new GitHubException("github_transport"); }
        catch (IOException) { throw new GitHubException("github_transport"); }
        catch (JsonException) { throw new GitHubException("github_invalid_response"); }
    }

    public Task<JsonElement> PostGraphQlAsync(JsonElement body, CancellationToken ct) =>
        SendReadJsonAsync(HttpMethod.Post, "/graphql", body, ct);

    public Task<JsonElement> GetJsonAsync(string path, CancellationToken ct) =>
        SendReadJsonAsync(HttpMethod.Get, path, null, ct);

    public async Task<ReadOnlyMemory<byte>> ReadRawAsync(string path, CancellationToken ct)
    {
        ValidatePath(path);
        var (settings, generation, token) = await AcquireTokenAsync(ct);
        using var deadline = new CancellationTokenSource(RequestTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            using var request = BuildRequest(HttpMethod.Get, path, "application/vnd.github.raw+json", null, token);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                settings.MarkUnauthorized(generation);
                throw Unauthorized();
            }
            if (!response.IsSuccessStatusCode)
            {
                var detail = await ReadErrorDetailAsync(response, linked.Token);
                throw new CallFailed("GitHub file read failed.\n\n" + detail);
            }
            var bytes = await ReadBoundedAsync(response, linked.Token);
            settings.Check(generation);
            return bytes;
        }
        catch (GitHubException error) { throw MapSettingsError(error); }
        catch (CallFailed) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { throw new CallFailed("GitHub timed out while reading the file."); }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            throw new CallFailed("Could not reach GitHub while reading the file.");
        }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    public async Task<JsonElement> SendWriteAsync(HttpMethod method, string path, JsonElement body, CancellationToken ct)
    {
        ValidatePath(path);
        var (settings, generation, token) = await AcquireTokenAsync(ct);
        using var deadline = new CancellationTokenSource(RequestTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            using var request = BuildRequest(method, path, "application/vnd.github+json", body, token);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                settings.MarkUnauthorized(generation);
                throw Unauthorized();
            }
            if (!response.IsSuccessStatusCode)
            {
                var detail = await ReadErrorDetailAsync(response, linked.Token);
                throw new CallFailed("GitHub refused the write: " + detail);
            }
            var bytes = await ReadBoundedAsync(response, linked.Token);
            settings.Check(generation);
            try
            {
                using var doc = JsonDocument.Parse(bytes);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    throw new GitHubApiUnconfirmed("GitHub's write was not confirmed. Refresh before trying again.");
                return doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                throw new GitHubApiUnconfirmed("GitHub's write was not confirmed. Refresh before trying again.");
            }
        }
        catch (GitHubException error) { throw MapSettingsError(error); }
        catch (CallFailed) { throw; }
        catch (GitHubApiUnconfirmed) { throw; }
        catch (OperationCanceledException error) when (linked.IsCancellationRequested)
        {
            throw new GitHubApiInterrupted("GitHub's completion was interrupted.", error, linked.Token);
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            throw new GitHubApiInterrupted("GitHub's completion was lost.", error, linked.Token);
        }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    private async Task<JsonElement> SendReadJsonAsync(HttpMethod method, string path, JsonElement? body, CancellationToken ct)
    {
        ValidatePath(path);
        var (settings, generation, token) = await AcquireTokenAsync(ct);
        using var deadline = new CancellationTokenSource(RequestTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            using var request = BuildRequest(method, path, "application/vnd.github+json", body, token);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                settings.MarkUnauthorized(generation);
                throw Unauthorized();
            }
            if (!response.IsSuccessStatusCode)
            {
                var detail = await ReadErrorDetailAsync(response, linked.Token);
                throw new CallFailed("GitHub couldn't complete this request.\n\n" + detail);
            }
            var bytes = await ReadBoundedAsync(response, linked.Token);
            settings.Check(generation);
            try
            {
                using var doc = JsonDocument.Parse(bytes);
                return doc.RootElement.Clone();
            }
            catch (JsonException) { throw new CallFailed("GitHub returned invalid JSON."); }
        }
        catch (GitHubException error) { throw MapSettingsError(error); }
        catch (CallFailed) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { throw new CallFailed("GitHub timed out while completing this request."); }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            throw new CallFailed("Could not reach GitHub.");
        }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    private async Task<(GitHubSettings Settings, long Generation, byte[] Token)> AcquireTokenAsync(CancellationToken ct)
    {
        var settings = _settings ?? throw NotSignedIn();
        var view = settings.Read();
        if (!view.HasToken || view.State != "connected") throw NotSignedIn();
        try
        {
            var token = await settings.TokenAsync(view.Generation, ct);
            ValidateToken(token);
            return (settings, view.Generation, token);
        }
        catch (GitHubException error) { throw MapSettingsError(error); }
    }

    private HttpRequestMessage BuildRequest(HttpMethod method, string path, string accept, JsonElement? body, byte[] token)
    {
        var request = new HttpRequestMessage(method, new Uri(_apiBaseUrl + path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Encoding.UTF8.GetString(token));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Assembly", "1.0"));
        if (body is { } value)
            request.Content = new StringContent(value.GetRawText(), Encoding.UTF8, "application/json");
        return request;
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, CancellationToken ct, string? tooLargeCode = null)
    {
        if (response.Content.Headers.ContentLength > ResponseLimitBytes)
            throw tooLargeCode is null ? new CallFailed("GitHub's answer was too large") : new GitHubException(tooLargeCode);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int count;
        while ((count = await stream.ReadAsync(chunk, ct)) != 0)
        {
            if (buffer.Length + count > ResponseLimitBytes)
                throw tooLargeCode is null ? new CallFailed("GitHub's answer was too large") : new GitHubException(tooLargeCode);
            buffer.Write(chunk, 0, count);
        }
        return buffer.ToArray();
    }

    private static async Task<string> ReadErrorDetailAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var bytes = await ReadBoundedAsync(response, ct);
            if (bytes.Length == 0) return $"HTTP {(int)response.StatusCode}";
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var message = doc.RootElement.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String
                    ? msg.GetString()
                    : null;
                if (doc.RootElement.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array && errs.GetArrayLength() > 0)
                {
                    var first = errs[0];
                    var detail = first.ValueKind == JsonValueKind.Object && first.TryGetProperty("message", out var em) && em.ValueKind == JsonValueKind.String
                        ? em.GetString()
                        : first.ValueKind == JsonValueKind.String ? first.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(detail))
                        return string.IsNullOrWhiteSpace(message) ? detail : $"{message}: {detail}";
                }
                if (!string.IsNullOrWhiteSpace(message)) return message;
            }
        }
        catch (Exception error) when (error is not OperationCanceledException) { }
        return $"HTTP {(int)response.StatusCode}";
    }

    private static void ValidatePath(string path)
    {
        if (!ApiPath().IsMatch(path) || path.Contains("/../", StringComparison.Ordinal) || path.EndsWith("/..", StringComparison.Ordinal))
            throw new CallFailed("Invalid GitHub API path.");
    }

    private static void ValidateToken(byte[] token)
    {
        if (token.Length is 0 or > 65536 || token.Any(b => b is < 0x21 or > 0x7e))
            throw new GitHubException("invalid_token");
    }

    private static CallFailed MapSettingsError(GitHubException error) => error.Code switch
    {
        GitHubApiErrors.NotSignedIn => NotSignedIn(),
        "github_connection_changed" => new CallFailed("GitHub account changed. Refresh and try again.", error.Code),
        _ => new CallFailed("GitHub authentication failed.", error.Code)
    };

    private static CallFailed NotSignedIn() =>
        new("Sign in to GitHub to view and manage pull requests.", GitHubApiErrors.NotSignedIn);

    private static CallFailed Unauthorized() =>
        new("Your GitHub sign-in is no longer valid. Sign in to GitHub again.", GitHubApiErrors.NotSignedIn);

    private static string ResolveApiBaseUrl(string? explicitBaseUrl)
    {
        var raw = string.IsNullOrWhiteSpace(explicitBaseUrl)
            ? Environment.GetEnvironmentVariable("ASSEMBLY_GITHUB_API_URL")
            : explicitBaseUrl;
        if (string.IsNullOrWhiteSpace(raw)) return DefaultApiBaseUrl;
        var trimmed = raw.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            throw new ArgumentException("Invalid GitHub API URL.", nameof(explicitBaseUrl));
        if (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback))
            throw new ArgumentException("GitHub API URL must use https (or loopback http for local tests).", nameof(explicitBaseUrl));
        return trimmed;
    }
}
