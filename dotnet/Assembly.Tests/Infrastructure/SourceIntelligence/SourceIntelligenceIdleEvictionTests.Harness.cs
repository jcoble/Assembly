using System.Diagnostics;
using System.Globalization;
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
using Microsoft.Extensions.Time.Testing;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Infrastructure.SourceIntelligence;

public sealed partial class SourceIntelligenceIdleEvictionTests
{
    private const string IdleFakeLspScript = """
        const fs = require('fs');
        const path = require('path');

        const args = process.argv.slice(2);
        function argValue(flag) {
          const i = args.indexOf(flag);
          return i >= 0 && i + 1 < args.length ? args[i + 1] : '';
        }
        function argPair(flag) {
          const i = args.indexOf(flag);
          return i >= 0 && i + 2 < args.length ? [args[i + 1], args[i + 2]] : null;
        }

        const pidLog = argValue('--pid-log');
        const extraDiagUri = argValue('--extra-diag-uri');
        const initGate = argPair('--init-gate');
        const shutdownGate = argPair('--shutdown-gate');
        const hoverGate = argPair('--hover-gate');

        let buffer = Buffer.alloc(0);
        let shutdownPaused = false;
        let exitPending = false;

        function send(obj) {
          const body = Buffer.from(JSON.stringify(obj), 'utf8');
          process.stdout.write(`Content-Length: ${body.length}\r\n\r\n`);
          process.stdout.write(body);
        }

        function writeAtomic(filePath, text) {
          const tmp = `${filePath}.${process.pid}.tmp`;
          fs.writeFileSync(tmp, text, 'utf8');
          fs.renameSync(tmp, filePath);
        }

        function waitForFile(filePath, onReady) {
          if (fs.existsSync(filePath)) { onReady(); return; }
          const dir = path.dirname(filePath);
          const name = path.basename(filePath);
          let done = false;
          const watcher = fs.watch(dir, (_, filename) => {
            if (!done && (!filename || filename === name) && fs.existsSync(filePath)) {
              done = true;
              watcher.close();
              onReady();
            }
          });
          if (!done && fs.existsSync(filePath)) {
            done = true;
            watcher.close();
            onReady();
          }
        }

        function replyInitialize(id) {
          send({
            jsonrpc: '2.0',
            id,
            result: {
              capabilities: {
                textDocumentSync: 2,
                diagnosticProvider: { identifier: 'fake-idle-lsp' }
              }
            }
          });
        }

        function handle(msg) {
          if (msg.method === 'initialize') {
            if (pidLog) fs.appendFileSync(pidLog, `${process.pid}\n`);
            if (initGate) {
              writeAtomic(initGate[0], `${process.pid}`);
              waitForFile(initGate[1], () => replyInitialize(msg.id));
              return;
            }
            replyInitialize(msg.id);
            return;
          }
          if (msg.method === 'initialized') return;
          if (msg.method === 'textDocument/didOpen' || msg.method === 'textDocument/didChange') {
            const uri = msg.params.textDocument.uri;
            send({
              jsonrpc: '2.0',
              method: 'textDocument/publishDiagnostics',
              params: {
                uri,
                diagnostics: [{
                  range: { start: { line: 0, character: 0 }, end: { line: 0, character: 5 } },
                  severity: 1,
                  source: 'fake-idle-lsp',
                  message: 'Primary file diagnostic'
                }]
              }
            });
            if (extraDiagUri && extraDiagUri !== uri) {
              send({
                jsonrpc: '2.0',
                method: 'textDocument/publishDiagnostics',
                params: {
                  uri: extraDiagUri,
                  diagnostics: [{
                    range: { start: { line: 0, character: 0 }, end: { line: 0, character: 6 } },
                    severity: 2,
                    source: 'fake-idle-lsp',
                    message: 'Workspace helper diagnostic'
                  }]
                }
              });
            }
            return;
          }
          if (msg.method === 'textDocument/didClose') return;
          if (msg.method === 'textDocument/hover') {
            const reply = () => send({
              jsonrpc: '2.0',
              id: msg.id,
              result: { contents: { kind: 'markdown', value: `pid:${process.pid}` } }
            });
            if (hoverGate) {
              writeAtomic(hoverGate[0], `${process.pid}`);
              waitForFile(hoverGate[1], reply);
              return;
            }
            reply();
            return;
          }
          if (msg.method === 'textDocument/diagnostic') {
            send({ jsonrpc: '2.0', id: msg.id, result: { items: [] } });
            return;
          }
          if (msg.method === 'shutdown') {
            if (shutdownGate) {
              shutdownPaused = true;
              writeAtomic(shutdownGate[0], `${process.pid}`);
              waitForFile(shutdownGate[1], () => {
                shutdownPaused = false;
                send({ jsonrpc: '2.0', id: msg.id, result: null });
                if (exitPending) process.exit(0);
              });
              return;
            }
            send({ jsonrpc: '2.0', id: msg.id, result: null });
            return;
          }
          if (msg.method === 'exit') {
            if (shutdownPaused) { exitPending = true; return; }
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

    private static string NodePath => File.Exists("/usr/local/bin/node") ? "/usr/local/bin/node" : "node";

    private static string WriteIdleLspScript(string dir)
    {
        var path = Path.Combine(dir, "idle-fake-lsp.cjs");
        File.WriteAllText(path, IdleFakeLspScript);
        return path;
    }

    private static Func<string, string?, ResolvedLspServer?> MakeResolver(
        string scriptPath,
        Func<LspServerSpec, string?, IReadOnlyList<string>>? extraArgs = null) =>
        (language, root) =>
        {
            var spec = LspServerDiscovery.SpecForLanguage(language);
            if (spec is null) return null;
            var args = new List<string> { scriptPath };
            if (extraArgs is not null)
                args.AddRange(extraArgs(spec, root));
            return new ResolvedLspServer(spec, NodePath, args);
        };

    private static SourceLspPreviewDto MakePreview(string path, string fileName, string language, string content) =>
        new(path, fileName, fileName, language, Encoding.UTF8.GetByteCount(content), content, content.Count('\n') + 1);

    private static int ParseHoverPid(SourceLspHoverDto? hover)
    {
        Assert.NotNull(hover);
        var line = Assert.Single(hover.Contents);
        Assert.StartsWith("pid:", line, StringComparison.Ordinal);
        return int.Parse(line["pid:".Length..], CultureInfo.InvariantCulture);
    }

    private static int[] ReadPidLog(string pidLogPath)
    {
        if (!File.Exists(pidLogPath)) return [];
        return File.ReadAllLines(pidLogPath)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => int.Parse(l.Trim(), CultureInfo.InvariantCulture))
            .ToArray();
    }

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

    private static async Task WaitForFileAsync(string filePath, CancellationToken ct)
    {
        if (File.Exists(filePath)) return;
        var dir = Path.GetDirectoryName(filePath)!;
        var name = Path.GetFileName(filePath);
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new FileSystemWatcher(dir, name)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.LastWrite,
            EnableRaisingEvents = true
        };
        watcher.Created += (_, _) => tcs.TrySetResult();
        watcher.Renamed += (_, _) => tcs.TrySetResult();
        watcher.Changed += (_, _) => tcs.TrySetResult();
        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        if (File.Exists(filePath)) return;
        await tcs.Task;
    }

    private static void SignalFile(string filePath)
    {
        var tmp = $"{filePath}.signal.tmp";
        File.WriteAllText(tmp, "go");
        File.Move(tmp, filePath, overwrite: true);
    }

    private static Task SendAsync(ClientWebSocket socket, object value, CancellationToken ct) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value)), WebSocketMessageType.Text, true, ct);

    private static async Task<JsonElement> ReadAsync(ClientWebSocket socket, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        WebSocketReceiveResult part;
        do
        {
            part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            output.Write(buffer, 0, part.Count);
        } while (!part.EndOfMessage);
        using var json = JsonDocument.Parse(output.ToArray());
        return json.RootElement.Clone();
    }

    private static async Task<JsonElement> ReadUntilIdAsync(
        ClientWebSocket socket, long id, List<JsonElement>? changeFrames, CancellationToken ct)
    {
        for (var i = 0; i < 80; i++)
        {
            var frame = await ReadAsync(socket, ct);
            if (changeFrames is not null && frame.TryGetProperty("t", out var tEl) && tEl.GetString() == "change")
                changeFrames.Add(frame);
            if (frame.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var found) && found == id)
                return frame;
        }
        throw new TimeoutException($"Did not receive socket reply for call id {id}.");
    }

    private static async Task<JsonElement> ReadUntilChangeAsync(
        ClientWebSocket socket, Func<JsonElement, bool> match, List<JsonElement> seen, CancellationToken ct)
    {
        foreach (var existing in seen)
            if (match(existing)) return existing;
        for (var i = 0; i < 80; i++)
        {
            var frame = await ReadAsync(socket, ct);
            if (frame.TryGetProperty("t", out var tEl) && tEl.GetString() == "change")
            {
                seen.Add(frame);
                if (match(frame)) return frame;
            }
        }
        throw new TimeoutException("Did not receive expected topic change frame.");
    }

    private sealed class IdleSocketHarness : IAsyncDisposable
    {
        private readonly TempDatabase _dbFile;
        private readonly global::Assembly.Infrastructure.Persistence.AppDatabase _db;
        private readonly WebApplication _app;
        private readonly Uri _address;

        private IdleSocketHarness(
            TempDatabase dbFile,
            global::Assembly.Infrastructure.Persistence.AppDatabase db,
            SourceIntelligenceFeature feature,
            WebApplication app,
            Uri address)
        {
            _dbFile = dbFile;
            _db = db;
            Feature = feature;
            _app = app;
            _address = address;
        }

        public SourceIntelligenceFeature Feature { get; }

        public static async Task<IdleSocketHarness> StartAsync(
            Func<string, string?, ResolvedLspServer?> resolver,
            FakeTimeProvider time,
            TimeSpan idleTimeout,
            CancellationToken ct)
        {
            var dbFile = new TempDatabase();
            var db = TestDatabase.Open(dbFile.Path);
            var topics = new TopicSet();
            var feature = new SourceIntelligenceFeature(
                db,
                topics: topics,
                serverResolver: resolver,
                timeProvider: time,
                idleTimeout: idleTimeout);

            var calls = new SocketDispatcher(db.Writer, topics, TimeProvider.System, new Assembly.Tests.Infrastructure.Socket.SocketTests.FakeLog());
            feature.Register(calls);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            app.UseWebSockets();
            var endpoint = new SocketEndpoint("idle-tok", calls, "local-machine", TimeProvider.System);
            app.Map("/socket", endpoint.HandleAsync);
            app.Lifetime.ApplicationStopping.Register(endpoint.CloseAll);
            await app.StartAsync(ct);
            var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            return new IdleSocketHarness(dbFile, db, feature, app, address);
        }

        public async Task<ClientWebSocket> OpenAsync(CancellationToken ct)
        {
            var socket = new ClientWebSocket();
            await socket.ConnectAsync(new Uri($"ws://{_address.Authority}/socket"), ct);
            await SendAsync(socket, new { t = "hello", protocol = 1, token = "idle-tok" }, ct);
            Assert.Equal("welcome", (await ReadAsync(socket, ct)).GetProperty("t").GetString());
            return socket;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            await Feature.DisposeAsync();
            _db.Dispose();
            _dbFile.Dispose();
        }
    }
}
