using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;

namespace Assembly.Infrastructure.SourceIntelligence;

/// <summary>
/// Owns a single LSP child process over stdio: serializes writes through a bounded channel,
/// supports concurrent JSON-RPC requests with <c>$/cancelRequest</c> propagation on
/// <see cref="CancellationToken"/>, tracks open documents and <c>$/progress</c>, caches
/// published diagnostics, and terminates the entire process tree on <see cref="DisposeAsync"/>.
/// </summary>
internal sealed partial class LspConnection : IAsyncDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DiagnosticsWaitTimeout = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan PullDiagnosticsTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromMilliseconds(1200);
    private const int MaxLogLines = 200;

    private readonly Process _process;
    private readonly ResolvedLspServer _server;
    private readonly string _root;
    private readonly Action<string, string, string, string?> _onStatus;
    private readonly Action<string> _onDiagnosticsChanged;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<byte[]> _writeQueue = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly Lock _stateGate = new();
    private readonly Dictionary<string, OpenDocument> _documents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<SourceDiagnosticDto>> _diagnosticsByUri = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _publishCountByUri = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<TaskCompletionSource<bool>>> _diagnosticWaiters = new(StringComparer.Ordinal);
    private readonly List<ProgressJob> _jobs = [];
    private readonly Queue<string> _stderrLog = new();
    private readonly Task _writeLoop;
    private readonly Task _stdoutLoop;
    private readonly Task _stderrLoop;

    private long _nextId = 1;
    private int _reporting = 1;
    private int _disposed;
    private bool _usesIncrementalSync;
    private bool _hasDiagnosticProvider;
    private bool _hasReceivedPushDiagnostics;
    private IReadOnlyList<string> _semanticTokenTypes = [];
    private string? _diagnosticIdentifier;
    private readonly List<string> _dynamicDiagnosticIdentifiers = [];

    private sealed record OpenDocument(int Version, string Content);
    private sealed class ProgressJob(string token, string title, string? message, int? percentage)
    {
        public string Token { get; } = token;
        public string Title { get; set; } = title;
        public string? Message { get; set; } = message;
        public int? Percentage { get; set; } = percentage;

        public string Describe()
        {
            var head = string.IsNullOrWhiteSpace(Title) ? "Reading the project" : Title;
            if (!string.IsNullOrWhiteSpace(Message)) head = $"{head}: {Message}";
            if (Percentage is { } pct) head = $"{head} ({pct}% done)";
            return head;
        }
    }

    private LspConnection(
        Process process,
        ResolvedLspServer server,
        string root,
        Action<string, string, string, string?> onStatus,
        Action<string> onDiagnosticsChanged)
    {
        _process = process;
        _server = server;
        _root = root;
        _onStatus = onStatus;
        _onDiagnosticsChanged = onDiagnosticsChanged;
        _writeLoop = WriteLoopAsync(_stop.Token);
        _stdoutLoop = ReadStdoutLoopAsync(_stop.Token);
        _stderrLoop = ReadStderrLoopAsync(_stop.Token);
    }

    internal int? ProcessId
    {
        get
        {
            try { return _process.HasExited ? null : _process.Id; }
            catch (InvalidOperationException) { return null; }
        }
    }

    internal bool IsAlive
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            try { return !_process.HasExited; }
            catch (InvalidOperationException) { return false; }
        }
    }

    internal string Root => _root;
    internal string LanguageId => _server.Spec.LanguageId;
    internal string CanonicalLanguage => _server.Spec.CanonicalLanguage;
    internal string ServerBucket => _server.Spec.ServerBucket;
    internal string ServerName => _server.Spec.ServerName;
    internal IReadOnlyList<string> SemanticTokenTypes => _semanticTokenTypes;

    internal int OpenDocumentCount
    {
        get { lock (_stateGate) return _documents.Count; }
    }

    internal static async Task<LspConnection> StartAsync(
        ResolvedLspServer server,
        string root,
        Action<string, string, string, string?> onStatus,
        Action<string> onDiagnosticsChanged,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo
        {
            FileName = server.Command,
            WorkingDirectory = root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in server.Args)
            psi.ArgumentList.Add(arg);
        if (server.Spec.CanonicalLanguage == "csharp" &&
            (server.Command.EndsWith("Microsoft.CodeAnalysis.LanguageServer", StringComparison.Ordinal) ||
             server.Command.EndsWith("roslyn-language-server", StringComparison.Ordinal)))
        {
            psi.ArgumentList.Add("--clientProcessId");
            psi.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var logDir = Path.Combine(Path.GetTempPath(), "assembly-roslyn-logs");
            Directory.CreateDirectory(logDir);
            psi.ArgumentList.Add("--extensionLogDirectory");
            psi.ArgumentList.Add(logDir);
        }
        psi.Environment["PATH"] = LspServerDiscovery.BuildChildPathEnv(root);

        var process = new Process { StartInfo = psi };
        if (!process.Start())
            throw new InvalidOperationException($"Could not start {server.Spec.ServerName}.");

        var connection = new LspConnection(process, server, root, onStatus, onDiagnosticsChanged);
        try
        {
            connection.Report("starting", $"Starting {server.Spec.ServerName}.");
            await connection.InitializeAsync(ct);
            connection.Report("ready", null);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task InitializeAsync(CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var frame = LspProtocol.BuildJsonFrame(w => LspProtocol.WriteInitializeRequest(w, id, _root));
        var response = await SendRawRequestAsync(id, frame, RequestTimeout, ct);
        if (response.TryGetProperty("error", out var error))
            throw new InvalidOperationException($"Language server initialize failed: {error}");

        (_usesIncrementalSync, _semanticTokenTypes, _hasDiagnosticProvider, _diagnosticIdentifier) =
            LspProtocol.ParseInitializeCapabilities(response);

        var initialized = LspProtocol.BuildJsonFrame(w =>
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WriteString("method", "initialized");
            w.WritePropertyName("params");
            w.WriteStartObject();
            w.WriteEndObject();
            w.WriteEndObject();
        });
        _writeQueue.Writer.TryWrite(initialized);
        if (_server.Spec.CanonicalLanguage == "csharp")
            QueueCsharpWorkspaceOpen();
    }

    private void QueueCsharpWorkspaceOpen()
    {
        try
        {
            var sln = FindShallowFiles(_root, ".sln", ".slnx", maxDepth: 2, limit: 1);
            if (sln.Count > 0)
            {
                var uri = LspProtocol.PathToFileUri(sln[0]);
                _writeQueue.Writer.TryWrite(LspProtocol.BuildJsonFrame(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("jsonrpc", "2.0");
                    w.WriteString("method", "solution/open");
                    w.WritePropertyName("params");
                    w.WriteStartObject();
                    w.WriteString("solution", uri);
                    w.WriteEndObject();
                    w.WriteEndObject();
                }));
                return;
            }
            var projects = FindShallowFiles(_root, ".csproj", null, maxDepth: 2, limit: 32);
            if (projects.Count > 0)
            {
                _writeQueue.Writer.TryWrite(LspProtocol.BuildJsonFrame(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("jsonrpc", "2.0");
                    w.WriteString("method", "project/open");
                    w.WritePropertyName("params");
                    w.WriteStartObject();
                    w.WritePropertyName("projects");
                    w.WriteStartArray();
                    foreach (var proj in projects) w.WriteStringValue(LspProtocol.PathToFileUri(proj));
                    w.WriteEndArray();
                    w.WriteEndObject();
                    w.WriteEndObject();
                }));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static List<string> FindShallowFiles(string root, string extA, string? extB, int maxDepth, int limit)
    {
        var found = new List<string>();
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));
        while (queue.Count > 0 && found.Count < limit)
        {
            var (dir, depth) = queue.Dequeue();
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                if (file.EndsWith(extA, StringComparison.OrdinalIgnoreCase) ||
                    (extB is not null && file.EndsWith(extB, StringComparison.OrdinalIgnoreCase)))
                {
                    found.Add(file);
                    if (found.Count >= limit) break;
                }
            }
            if (depth >= maxDepth || found.Count >= limit) continue;
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (name is ".git" or "node_modules" or "bin" or "obj" or "target") continue;
                queue.Enqueue((sub, depth + 1));
            }
        }
        return found;
    }

    internal Task<string> EnsureDocumentOpenAsync(SourceLspPreviewDto preview, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var uri = LspProtocol.PathToFileUri(preview.Path);
        byte[]? frame = null;

        lock (_stateGate)
        {
            if (!_documents.TryGetValue(uri, out var open))
            {
                var docLanguageId = LspServerDiscovery.LspLanguageIdForDocument(preview.Path, preview.Language, _server.Spec.LanguageId);
                _documents[uri] = new OpenDocument(1, preview.Content);
                frame = LspProtocol.BuildJsonFrame(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("jsonrpc", "2.0");
                    w.WriteString("method", "textDocument/didOpen");
                    w.WritePropertyName("params");
                    w.WriteStartObject();
                    w.WritePropertyName("textDocument");
                    w.WriteStartObject();
                    w.WriteString("uri", uri);
                    w.WriteString("languageId", docLanguageId);
                    w.WriteNumber("version", 1);
                    w.WriteString("text", preview.Content);
                    w.WriteEndObject();
                    w.WriteEndObject();
                    w.WriteEndObject();
                });
            }
            else if (!string.Equals(open.Content, preview.Content, StringComparison.Ordinal))
            {
                var nextVersion = open.Version + 1;
                var prevEnd = LspProtocol.DocumentEndPosition(open.Content);
                _documents[uri] = new OpenDocument(nextVersion, preview.Content);
                frame = LspProtocol.BuildJsonFrame(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("jsonrpc", "2.0");
                    w.WriteString("method", "textDocument/didChange");
                    w.WritePropertyName("params");
                    w.WriteStartObject();
                    w.WritePropertyName("textDocument");
                    w.WriteStartObject();
                    w.WriteString("uri", uri);
                    w.WriteNumber("version", nextVersion);
                    w.WriteEndObject();
                    w.WritePropertyName("contentChanges");
                    w.WriteStartArray();
                    w.WriteStartObject();
                    if (_usesIncrementalSync)
                    {
                        w.WritePropertyName("range");
                        w.WriteStartObject();
                        w.WritePropertyName("start");
                        w.WriteStartObject();
                        w.WriteNumber("line", 0);
                        w.WriteNumber("character", 0);
                        w.WriteEndObject();
                        w.WritePropertyName("end");
                        w.WriteStartObject();
                        w.WriteNumber("line", prevEnd.Line);
                        w.WriteNumber("character", prevEnd.Character);
                        w.WriteEndObject();
                        w.WriteEndObject();
                    }
                    w.WriteString("text", preview.Content);
                    w.WriteEndObject();
                    w.WriteEndArray();
                    w.WriteEndObject();
                    w.WriteEndObject();
                });
            }
        }

        if (frame is not null) _writeQueue.Writer.TryWrite(frame);
        return Task.FromResult(uri);
    }

    internal bool CloseDocument(string path)
    {
        var uri = LspProtocol.PathToFileUri(path);
        byte[]? frame;
        var clearedDiagnostics = false;
        lock (_stateGate)
        {
            if (!_documents.Remove(uri)) return false;
            clearedDiagnostics = _diagnosticsByUri.Remove(uri);
            frame = LspProtocol.BuildJsonFrame(w =>
            {
                w.WriteStartObject();
                w.WriteString("jsonrpc", "2.0");
                w.WriteString("method", "textDocument/didClose");
                w.WritePropertyName("params");
                w.WriteStartObject();
                w.WritePropertyName("textDocument");
                w.WriteStartObject();
                w.WriteString("uri", uri);
                w.WriteEndObject();
                w.WriteEndObject();
                w.WriteEndObject();
            });
        }
        _writeQueue.Writer.TryWrite(frame);
        if (clearedDiagnostics) _onDiagnosticsChanged(_root);
        return true;
    }

    internal async Task<JsonElement?> SendRequestAsync(string method, Action<Utf8JsonWriter> writeParams, CancellationToken ct, TimeSpan? timeout = null)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var id = Interlocked.Increment(ref _nextId);
            var frame = LspProtocol.BuildJsonFrame(w =>
            {
                w.WriteStartObject();
                w.WriteString("jsonrpc", "2.0");
                w.WriteNumber("id", id);
                w.WriteString("method", method);
                w.WritePropertyName("params");
                writeParams(w);
                w.WriteEndObject();
            });
            var response = await SendRawRequestAsync(id, frame, timeout ?? RequestTimeout, ct);
            if (response.TryGetProperty("error", out var error))
            {
                // Roslyn returns -32800 (RequestCancelled) while swapping workspace snapshots on initial load.
                if (attempt == 0 && error.ValueKind == JsonValueKind.Object &&
                    error.TryGetProperty("code", out var codeEl) && codeEl.TryGetInt32(out var code) && code == -32800)
                {
                    await Task.Delay(180, ct);
                    continue;
                }
                return null;
            }
            if (response.TryGetProperty("result", out var result) && result.ValueKind != JsonValueKind.Null)
                return result;
            return null;
        }
        return null;
    }

    internal async Task<IReadOnlyList<SourceDiagnosticDto>> ReadFileDiagnosticsAsync(SourceLspPreviewDto preview, CancellationToken ct)
    {
        var uri = LspProtocol.PathToFileUri(preview.Path);
        long beforeCount;
        bool supportsPull;
        bool pushObserved;
        lock (_stateGate)
        {
            beforeCount = _publishCountByUri.GetValueOrDefault(uri);
            supportsPull = _hasDiagnosticProvider || _dynamicDiagnosticIdentifiers.Count > 0 || !string.IsNullOrEmpty(_diagnosticIdentifier);
            pushObserved = _hasReceivedPushDiagnostics;
        }

        await EnsureDocumentOpenAsync(preview, ct);

        var pushWait = supportsPull && !pushObserved ? TimeSpan.FromMilliseconds(150) : DiagnosticsWaitTimeout;
        var fresh = await WaitForFreshDiagnosticsAsync(uri, beforeCount, ct, pushWait);
        if (fresh is not null) return fresh;

        lock (_stateGate) pushObserved = _hasReceivedPushDiagnostics;
        var cached = PublishedDiagnosticsForUri(uri);
        if ((!supportsPull || pushObserved) && cached.Count > 0) return cached;

        var (pulledAny, merged) = await PullDiagnosticsForUriAsync(uri, ct);
        if (pulledAny)
        {
            if (RecordPulledDiagnostics(uri, merged)) _onDiagnosticsChanged(_root);
            return merged;
        }
        return cached;
    }

    internal async Task RefreshOpenPullDiagnosticsAsync(CancellationToken ct)
    {
        string[] uris;
        lock (_stateGate)
        {
            var supportsPull = _hasDiagnosticProvider || _dynamicDiagnosticIdentifiers.Count > 0 || !string.IsNullOrEmpty(_diagnosticIdentifier);
            if (!supportsPull || _hasReceivedPushDiagnostics || _documents.Count == 0) return;
            uris = _documents.Keys.Take(8).ToArray();
        }
        var anyChanged = false;
        foreach (var uri in uris)
        {
            var (pulledAny, merged) = await PullDiagnosticsForUriAsync(uri, ct);
            if (pulledAny && RecordPulledDiagnostics(uri, merged)) anyChanged = true;
        }
        if (anyChanged) _onDiagnosticsChanged(_root);
    }

    private async Task<(bool PulledAny, List<SourceDiagnosticDto> Diagnostics)> PullDiagnosticsForUriAsync(string uri, CancellationToken ct)
    {
        var identifiers = SnapshotPullDiagnosticIdentifiers();
        var merged = new List<SourceDiagnosticDto>();
        var seen = new HashSet<(int, int, string, string)>();
        var pulledAny = false;

        foreach (var identifier in identifiers)
        {
            ct.ThrowIfCancellationRequested();
            JsonElement? pull;
            try
            {
                pull = await SendRequestAsync("textDocument/diagnostic", w =>
                {
                    w.WriteStartObject();
                    w.WritePropertyName("textDocument");
                    w.WriteStartObject();
                    w.WriteString("uri", uri);
                    w.WriteEndObject();
                    if (!string.IsNullOrEmpty(identifier))
                        w.WriteString("identifier", identifier);
                    w.WriteEndObject();
                }, ct, PullDiagnosticsTimeout);
            }
            catch (Exception error) when (error is TimeoutException or InvalidOperationException)
            {
                continue;
            }

            if (pull is { ValueKind: JsonValueKind.Object } result && result.TryGetProperty("items", out var itemsEl))
            {
                pulledAny = true;
                foreach (var diag in LspResponseParsers.ParseDiagnosticsArray(itemsEl, uri))
                {
                    if (seen.Add((diag.Line, diag.Column, diag.Severity, diag.Message)))
                        merged.Add(diag);
                }
            }
        }
        return (pulledAny, merged);
    }

    private bool RecordPulledDiagnostics(string uri, List<SourceDiagnosticDto> merged)
    {
        lock (_stateGate)
        {
            var had = _diagnosticsByUri.TryGetValue(uri, out var prev) ? prev.Count : -1;
            if (merged.Count == 0 && had <= 0) return false;
            _diagnosticsByUri[uri] = merged;
            _publishCountByUri[uri] = _publishCountByUri.GetValueOrDefault(uri) + 1;
            return true;
        }
    }

    private IReadOnlyList<string?> SnapshotPullDiagnosticIdentifiers()
    {
        lock (_stateGate)
        {
            if (_dynamicDiagnosticIdentifiers.Count > 0)
                return _dynamicDiagnosticIdentifiers.Cast<string?>().ToArray();
        }
        return [_diagnosticIdentifier];
    }

    internal IReadOnlyDictionary<string, IReadOnlyList<SourceDiagnosticDto>> SnapshotPublishedDiagnostics()
    {
        lock (_stateGate)
            return new Dictionary<string, IReadOnlyList<SourceDiagnosticDto>>(_diagnosticsByUri, StringComparer.Ordinal);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Volatile.Write(ref _reporting, 0);

        var shutdownId = Interlocked.Increment(ref _nextId);
        _writeQueue.Writer.TryWrite(LspProtocol.BuildJsonFrame(w =>
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WriteNumber("id", shutdownId);
            w.WriteString("method", "shutdown");
            w.WriteEndObject();
        }));
        _writeQueue.Writer.TryWrite(LspProtocol.BuildJsonFrame(w =>
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WriteString("method", "exit");
            w.WriteEndObject();
        }));
        _writeQueue.Writer.TryComplete();

        try
        {
            using var grace = new CancellationTokenSource(ShutdownGrace);
            await _writeLoop.WaitAsync(grace.Token);
            if (!_process.HasExited)
                await _process.WaitForExitAsync(grace.Token);
        }
        catch (Exception error) when (error is OperationCanceledException or InvalidOperationException or IOException)
        {
        }

        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                using var killWait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _process.WaitForExitAsync(killWait.Token);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
        }

        await _stop.CancelAsync();
        FailPending("Language server disposed.");

        try { await Task.WhenAll(_writeLoop, _stdoutLoop, _stderrLoop); }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { }

        _stop.Dispose();
        _process.Dispose();
    }
}
