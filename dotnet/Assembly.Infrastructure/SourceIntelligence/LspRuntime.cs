using System.Collections.Concurrent;
using System.Text.Json;
using Assembly.Application.Common.Topics;

namespace Assembly.Infrastructure.SourceIntelligence;

/// <summary>
/// Manages running LSP child processes (max 1 workspace per canonical language), respects Backend 1B
/// global and per-language toggles plus per-workspace intelligence mode, pushes status and diagnostic
/// deltas to <see cref="ITopics"/>, and guarantees zero leaked child processes on disable or shutdown.
/// </summary>
internal sealed partial class LspRuntime : ILanguageServerRuntime, IAsyncDisposable
{
    internal const string LspStatusTopic = "sourceIntelligence-lspStatus";
    internal const string DiagnosticsTopic = "sourceIntelligence-diagnostics";
    private const int MaxPushedDiagnosticsPerRoot = 500;

    internal static string LspStatusKey(string? machine, string languageId, string root) =>
        $"{(string.IsNullOrWhiteSpace(machine) ? "local" : machine)}:{languageId}:{root}";

    internal static string DiagnosticsKey(string? machine, string root) =>
        $"{(string.IsNullOrWhiteSpace(machine) ? "local" : machine)}:{root}";

    private readonly Func<string, bool> _isLanguageAllowed;
    private readonly ITopics? _topics;
    private readonly Func<string, string?, ResolvedLspServer?> _resolveServer;
    private readonly TextWriter _log;

    private readonly Lock _gate = new();
    private readonly Dictionary<(string ServerBucket, string Root), LspConnection> _connections = [];
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _languageGates = new(StringComparer.Ordinal);
    private readonly HashSet<string> _disabledRoots = new(StringComparer.Ordinal);
    private readonly Dictionary<(string LanguageId, string Root), SourceLspStatusChangeDto> _statuses = [];
    private readonly CancellationTokenSource _shutdown = new();
    private int _disposed;

    public LspRuntime(
        Func<string, bool> isLanguageAllowed,
        ITopics? topics = null,
        Func<string, string?, ResolvedLspServer?>? serverResolver = null,
        TextWriter? log = null)
    {
        _isLanguageAllowed = isLanguageAllowed;
        _topics = topics;
        _resolveServer = serverResolver ?? LspServerDiscovery.Resolve;
        _log = log ?? TextWriter.Null;
    }

    internal int RunningCount
    {
        get { lock (_gate) return _connections.Count; }
    }

    internal IReadOnlyList<SourceLspStatusChangeDto> SnapshotStatuses()
    {
        lock (_gate) return [.. _statuses.Values];
    }

    internal IReadOnlyList<SourceDiagnosticsUpdateDto> SnapshotDiagnosticsUpdates()
    {
        string[] roots;
        lock (_gate) roots = _connections.Keys.Select(k => k.Root).Distinct(StringComparer.Ordinal).ToArray();
        var list = new List<SourceDiagnosticsUpdateDto>(roots.Length);
        foreach (var root in roots)
            list.Add(new SourceDiagnosticsUpdateDto(root, CollectDiagnosticsForRoot(root)));
        return list;
    }

