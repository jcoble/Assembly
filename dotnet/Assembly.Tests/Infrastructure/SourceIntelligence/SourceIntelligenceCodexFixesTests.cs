using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Infrastructure.Remote;
using Assembly.Infrastructure.Socket;
using Assembly.Infrastructure.SourceIntelligence;
using Assembly.Tests.Features.Chat.Sessions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Infrastructure.SourceIntelligence;

/// <summary>
/// Kind 1 &amp; Kind 2 regression tests for PR #213 Codex P2 findings:
/// 1) Per-document LSP languageId on shared TypeScript/JS servers (.js, .ts, .tsx, .jsx).
/// 2) sourceIntelligence/closeDocument sending textDocument/didClose and discarding unsaved drafts.
/// 3) Remote sourceIntelligence-lspStatus and sourceIntelligence-diagnostics topic bridging and clean unsub.
/// </summary>
public sealed class SourceIntelligenceCodexFixesTests
{
    private const string RecordingLspScript = """
        const fs = require('fs');
        const path = require('path');
        const logFile = process.env.FAKE_LSP_EVENT_LOG || '';
        const docs = new Map();
        let buffer = Buffer.alloc(0);

        function send(obj) {
          const body = Buffer.from(JSON.stringify(obj), 'utf8');
          process.stdout.write(`Content-Length: ${body.length}\r\n\r\n`);
          process.stdout.write(body);
        }

        function log(line) {
          if (logFile) fs.appendFileSync(logFile, `${line}\n`);
        }

        function handle(msg) {
          if (msg.method === 'initialize') {
            send({ jsonrpc: '2.0', id: msg.id, result: { capabilities: { textDocumentSync: 1 } } });
            return;
          }
          if (msg.method === 'initialized') return;
          if (msg.method === 'textDocument/didOpen') {
            const td = msg.params.textDocument;
            docs.set(td.uri, td.text || '');
            log(`open|${path.basename(td.uri)}|${td.languageId}|${(td.text || '').trim()}`);
            return;
          }
          if (msg.method === 'textDocument/didChange') {
            const uri = msg.params.textDocument.uri;
            const changes = msg.params.contentChanges || [];
            if (changes.length > 0) docs.set(uri, changes[changes.length - 1].text || '');
            return;
          }
          if (msg.method === 'textDocument/didClose') {
            const uri = msg.params.textDocument.uri;
            docs.delete(uri);
            log(`close|${path.basename(uri)}`);
            return;
          }
          if (msg.method === 'textDocument/hover') {
            const uri = msg.params.textDocument.uri;
            send({ jsonrpc: '2.0', id: msg.id, result: { contents: docs.get(uri) || '' } });
            return;
          }
          if (msg.method === 'textDocument/documentSymbol') {
            const uri = msg.params.textDocument.uri;
            const text = (docs.get(uri) || '').trim();
            send({
              jsonrpc: '2.0',
              id: msg.id,
              result: [{ name: text, kind: 12, range: { start: { line: 0, character: 0 }, end: { line: 0, character: 5 } }, selectionRange: { start: { line: 0, character: 0 }, end: { line: 0, character: 5 } } }]
            });
            return;
          }
          if (msg.method === 'shutdown') {
            send({ jsonrpc: '2.0', id: msg.id, result: null });
            return;
          }
          if (msg.method === 'exit') process.exit(0);
        }

        process.stdin.on('data', (chunk) => {
          buffer = Buffer.concat([buffer, chunk]);
          while (true) {
            const sep = buffer.indexOf('\r\n\r\n');
            if (sep < 0) return;
            const header = buffer.slice(0, sep).toString('ascii');
            const m = /Content-Length:\s*(\d+)/i.exec(header);
            if (!m) return;
            const len = parseInt(m[1], 10);
            if (buffer.length < sep + 4 + len) return;
            const body = buffer.slice(sep + 4, sep + 4 + len).toString('utf8');
            buffer = buffer.slice(sep + 4 + len);
            handle(JSON.parse(body));
          }
        });
        """;

