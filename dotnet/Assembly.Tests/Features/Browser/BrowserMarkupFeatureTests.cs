using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Engine;
using Assembly.Application.Common.Images;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Domain.Sessions;
using Assembly.Engine.Mcp;
using Assembly.Engine.Sessions;
using Assembly.Infrastructure.Browser;
using Assembly.Infrastructure.Chat;
using Assembly.Infrastructure.Chat.Attachments;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Engine.Needs;
using Assembly.Infrastructure.Engine.Sessions;
using Assembly.Infrastructure.Http;
using Assembly.Infrastructure.Machines;
using Assembly.Infrastructure.Persistence;
using Assembly.Tests.Features.Chat.Sessions;
using Assembly.Tests.Infrastructure.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Assembly.Tests.Features.Browser;

/// <summary>
/// Kind 1 &amp; Kind 3 socket tests for <see cref="BrowserMarkupFeature"/>:
/// bounded capture/attachment validation + staging cleanup on error/close, and full
/// <c>browser/markupBegin</c> -&gt; <c>markupChunk</c> -&gt; <c>markupCommit</c> -&gt; <c>browser/sendMarkup</c>
/// round-trip handing annotated captures into the owning session's engine prompt stream.
/// </summary>
public sealed class BrowserMarkupFeatureTests : IAsyncLifetime
{
    private const string Token = "browser-markup-test-token";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private static readonly byte[] ValidPng = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 1, 2, 3];

    private readonly TempDatabase _db = new();
    private readonly string _work = Directory.CreateTempSubdirectory("assembly-browser-markup-").FullName;
    private readonly FakeLauncher _launcher = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.FromUnixTimeMilliseconds(2_000_000));
    private readonly global::Assembly.Infrastructure.Topics.Topics _topics = new();

    private AppDatabase _database = null!;
    private LiveHub _hub = null!;
    private SessionStore _sessionStore = null!;
    private SessionRegistry _sessions = null!;
    private AttachmentStore _attachments = null!;
    private EngineRuntime _engine = null!;
    private NeedAnswers _answers = null!;
    private BackgroundWork _workQueue = null!;
    private WebApplication _app = null!;
    private Uri _base = null!;
    private string Staging => Path.Combine(_work, "staging", "browser-markup");

    public async Task InitializeAsync()
    {
        _database = AppDatabase.Open(_db.Path, _time, _topics);
        var store = RowStore.Open(_database);
        var summaries = SessionSummaries.Load(store);
        _sessionStore = SessionStore.Open(_database, _time, "checkouts", summaries);
        _hub = new LiveHub(store, topics: _topics, summaries: summaries, summaryChanged: _sessionStore.PublishSummary);
        var limits = new SessionLimits(() => 5, () => 10);
        _workQueue = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        _attachments = new AttachmentStore(Path.Combine(_work, "attachments"));
        // Keep queued prompts in 'queued' state for OwnerPrompts inspection instead of starting an un-driven
        // background AdapterEffects loop against FakeLauncher (which races OwnerPrompts by failing the send).
        _engine = EngineRuntime.Start(_database, _topics, TimeProvider.System, limits,
            cutover: new SessionCutover(_database, _sessionStore, _launcher, "checkouts", TimeProvider.System, owningHome: _work));
        _sessions = new SessionRegistry(_hub, _sessionStore, _launcher, TimeProvider.System, TextWriter.Null, _workQueue,
            feed: new EngineFeed(_engine, TextWriter.Null, TimeProvider.System),
            images: _attachments);
        _answers = new NeedAnswers(new McpGate(_engine, limits, TimeProvider.System), _engine, _sessions, TimeProvider.System);
        var machines = new MachineSet(new LocalMachine(_hub, _sessionStore, _sessions, _attachments));
        var door = new EngineDoor(_engine, _sessionStore, machines, _attachments, TimeProvider.System, _answers, _hub);
        _app = ApiServer.Build(new ApiServices(_hub, _sessionStore, machines, _attachments, Token,
            Writer: _database.Writer, Topics: _topics,
            Features: [new BrowserMarkupFeature(_sessionStore, machines, door, Staging)]), port: 0, out _);
        await _app.StartAsync();
        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        _base = new Uri(address);
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        await _answers.DisposeAsync();
        await _engine.DisposeAsync();
        await _sessions.DisposeAsync();
        await _workQueue.DisposeAsync();
        _hub.Dispose();
        _database.Dispose();
        _db.Dispose();
        if (Directory.Exists(_work)) Directory.Delete(_work, recursive: true);
    }

    [Fact]
    public async Task Save_and_send_markup_round_trips_over_bulk_and_engine_sockets()
    {
        var session = _sessionStore.Create("claude", _work);
        using var bulk = await OpenSocketAsync("/socket/bulk");
        using var control = await OpenSocketAsync("/socket");

        await CallAsync(bulk, 1, "browser", "markupBegin", $$"""
            {"session":"{{session.SessionId}}","mimeType":"image/png","size":{{ValidPng.Length}},"name":"annotated-page.png"}
            """);
        var begun = Result(await ReadAsync(bulk));
        var uploadId = begun.GetProperty("uploadId").GetString()!;
        Assert.Equal(BrowserMarkupFeature.ChunkBytes, begun.GetProperty("chunkBytes").GetInt32());
        Assert.Single(Directory.GetFiles(Staging));

        var split = 4;
        await CallAsync(bulk, 2, "browser", "markupChunk", $$"""
            {"uploadId":"{{uploadId}}","offset":0,"data":"{{Convert.ToBase64String(ValidPng[..split])}}"}
            """);
        Assert.Equal(split, Result(await ReadAsync(bulk)).GetProperty("bytes").GetInt64());

        await CallAsync(bulk, 3, "browser", "markupChunk", $$"""
            {"uploadId":"{{uploadId}}","offset":{{split}},"data":"{{Convert.ToBase64String(ValidPng[split..])}}"}
            """);
        Assert.Equal(ValidPng.Length, Result(await ReadAsync(bulk)).GetProperty("bytes").GetInt64());

        await CallAsync(bulk, 4, "browser", "markupCommit", $$"""{"uploadId":"{{uploadId}}"}""");
        var saved = Result(await ReadAsync(bulk));
        var savedPath = saved.GetProperty("path").GetString()!;
        Assert.Equal("annotated-page.png", saved.GetProperty("name").GetString());
        Assert.Equal("image/png", saved.GetProperty("mimeType").GetString());
        Assert.True(_attachments.Owns(session.SessionId, savedPath));
        Assert.Equal(ValidPng, await File.ReadAllBytesAsync(savedPath));
        Assert.Empty(Directory.GetFiles(Staging));

        await CallAsync(control, 5, "browser", "sendMarkup", JsonSerializer.Serialize(new
        {
            session = session.SessionId,
            text = "Tighten the spacing on [1] button.primary.",
            attachmentPath = savedPath,
            attachmentName = "annotated-page.png",
            clientId = "markup-test-1"
        }));
        var accepted = Result(await ReadAsync(control));
        Assert.Equal(session.SessionId, accepted.GetProperty("sessionId").GetString());
        Assert.Equal("markup-test-1", accepted.GetProperty("clientId").GetString());
        Assert.Equal("queued", accepted.GetProperty("state").GetString());

        var stored = _engine.Reader.OwnerPrompts(new OwnerPromptReadArgs(session.SessionId), _ => 0, CancellationToken.None);
        var prompt = Assert.Single(stored.Items);
        var textChunk = _engine.Reader.OwnerPromptContent(
            new OwnerPromptChunkArgs(session.SessionId, prompt.ClientId, prompt.ContentSha256, "text", 0),
            CancellationToken.None);
        var attachmentsChunk = _engine.Reader.OwnerPromptContent(
            new OwnerPromptChunkArgs(session.SessionId, prompt.ClientId, prompt.ContentSha256, "attachments", 0),
            CancellationToken.None);
        Assert.Equal($"Tighten the spacing on [1] button.primary.\n\nAttached image: {savedPath} (annotated-page.png)",
            Encoding.UTF8.GetString(textChunk.Data));
        Assert.Equal(1, prompt.AttachmentCount);
        Assert.Equal([savedPath], JsonSerializer.Deserialize<string[]>(attachmentsChunk.Data)!);
    }

    [Fact]
    public async Task Oversize_spoofed_and_out_of_order_markup_uploads_fail_and_clean_staging()
    {
        var session = _sessionStore.Create("claude", _work);
        using var bulk = await OpenSocketAsync("/socket/bulk");

        // Exceeds 20 MiB ceiling.
        await CallAsync(bulk, 1, "browser", "markupBegin", $$"""
            {"session":"{{session.SessionId}}","mimeType":"image/png","size":{{AttachmentStore.MaxBytes + 1}}}
            """);
        Assert.Equal("failed", ErrorCode(await ReadAsync(bulk)));

        // Non-PNG bytes claiming image/png fail magic-byte validation on commit and drop staging file.
        var fakeBytes = Encoding.UTF8.GetBytes("not-a-png-header");
        await CallAsync(bulk, 2, "browser", "markupBegin", $$"""
            {"session":"{{session.SessionId}}","mimeType":"image/png","size":{{fakeBytes.Length}}}
            """);
        var spoofedId = Result(await ReadAsync(bulk)).GetProperty("uploadId").GetString()!;
        await CallAsync(bulk, 3, "browser", "markupChunk", $$"""
            {"uploadId":"{{spoofedId}}","offset":0,"data":"{{Convert.ToBase64String(fakeBytes)}}"}
            """);
        Assert.Equal(fakeBytes.Length, Result(await ReadAsync(bulk)).GetProperty("bytes").GetInt64());
        await CallAsync(bulk, 4, "browser", "markupCommit", $$"""{"uploadId":"{{spoofedId}}"}""");
        Assert.Equal("failed", ErrorCode(await ReadAsync(bulk)));
        Assert.Empty(Directory.GetFiles(Staging));

        // Out-of-order chunk fails and drops upload + staging file.
        await CallAsync(bulk, 5, "browser", "markupBegin", $$"""
            {"session":"{{session.SessionId}}","mimeType":"image/png","size":12}
            """);
        var badOffsetId = Result(await ReadAsync(bulk)).GetProperty("uploadId").GetString()!;
        await CallAsync(bulk, 6, "browser", "markupChunk", $$"""
            {"uploadId":"{{badOffsetId}}","offset":4,"data":"{{Convert.ToBase64String(new byte[4])}}"}
            """);
        Assert.Equal("failed", ErrorCode(await ReadAsync(bulk)));
        Assert.Empty(Directory.GetFiles(Staging));
    }

    [Fact]
    public async Task Send_markup_rejects_oversize_empty_or_unowned_attachment_paths()
    {
        var session = _sessionStore.Create("claude", _work);
        var otherSession = _sessionStore.Create("claude", _work);
        var otherAttachment = await _attachments.SaveAsync(otherSession.SessionId,
            ImageType.ForContentType("image/png")!, ValidPng, CancellationToken.None);
        using var control = await OpenSocketAsync("/socket");

        // Empty text and no attachment.
        await CallAsync(control, 1, "browser", "sendMarkup", JsonSerializer.Serialize(new
        {
            session = session.SessionId,
            text = "   "
        }));
        Assert.Equal("failed", ErrorCode(await ReadAsync(control)));

        // Prompt exceeding 64 KiB cap.
        await CallAsync(control, 2, "browser", "sendMarkup", JsonSerializer.Serialize(new
        {
            session = session.SessionId,
            text = new string('x', BrowserMarkupFeature.MaxPromptBytes + 1)
        }));
        Assert.Equal("failed", ErrorCode(await ReadAsync(control)));

        // Attachment saved for a different session must be rejected by EngineDoor ownership check.
        await CallAsync(control, 3, "browser", "sendMarkup", JsonSerializer.Serialize(new
        {
            session = session.SessionId,
            text = "Wrong session image",
            attachmentPath = otherAttachment,
            attachmentName = "stolen.png"
        }));
        Assert.Equal("failed", ErrorCode(await ReadAsync(control)));
    }

    [Fact]
    public async Task Save_and_send_markup_accepts_attachment_paths_containing_spaces()
    {
        var spacedRoot = Path.Combine(_work, "Application Support", "Assembly", "attachments");
        var spacedStaging = Path.Combine(_work, "Application Support", "Assembly", "staging");
        var spacedAttachments = new AttachmentStore(spacedRoot);
        var spacedMachines = new MachineSet(new LocalMachine(_hub, _sessionStore, _sessions, spacedAttachments));
        var spacedDoor = new EngineDoor(_engine, _sessionStore, spacedMachines, spacedAttachments, TimeProvider.System, _answers, _hub);
        await using var app = ApiServer.Build(new ApiServices(_hub, _sessionStore, spacedMachines, spacedAttachments, Token,
            Writer: _database.Writer, Topics: _topics,
            Features: [new BrowserMarkupFeature(_sessionStore, spacedMachines, spacedDoor, spacedStaging)]), port: 0, out _);
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var spacedBase = new Uri(address);
            var session = _sessionStore.Create("claude", _work);
            using var bulk = await OpenSocketAsync(spacedBase, "/socket/bulk");
            using var control = await OpenSocketAsync(spacedBase, "/socket");

            await CallAsync(bulk, 1, "browser", "markupBegin", $$"""
                {"session":"{{session.SessionId}}","mimeType":"image/png","size":{{ValidPng.Length}},"name":"macos-markup.png"}
                """);
            var uploadId = Result(await ReadAsync(bulk)).GetProperty("uploadId").GetString()!;
            await CallAsync(bulk, 2, "browser", "markupChunk", $$"""
                {"uploadId":"{{uploadId}}","offset":0,"data":"{{Convert.ToBase64String(ValidPng)}}"}
                """);
            Assert.Equal(ValidPng.Length, Result(await ReadAsync(bulk)).GetProperty("bytes").GetInt64());
            await CallAsync(bulk, 3, "browser", "markupCommit", $$"""{"uploadId":"{{uploadId}}"}""");
            var savedPath = Result(await ReadAsync(bulk)).GetProperty("path").GetString()!;
            Assert.Contains("Application Support", savedPath);

            await CallAsync(control, 4, "browser", "sendMarkup", JsonSerializer.Serialize(new
            {
                session = session.SessionId,
                text = "Check macOS attachment path with spaces.",
                attachmentPath = savedPath,
                attachmentName = "macos-markup.png",
                clientId = "markup-macos-space-1"
            }));
            var accepted = Result(await ReadAsync(control));
            Assert.Equal("queued", accepted.GetProperty("state").GetString());
            Assert.Equal("markup-macos-space-1", accepted.GetProperty("clientId").GetString());
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private Task<ClientWebSocket> OpenSocketAsync(string path) => OpenSocketAsync(_base, path);

    private static async Task<ClientWebSocket> OpenSocketAsync(Uri baseUri, string path)
    {
        var socket = new ClientWebSocket();
        var uri = new UriBuilder(baseUri) { Scheme = "ws", Path = path }.Uri;
        using var deadline = new CancellationTokenSource(Wait);
        await socket.ConnectAsync(uri, deadline.Token);
        await SendAsync(socket, $$"""{"t":"hello","protocol":1,"token":"{{Token}}"}""");
        using var welcome = JsonDocument.Parse(await ReadAsync(socket));
        Assert.Equal("welcome", welcome.RootElement.GetProperty("t").GetString());
        return socket;
    }

    private static Task CallAsync(ClientWebSocket socket, int id, string feature, string method, string argsJson) =>
        SendAsync(socket, $$"""{"t":"call","id":{{id}},"feature":"{{feature}}","method":"{{method}}","args":{{argsJson}}}""");

    private static async Task SendAsync(ClientWebSocket socket, string frame)
    {
        using var deadline = new CancellationTokenSource(Wait);
        await socket.SendAsync(Encoding.UTF8.GetBytes(frame), WebSocketMessageType.Text, true, deadline.Token);
    }

    private static async Task<string> ReadAsync(ClientWebSocket socket)
    {
        using var deadline = new CancellationTokenSource(Wait);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        while (true)
        {
            var received = await socket.ReceiveAsync(chunk, deadline.Token);
            buffer.Write(chunk, 0, received.Count);
            if (received.EndOfMessage) return Encoding.UTF8.GetString(buffer.ToArray());
        }
    }

    private static JsonElement Result(string frame)
    {
        using var doc = JsonDocument.Parse(frame);
        Assert.Equal("result", doc.RootElement.GetProperty("t").GetString());
        return doc.RootElement.GetProperty("result").Clone();
    }

    private static string ErrorCode(string frame)
    {
        using var doc = JsonDocument.Parse(frame);
        Assert.Equal("error", doc.RootElement.GetProperty("t").GetString());
        return doc.RootElement.GetProperty("code").GetString()!;
    }
}