    internal SourceLspStatusDto ReadStatus(string root, string language)
    {
        var spec = LspServerDiscovery.SpecForLanguage(language);
        if (spec is null)
            return new SourceLspStatusDto(language, language, false, "unknown", "", [], $"Unsupported language: {language}", "not-running", $"No language server is configured for {language}.");

        var normalizedRoot = LspServerDiscovery.NormalizeRoot(root);
        var keyRoot = normalizedRoot ?? LspServerDiscovery.KeyRoot(root);
        var resolved = _resolveServer(language, normalizedRoot);
        var available = resolved is not null;
        var allowed = _isLanguageAllowed(spec.CanonicalLanguage);
        bool workspaceDisabled;
        SourceLspStatusChangeDto? recorded;
        lock (_gate)
        {
            workspaceDisabled = _disabledRoots.Contains(keyRoot);
            _statuses.TryGetValue((spec.LanguageId, keyRoot), out recorded);
        }

        string state;
        string? detail;
        string? reason = null;
        if (!allowed)
        {
            state = "disabled";
            detail = $"The {spec.ServerName} language server is switched off in Settings.";
            reason = detail;
        }
        else if (normalizedRoot is null)
        {
            state = "not-running";
            reason = "Project root is not a directory";
            detail = "The folder this was asked about is not a folder on disk.";
        }
        else if (!available)
        {
            state = "not-running";
            reason = $"{spec.Command} is not installed or not on PATH";
            detail = $"{spec.Command} is not installed, or it is not on the search path.";
        }
        else if (workspaceDisabled)
        {
            state = "disabled";
            detail = "Language intelligence is off for this workspace. Files open with colouring only.";
        }
        else if (recorded is not null)
        {
            state = recorded.State;
            detail = recorded.Detail ?? DefaultDetail(spec.ServerName, state);
        }
        else
        {
            state = "not-running";
            detail = DefaultDetail(spec.ServerName, state);
        }

        return new SourceLspStatusDto(
            language,
            spec.LanguageId,
            available,
            resolved?.Spec.ServerName ?? spec.ServerName,
            resolved?.Command ?? spec.Command,
            resolved?.Args ?? spec.Args,
            reason,
            state,
            detail);
    }

    internal async Task<WarmLspResultDto> WarmAsync(string root, string? language, CancellationToken ct)
    {
        var normalizedRoot = LspServerDiscovery.NormalizeRoot(root);
        if (normalizedRoot is null)
            return new WarmLspResultDto(LspServerDiscovery.KeyRoot(root), 0, []);

        IReadOnlyList<string> candidates = !string.IsNullOrWhiteSpace(language)
            ? [language.Trim()]
            : LspServerDiscovery.DetectWorkspaceLanguages(normalizedRoot);

        var startedLanguages = new List<string>();
        foreach (var lang in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var conn = await EnsureConnectionAsync(normalizedRoot, lang, ct);
            if (conn is not null)
                startedLanguages.Add(conn.ServerBucket);
        }
        return new WarmLspResultDto(normalizedRoot, startedLanguages.Count, startedLanguages);
    }

    internal async Task<WorkspaceLanguageIntelligenceDto> SetWorkspaceIntelligenceAsync(
        string root, bool enabled, string? language, CancellationToken ct)
    {
        var keyRoot = LspServerDiscovery.KeyRoot(root);
        List<LspConnection> toStop = [];
        lock (_gate)
        {
            if (enabled)
            {
                _disabledRoots.Remove(keyRoot);
            }
            else
            {
                _disabledRoots.Add(keyRoot);
                foreach (var kv in _connections.Where(k => k.Key.Root == keyRoot).ToArray())
                {
                    _connections.Remove(kv.Key);
                    toStop.Add(kv.Value);
                }
            }
        }

        foreach (var conn in toStop)
        {
            await conn.DisposeAsync();
            PublishStatus(keyRoot, conn.LanguageId, "disabled", "Language intelligence is off for this workspace.");
        }
        if (toStop.Count > 0)
            PublishDiagnostics(keyRoot);

        if (enabled && !string.IsNullOrWhiteSpace(language))
            await EnsureConnectionAsync(keyRoot, language, ct);

        var pids = PidsForRoot(keyRoot);
        var message = enabled
            ? pids.Count > 0
                ? $"Language intelligence is on ({pids.Count} server running)."
                : "Language intelligence is on for this workspace."
            : toStop.Count > 0
                ? $"Language intelligence is off and {toStop.Count} language server(s) stopped."
                : "Language intelligence is off for this workspace.";

        return new WorkspaceLanguageIntelligenceDto(keyRoot, enabled, pids.Count, toStop.Count, pids, message);
    }

