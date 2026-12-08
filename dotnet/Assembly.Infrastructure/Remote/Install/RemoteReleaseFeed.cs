using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Socket;

namespace Assembly.Infrastructure.Remote.Install;

internal sealed record RemoteReleaseRecord(int SchemaVersion, string Version, int ProtocolVersion, string Target, string ArchiveFile, long Bytes, string Sha256);
/// <summary>An adapter release whose signed manifest passed. A remote fetches it by this tag and refuses any other manifest.</summary>
internal sealed record VerifiedAdapters(string Tag, string ManifestSha256);
/// <summary>A release whose signed files passed. The archive URL, record and adapters are what a remote is told to fetch and check.</summary>
internal sealed record VerifiedRemoteRelease(string ArchiveUrl, RemoteReleaseRecord Record, VerifiedAdapters Adapters);
/// <summary>What's published, for the update check. A null is something that couldn't be read, which never counts as behind.</summary>
/// <summary>The app's archive for one version, and the signature its release's latest.json carries for it.</summary>
internal sealed record AppRelease(string Version, string ArchiveUrl, long Bytes, string Signature);

internal sealed record PublishedVersions(string? App, IReadOnlyDictionary<string, string>? Adapters, string? Packaging);

/// <summary>
/// Finds the latest published release and adapters and verifies their signed files here, on the desktop, which holds the
/// pinned key. Only these small files come to the desktop: the remote downloads the archives itself.
/// </summary>
internal sealed partial class RemoteReleaseFeed(HttpClient http, string publicKey = RemoteReleaseTrust.SigningPublicKey, TimeProvider? time = null, TimeSpan? chunkTimeout = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly TimeSpan _chunkTimeout = chunkTimeout ?? TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _listingGate = new(1, 1);
    private readonly Lock _publishedFlightGate = new();
    private readonly Lock _adapterCacheGate = new();
    private readonly Dictionary<string, (VerifiedAdapters Verified, byte[] Manifest, DateTimeOffset At)> _adapterCache = new(StringComparer.Ordinal);
    private Task<PublishedVersions>? _inFlightPublished;
    private DateTimeOffset? _rateLimitedUntil;
    private volatile string? _listingEtag;
    internal const string Target = "x86_64-unknown-linux-gnu";
    internal const long MaxArchive = 512L * 1024 * 1024;
    private const long MaxApp = 1024L * 1024 * 1024;
    private const string AppPlatform = "darwin-aarch64-app";
    private const string Endpoint = "https://api.github.com/repos/jcoble/Assembly/releases?per_page=100";
    private const string ReleasesAtomUrl = "https://github.com/jcoble/Assembly/releases.atom";
    private const string DownloadBaseUrl = "https://github.com/jcoble/Assembly/releases/download/";
    private const string ReleaseTagUrlPrefix = "https://github.com/jcoble/Assembly/releases/tag/";
    private static readonly TimeSpan AdapterCacheTtl = TimeSpan.FromMinutes(10);
    private const string TagPrefix = "assembly-v";
    private const string RemoteAdapters = "linux-x64", AppFeed = "latest.json";
    private const string AssetPrefix = "/jcoble/Assembly/releases/download/";
    private const int MaxSmallAsset = 16 * 1024, MaxListing = 8 * 1024 * 1024;

    private sealed record Asset(string Name, long Size, string Url);

    internal Task<VerifiedRemoteRelease> LatestAsync(CancellationToken ct) => FindAsync(null, ct);

    /// <summary>The release of exactly this version: a remote is put on this app's own number, whatever's newer.</summary>
    internal Task<VerifiedRemoteRelease> ForVersionAsync(string version, CancellationToken ct) => FindAsync(version, ct);

    private async Task<VerifiedRemoteRelease> FindAsync(string? version, CancellationToken ct)
    {
        using var listing = await ListingAsync(ct);
        var release = Published(listing.RootElement, version is null ? null : TagPrefix + version);
        if (release.ValueKind == JsonValueKind.Undefined)
            throw Failure(version is null ? "No published Assembly backend release is available." : $"Assembly {version} has no published release to install.", "release_missing");
        var tag = release.GetProperty("tag_name").GetString()!;
        var number = tag[TagPrefix.Length..];
        if (!StableVersion().IsMatch(number)) throw Failure($"Invalid Assembly backend release tag: {tag}", "release_invalid");
        var assets = Assets(release);
        var archiveName = $"assembly-remote-backend-{number}-{Target}.tar.gz";
        var archive = Find(assets, archiveName) ?? throw Failure($"{tag} has no Linux x86-64 backend package.", "release_incomplete");
        var record = Find(assets, archiveName + ".download.json") ?? throw Failure($"{tag} lacks the signed download record; publish a compatible backend release.", "release_incomplete");
        var signature = Find(assets, archiveName + ".download.json.sig") ?? throw Failure($"{tag} lacks the signed download record signature.", "release_incomplete");
        var recordBytes = await SmallAsync(record, ct);
        var signatureBytes = await SmallAsync(signature, ct);
        RemoteReleaseTrust.Verify(recordBytes, signatureBytes, publicKey);
        RemoteReleaseRecord parsed;
        try { parsed = JsonSerializer.Deserialize(recordBytes, RemoteReleaseJson.Default.RemoteReleaseRecord) ?? throw Failure("Signed backend record is invalid.", "release_invalid"); }
        catch (JsonException) { throw Failure("Signed backend record is invalid.", "release_invalid"); }
        Validate(parsed, archive, number);
        RequirePublicUrl(archive.Url);
        return new(archive.Url, parsed, (await AdaptersAsync(listing.RootElement, RemoteAdapters, ct)).Verified);
    }

    /// <summary>This Mac's app for exactly this version. The archive is only trusted once its signature has passed.</summary>
    internal async Task<AppRelease> AppReleaseAsync(string version, CancellationToken ct)
    {
        // The check that found this version has just read the listing; a release it didn't have is read again.
        using var kept = _checked is { } bytes ? JsonDocument.Parse(bytes) : null;
        var found = kept is null ? default : Published(kept.RootElement, TagPrefix + version);
        using var listing = found.ValueKind == JsonValueKind.Undefined ? await ListingAsync(ct) : null;
        var release = listing is null ? found : Published(listing.RootElement, TagPrefix + version);
        if (release.ValueKind == JsonValueKind.Undefined) throw Failure($"Assembly {version} has no published release to install.", "release_missing");
        var assets = Assets(release);
        var feed = Find(assets, AppFeed) ?? throw Failure($"Assembly {version} has no {AppFeed}.", "release_incomplete");
        var archive = Find(assets, $"Assembly_{version}_aarch64.app.tar.gz") ?? throw Failure($"Assembly {version} has no app for this Mac.", "release_incomplete");
        try
        {
            using var json = JsonDocument.Parse(await SmallAsync(feed, ct));
            var platform = json.RootElement.GetProperty("platforms").GetProperty(AppPlatform);
            var url = platform.GetProperty("url").GetString();
            if (json.RootElement.GetProperty("version").GetString() != version || url != archive.Url || archive.Size <= 0 || archive.Size > MaxApp)
                throw Failure($"Assembly {version}'s {AppFeed} doesn't match its release.", "release_invalid");
            RequirePublicUrl(archive.Url);
            return new(version, archive.Url, archive.Size, platform.GetProperty("signature").GetString()!);
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
        { throw Failure($"Assembly {version}'s {AppFeed} can't be read.", "release_invalid"); }
    }

    /// <summary>Downloads the app's archive to a file and checks it against the pinned key.</summary>
    internal async Task DownloadAppAsync(AppRelease app, string file, CancellationToken ct, Action<long>? received = null, Action<string, long>? timed = null, TimeSpan? chunkTimeout = null)
    {
        var inactivity = chunkTimeout ?? _chunkTimeout;
        ReleaseDigest digest;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, app.ArchiveUrl);
            request.Headers.UserAgent.ParseAdd("Assembly-backend-installer");
            using var response = await SendAsyncWithTimeout(request, inactivity, ct);
            if (!response.IsSuccessStatusCode) throw Failure($"Could not download Assembly {app.Version}: HTTP {(int)response.StatusCode}.", "release_unavailable");
            await using (var output = File.Create(file))
            await using (var body = await ReadStreamWithTimeoutAsync(response, inactivity, ct))
            {
                var buffer = new byte[81920];
                long total = 0;
                digest = new ReleaseDigest();
                int count;
                while ((count = await ReadChunkWithTimeoutAsync(body, buffer, inactivity, ct)) > 0)
                {
                    total += count;
                    if (total > app.Bytes) throw Failure($"The download of Assembly {app.Version} is larger than its release says.", "release_invalid");
                    await output.WriteAsync(buffer.AsMemory(0, count), ct);
                    digest.Add(buffer.AsSpan(0, count));
                    received?.Invoke(total);
                }
            }
        }
        catch (HttpRequestException error) { throw Failure($"Could not download Assembly {app.Version}: {error.Message}", "release_unavailable"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw Failure("Download timed out waiting for data from GitHub Releases.", "release_unavailable");
        }
        if (new FileInfo(file).Length != app.Bytes) throw Failure($"The download of Assembly {app.Version} was incomplete.", "release_invalid");
        timed?.Invoke("download", started);
        var verifying = System.Diagnostics.Stopwatch.GetTimestamp();
        RemoteReleaseTrust.Verify(digest, Encoding.UTF8.GetBytes(app.Signature), publicKey);
        timed?.Invoke("verify", verifying);
    }

    /// <summary>The newest signed adapters for one platform, for this machine's own install.</summary>
    internal async Task<VerifiedAdapters> AdaptersForAsync(string target, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        lock (_adapterCacheGate)
        {
            if (_adapterCache.TryGetValue(target, out var cached) && now - cached.At < AdapterCacheTtl)
                return cached.Verified;
        }

        // Prefer github.com/releases.atom + direct release CDN (zero api.github.com quota) and verify the same Ed25519 signature.
        if (await TryAdaptersFromAtomAsync(target, ct) is { } fromAtom)
        {
            CacheAdapter(target, fromAtom.Verified, fromAtom.Manifest);
            return fromAtom.Verified;
        }

        using var listing = await ListingAsync(ct);
        var resolved = await AdaptersAsync(listing.RootElement, target, ct);
        CacheAdapter(target, resolved.Verified, resolved.Manifest);
        return resolved.Verified;
    }

    private void CacheAdapter(string target, VerifiedAdapters verified, byte[] manifest)
    {
        lock (_adapterCacheGate)
            _adapterCache[target] = (verified, manifest, _time.GetUtcNow());
    }

    private async Task<(VerifiedAdapters Verified, byte[] Manifest)?> TryAdaptersFromAtomAsync(string target, CancellationToken ct)
    {
        byte[] atomBytes;
        try
        {
            atomBytes = await GetAsync(ReleasesAtomUrl, MaxListing, "Could not check public adapter releases", ct);
        }
        catch (CallFailed error) when (error.Reason == "rate_limited")
        {
            throw;
        }
        catch (CallFailed)
        {
            return null;
        }

        var tags = ParseAdapterTagsFromAtom(atomBytes);
        if (tags.Count == 0) return null;

        var manifestFile = $"assembly-adapters-{target}.json";
        var archiveFile = $"assembly-adapters-{target}.tar.gz";
        foreach (var tag in tags.Take(5))
        {
            var manifestUrl = $"{DownloadBaseUrl}{tag}/{manifestFile}";
            var signatureUrl = manifestUrl + ".sig";
            RequirePublicUrl(manifestUrl);
            RequirePublicUrl(signatureUrl);
            byte[] manifest;
            byte[] signature;
            try
            {
                manifest = await GetAsync(manifestUrl, MaxSmallAsset, $"Could not download {manifestFile}", ct);
                signature = await GetAsync(signatureUrl, MaxSmallAsset, $"Could not download {manifestFile}.sig", ct);
            }
            catch (CallFailed error) when (error.Reason is "release_unavailable")
            {
                continue;
            }
            RemoteReleaseTrust.Verify(manifest, signature, publicKey);
            ValidateAdapterManifestForTarget(manifest, target, archiveFile);
            return (new(tag, Convert.ToHexStringLower(SHA256.HashData(manifest))), manifest);
        }
        return null;
    }

    private static List<string> ParseAdapterTagsFromAtom(byte[] atomBytes)
    {
        var tags = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var stream = new MemoryStream(atomBytes, writable: false);
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, IgnoreWhitespace = true };
            using var reader = XmlReader.Create(stream, settings);
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element) continue;
                string? candidate = null;
                if (reader.LocalName == "link" && reader.GetAttribute("href") is { } href &&
                    href.StartsWith(ReleaseTagUrlPrefix, StringComparison.Ordinal))
                {
                    candidate = href[ReleaseTagUrlPrefix.Length..];
                }
                else if (reader.LocalName == "id")
                {
                    var text = reader.ReadElementContentAsString();
                    var slash = text.LastIndexOf('/');
                    if (slash >= 0 && slash + 1 < text.Length)
                        candidate = text[(slash + 1)..];
                }
                if (candidate is not null && AdapterTag().IsMatch(candidate) && seen.Add(candidate))
                    tags.Add(candidate);
            }
        }
        catch (XmlException) { }
        return tags;
    }

    private static void ValidateAdapterManifestForTarget(byte[] manifest, string target, string archiveFile)
    {
        try
        {
            using var json = JsonDocument.Parse(manifest);
            if (json.RootElement.TryGetProperty("target", out var targetProp) && targetProp.GetString() != target)
                throw Failure($"Signed adapter manifest target does not match {target}.", "release_invalid");
            if (json.RootElement.TryGetProperty("archive", out var archiveProp) &&
                archiveProp.TryGetProperty("file", out var fileProp) && fileProp.GetString() != archiveFile)
                throw Failure($"Signed adapter manifest archive does not match {archiveFile}.", "release_invalid");
        }
        catch (JsonException)
        {
            throw Failure("Signed adapter manifest is invalid.", "release_invalid");
        }
    }

    /// <summary>The app's wanted version from the newest release's latest.json, and the newest signed adapters' versions and packaging.</summary>
    internal Task<PublishedVersions> PublishedAsync(CancellationToken ct)
    {
        Task<PublishedVersions> shared;
        lock (_publishedFlightGate)
        {
            if (_inFlightPublished is { } active && !active.IsCompleted)
                shared = active;
            else
                _inFlightPublished = shared = FetchPublishedCoalescedAsync();
        }
        return shared.WaitAsync(ct);
    }

    private async Task<PublishedVersions> FetchPublishedCoalescedAsync()
    {
        await _listingGate.WaitAsync(CancellationToken.None);
        try
        {
            if (_rateLimitedUntil is { } until && _time.GetUtcNow() < until)
                return await FallbackPublishedFromAtomAsync();
            var read = await GetAsync(Endpoint, MaxListing, "Could not check public backend releases", CancellationToken.None);
            using var listing = JsonDocument.Parse(read);
            _checked = read;
            var app = await Unknown(() => AppVersionAsync(listing.RootElement, CancellationToken.None));
            var adapters = await Unknown(async () => AdapterFacts((await AdaptersAsync(listing.RootElement, RemoteAdapters, CancellationToken.None)).Manifest));
            var published = new PublishedVersions(app, adapters?.Versions, adapters?.Packaging);
            if (published.App is not null || published.Adapters is not null) _lastPublished = published;
            return published;
        }
        catch (CallFailed error) when (error.Reason == "rate_limited")
        {
            return await FallbackPublishedFromAtomAsync();
        }
        catch (Exception error) when (error is CallFailed or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return _lastPublished ?? new(null, null, null);
        }
        finally
        {
            lock (_publishedFlightGate) _inFlightPublished = null;
            _listingGate.Release();
        }

        static async Task<T?> Unknown<T>(Func<Task<T?>> read) where T : class
        {
            try { return await read(); }
            catch (Exception error) when (error is CallFailed or JsonException or InvalidOperationException or KeyNotFoundException) { return null; }
        }
    }

    private PublishedVersions? _lastPublished;

    private async Task<PublishedVersions> FallbackPublishedFromAtomAsync()
    {
        try
        {
            if (await TryAdaptersFromAtomAsync(RemoteAdapters, CancellationToken.None) is { } atom)
            {
                CacheAdapter(RemoteAdapters, atom.Verified, atom.Manifest);
                var facts = AdapterFacts(atom.Manifest);
                var merged = new PublishedVersions(_lastPublished?.App, facts.Versions, facts.Packaging);
                _lastPublished = merged;
                return merged;
            }
        }
        catch (Exception error) when (error is CallFailed or JsonException or InvalidOperationException or KeyNotFoundException)
        {
        }
        return _lastPublished ?? new(null, null, null);
    }

    private async Task<string?> AppVersionAsync(JsonElement releases, CancellationToken ct)
    {
        var release = PublishedWithAsset(releases, AppFeed);
        if (release.ValueKind == JsonValueKind.Undefined) return null;
        var feed = Find(Assets(release), AppFeed);
        if (feed is null) return null;
        using var json = JsonDocument.Parse(await SmallAsync(feed, ct));
        var version = json.RootElement.GetProperty("version").GetString();
        // The tag and the feed come from one job, so a disagreement is a release that can't be trusted to say.
        return version is not null && TagPrefix + version == release.GetProperty("tag_name").GetString() && StableVersion().IsMatch(version) ? version : null;
    }

    private sealed record AdapterVersions(IReadOnlyDictionary<string, string> Versions, string? Packaging);

    private static AdapterVersions AdapterFacts(byte[] manifest)
    {
        using var json = JsonDocument.Parse(manifest);
        var versions = json.RootElement.GetProperty("versions").EnumerateObject().ToDictionary(item => item.Name, item => item.Value.GetString()!, StringComparer.Ordinal);
        return new(versions, json.RootElement.TryGetProperty("packaging", out var packaging) ? packaging.GetString() : null);
    }

    // What the last check read, for getting that version ready. Every check reads it again.
    private volatile byte[]? _checked;

    private async Task<JsonDocument> ListingAsync(CancellationToken ct) =>
        JsonDocument.Parse(await GetAsync(Endpoint, MaxListing, "Could not check public backend releases", ct));

    // The newest published release of Assembly itself, or the one with exactly this tag.
    private static JsonElement Published(JsonElement releases, string? exactTag) => releases.EnumerateArray().FirstOrDefault(item =>
        !item.GetProperty("draft").GetBoolean() && !item.GetProperty("prerelease").GetBoolean() &&
        item.GetProperty("tag_name").GetString() is { } tag && (exactTag is null ? tag.StartsWith(TagPrefix, StringComparison.Ordinal) : tag == exactTag));

    // The newest published Assembly release that carries a given asset (so remote-only releases don't hide the latest desktop feed).
    private static JsonElement PublishedWithAsset(JsonElement releases, string assetName) => releases.EnumerateArray().FirstOrDefault(item =>
        !item.GetProperty("draft").GetBoolean() && !item.GetProperty("prerelease").GetBoolean() &&
        item.GetProperty("tag_name").GetString() is { } tag && tag.StartsWith(TagPrefix, StringComparison.Ordinal) &&
        Find(Assets(item), assetName) is not null);

    // An unsigned adapter release never qualifies, so the newest signed one is the answer.
    private async Task<(VerifiedAdapters Verified, byte[] Manifest)> AdaptersAsync(JsonElement releases, string target, CancellationToken ct)
    {
        string adapterArchive = $"assembly-adapters-{target}.tar.gz", adapterManifest = $"assembly-adapters-{target}.json";
        var release = releases.EnumerateArray()
            .Where(item => !item.GetProperty("draft").GetBoolean() && !item.GetProperty("prerelease").GetBoolean() &&
                AdapterTag().IsMatch(item.GetProperty("tag_name").GetString() ?? ""))
            .OrderByDescending(item => item.GetProperty("published_at").GetDateTimeOffset())
            .Select(item => (Tag: item.GetProperty("tag_name").GetString()!, Assets: Assets(item)))
            .FirstOrDefault(item => Find(item.Assets, adapterArchive) is not null && Find(item.Assets, adapterManifest) is not null && Find(item.Assets, adapterManifest + ".sig") is not null);
        if (release.Tag is null) throw Failure("No signed adapter release is available.", "release_missing");
        var manifest = await SmallAsync(Find(release.Assets, adapterManifest)!, ct);
        var signature = await SmallAsync(Find(release.Assets, adapterManifest + ".sig")!, ct);
        RemoteReleaseTrust.Verify(manifest, signature, publicKey);
        return (new(release.Tag, Convert.ToHexStringLower(SHA256.HashData(manifest))), manifest);
    }

    private static Asset[] Assets(JsonElement release) => release.GetProperty("assets").EnumerateArray().Select(asset =>
        new Asset(asset.GetProperty("name").GetString()!, asset.GetProperty("size").GetInt64(), asset.GetProperty("browser_download_url").GetString()!)).ToArray();

    private static void Validate(RemoteReleaseRecord record, Asset archive, string version)
    {
        if (record.SchemaVersion != 1 || record.Version != version || record.Target != Target || record.ArchiveFile != archive.Name ||
            record.Bytes != archive.Size || record.Bytes <= 0 || record.Bytes > MaxArchive || !Hex(record.Sha256, 64))
            throw Failure("Signed backend download record does not match this release.", "release_invalid");
        var client = SocketConnection.Protocol;
        if (record.ProtocolVersion < client)
            throw Failure($"The latest published backend ({record.Version}) uses protocol {record.ProtocolVersion}, but this Assembly requires {client}. A matching backend release has not been published yet. Check for backend updates after the release build finishes; reinstalling the current release will not help.", "protocol_older");
        if (record.ProtocolVersion > client)
            throw Failure($"The latest backend ({record.Version}) requires protocol {record.ProtocolVersion}, but this Assembly uses {client}. Update Assembly before installing this backend.", "protocol_newer");
    }

    internal static bool Hex(string? value, int length) => value?.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static Asset? Find(Asset[] assets, string name) => assets.FirstOrDefault(asset => asset.Name == name);

    private async Task<byte[]> SmallAsync(Asset asset, CancellationToken ct)
    {
        if (asset.Size <= 0 || asset.Size > MaxSmallAsset) throw Failure($"Backend release record asset has an invalid size: {asset.Name}", "release_invalid");
        RequirePublicUrl(asset.Url);
        var bytes = await GetAsync(asset.Url, MaxSmallAsset, $"Could not download {asset.Name}", ct);
        if (bytes.Length != asset.Size) throw Failure($"Backend release asset was incomplete: {asset.Name}", "release_invalid");
        return bytes;
    }

    private static void RequirePublicUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps || url.Host != "github.com" ||
            !url.AbsolutePath.StartsWith(AssetPrefix, StringComparison.Ordinal))
            throw Failure("Backend asset URL is not a public HTTPS release URL.", "release_invalid");
    }

    private async Task<byte[]> GetAsync(string url, int limit, string label, CancellationToken ct)
    {
        if (url == Endpoint && _rateLimitedUntil is { } until && _time.GetUtcNow() < until)
            throw Failure($"{label}: rate limit backoff active.", "rate_limited");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("Assembly-backend-installer");
            if (url == Endpoint && _listingEtag is { Length: > 0 } etag && _checked is not null)
                request.Headers.IfNoneMatch.TryParseAdd(etag);
            using var response = await SendAsyncWithTimeout(request, _chunkTimeout, ct);
            if (url == Endpoint && response.StatusCode == HttpStatusCode.NotModified && _checked is { } cached)
                return cached;
            if ((int)response.StatusCode is 403 or 429)
            {
                if (url == Endpoint) RecordRateLimit(response);
                throw Failure($"{label}: HTTP {(int)response.StatusCode}.", "rate_limited");
            }
            if (!response.IsSuccessStatusCode) throw Failure($"{label}: HTTP {(int)response.StatusCode}.", "release_unavailable");
            await using var body = await ReadStreamWithTimeoutAsync(response, _chunkTimeout, ct);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            int count;
            while ((count = await ReadChunkWithTimeoutAsync(body, buffer, _chunkTimeout, ct)) > 0)
            {
                if (output.Length + count > limit) throw Failure($"{label}: the response is too large.", "release_invalid");
                output.Write(buffer, 0, count);
            }
            var result = output.ToArray();
            if (url == Endpoint)
            {
                _checked = result;
                if (response.Headers.ETag?.Tag is { Length: > 0 } newEtag)
                    _listingEtag = newEtag;
            }
            return result;
        }
        catch (HttpRequestException error) { throw Failure($"{label}: {error.Message}", "release_unavailable"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw Failure($"{label}: timed out.", "release_unavailable"); }
    }

    private async Task<HttpResponseMessage> SendAsyncWithTimeout(HttpRequestMessage request, TimeSpan timeout, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
    }

    private async Task<Stream> ReadStreamWithTimeoutAsync(HttpResponseMessage response, TimeSpan timeout, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        return await response.Content.ReadAsStreamAsync(linked.Token);
    }

    private async Task<int> ReadChunkWithTimeoutAsync(Stream body, Memory<byte> buffer, TimeSpan timeout, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        return await body.ReadAsync(buffer, linked.Token);
    }

    private void RecordRateLimit(HttpResponseMessage response)
    {
        var now = _time.GetUtcNow();
        DateTimeOffset until = now.AddMinutes(10);
        if (response.Headers.TryGetValues("X-RateLimit-Reset", out var values) &&
            long.TryParse(values.FirstOrDefault(), out var epoch) && epoch > 0)
        {
            var reset = DateTimeOffset.FromUnixTimeSeconds(epoch);
            if (reset > now && reset < now.AddHours(2)) until = reset;
        }
        else if (response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero && delta < TimeSpan.FromHours(2))
        {
            until = now.Add(delta);
        }
        _rateLimitedUntil = until;
    }

    private static CallFailed Failure(string message, string reason) => new(message, reason);

    [GeneratedRegex(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$")]
    private static partial Regex StableVersion();

    [GeneratedRegex(@"^assembly-providers-[0-9]+-[0-9]+$")]
    private static partial Regex AdapterTag();
}
