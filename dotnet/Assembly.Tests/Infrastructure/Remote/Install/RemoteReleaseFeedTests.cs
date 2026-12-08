using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Remote.Install;
using Assembly.Infrastructure.Socket;
using Microsoft.Extensions.Time.Testing;

namespace Assembly.Tests.Infrastructure.Remote;

public sealed class RemoteReleaseFeedTests
{
    private const string Version = "1.2.3";
    private const string Archive = "assembly-remote-backend-1.2.3-x86_64-unknown-linux-gnu.tar.gz";
    private const string Base = "https://github.com/jcoble/Assembly/releases/download/assembly-v1.2.3/";

    internal sealed class Handler(Dictionary<string, byte[]> responses) : HttpMessageHandler
    {
        internal readonly List<string> Asked = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            lock (Asked) Asked.Add(url);
            return Task.FromResult(responses.TryGetValue(url, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    internal static byte[] Record(int protocol = SocketConnection.Protocol, long bytes = 1000, string version = Version) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            version,
            protocolVersion = protocol,
            target = RemoteReleaseFeed.Target,
            archiveFile = Archive,
            bytes,
            sha256 = new string('a', 64)
        }));

    internal const string AdapterBase = "https://github.com/jcoble/Assembly/releases/download/assembly-providers-7-1/";
    internal const string AdapterManifest = "assembly-adapters-linux-x64.json";

    private static object AdapterAsset(string tag, string name, long size) =>
        new { name, size, browser_download_url = $"https://github.com/jcoble/Assembly/releases/download/{tag}/{name}" };