    internal async Task<CsharpLanguageServerDto> EnsureCsharpLanguageServerAsync(string root, CancellationToken ct)
    {
        var normalizedRoot = LspServerDiscovery.NormalizeRoot(root);
        var keyRoot = normalizedRoot ?? LspServerDiscovery.KeyRoot(root);
        var hasMarkers = normalizedRoot is not null && LspServerDiscovery.WorkspaceHasCsharpProjectMarker(normalizedRoot);
        var status = ReadStatus(keyRoot, "csharp");

        if (!hasMarkers || !_isLanguageAllowed("csharp") || !status.Available || IsWorkspaceDisabled(keyRoot))
        {
            var detail = !hasMarkers
                ? "No C# solution or project file (.sln, .slnx, .csproj) was found in this workspace."
                : status.Detail;
            return new CsharpLanguageServerDto(keyRoot, status.Available, false, hasMarkers, status.ServerName, status.State, detail, null);
        }

        var conn = await EnsureConnectionAsync(keyRoot, "csharp", ct);
        var updated = ReadStatus(keyRoot, "csharp");
        return new CsharpLanguageServerDto(
            keyRoot,
            updated.Available,
            conn is { IsAlive: true },
            hasMarkers,
            updated.ServerName,
            updated.State,
            updated.Detail,
            conn?.ProcessId);
    }

