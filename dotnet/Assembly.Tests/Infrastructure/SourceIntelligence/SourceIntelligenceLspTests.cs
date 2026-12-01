using System.Diagnostics;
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
/// Kind 1 (superseding request cancellation + $/cancelRequest, child process teardown on disable/dispose)
/// and Kind 3 (WebSocket round-trips across lifecycle, intelligence, diagnostics, referenceCounts, and push topics).
/// </summary>
public sealed class SourceIntelligenceLspTests
{
    private const string FakeLspNodeScript = """
        const fs = require('fs');
        const cancelLog = process.env.FAKE_LSP_CANCEL_LOG || '';
        const pendingSlow = new Map();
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
              result: {
                capabilities: {
                  textDocumentSync: 2,
                  semanticTokensProvider: {
                    legend: { tokenTypes: ['class', 'method', 'variable', 'keyword'], tokenModifiers: [] },
                    full: true
                  },
                  diagnosticProvider: { identifier: 'fake-lsp' }
                }
              }
            });
            return;
          }
          if (msg.method === 'initialized') {
            return;
          }
          if (msg.method === 'textDocument/didOpen' || msg.method === 'textDocument/didChange') {
            const uri = msg.params.textDocument.uri;
            send({ jsonrpc: '2.0', method: '$/progress', params: { token: 'idx', value: { kind: 'begin', title: 'Indexing', percentage: 50 } } });
            send({ jsonrpc: '2.0', method: '$/progress', params: { token: 'idx', value: { kind: 'end' } } });
            send({
              jsonrpc: '2.0',
              method: 'textDocument/publishDiagnostics',
              params: {
                uri,
                diagnostics: [{
                  range: { start: { line: 1, character: 2 }, end: { line: 1, character: 8 } },
                  severity: 1,
                  source: 'fake-lsp',
                  message: 'Simulated error in workspace file'
                }]
              }
            });
            return;
          }
          if (msg.method === '$/cancelRequest') {
            const id = msg.params && msg.params.id;
            if (cancelLog) fs.appendFileSync(cancelLog, `${id}\n`);
            const timer = pendingSlow.get(id);
            if (timer) {
              clearTimeout(timer);
              pendingSlow.delete(id);
              send({ jsonrpc: '2.0', method: '$/progress', params: { token: 'slow-hover', value: { kind: 'end' } } });
              send({ jsonrpc: '2.0', id, error: { code: -32800, message: 'Cancelled' } });
            }
            return;
          }
          if (msg.method === 'textDocument/hover') {
            if (msg.params.position.line === 98) {
              send({ jsonrpc: '2.0', method: '$/progress', params: { token: 'slow-hover', value: { kind: 'begin', title: 'SlowHoverPending' } } });
              const timer = setTimeout(() => {
                pendingSlow.delete(msg.id);
                send({ jsonrpc: '2.0', id: msg.id, result: { contents: 'late' } });
              }, 30000);
              pendingSlow.set(msg.id, timer);
              return;
            }
            send({ jsonrpc: '2.0', id: msg.id, result: { contents: { kind: 'markdown', value: 'function greet(name: string): string' } } });
            return;
          }
          if (msg.method === 'textDocument/definition') {
            send({
              jsonrpc: '2.0',
              id: msg.id,
              result: [{ uri: msg.params.textDocument.uri, range: { start: { line: 0, character: 0 }, end: { line: 0, character: 5 } } }]
            });
            return;
          }
          if (msg.method === 'textDocument/references') {
            send({
              jsonrpc: '2.0',
              id: msg.id,
              result: [
                { uri: msg.params.textDocument.uri, range: { start: { line: 0, character: 0 }, end: { line: 0, character: 5 } } },
                { uri: msg.params.textDocument.uri, range: { start: { line: 2, character: 4 }, end: { line: 2, character: 9 } } }
              ]
            });
            return;
          }
          if (msg.method === 'textDocument/completion') {
            send({
              jsonrpc: '2.0',
              id: msg.id,
              result: { items: [{ label: 'greet', kind: 3, detail: '(name: string) => string', insertText: 'greet' }] }
            });
            return;
          }
          if (msg.method === 'textDocument/codeAction') {
            send({
              jsonrpc: '2.0',
              id: msg.id,
              result: [{
                title: 'Fix simulated error',
                kind: 'quickfix',
                isPreferred: true,
                edit: { changes: { [msg.params.textDocument.uri]: [{ range: { start: { line: 1, character: 0 }, end: { line: 1, character: 3 } }, newText: 'let' }] } }
              }]
            });
            return;
          }
          if (msg.method === 'textDocument/inlayHint') {
            send({
              jsonrpc: '2.0',
              id: msg.id,
              result: [{ position: { line: 0, character: 14 }, label: ': string', kind: 1, paddingLeft: false, paddingRight: false }]
            });
            return;
          }
          if (msg.method === 'textDocument/semanticTokens/full') {
            send({ jsonrpc: '2.0', id: msg.id, result: { data: [0, 0, 5, 1, 0] } });
            return;
          }
          if (msg.method === 'textDocument/documentSymbol') {
            send({
              jsonrpc: '2.0',
              id: msg.id,
              result: [{ name: 'greet', kind: 12, detail: 'fn', range: { start: { line: 0, character: 0 }, end: { line: 2, character: 1 } }, selectionRange: { start: { line: 0, character: 9 }, end: { line: 0, character: 14 } } }]
            });
            return;
          }
          if (msg.method === 'textDocument/documentHighlight') {
            send({
              jsonrpc: '2.0',
              id: msg.id,
              result: [{ range: { start: { line: 0, character: 9 }, end: { line: 0, character: 14 } }, kind: 2 }]
            });
            return;
          }
          if (msg.method === 'textDocument/signatureHelp') {
            send({
              jsonrpc: '2.0',
              id: msg.id,
              result: { activeSignature: 0, activeParameter: 0, signatures: [{ label: 'greet(name: string)', documentation: 'Greets a user', parameters: [{ label: 'name: string', documentation: 'User name' }] }] }
            });
            return;
          }
          if (msg.method === 'textDocument/diagnostic') {
            send({ jsonrpc: '2.0', id: msg.id, result: { items: [] } });
            return;
          }
          if (msg.method === 'shutdown') {
            send({ jsonrpc: '2.0', id: msg.id, result: null });
            return;
          }
          if (msg.method === 'exit') {
            process.exit(0);
          }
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
    public async Task Superseding_request_cancels_in_flight_lsp_call_and_sends_cancel_request()
    {
        var workspace = Directory.CreateTempSubdirectory("assembly-lsp-cancel-");
        var scriptDir = Directory.CreateTempSubdirectory("assembly-lsp-script-");
        var cancelLog = Path.Combine(scriptDir.FullName, "cancels.log");
        var scriptPath = WriteFakeLspScript(scriptDir.FullName);
        var filePath = Path.Combine(workspace.FullName, "app.ts");
        await File.WriteAllTextAsync(filePath, "export function greet(name: string) { return name; }\n");

        Environment.SetEnvironmentVariable("FAKE_LSP_CANCEL_LOG", cancelLog);
        try
        {
            await using var harness = await TestSocketHarness.StartAsync(scriptPath);
            using var socket = await harness.OpenAsync();
            var preview = MakePreview(filePath, "app.ts", "typescript", await File.ReadAllTextAsync(filePath));

            // Subscribe to status push topic and warm server before starting the slow request.
            await SendAsync(socket, new { t = "sub", id = 100, topic = LspRuntime.LspStatusTopic });
            Assert.Equal("state", (await ReadAsync(socket)).GetProperty("t").GetString());
            await SendAsync(socket, new { t = "call", id = 10, feature = "sourceIntelligence", method = "warmLsp", args = new { root = workspace.FullName, language = "typescript" } });
            Assert.Equal("result", (await ReadUntilIdAsync(socket, 10)).GetProperty("t").GetString());

            // Slow hover at line 99 (0-based 98) emits $/progress SlowHoverPending, then blocks until cancelled.
            await SendAsync(socket, new { t = "call", id = 1, feature = "sourceIntelligence", method = "hover", args = new { root = workspace.FullName, preview, line = 99, column = 1 } });
            await ReadUntilTextAsync(socket, "SlowHoverPending");
            await SendAsync(socket, new { t = "cancel", id = 1 });
            var cancelled = await ReadUntilIdAsync(socket, 1);
            Assert.Equal("error", cancelled.GetProperty("t").GetString());
            Assert.Equal("cancelled", cancelled.GetProperty("code").GetString());

            // Follow-up hover succeeds on the same live server connection (also guarantees stdin FIFO flushed $/cancelRequest).
            await SendAsync(socket, new { t = "call", id = 2, feature = "sourceIntelligence", method = "hover", args = new { root = workspace.FullName, preview, line = 1, column = 17 } });
            var fast = await ReadUntilIdAsync(socket, 2);
            Assert.Equal("result", fast.GetProperty("t").GetString());
            Assert.Contains("greet", fast.GetProperty("result").GetProperty("contents")[0].GetString());

            // Verify $/cancelRequest actually reached the fake LSP server process.
            Assert.True(File.Exists(cancelLog), "Expected $/cancelRequest to be delivered to the LSP child process.");
            Assert.NotEmpty((await File.ReadAllTextAsync(cancelLog)).Trim());
            socket.Abort();
        }
        finally
        {
            Environment.SetEnvironmentVariable("FAKE_LSP_CANCEL_LOG", null);
            workspace.Delete(recursive: true);
            scriptDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Disabling_language_server_and_disposing_backend_stop_child_processes_cleanly()
    {
        var workspace = Directory.CreateTempSubdirectory("assembly-lsp-stop-");
        var scriptDir = Directory.CreateTempSubdirectory("assembly-lsp-script-");
        var scriptPath = WriteFakeLspScript(scriptDir.FullName);
        await File.WriteAllTextAsync(Path.Combine(workspace.FullName, "Demo.csproj"), "<Project />");
        await File.WriteAllTextAsync(Path.Combine(workspace.FullName, "Cargo.toml"), "[package]\nname = \"demo\"\n");
        await File.WriteAllTextAsync(Path.Combine(workspace.FullName, "tsconfig.json"), "{}");

        try
        {
            int csharpPid;
            int tsPid;
            await using (var harness = await TestSocketHarness.StartAsync(scriptPath))
            {
                using var socket = await harness.OpenAsync();

                // Start C# and TypeScript servers via socket RPCs.
                await SendAsync(socket, new { t = "call", id = 1, feature = "sourceIntelligence", method = "csharpLanguageServer", args = new { root = workspace.FullName } });
                var csReply = await ReadUntilIdAsync(socket, 1);
                Assert.True(csReply.GetProperty("result").GetProperty("running").GetBoolean());
                csharpPid = csReply.GetProperty("result").GetProperty("pid").GetInt32();
                Assert.True(IsProcessRunning(csharpPid));

                await SendAsync(socket, new { t = "call", id = 2, feature = "sourceIntelligence", method = "setWorkspaceLanguageIntelligence", args = new { root = workspace.FullName, enabled = true, language = "typescript" } });
                var tsReply = await ReadUntilIdAsync(socket, 2);
                var pids = tsReply.GetProperty("result").GetProperty("serverPids").EnumerateArray().Select(e => e.GetInt32()).ToArray();
                tsPid = pids.Single(p => p != csharpPid);
                Assert.True(IsProcessRunning(tsPid));

                // Disable C# -> stops C# process immediately, leaves TS alive.
                await SendAsync(socket, new { t = "call", id = 3, feature = "sourceIntelligence", method = "setLanguageServerEnabled", args = new { language = "csharp", enabled = false } });
                var csOff = await ReadUntilIdAsync(socket, 3);
                Assert.Equal(1, csOff.GetProperty("result").GetProperty("stoppedServers").GetInt32());
                Assert.False(IsProcessRunning(csharpPid));
                Assert.True(IsProcessRunning(tsPid));

                // Re-warm C# while disabled -> must NOT spawn a server.
                await SendAsync(socket, new { t = "call", id = 4, feature = "sourceIntelligence", method = "csharpLanguageServer", args = new { root = workspace.FullName } });
                var csDisabled = await ReadUntilIdAsync(socket, 4);
                Assert.False(csDisabled.GetProperty("result").GetProperty("running").GetBoolean());
                Assert.Equal("disabled", csDisabled.GetProperty("result").GetProperty("state").GetString());

                socket.Abort();
            }

            // Disposing the harness (backend shutdown) must terminate the remaining TS LSP process cleanly.
            Assert.False(IsProcessRunning(tsPid));
        }
        finally
        {
            workspace.Delete(recursive: true);
            scriptDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Socket_round_trips_lsp_lifecycle_intelligence_diagnostics_and_push_topics()
    {
        var workspace = Directory.CreateTempSubdirectory("assembly-lsp-roundtrip-");
        var scriptDir = Directory.CreateTempSubdirectory("assembly-lsp-script-");
        var scriptPath = WriteFakeLspScript(scriptDir.FullName);
        var tsPath = Path.Combine(workspace.FullName, "sample.ts");
        var content = "export function greet(name: string) {\n  return greet(name);\n}\n";
        await File.WriteAllTextAsync(tsPath, content);
        await File.WriteAllTextAsync(Path.Combine(workspace.FullName, "tsconfig.json"), "{}");

        try
        {
            await using var harness = await TestSocketHarness.StartAsync(scriptPath);
            using var socket = await harness.OpenAsync();
            var preview = MakePreview(tsPath, "sample.ts", "typescript", content);
            var pushedSubs = new HashSet<long>();

            // Subscribe to push topics for status and diagnostics (zero polling).
            await SendAsync(socket, new { t = "sub", id = 100, topic = LspRuntime.LspStatusTopic });
            var statusInit = await ReadAsync(socket);
            Assert.Equal("state", statusInit.GetProperty("t").GetString());

            await SendAsync(socket, new { t = "sub", id = 101, topic = LspRuntime.DiagnosticsTopic });
            var diagInit = await ReadAsync(socket);
            Assert.Equal("state", diagInit.GetProperty("t").GetString());

            // Warm & status
            await SendAsync(socket, new { t = "call", id = 1, feature = "sourceIntelligence", method = "warmLsp", args = new { root = workspace.FullName, language = "typescript" } });
            var warm = await ReadUntilIdAsync(socket, 1, pushedSubs);
            Assert.Equal(1, warm.GetProperty("result").GetProperty("started").GetInt32());

            await SendAsync(socket, new { t = "call", id = 2, feature = "sourceIntelligence", method = "lspStatus", args = new { root = workspace.FullName, language = "typescript" } });
            var status = await ReadUntilIdAsync(socket, 2, pushedSubs);
            Assert.Equal("ready", status.GetProperty("result").GetProperty("state").GetString());

            // Definitions, references, hover, completions, codeActions, inlayHints, semanticTokens, documentSymbols, documentHighlights, signatureHelp
            await SendAsync(socket, new { t = "call", id = 3, feature = "sourceIntelligence", method = "definitions", args = new { root = workspace.FullName, preview, line = 2, column = 10 } });
            Assert.Single((await ReadUntilIdAsync(socket, 3, pushedSubs)).GetProperty("result").EnumerateArray());

            await SendAsync(socket, new { t = "call", id = 4, feature = "sourceIntelligence", method = "references", args = new { root = workspace.FullName, preview, line = 1, column = 17 } });
            Assert.Equal(2, (await ReadUntilIdAsync(socket, 4, pushedSubs)).GetProperty("result").GetArrayLength());

            await SendAsync(socket, new { t = "call", id = 5, feature = "sourceIntelligence", method = "hover", args = new { root = workspace.FullName, preview, line = 1, column = 17 } });
            Assert.Contains("greet", (await ReadUntilIdAsync(socket, 5, pushedSubs)).GetProperty("result").GetProperty("contents")[0].GetString());

            await SendAsync(socket, new { t = "call", id = 6, feature = "sourceIntelligence", method = "completions", args = new { root = workspace.FullName, preview, line = 2, column = 12 } });
            Assert.Equal("greet", (await ReadUntilIdAsync(socket, 6, pushedSubs)).GetProperty("result")[0].GetProperty("label").GetString());

            await SendAsync(socket, new { t = "call", id = 7, feature = "sourceIntelligence", method = "codeActions", args = new { root = workspace.FullName, preview, startLine = 2, startColumn = 1, endLine = 2, endColumn = 10, diagnostics = Array.Empty<object>() } });
            Assert.Equal("Fix simulated error", (await ReadUntilIdAsync(socket, 7, pushedSubs)).GetProperty("result")[0].GetProperty("title").GetString());

            await SendAsync(socket, new { t = "call", id = 8, feature = "sourceIntelligence", method = "inlayHints", args = new { root = workspace.FullName, preview, startLine = 1, startColumn = 1, endLine = 3, endColumn = 1 } });
            Assert.Equal(": string", (await ReadUntilIdAsync(socket, 8, pushedSubs)).GetProperty("result")[0].GetProperty("label").GetString());

            await SendAsync(socket, new { t = "call", id = 9, feature = "sourceIntelligence", method = "semanticTokens", args = new { root = workspace.FullName, preview, line = 1, column = 1 } });
            Assert.Equal("method", (await ReadUntilIdAsync(socket, 9, pushedSubs)).GetProperty("result")[0].GetProperty("tokenType").GetString());

            await SendAsync(socket, new { t = "call", id = 10, feature = "sourceIntelligence", method = "documentSymbols", args = new { root = workspace.FullName, language = "typescript", path = tsPath, content } });
            Assert.Equal("greet", (await ReadUntilIdAsync(socket, 10, pushedSubs)).GetProperty("result")[0].GetProperty("name").GetString());

            await SendAsync(socket, new { t = "call", id = 11, feature = "sourceIntelligence", method = "documentHighlights", args = new { root = workspace.FullName, preview, line = 1, column = 17 } });
            Assert.Equal("read", (await ReadUntilIdAsync(socket, 11, pushedSubs)).GetProperty("result")[0].GetProperty("kind").GetString());

            await SendAsync(socket, new { t = "call", id = 12, feature = "sourceIntelligence", method = "signatureHelp", args = new { root = workspace.FullName, preview, line = 2, column = 15 } });
            Assert.Equal("greet(name: string)", (await ReadUntilIdAsync(socket, 12, pushedSubs)).GetProperty("result").GetProperty("signatures")[0].GetProperty("label").GetString());

            // File diagnostics & workspace diagnostics
            await SendAsync(socket, new { t = "call", id = 13, feature = "sourceIntelligence", method = "fileDiagnostics", args = new { root = workspace.FullName, path = tsPath, language = "typescript", content } });
            var fileDiags = await ReadUntilIdAsync(socket, 13, pushedSubs);
            Assert.Equal("Simulated error in workspace file", fileDiags.GetProperty("result")[0].GetProperty("message").GetString());

            await SendAsync(socket, new { t = "call", id = 14, feature = "sourceIntelligence", method = "diagnostics", args = new { root = workspace.FullName } });
            var wsDiags = await ReadUntilIdAsync(socket, 14, pushedSubs);
            Assert.False(wsDiags.GetProperty("result").GetProperty("unavailable").GetBoolean());
            Assert.Equal("Simulated error in workspace file", wsDiags.GetProperty("result").GetProperty("diagnostics")[0].GetProperty("message").GetString());

            // Reference counts (bounded token scan)
            await SendAsync(socket, new { t = "call", id = 15, feature = "sourceIntelligence", method = "referenceCounts", args = new { root = workspace.FullName, symbolNames = new[] { "greet" } } });
            var counts = await ReadUntilIdAsync(socket, 15, pushedSubs);
            Assert.Equal(2, counts.GetProperty("result").GetProperty("counts").GetProperty("greet").GetInt32());

            Assert.Contains(100L, pushedSubs);
            Assert.Contains(101L, pushedSubs);

            socket.Abort();
        }
        finally
        {
            workspace.Delete(recursive: true);
            scriptDir.Delete(recursive: true);
        }
    }

    private static string WriteFakeLspScript(string dir)
    {
        var path = Path.Combine(dir, "fake-lsp.cjs");
        File.WriteAllText(path, FakeLspNodeScript);
        return path;
    }

    private static object MakePreview(string path, string fileName, string language, string content) => new
    {
        path,
        relativePath = fileName,
        fileName,
        language,
        byteCount = Encoding.UTF8.GetByteCount(content),
        content,
        lineCount = content.Split('\n').Length
    };

    private static bool IsProcessRunning(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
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

    private static async Task<JsonElement> ReadUntilIdAsync(ClientWebSocket socket, long id, HashSet<long>? pushedSubs = null)
    {
        for (var i = 0; i < 60; i++)
        {
            var frame = await ReadAsync(socket);
            if (pushedSubs is not null && frame.TryGetProperty("t", out var tEl) && tEl.GetString() == "change" &&
                frame.TryGetProperty("sub", out var subEl) && subEl.TryGetInt64(out var sub))
                pushedSubs.Add(sub);
            if (frame.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var found) && found == id)
                return frame;
        }
        throw new TimeoutException($"Did not receive socket reply for call id {id}.");
    }

    private static async Task ReadUntilTextAsync(ClientWebSocket socket, string needle)
    {
        for (var i = 0; i < 40; i++)
        {
            var frame = await ReadAsync(socket);
            if (frame.GetRawText().Contains(needle, StringComparison.Ordinal))
                return;
        }
        throw new TimeoutException($"Did not receive socket frame containing '{needle}'.");
    }

    private sealed class TestSocketHarness : IAsyncDisposable
    {
        private readonly TempDatabase _dbFile;
        private readonly global::Assembly.Infrastructure.Persistence.AppDatabase _db;
        private readonly SourceIntelligenceFeature _feature;
        private readonly WebApplication _app;
        private readonly Uri _address;

        private TestSocketHarness(TempDatabase dbFile, global::Assembly.Infrastructure.Persistence.AppDatabase db,
            SourceIntelligenceFeature feature, WebApplication app, Uri address)
        {
            _dbFile = dbFile;
            _db = db;
            _feature = feature;
            _app = app;
            _address = address;
        }

        public static async Task<TestSocketHarness> StartAsync(string fakeScriptPath)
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
                    return spec is null ? null : new ResolvedLspServer(spec, nodePath, [fakeScriptPath]);
                });

            var calls = new SocketDispatcher(db.Writer, topics, TimeProvider.System, new Assembly.Tests.Infrastructure.Socket.SocketTests.FakeLog());
            feature.Register(calls);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            app.UseWebSockets();
            var endpoint = new SocketEndpoint("lsp-tok", calls, "local-machine", TimeProvider.System);
            app.Map("/socket", endpoint.HandleAsync);
            app.Lifetime.ApplicationStopping.Register(endpoint.CloseAll);
            await app.StartAsync();
            var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            return new TestSocketHarness(dbFile, db, feature, app, address);
        }

        public async Task<ClientWebSocket> OpenAsync()
        {
            var socket = new ClientWebSocket();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await socket.ConnectAsync(new Uri($"ws://{_address.Authority}/socket"), timeout.Token);
            await SendAsync(socket, new { t = "hello", protocol = 1, token = "lsp-tok" });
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
