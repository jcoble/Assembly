using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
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
/// Kind 2 (pull-only LSP clears stale diagnostics after an edit fixes the error) and Kind 1
/// (path traversal / relative escape / symlink refusal, Svelte vs TypeScript server isolation,
/// and machine-scoped topic keys).
/// </summary>
public sealed class SourceIntelligenceLspEdgeCaseTests
{
    private const string PullOnlyLspScript = """
        const fs = require('fs');
        const openedLog = process.env.FAKE_LSP_OPENED_LOG || '';
        const docs = new Map();
        let buffer = Buffer.alloc(0);

        function send(obj) {
          const body = Buffer.from(JSON.stringify(obj), 'utf8');
          process.stdout.write(`Content-Length: ${body.length}\r\n\r\n`);
          process.stdout.write(body);
        }

        function handle(msg) {
          if (msg.method === 'initialize') {
            send({
              jsonrpc: '2.0',
              id: msg.id,
              result: { capabilities: { textDocumentSync: 1 } }
            });
            return;
          }
          if (msg.method === 'initialized') {
            // Mirror Roslyn: dynamically register pull diagnostics with zero publishDiagnostics.
            send({
              jsonrpc: '2.0',
              id: 9001,
              method: 'client/registerCapability',
              params: {
                registrations: [{
                  id: 'pull-semantic',
                  method: 'textDocument/diagnostic',
                  registerOptions: { identifier: 'DocumentCompilerSemantic', interFileDependencies: true, workspaceDiagnostics: false }
                }]
              }
            });
            return;
          }
          if (msg.method === 'textDocument/didOpen') {
            const uri = msg.params.textDocument.uri;
            docs.set(uri, msg.params.textDocument.text || '');
            if (openedLog) fs.appendFileSync(openedLog, `${uri}\n`);
            return;
          }
          if (msg.method === 'textDocument/didChange') {
            const uri = msg.params.textDocument.uri;
            const changes = msg.params.contentChanges || [];
            if (changes.length > 0) docs.set(uri, changes[changes.length - 1].text || '');
            return;
          }
          if (msg.method === 'textDocument/diagnostic') {
            const uri = msg.params.textDocument.uri;
            const text = docs.get(uri) || '';
            const items = text.includes('MissingSymbol')
              ? [{
                  range: { start: { line: 0, character: 0 }, end: { line: 0, character: 13 } },
                  severity: 1,
                  source: 'roslyn-pull',
                  message: "The name 'MissingSymbol' does not exist"
                }]
              : [];
            send({ jsonrpc: '2.0', id: msg.id, result: { kind: 'full', items } });
            return;
          }
          if (msg.method === 'textDocument/hover') {
            send({ jsonrpc: '2.0', id: msg.id, result: { contents: 'ok' } });
            return;
          }
          if (msg.method === 'textDocument/documentSymbol') {
            send({
              jsonrpc: '2.0',
              id: msg.id,
              result: [{ name: 'Sym', kind: 12, range: { start: { line: 0, character: 0 }, end: { line: 0, character: 3 } }, selectionRange: { start: { line: 0, character: 0 }, end: { line: 0, character: 3 } } }]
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
    public async Task Pull_only_lsp_clears_cached_file_and_workspace_diagnostics_after_error_is_fixed()
    {
        var workspace = Directory.CreateTempSubdirectory("assembly-lsp-pull-");
        var scriptDir = Directory.CreateTempSubdirectory("assembly-lsp-pull-script-");
        var scriptPath = Path.Combine(scriptDir.FullName, "pull-lsp.cjs");
        await File.WriteAllTextAsync(scriptPath, PullOnlyLspScript);
        var csPath = Path.Combine(workspace.FullName, "Demo.cs");
        var broken = "var x = MissingSymbol;\n";
        var fixedCode = "var x = 42;\n";
        await File.WriteAllTextAsync(csPath, broken);

        try
        {
            await using var harness = await EdgeHarness.StartAsync(scriptPath);
            using var socket = await harness.OpenAsync();
            var diagPushes = new List<JsonElement>();

            await SendAsync(socket, new { t = "sub", id = 101, topic = LspRuntime.DiagnosticsTopic });
            Assert.Equal("state", (await ReadAsync(socket)).GetProperty("t").GetString());

            // Warm server, then run one hover so FIFO stdout guarantees client/registerCapability was processed.
            await SendAsync(socket, new { t = "call", id = 1, feature = "sourceIntelligence", method = "warmLsp", args = new { root = workspace.FullName, language = "csharp" } });
            Assert.Equal("result", (await ReadUntilIdAsync(socket, 1, diagPushes)).GetProperty("t").GetString());
            var preview = new { path = csPath, relativePath = "Demo.cs", fileName = "Demo.cs", language = "csharp", byteCount = broken.Length, content = broken, lineCount = 1 };
            await SendAsync(socket, new { t = "call", id = 11, feature = "sourceIntelligence", method = "hover", args = new { root = workspace.FullName, preview, line = 1, column = 1 } });
            Assert.Equal("result", (await ReadUntilIdAsync(socket, 11, diagPushes)).GetProperty("t").GetString());

            // Version 1 has an error -> fileDiagnostics and workspace diagnostics both report it.
            await SendAsync(socket, new { t = "call", id = 2, feature = "sourceIntelligence", method = "fileDiagnostics", args = new { root = workspace.FullName, path = csPath, language = "csharp", content = broken } });
            var first = await ReadUntilIdAsync(socket, 2, diagPushes);
            Assert.Single(first.GetProperty("result").EnumerateArray());
            Assert.Contains("MissingSymbol", first.GetProperty("result")[0].GetProperty("message").GetString());

            await SendAsync(socket, new { t = "call", id = 3, feature = "sourceIntelligence", method = "diagnostics", args = new { root = workspace.FullName } });
            var wsBroken = await ReadUntilIdAsync(socket, 3, diagPushes);
            Assert.Single(wsBroken.GetProperty("result").GetProperty("diagnostics").EnumerateArray());

            // Version 2 fixes the error -> pull-only LSP must re-pull and clear stale cached diagnostics!
            await SendAsync(socket, new { t = "call", id = 4, feature = "sourceIntelligence", method = "fileDiagnostics", args = new { root = workspace.FullName, path = csPath, language = "csharp", content = fixedCode } });
            var cleared = await ReadUntilIdAsync(socket, 4, diagPushes);
            Assert.Empty(cleared.GetProperty("result").EnumerateArray());

            await SendAsync(socket, new { t = "call", id = 5, feature = "sourceIntelligence", method = "diagnostics", args = new { root = workspace.FullName } });
            var wsCleared = await ReadUntilIdAsync(socket, 5, diagPushes);
            Assert.Empty(wsCleared.GetProperty("result").GetProperty("diagnostics").EnumerateArray());

            // Topic key must be scoped by machine ("local:<root>") to prevent remote collision.
            Assert.Contains(diagPushes, frame =>
                frame.TryGetProperty("key", out var k) &&
                k.GetString() == LspRuntime.DiagnosticsKey(null, LspServerDiscovery.KeyRoot(workspace.FullName)));

            socket.Abort();
        }
        finally
        {
            workspace.Delete(recursive: true);
            scriptDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Containment_refuses_traversal_relative_escape_and_symlinks_and_svelte_ts_use_distinct_servers()
    {
        var workspace = Directory.CreateTempSubdirectory("assembly-lsp-contain-");
        var secretDir = Directory.CreateTempSubdirectory("assembly-lsp-secret-");
        var scriptDir = Directory.CreateTempSubdirectory("assembly-lsp-contain-script-");
        var scriptPath = Path.Combine(scriptDir.FullName, "pull-lsp.cjs");
        var openedLog = Path.Combine(scriptDir.FullName, "opened.log");
        await File.WriteAllTextAsync(scriptPath, PullOnlyLspScript);

        var insideTs = Path.Combine(workspace.FullName, "inside.ts");
        var insideSvelte = Path.Combine(workspace.FullName, "App.svelte");
        var secretTs = Path.Combine(secretDir.FullName, "secret.ts");
        await File.WriteAllTextAsync(insideTs, "export const ok = 1;\n");
        await File.WriteAllTextAsync(insideSvelte, "<script lang=\"ts\">const x = 1;</script>\n");
        await File.WriteAllTextAsync(secretTs, "export const SECRET = 'do-not-leak';\n");

        var subDir = Directory.CreateDirectory(Path.Combine(workspace.FullName, "sub"));
        var fileSymlink = Path.Combine(workspace.FullName, "escape.ts");
        var dirSymlink = Path.Combine(workspace.FullName, "linked");
        var brokenSymlink = Path.Combine(workspace.FullName, "dangling.ts");
        File.CreateSymbolicLink(fileSymlink, secretTs);
        Directory.CreateSymbolicLink(dirSymlink, secretDir.FullName);
        File.CreateSymbolicLink(brokenSymlink, Path.Combine(secretDir.FullName, "missing.ts"));

        Environment.SetEnvironmentVariable("FAKE_LSP_OPENED_LOG", openedLog);
        try
        {
            await using var harness = await EdgeHarness.StartAsync(scriptPath);
            using var socket = await harness.OpenAsync();

            var traversalPath = Path.Combine(subDir.FullName, "..", "..", secretDir.Name, "secret.ts");
            var relativeEscape = Path.Combine("..", secretDir.Name, "secret.ts");
            var dirSymlinkFile = Path.Combine(dirSymlink, "secret.ts");
            var badPaths = new[] { traversalPath, relativeEscape, fileSymlink, dirSymlinkFile, brokenSymlink };

            var nextId = 1;
            foreach (var bad in badPaths)
            {
                var hoverId = nextId++;
                var preview = new { path = bad, relativePath = "bad.ts", fileName = "bad.ts", language = "typescript", byteCount = 5, content = "const", lineCount = 1 };
                await SendAsync(socket, new { t = "call", id = hoverId, feature = "sourceIntelligence", method = "hover", args = new { root = workspace.FullName, preview, line = 1, column = 1 } });
                Assert.Equal(JsonValueKind.Null, (await ReadUntilIdAsync(socket, hoverId)).GetProperty("result").ValueKind);

                var symId = nextId++;
                await SendAsync(socket, new { t = "call", id = symId, feature = "sourceIntelligence", method = "documentSymbols", args = new { root = workspace.FullName, language = "typescript", path = bad } });
                Assert.Empty((await ReadUntilIdAsync(socket, symId)).GetProperty("result").EnumerateArray());

                var diagId = nextId++;
                await SendAsync(socket, new { t = "call", id = diagId, feature = "sourceIntelligence", method = "fileDiagnostics", args = new { root = workspace.FullName, language = "typescript", path = bad } });
                Assert.Empty((await ReadUntilIdAsync(socket, diagId)).GetProperty("result").EnumerateArray());
            }

            // None of the escaping paths should have started or sent didOpen to the LSP server.
            Assert.False(File.Exists(openedLog), "Out-of-root paths must never reach LSP didOpen.");

            // Opening a TypeScript file and a Svelte file in the same workspace starts 2 distinct servers.
            var tsSymId = nextId++;
            await SendAsync(socket, new { t = "call", id = tsSymId, feature = "sourceIntelligence", method = "documentSymbols", args = new { root = workspace.FullName, language = "typescript", path = insideTs } });
            Assert.Single((await ReadUntilIdAsync(socket, tsSymId)).GetProperty("result").EnumerateArray());

            var svelteSymId = nextId++;
            await SendAsync(socket, new { t = "call", id = svelteSymId, feature = "sourceIntelligence", method = "documentSymbols", args = new { root = workspace.FullName, language = "svelte", path = insideSvelte } });
            Assert.Single((await ReadUntilIdAsync(socket, svelteSymId)).GetProperty("result").EnumerateArray());

            // Turning off TypeScript in Settings must stop BOTH typescript-language-server and svelteserver.
            var stopId = nextId++;
            await SendAsync(socket, new { t = "call", id = stopId, feature = "sourceIntelligence", method = "setLanguageServerEnabled", args = new { language = "typescript", enabled = false } });
            var stopped = await ReadUntilIdAsync(socket, stopId);
            Assert.Equal(2, stopped.GetProperty("result").GetProperty("stoppedServers").GetInt32());

            socket.Abort();
        }
        finally
        {
            Environment.SetEnvironmentVariable("FAKE_LSP_OPENED_LOG", null);
            workspace.Delete(recursive: true);
            secretDir.Delete(recursive: true);
            scriptDir.Delete(recursive: true);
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

    private static async Task<JsonElement> ReadUntilIdAsync(ClientWebSocket socket, long id, List<JsonElement>? changeFrames = null)
    {
        for (var i = 0; i < 60; i++)
        {
            var frame = await ReadAsync(socket);
            if (changeFrames is not null && frame.TryGetProperty("t", out var tEl) && tEl.GetString() == "change")
                changeFrames.Add(frame);
            if (frame.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var found) && found == id)
                return frame;
        }
        throw new TimeoutException($"Did not receive socket reply for call id {id}.");
    }

    private sealed class EdgeHarness : IAsyncDisposable
    {
        private readonly TempDatabase _dbFile;
        private readonly global::Assembly.Infrastructure.Persistence.AppDatabase _db;
        private readonly SourceIntelligenceFeature _feature;
        private readonly WebApplication _app;
        private readonly Uri _address;

        private EdgeHarness(TempDatabase dbFile, global::Assembly.Infrastructure.Persistence.AppDatabase db,
            SourceIntelligenceFeature feature, WebApplication app, Uri address)
        {
            _dbFile = dbFile;
            _db = db;
            _feature = feature;
            _app = app;
            _address = address;
        }

        public static async Task<EdgeHarness> StartAsync(string scriptPath)
        {
            var dbFile = new TempDatabase();
            var db = TestDatabase.Open(dbFile.Path);
            var topics = new TopicSet();
            var nodePath = File.Exists("/usr/local/bin/node") ? "/usr/local/bin/node" : "node";
            var feature = new SourceIntelligenceFeature(
                db,
                topics: topics,
                serverResolver: (language, _) =>
                {
                    var spec = LspServerDiscovery.SpecForLanguage(language);
                    return spec is null ? null : new ResolvedLspServer(spec, nodePath, [scriptPath]);
                });

            var calls = new SocketDispatcher(db.Writer, topics, TimeProvider.System, new Assembly.Tests.Infrastructure.Socket.SocketTests.FakeLog());
            feature.Register(calls);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            app.UseWebSockets();
            var endpoint = new SocketEndpoint("edge-tok", calls, "local-machine", TimeProvider.System);
            app.Map("/socket", endpoint.HandleAsync);
            app.Lifetime.ApplicationStopping.Register(endpoint.CloseAll);
            await app.StartAsync();
            var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            return new EdgeHarness(dbFile, db, feature, app, address);
        }

        public async Task<ClientWebSocket> OpenAsync()
        {
            var socket = new ClientWebSocket();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await socket.ConnectAsync(new Uri($"ws://{_address.Authority}/socket"), timeout.Token);
            await SendAsync(socket, new { t = "hello", protocol = 1, token = "edge-tok" });
            Assert.Equal("welcome", (await ReadAsync(socket)).GetProperty("t").GetString());
            return socket;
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
}