    public async Task<int> StopAllAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        List<LspConnection> stopping;
        lock (_gate)
        {
            stopping = [.. _connections.Values];
            _connections.Clear();
        }
        var roots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var conn in stopping)
        {
            roots.Add(conn.Root);
            await conn.DisposeAsync();
            PublishStatus(conn.Root, conn.LanguageId, "disabled", "Language servers are switched off in Settings.");
        }
        foreach (var root in roots) PublishDiagnostics(root);
        return stopping.Count;
    }

    public async Task<int> StopLanguageAsync(string canonicalLanguage, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        List<LspConnection> stopping;
        lock (_gate)
        {
            var matched = _connections.Where(kv => kv.Value.CanonicalLanguage == canonicalLanguage).ToArray();
            stopping = matched.Select(kv => kv.Value).ToList();
            foreach (var kv in matched) _connections.Remove(kv.Key);
        }
        var roots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var conn in stopping)
        {
            roots.Add(conn.Root);
            await conn.DisposeAsync();
            PublishStatus(conn.Root, conn.LanguageId, "disabled", $"The {conn.ServerName} language server is switched off in Settings.");
        }
        foreach (var root in roots) PublishDiagnostics(root);
        return stopping.Count;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _shutdown.Cancel();
        List<LspConnection> stopping;
        lock (_gate)
        {
            stopping = [.. _connections.Values];
            _connections.Clear();
        }
        foreach (var conn in stopping)
            await conn.DisposeAsync();
        // Do not dispose SemaphoreSlim instances while concurrent EnsureConnectionAsync callers may
        // still be unwinding their finally { langGate.Release(); }; they hold no OS wait handles.
        _languageGates.Clear();
    }

    private async Task<LspConnection?> EnsureConnectionAsync(string root, string language, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0) return null;
        var spec = LspServerDiscovery.SpecForLanguage(language);
        if (spec is null) return null;
        if (!_isLanguageAllowed(spec.CanonicalLanguage)) return null;
        var normalizedRoot = LspServerDiscovery.NormalizeRoot(root);
        if (normalizedRoot is null || IsWorkspaceDisabled(normalizedRoot)) return null;

        var key = (spec.ServerBucket, normalizedRoot);
        lock (_gate)
        {
            if (_connections.TryGetValue(key, out var existing) && existing.IsAlive)
                return existing;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        var langGate = _languageGates.GetOrAdd(spec.ServerBucket, _ => new SemaphoreSlim(1, 1));
        try
        {
            await langGate.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }

        try
        {
            if (Volatile.Read(ref _disposed) != 0 || !_isLanguageAllowed(spec.CanonicalLanguage) || IsWorkspaceDisabled(normalizedRoot))
                return null;

            LspConnection? deadExisting = null;
            lock (_gate)
            {
                if (_connections.TryGetValue(key, out var existing))
                {
                    if (existing.IsAlive) return existing;
                    _connections.Remove(key);
                    deadExisting = existing;
                }
            }
            if (deadExisting is not null)
                await deadExisting.DisposeAsync();

            var resolved = _resolveServer(language, normalizedRoot);
            if (resolved is null) return null;

            LspConnection started;
            try
            {
                started = await LspConnection.StartAsync(resolved, normalizedRoot, PublishStatus, PublishDiagnostics, linked.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                _log.WriteLine($"sourceIntelligence: {resolved.Spec.ServerName} failed to start for {normalizedRoot}: {error.Message}");
                PublishStatus(normalizedRoot, resolved.Spec.LanguageId, "not-running", error.Message);
                return null;
            }

            var keep = Volatile.Read(ref _disposed) == 0 && _isLanguageAllowed(spec.CanonicalLanguage) && !IsWorkspaceDisabled(normalizedRoot);
            if (!keep)
            {
                await started.DisposeAsync();
                return null;
            }

            List<LspConnection> evicted = [];
            lock (_gate)
            {
                foreach (var old in _connections.Where(kv => kv.Key.ServerBucket == spec.ServerBucket && kv.Key.Root != normalizedRoot).ToArray())
                {
                    _connections.Remove(old.Key);
                    evicted.Add(old.Value);
                }
                _connections[key] = started;
            }
            foreach (var old in evicted)
            {
                await old.DisposeAsync();
                PublishStatus(old.Root, old.LanguageId, "not-running", "Released when switching to another workspace.");
                PublishDiagnostics(old.Root);
            }
            return started;
        }
        finally
        {
            langGate.Release();
        }
    }

    private void PublishStatus(string root, string languageId, string state, string? detail)
    {
        var item = new SourceLspStatusChangeDto(root, languageId, state, detail);
        lock (_gate)
        {
            if (_statuses.TryGetValue((languageId, root), out var prev) &&
                prev.State == state && prev.Detail == detail)
                return;
            _statuses[(languageId, root)] = item;
        }
        _topics?.Publish(LspStatusTopic, LspStatusKey(machine: null, languageId, root),
            JsonSerializer.Serialize(item, SourceIntelligenceJson.Default.SourceLspStatusChangeDto));
    }

    private void PublishDiagnostics(string root)
    {
        var all = CollectDiagnosticsForRoot(root);
        var bounded = all.Count > MaxPushedDiagnosticsPerRoot ? all.Take(MaxPushedDiagnosticsPerRoot).ToArray() : all;
        var update = new SourceDiagnosticsUpdateDto(root, bounded);
        _topics?.Publish(DiagnosticsTopic, DiagnosticsKey(machine: null, root),
            JsonSerializer.Serialize(update, SourceIntelligenceJson.Default.SourceDiagnosticsUpdateDto));
    }

    private bool IsWorkspaceDisabled(string keyRoot)
    {
        lock (_gate) return _disabledRoots.Contains(keyRoot);
    }

    private IReadOnlyList<int> PidsForRoot(string keyRoot)
    {
        lock (_gate)
            return _connections.Where(kv => kv.Key.Root == keyRoot)
                .Select(kv => kv.Value.ProcessId)
                .Where(pid => pid is > 0)
                .Select(pid => pid!.Value)
                .ToArray();
    }

    private static string DefaultDetail(string serverName, string state) => state switch
    {
        "ready" => $"{serverName} has read the project and is answering questions.",
        "starting" => $"Starting {serverName}.",
        "indexing" => $"{serverName} is still reading the project.",
        _ => $"{serverName} has not been started yet. It starts when you open a file it understands."
    };
}