    [Fact]
    public async Task Shared_typescript_server_sends_per_document_lsp_language_id_for_js_ts_tsx_and_jsx()
    {
        var workspace = Directory.CreateTempSubdirectory("assembly-lsp-langid-");
        var scriptDir = Directory.CreateTempSubdirectory("assembly-lsp-langid-script-");
        var scriptPath = Path.Combine(scriptDir.FullName, "record-lsp.cjs");
        var logFile = Path.Combine(scriptDir.FullName, "events.log");
        await File.WriteAllTextAsync(scriptPath, RecordingLspScript);

        var jsPath = Path.Combine(workspace.FullName, "index.js");
        var tsPath = Path.Combine(workspace.FullName, "util.ts");
        var tsxPath = Path.Combine(workspace.FullName, "App.tsx");
        var jsxPath = Path.Combine(workspace.FullName, "Widget.jsx");
        await File.WriteAllTextAsync(jsPath, "export const a = 1;\n");
        await File.WriteAllTextAsync(tsPath, "export const b: number = 2;\n");
        await File.WriteAllTextAsync(tsxPath, "export const App = () => <div />;\n");
        await File.WriteAllTextAsync(jsxPath, "export const Widget = () => <span />;\n");

        Environment.SetEnvironmentVariable("FAKE_LSP_EVENT_LOG", logFile);
        try
        {
            await using var harness = await LocalHarness.StartAsync(scriptPath);
            using var socket = await harness.OpenAsync();

            // Open .js FIRST so the shared typescript server connection starts with javascript,
            // then open .ts, .tsx, and .jsx on the same shared connection.
            var files = new[]
            {
                (Path: jsPath, Name: "index.js", Lang: "javascript"),
                (Path: tsPath, Name: "util.ts", Lang: "typescript"),
                (Path: tsxPath, Name: "App.tsx", Lang: "tsx"),
                (Path: jsxPath, Name: "Widget.jsx", Lang: "jsx")
            };
            var id = 1;
            foreach (var f in files)
            {
                var content = await File.ReadAllTextAsync(f.Path);
                var preview = new { path = f.Path, relativePath = f.Name, fileName = f.Name, language = f.Lang, byteCount = content.Length, content, lineCount = 1 };
                await SendAsync(socket, new { t = "call", id, feature = "sourceIntelligence", method = "hover", args = new { root = workspace.FullName, preview, line = 1, column = 1 } });
                Assert.Equal("result", (await ReadUntilIdAsync(socket, id)).GetProperty("t").GetString());
                id++;
            }

            Assert.Equal(1, harness.Feature.Lsp!.RunningCount);
            var lines = (await File.ReadAllLinesAsync(logFile)).Select(l => l.Split('|')).ToArray();
            Assert.Equal(4, lines.Length);
            Assert.Equal(("index.js", "javascript"), (lines[0][1], lines[0][2]));
            Assert.Equal(("util.ts", "typescript"), (lines[1][1], lines[1][2]));
            Assert.Equal(("App.tsx", "typescriptreact"), (lines[2][1], lines[2][2]));
            Assert.Equal(("Widget.jsx", "javascriptreact"), (lines[3][1], lines[3][2]));

            socket.Abort();
        }
        finally
        {
            Environment.SetEnvironmentVariable("FAKE_LSP_EVENT_LOG", null);
            workspace.Delete(recursive: true);
            scriptDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CloseDocument_sends_didClose_and_reopens_from_disk_instead_of_discarded_draft()
    {
        var workspace = Directory.CreateTempSubdirectory("assembly-lsp-close-");
        var scriptDir = Directory.CreateTempSubdirectory("assembly-lsp-close-script-");
        var scriptPath = Path.Combine(scriptDir.FullName, "record-lsp.cjs");
        var logFile = Path.Combine(scriptDir.FullName, "events.log");
        await File.WriteAllTextAsync(scriptPath, RecordingLspScript);

        var tsPath = Path.Combine(workspace.FullName, "app.ts");
        const string onDisk = "export const version = 'on-disk';";
        const string unsavedDraft = "export const version = 'discarded-draft';";
        await File.WriteAllTextAsync(tsPath, onDisk + "\n");

        Environment.SetEnvironmentVariable("FAKE_LSP_EVENT_LOG", logFile);
        try
        {
            await using var harness = await LocalHarness.StartAsync(scriptPath);
            using var socket = await harness.OpenAsync();

            // Sync an unsaved draft to the LSP via hover.
            var draftPreview = new { path = tsPath, relativePath = "app.ts", fileName = "app.ts", language = "typescript", byteCount = unsavedDraft.Length, content = unsavedDraft, lineCount = 1 };
            await SendAsync(socket, new { t = "call", id = 1, feature = "sourceIntelligence", method = "hover", args = new { root = workspace.FullName, preview = draftPreview, line = 1, column = 1 } });
            var draftHover = await ReadUntilIdAsync(socket, 1);
            Assert.Contains("discarded-draft", draftHover.GetProperty("result").GetProperty("contents")[0].GetString());

            // Discard the tab -> closeDocument must send textDocument/didClose and drop from _documents.
            await SendAsync(socket, new { t = "call", id = 2, feature = "sourceIntelligence", method = "closeDocument", args = new { root = workspace.FullName, path = tsPath, language = "typescript" } });
            var closeReply = await ReadUntilIdAsync(socket, 2);
            Assert.True(closeReply.GetProperty("result").GetProperty("closed").GetBoolean());

            // Second close is a clean idempotent no-op.
            await SendAsync(socket, new { t = "call", id = 3, feature = "sourceIntelligence", method = "closeDocument", args = new { root = workspace.FullName, path = tsPath, language = "typescript" } });
            Assert.False((await ReadUntilIdAsync(socket, 3)).GetProperty("result").GetProperty("closed").GetBoolean());

            // Subsequent disk-backed documentSymbols must re-open from disk (not stale discarded draft!).
            await SendAsync(socket, new { t = "call", id = 4, feature = "sourceIntelligence", method = "documentSymbols", args = new { root = workspace.FullName, language = "typescript", path = tsPath } });
            var symReply = await ReadUntilIdAsync(socket, 4);
            Assert.Equal(onDisk, symReply.GetProperty("result")[0].GetProperty("name").GetString());

            var events = await File.ReadAllLinesAsync(logFile);
            Assert.Contains(events, e => e == "close|app.ts");
            Assert.Contains(events, e => e.StartsWith($"open|app.ts|typescript|{onDisk}", StringComparison.Ordinal));

            socket.Abort();
        }
        finally
        {
            Environment.SetEnvironmentVariable("FAKE_LSP_EVENT_LOG", null);
            workspace.Delete(recursive: true);
            scriptDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Remote_topic_bridge_forwards_status_and_diagnostics_pushes_and_unsubscribes_cleanly()
    {
        const string remoteName = "workbox-remote";
        const string remoteEngineId = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        await using var remoteHost = await RemoteHostHarness.StartAsync(remoteEngineId);
        using var desktopDbFile = new TempDatabase();
        using var desktopDb = TestDatabase.Open(desktopDbFile.Path);
        var desktopTopics = new TopicSet();
        using var hub = new LiveHub(RowStore.Open(desktopDb));
        var sessions = SessionStore.Open(desktopDb, TimeProvider.System, "checkouts");
        var status = new MachineStatus(desktopTopics, [remoteName]);

        await using var remoteMachine = new RemoteMachine(
            remoteName, remoteHost.Address, "remote-tok", hub, sessions, TextWriter.Null, status, topics: desktopTopics);
        await remoteMachine.ProbeAsync(CancellationToken.None);
        var (_, binding) = await remoteMachine.ReadMirrorOwnerAsync(CancellationToken.None);

        var desktopFeature = new SourceIntelligenceFeature(
            desktopDb,
            topics: desktopTopics,
            listLiveMachines: _ => [remoteName],
            openRemoteTopic: (_, topic, ct) => remoteMachine.TopicFramesAsync(topic, binding, ct));

        await using var desktopHost = await DesktopSocketHarness.StartAsync(desktopDb, desktopTopics, desktopFeature);
        using var client = await desktopHost.OpenAsync();

        var remoteUnsubbed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var unsubTopics = new HashSet<string>(StringComparer.Ordinal);
        remoteHost.Topics.Unsubscribed += (topic, key) =>
        {
            if (key is null && topic is (LspRuntime.LspStatusTopic or LspRuntime.DiagnosticsTopic))
            {
                lock (unsubTopics)
                {
                    unsubTopics.Add(topic);
                    if (unsubTopics.Count == 2) remoteUnsubbed.TrySetResult(true);
                }
            }
        };

        // Subscribe on the desktop socket to both sourceIntelligence topics (no manual refresh RPC!).
        await SendAsync(client, new { t = "sub", id = 100, topic = LspRuntime.LspStatusTopic });
        Assert.Equal("state", (await ReadAsync(client)).GetProperty("t").GetString());
        await SendAsync(client, new { t = "sub", id = 101, topic = LspRuntime.DiagnosticsTopic });
        Assert.Equal("state", (await ReadAsync(client)).GetProperty("t").GetString());

        // Wait until the desktop remote bridge has subscribed to both topics on the real remote host.
        await WaitUntilAsync(() =>
            remoteHost.Topics.HasSubscribers(LspRuntime.LspStatusTopic) &&
            remoteHost.Topics.HasSubscribers(LspRuntime.DiagnosticsTopic));

        // Remote host publishes a live status transition and a live diagnostic update on its own topics.
        var remoteStatus = new SourceLspStatusChangeDto("/remote/proj", "csharp", "ready", "Roslyn ready on remote");
        remoteHost.Topics.Publish(LspRuntime.LspStatusTopic, LspRuntime.LspStatusKey(null, "csharp", "/remote/proj"),
            JsonSerializer.Serialize(remoteStatus, SourceIntelligenceJson.Default.SourceLspStatusChangeDto));

        var remoteDiag = new SourceDiagnosticsUpdateDto("/remote/proj",
            [new SourceDiagnosticDto("error", "Remote CS0103 error", 9, 27, "roslyn", "/remote/proj/Demo.cs")]);
        remoteHost.Topics.Publish(LspRuntime.DiagnosticsTopic, LspRuntime.DiagnosticsKey(null, "/remote/proj"),
            JsonSerializer.Serialize(remoteDiag, SourceIntelligenceJson.Default.SourceDiagnosticsUpdateDto));

        // Desktop client must receive BOTH forwarded pushes under machine-scoped keys with machine = workbox-remote.
        JsonElement? gotStatus = null;
        JsonElement? gotDiag = null;
        for (var i = 0; i < 20 && (gotStatus is null || gotDiag is null); i++)
        {
            var frame = await ReadAsync(client);
            if (frame.GetProperty("t").GetString() != "change") continue;
            var sub = frame.GetProperty("sub").GetInt64();
            if (sub == 100) gotStatus = frame;
            else if (sub == 101) gotDiag = frame;
        }
        Assert.NotNull(gotStatus);
        Assert.Equal($"{remoteName}:csharp:/remote/proj", gotStatus.Value.GetProperty("key").GetString());
        Assert.Equal(remoteName, gotStatus.Value.GetProperty("item").GetProperty("machine").GetString());
        Assert.Equal("ready", gotStatus.Value.GetProperty("item").GetProperty("state").GetString());

        Assert.NotNull(gotDiag);
        Assert.Equal($"{remoteName}:/remote/proj", gotDiag.Value.GetProperty("key").GetString());
        Assert.Equal(remoteName, gotDiag.Value.GetProperty("item").GetProperty("machine").GetString());
        Assert.Equal("Remote CS0103 error", gotDiag.Value.GetProperty("item").GetProperty("diagnostics")[0].GetProperty("message").GetString());

        // Unsubscribing both local topics must cleanly unsubscribe the remote bridge on the remote host.
        await SendAsync(client, new { t = "unsub", id = 100 });
        await SendAsync(client, new { t = "unsub", id = 101 });
        using var unsubTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await remoteUnsubbed.Task.WaitAsync(unsubTimeout.Token);
        Assert.False(remoteHost.Topics.HasSubscribers(LspRuntime.LspStatusTopic));
        Assert.False(remoteHost.Topics.HasSubscribers(LspRuntime.DiagnosticsTopic));

        client.Abort();
        await desktopFeature.DisposeAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Timed out waiting for remote bridge subscription.");
            await Task.Delay(25);
        }
    }

    private static Task SendAsync(ClientWebSocket socket, object value) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value)), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<JsonElement> ReadAsync(ClientWebSocket socket)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        WebSocketReceiveResult part;
        do
        {
            part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), stop.Token);
            output.Write(buffer, 0, part.Count);
        } while (!part.EndOfMessage);
        using var json = JsonDocument.Parse(output.ToArray());
        return json.RootElement.Clone();
    }

    private static async Task<JsonElement> ReadUntilIdAsync(ClientWebSocket socket, long id)
    {
        for (var i = 0; i < 40; i++)
        {
            var frame = await ReadAsync(socket);
            if (frame.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var found) && found == id)
                return frame;
        }
        throw new TimeoutException($"Did not receive socket reply for call id {id}.");
    }

    private sealed class LocalHarness : IAsyncDisposable
    {
        private readonly TempDatabase _dbFile;
        private readonly global::Assembly.Infrastructure.Persistence.AppDatabase _db;
        private readonly WebApplication _app;
        private readonly Uri _address;
        internal SourceIntelligenceFeature Feature { get; }

        private LocalHarness(TempDatabase dbFile, global::Assembly.Infrastructure.Persistence.AppDatabase db,
            SourceIntelligenceFeature feature, WebApplication app, Uri address)
        {
            (_dbFile, _db, Feature, _app, _address) = (dbFile, db, feature, app, address);
        }

        public static async Task<LocalHarness> StartAsync(string scriptPath)
        {
            var dbFile = new TempDatabase();
            var db = TestDatabase.Open(dbFile.Path);
            var topics = new TopicSet();
            var nodePath = File.Exists("/usr/local/bin/node") ? "/usr/local/bin/node" : "node";
            var feature = new SourceIntelligenceFeature(db, topics: topics, serverResolver: (language, _) =>
            {
                var spec = LspServerDiscovery.SpecForLanguage(language);
                return spec is null ? null : new ResolvedLspServer(spec, nodePath, [scriptPath]);
            });
            var calls = new SocketDispatcher(db.Writer, topics, TimeProvider.System, new Assembly.Tests.Infrastructure.Socket.SocketTests.FakeLog());
            feature.Register(calls);
            var (app, address) = await StartSocketAppAsync("codex-tok", calls, "local-machine");
            return new LocalHarness(dbFile, db, feature, app, address);
        }

        public Task<ClientWebSocket> OpenAsync() => ConnectSocketAsync(_address, "codex-tok");

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            await Feature.DisposeAsync();
            _db.Dispose();
            _dbFile.Dispose();
        }
    }

    private sealed class RemoteHostHarness : IAsyncDisposable
    {
        private readonly TempDatabase _dbFile;
        private readonly global::Assembly.Infrastructure.Persistence.AppDatabase _db;
        private readonly SourceIntelligenceFeature _feature;
        private readonly WebApplication _app;
        internal TopicSet Topics { get; }
        internal Uri Address { get; }

        private RemoteHostHarness(TempDatabase dbFile, global::Assembly.Infrastructure.Persistence.AppDatabase db,
            TopicSet topics, SourceIntelligenceFeature feature, WebApplication app, Uri address)
        {
            (_dbFile, _db, Topics, _feature, _app, Address) = (dbFile, db, topics, feature, app, address);
        }

        public static async Task<RemoteHostHarness> StartAsync(string engineId)
        {
            var dbFile = new TempDatabase();
            var db = TestDatabase.Open(dbFile.Path);
            var topics = new TopicSet();
            var feature = new SourceIntelligenceFeature(db, topics: topics);
            var calls = new SocketDispatcher(db.Writer, topics, TimeProvider.System, new Assembly.Tests.Infrastructure.Socket.SocketTests.FakeLog());
            feature.Register(calls);
            calls.Read("engine", "machine",
                global::Assembly.Engine.EngineJson.Default.JsonElement,
                global::Assembly.Infrastructure.Engine.EngineSocketJson.Default.MachineInfo,
                (_, _) => Task.FromResult(new global::Assembly.Engine.Reading.MachineInfo(engineId, 0)));
            calls.Topic("sessions", SessionsJson.Default.SessionItem, item => item.SessionId, (_, _) => []);
            var (app, address) = await StartSocketAppAsync("remote-tok", calls, engineId);
            return new RemoteHostHarness(dbFile, db, topics, feature, app, address);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            await _feature.DisposeAsync();
            _db.Dispose();
            _dbFile.Dispose();
        }
    }

    private sealed class DesktopSocketHarness : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly Uri _address;

        private DesktopSocketHarness(WebApplication app, Uri address) => (_app, _address) = (app, address);

        public static async Task<DesktopSocketHarness> StartAsync(
            global::Assembly.Infrastructure.Persistence.AppDatabase db, TopicSet topics, SourceIntelligenceFeature feature)
        {
            var calls = new SocketDispatcher(db.Writer, topics, TimeProvider.System, new Assembly.Tests.Infrastructure.Socket.SocketTests.FakeLog());
            feature.Register(calls);
            var (app, address) = await StartSocketAppAsync("desk-tok", calls, "local-machine");
            return new DesktopSocketHarness(app, address);
        }

        public Task<ClientWebSocket> OpenAsync() => ConnectSocketAsync(_address, "desk-tok");

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private static async Task<(WebApplication App, Uri Address)> StartSocketAppAsync(string token, SocketDispatcher calls, string engineId)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.UseWebSockets();
        var endpoint = new SocketEndpoint(token, calls, engineId, TimeProvider.System);
        app.Map("/socket", endpoint.HandleAsync);
        app.Lifetime.ApplicationStopping.Register(endpoint.CloseAll);
        await app.StartAsync();
        var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        return (app, address);
    }

    private static async Task<ClientWebSocket> ConnectSocketAsync(Uri address, string token)
    {
        var socket = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await socket.ConnectAsync(new Uri($"ws://{address.Authority}/socket"), timeout.Token);
        await SendAsync(socket, new { t = "hello", protocol = 1, token });
        Assert.Equal("welcome", (await ReadAsync(socket)).GetProperty("t").GetString());
        return socket;
    }
}