    internal static byte[] Listing(long archiveBytes, int recordBytes, int signatureBytes, string assetHost = "github.com", int adapterManifestBytes = 100, int adapterSignatureBytes = 100) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new object[]
        {
            // Newer, but unsigned: it never qualifies.
            new { tag_name = "assembly-providers-8-1", draft = false, prerelease = false, published_at = "2026-11-02T00:00:00Z", assets = new object[]
            { AdapterAsset("assembly-providers-8-1", "assembly-adapters-linux-x64.tar.gz", 1000), AdapterAsset("assembly-providers-8-1", AdapterManifest, 100) } },
            new { tag_name = "assembly-providers-7-1", draft = false, prerelease = false, published_at = "2026-11-01T00:00:00Z", assets = new object[]
            {
                AdapterAsset("assembly-providers-7-1", "assembly-adapters-linux-x64.tar.gz", 1000),
                AdapterAsset("assembly-providers-7-1", AdapterManifest, adapterManifestBytes),
                AdapterAsset("assembly-providers-7-1", AdapterManifest + ".sig", adapterSignatureBytes),
            } },
            new { tag_name = "assembly-v9.9.9", draft = true, prerelease = false, assets = Array.Empty<object>() },
            new { tag_name = "assembly-v9.9.8", draft = false, prerelease = true, assets = Array.Empty<object>() },
            new { tag_name = "assembly-v1.2.3", draft = false, prerelease = false, assets = new object[]
            {
                new { name = Archive, size = archiveBytes, browser_download_url = $"https://{assetHost}/jcoble/Assembly/releases/download/assembly-v1.2.3/{Archive}" },
                new { name = Archive + ".download.json", size = recordBytes, browser_download_url = Base + Archive + ".download.json" },
                new { name = Archive + ".download.json.sig", size = signatureBytes, browser_download_url = Base + Archive + ".download.json.sig" },
            } },
        }));

    private static readonly byte[] Manifest = "{\"schemaVersion\":1}"u8.ToArray();

    private static (RemoteReleaseFeed Feed, Handler Handler) Feed(byte[] record, byte[]? signature = null, string assetHost = "github.com", long archiveBytes = 1000, byte[]? adapterSignature = null)
    {
        var signer = new ReleaseSigner();
        var signed = signature ?? signer.Sign(record);
        var adapterSigned = adapterSignature ?? signer.Sign(Manifest);
        var handler = new Handler(new()
        {
            ["https://api.github.com/repos/jcoble/Assembly/releases?per_page=100"] = Listing(archiveBytes, record.Length, signed.Length, assetHost, Manifest.Length, adapterSigned.Length),
            [Base + Archive + ".download.json"] = record,
            [Base + Archive + ".download.json.sig"] = signed,
            [AdapterBase + AdapterManifest] = Manifest,
            [AdapterBase + AdapterManifest + ".sig"] = adapterSigned,
        });
        return (new RemoteReleaseFeed(new HttpClient(handler), signer.PublicKey), handler);
    }

    [Fact]
    public async Task Picks_the_newest_published_backend_and_reads_only_its_small_signed_files()
    {
        var (feed, handler) = Feed(Record());
        var release = await feed.LatestAsync(default);
        Assert.Equal(Base + Archive, release.ArchiveUrl);
        Assert.Equal(Version, release.Record.Version);
        Assert.DoesNotContain(Base + Archive, handler.Asked);
    }

    [Fact]
    public async Task An_install_keeps_its_own_release_when_another_prepares_with_a_newer_one()
    {
        var signer = new ReleaseSigner();
        var record = Record();
        var (second, signature) = ("{\"schemaVersion\":2}"u8.ToArray(), signer.Sign(Manifest));
        var files = new Dictionary<string, byte[]>
        {
            ["https://api.github.com/repos/jcoble/Assembly/releases?per_page=100"] = Listing(1000, record.Length, signer.Sign(record).Length, "github.com", Manifest.Length, signature.Length),
            [Base + Archive + ".download.json"] = record,
            [Base + Archive + ".download.json.sig"] = signer.Sign(record),
            [AdapterBase + AdapterManifest] = Manifest,
            [AdapterBase + AdapterManifest + ".sig"] = signature,
        };
        var feed = new RemoteReleaseFeed(new HttpClient(new Handler(files)), signer.PublicKey);
        var packages = new ReleasePackages(feed, new RemoteReleaseShell(), null);
        var first = await packages.PrepareAsync(default);
        var before = await first.InstallAdaptersAsync("box", "'stage'", false, _ => { }, default);

        files[AdapterBase + AdapterManifest] = second;
        files[AdapterBase + AdapterManifest + ".sig"] = signer.Sign(second);
        var other = await packages.PrepareAsync(default);

        var theirs = await other.InstallAdaptersAsync("box", "'stage'", false, _ => { }, default);
        Assert.NotEqual(before.ManifestSha256, theirs.ManifestSha256);
        Assert.Equal(before, await first.InstallAdaptersAsync("box", "'stage'", false, _ => { }, default));
    }

    [Fact]
    public async Task Names_the_newest_signed_adapters_and_the_hash_of_their_manifest()
    {
        var (feed, handler) = Feed(Record());
        var release = await feed.LatestAsync(default);
        Assert.Equal("assembly-providers-7-1", release.Adapters.Tag);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Manifest)), release.Adapters.ManifestSha256);
        Assert.DoesNotContain(handler.Asked, url => url.EndsWith(".tar.gz", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_adapter_manifest_signed_by_another_key_never_becomes_a_release()
    {
        var (feed, _) = Feed(Record(), adapterSignature: new ReleaseSigner().Sign(Manifest));
        Assert.Equal("release_untrusted", (await Assert.ThrowsAsync<CallFailed>(() => feed.LatestAsync(default))).Reason);
    }

    [Fact]
    public async Task A_tampered_record_never_becomes_a_release()
    {
        var original = Record();
        var signature = new ReleaseSigner().Sign(original);
        var (feed, _) = Feed(Record(bytes: 2000), signature);
        Assert.Equal("release_untrusted", (await Assert.ThrowsAsync<CallFailed>(() => feed.LatestAsync(default))).Reason);
    }

    [Theory]
    [InlineData(-1, "protocol_older", "A matching backend release has not been published yet")]
    [InlineData(1, "protocol_newer", "Update Assembly")]
    public async Task Names_both_protocols_when_the_release_does_not_match(int offset, string reason, string message)
    {
        var (feed, _) = Feed(Record(protocol: SocketConnection.Protocol + offset));
        var failed = await Assert.ThrowsAsync<CallFailed>(() => feed.LatestAsync(default));
        Assert.Equal(reason, failed.Reason);
        Assert.Contains(message, failed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refuses_an_archive_outside_this_repository()
    {
        var (feed, _) = Feed(Record(), assetHost: "example.com");
        Assert.Equal("release_invalid", (await Assert.ThrowsAsync<CallFailed>(() => feed.LatestAsync(default))).Reason);
    }

    [Fact]
    public async Task Refuses_a_record_that_disagrees_with_the_published_archive()
    {
        var (feed, _) = Feed(Record(bytes: 1000), archiveBytes: 999);
        Assert.Equal("release_invalid", (await Assert.ThrowsAsync<CallFailed>(() => feed.LatestAsync(default))).Reason);
        var (other, _) = Feed(Record(version: "1.2.4"));
        Assert.Equal("release_invalid", (await Assert.ThrowsAsync<CallFailed>(() => other.LatestAsync(default))).Reason);
    }

    [Fact]
    public async Task Says_when_nothing_is_published()
    {
        var feed = new RemoteReleaseFeed(new HttpClient(new Handler(new()
        { ["https://api.github.com/repos/jcoble/Assembly/releases?per_page=100"] = "[]"u8.ToArray() })));
        Assert.Equal("release_missing", (await Assert.ThrowsAsync<CallFailed>(() => feed.LatestAsync(default))).Reason);
    }

    [Fact]
    public async Task AdaptersForAsync_discovers_signed_release_from_releases_atom_without_calling_github_api_and_caches()
    {
        var signer = new ReleaseSigner();
        var manifest = """{"schemaVersion":1,"target":"darwin-arm64","archive":{"file":"assembly-adapters-darwin-arm64.tar.gz","sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}}"""u8.ToArray();
        var signature = signer.Sign(manifest);
        var atom = """
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry>
                <id>tag:github.com,2008:Repository/1/assembly-providers-99-1</id>
                <link rel="alternate" type="text/html" href="https://github.com/jcoble/Assembly/releases/tag/assembly-providers-99-1"/>
              </entry>
              <entry>
                <id>tag:github.com,2008:Repository/1/assembly-providers-98-1</id>
                <link rel="alternate" type="text/html" href="https://github.com/jcoble/Assembly/releases/tag/assembly-providers-98-1"/>
              </entry>
            </feed>
            """u8.ToArray();
        // assembly-providers-99-1 has no .sig (mid-publish/unsigned), so feed skips cleanly to signed 98-1.
        var handler = new Handler(new()
        {
            ["https://github.com/jcoble/Assembly/releases.atom"] = atom,
            ["https://github.com/jcoble/Assembly/releases/download/assembly-providers-99-1/assembly-adapters-darwin-arm64.json"] = manifest,
            ["https://github.com/jcoble/Assembly/releases/download/assembly-providers-98-1/assembly-adapters-darwin-arm64.json"] = manifest,
            ["https://github.com/jcoble/Assembly/releases/download/assembly-providers-98-1/assembly-adapters-darwin-arm64.json.sig"] = signature,
        });
        var feed = new RemoteReleaseFeed(new HttpClient(handler), signer.PublicKey);

        var first = await feed.AdaptersForAsync("darwin-arm64", default);
        var asksAfterFirst = handler.Asked.Count;
        var second = await feed.AdaptersForAsync("darwin-arm64", default);

        Assert.Equal("assembly-providers-98-1", first.Tag);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(manifest)), first.ManifestSha256);
        Assert.Equal(first, second);
        Assert.Equal(asksAfterFirst, handler.Asked.Count);
        Assert.DoesNotContain(handler.Asked, url => url.Contains("api.github.com", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Listing_sends_IfNoneMatch_and_reuses_cached_body_on_304()
    {
        var signer = new ReleaseSigner();
        var record = Record();
        var signed = signer.Sign(record);
        var adapterSigned = signer.Sign(Manifest);
        var listing = Listing(1000, record.Length, signed.Length, "github.com", Manifest.Length, adapterSigned.Length);
        var listingCalls = 0;
        string? secondIfNoneMatch = null;
        var etagHandler = new EtagHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == "https://api.github.com/repos/jcoble/Assembly/releases?per_page=100")
            {
                listingCalls++;
                if (listingCalls == 1)
                {
                    var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(listing) };
                    ok.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1\"");
                    return ok;
                }
                secondIfNoneMatch = req.Headers.IfNoneMatch.FirstOrDefault()?.Tag;
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            }
            if (url == Base + Archive + ".download.json") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(record) };
            if (url == Base + Archive + ".download.json.sig") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(signed) };
            if (url == AdapterBase + AdapterManifest) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Manifest) };
            if (url == AdapterBase + AdapterManifest + ".sig") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(adapterSigned) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var feed = new RemoteReleaseFeed(new HttpClient(etagHandler), signer.PublicKey);

        var first = await feed.LatestAsync(default);
        var second = await feed.LatestAsync(default);

        Assert.Equal(first.Record.Version, second.Record.Version);
        Assert.Equal("\"v1\"", secondIfNoneMatch);
        Assert.Equal(2, listingCalls);
    }

    private sealed class EtagHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class ChunkedSlowStream(byte[][] chunks, FakeTimeProvider clock, TimeSpan stepPerChunk, TimeSpan? stallAdvance = null) : Stream
    {
        private int _index;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_index > 0 && stallAdvance is { } stall)
            {
                clock.Advance(stall);
                cancellationToken.ThrowIfCancellationRequested();
                return ValueTask.FromResult(0);
            }
            if (_index >= chunks.Length) return ValueTask.FromResult(0);
            clock.Advance(stepPerChunk);
            cancellationToken.ThrowIfCancellationRequested();
            var chunk = chunks[_index++];
            chunk.CopyTo(buffer);
            return ValueTask.FromResult(chunk.Length);
        }
    }

    [Fact]
    public async Task DownloadAppAsync_succeeds_when_total_duration_exceeds_chunk_timeout_while_each_chunk_is_timely()
    {
        var payload = "hello-chunked-archive-bytes-for-release-verification"u8.ToArray();
        var chunks = payload.Chunk(12).ToArray();
        var signer = new ReleaseSigner();
        var sig = Encoding.UTF8.GetString(signer.Sign(payload));
        var appUrl = Base + "Assembly_1.2.3_aarch64.app.tar.gz";
        var clock = new FakeTimeProvider();
        var handler = new EtagHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new ChunkedSlowStream(chunks, clock, TimeSpan.FromSeconds(20)))
        });
        var feed = new RemoteReleaseFeed(new HttpClient(handler), signer.PublicKey, clock, chunkTimeout: TimeSpan.FromSeconds(30));
        var dir = Directory.CreateTempSubdirectory("feed-chunk-ok-");
        try
        {
            var dest = Path.Combine(dir.FullName, "app.tar.gz");
            // 5 chunks * 20s = 100s virtual total > 30s chunkTimeout, yet each chunk arrives in 20s < 30s.
            await feed.DownloadAppAsync(new("1.2.3", appUrl, payload.Length, sig), dest, default);
            Assert.Equal(payload, File.ReadAllBytes(dest));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task DownloadAppAsync_throws_release_unavailable_when_chunk_stalls_past_chunk_timeout()
    {
        var payload = "stalled-archive-bytes"u8.ToArray();
        var signer = new ReleaseSigner();
        var sig = Encoding.UTF8.GetString(signer.Sign(payload));
        var appUrl = Base + "Assembly_1.2.3_aarch64.app.tar.gz";
        var clock = new FakeTimeProvider();
        var handler = new EtagHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new ChunkedSlowStream([payload[..6], payload[6..]], clock, TimeSpan.FromSeconds(5), stallAdvance: TimeSpan.FromSeconds(31)))
        });
        var feed = new RemoteReleaseFeed(new HttpClient(handler), signer.PublicKey, clock, chunkTimeout: TimeSpan.FromSeconds(30));
        var dir = Directory.CreateTempSubdirectory("feed-chunk-stall-");
        try
        {
            var dest = Path.Combine(dir.FullName, "app.tar.gz");
            var failed = await Assert.ThrowsAsync<CallFailed>(() =>
                feed.DownloadAppAsync(new("1.2.3", appUrl, payload.Length, sig), dest, default));
            Assert.Equal("release_unavailable", failed.Reason);
            Assert.Contains("timed out", failed.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task PublishedAsync_finds_latest_desktop_feed_even_when_a_newer_remote_only_release_has_no_latest_json()
    {
        var olderBase = "https://github.com/jcoble/Assembly/releases/download/assembly-v1.2.3/";
        var newerBase = "https://github.com/jcoble/Assembly/releases/download/assembly-v1.2.4/";
        var latestJson = Encoding.UTF8.GetBytes("{\"version\":\"1.2.3\"}");
        var listing = JsonSerializer.SerializeToUtf8Bytes(new object[]
        {
            new
            {
                tag_name = "assembly-v1.2.4",
                draft = false,
                prerelease = false,
                assets = new object[]
                {
                    new { name = $"assembly-remote-backend-1.2.4-{RemoteReleaseFeed.Target}.tar.gz", size = 1000L, browser_download_url = newerBase + $"assembly-remote-backend-1.2.4-{RemoteReleaseFeed.Target}.tar.gz" },
                }
            },
            new
            {
                tag_name = "assembly-v1.2.3",
                draft = false,
                prerelease = false,
                assets = new object[]
                {
                    new { name = "latest.json", size = (long)latestJson.Length, browser_download_url = olderBase + "latest.json" },
                }
            }
        });
        var feed = new RemoteReleaseFeed(new HttpClient(new Handler(new()
        {
            ["https://api.github.com/repos/jcoble/Assembly/releases?per_page=100"] = listing,
            [olderBase + "latest.json"] = latestJson,
        })));

        var published = await feed.PublishedAsync(default);
        Assert.Equal("1.2.3", published.App);
    }
}
