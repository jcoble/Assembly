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
    internal static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxIdleTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
    private const int MaxPushedDiagnosticsPerRoot = 500;

    internal static string LspStatusKey(string? machine, string languageId, string root) =>
        $"{(string.IsNullOrWhiteSpace(machine) ? "local" : machine)}:{languageId}:{root}";

    internal static string DiagnosticsKey(string? machine, string root) =>
        $"{(string.IsNullOrWhiteSpace(machine) ? "local" : machine)}:{root}";

    private readonly Func<string, bool> _isLanguageAllowed;
    private readonly ITopics? _topics;
    private readonly Func<string, string?, ResolvedLspServer?> _resolveServer;
    private readonly TextWriter _log;
    private readonly TimeProvider _time;
    private readonly TimeSpan _idleTimeout;

    private readonly Lock _gate = new();
    private readonly Dictionary<(string ServerBucket, string Root), ConnectionEntry> _connections = [];
    private readonly HashSet<IdleRun> _idleRuns = [];
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _languageGates = new(StringComparer.Ordinal);
    private readonly HashSet<string> _disabledRoots = new(StringComparer.Ordinal);
    private readonly Dictionary<(string LanguageId, string Root), SourceLspStatusChangeDto> _statuses = [];
    private readonly Dictionary<string, long> _stopLanguageGenerations = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private long _stopAllGeneration;
    private int _disposed;

    public LspRuntime(
        Func<string, bool> isLanguageAllowed,
        ITopics? topics = null,
        Func<string, string?, ResolvedLspServer?>? serverResolver = null,
        TextWriter? log = null,
        TimeProvider? timeProvider = null,
        TimeSpan? idleTimeout = null)
    {
        var timeout = idleTimeout ?? DefaultIdleTimeout;
        if (timeout != Timeout.InfiniteTimeSpan && (timeout < TimeSpan.Zero || timeout > MaxIdleTimeout))
            throw new ArgumentOutOfRangeException(nameof(idleTimeout), timeout, "Idle timeout must be Timeout.InfiniteTimeSpan or between 0 and uint.MaxValue - 1 milliseconds.");

        _isLanguageAllowed = isLanguageAllowed;
        _topics = topics;
        _resolveServer = serverResolver ?? LspServerDiscovery.Resolve;
        _log = log ?? TextWriter.Null;
        _time = timeProvider ?? TimeProvider.System;
        _idleTimeout = timeout;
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
            var entry = await EnsureConnectionAsync(normalizedRoot, lang, pinActive: false, ct);
            if (entry is not null)
                startedLanguages.Add(entry.Connection.ServerBucket);
        }
        return new WarmLspResultDto(normalizedRoot, startedLanguages.Count, startedLanguages);
    }

    internal async Task<WorkspaceLanguageIntelligenceDto> SetWorkspaceIntelligenceAsync(
        string root, bool enabled, string? language, CancellationToken ct)
    {
        var keyRoot = LspServerDiscovery.KeyRoot(root);
        List<LspConnection> toStop = [];
        List<Task> drainTasks = [];
        List<IdleRun> evictingRuns = [];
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
                    CancelIdleLocked(kv.Value);
                    toStop.Add(kv.Value.Connection);
                }
                CollectAndCancelIdleRunsLocked(run => run.Root == keyRoot, drainTasks, evictingRuns);
            }
        }

        if (!enabled)
        {
            await DisposeAndDrainStoppedAsync(
                toStop,
                drainTasks,
                evictingRuns,
                static _ => "Language intelligence is off for this workspace.");
        }

        if (enabled && !string.IsNullOrWhiteSpace(language))
            await EnsureConnectionAsync(keyRoot, language, pinActive: false, ct);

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

        var entry = await EnsureConnectionAsync(keyRoot, "csharp", pinActive: false, ct);
        var conn = entry?.Connection;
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
        List<LspConnection> stopping = [];
        List<Task> drainTasks = [];
        List<IdleRun> evictingRuns = [];
        lock (_gate)
        {
            _stopAllGeneration++;
            foreach (var entry in _connections.Values)
            {
                CancelIdleLocked(entry);
                stopping.Add(entry.Connection);
            }
            _connections.Clear();
            CollectAndCancelIdleRunsLocked(_ => true, drainTasks, evictingRuns);
        }
        await DisposeAndDrainStoppedAsync(
            stopping,
            drainTasks,
            evictingRuns,
            static _ => "Language servers are switched off in Settings.");
        return stopping.Count;
    }

    public async Task<int> StopLanguageAsync(string canonicalLanguage, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        List<LspConnection> stopping = [];
        List<Task> drainTasks = [];
        List<IdleRun> evictingRuns = [];
        lock (_gate)
        {
            IncrementStopLanguageGenerationLocked(canonicalLanguage);
            var matched = _connections.Where(kv => kv.Value.Connection.CanonicalLanguage == canonicalLanguage).ToArray();
            foreach (var kv in matched)
            {
                _connections.Remove(kv.Key);
                CancelIdleLocked(kv.Value);
                stopping.Add(kv.Value.Connection);
            }
            CollectAndCancelIdleRunsLocked(run => run.CanonicalLanguage == canonicalLanguage, drainTasks, evictingRuns);
        }
        await DisposeAndDrainStoppedAsync(
            stopping,
            drainTasks,
            evictingRuns,
            static serverName => $"The {serverName} language server is switched off in Settings.");
        return stopping.Count;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _shutdown.Cancel();
        List<LspConnection> stopping = [];
        List<Task> drainTasks = [];
        lock (_gate)
        {
            _stopAllGeneration++;
            foreach (var entry in _connections.Values)
            {
                CancelIdleLocked(entry);
                stopping.Add(entry.Connection);
            }
            _connections.Clear();
            CollectAndCancelIdleRunsLocked(_ => true, drainTasks, evictingRuns: null);
        }
        foreach (var conn in stopping)
            await conn.DisposeAsync();
        if (drainTasks.Count > 0)
            await Task.WhenAll(drainTasks);
        // Do not dispose SemaphoreSlim instances while concurrent EnsureConnectionAsync callers may
        // still be unwinding their finally { langGate.Release(); }; they hold no OS wait handles.
        _languageGates.Clear();
    }

    private async Task<ConnectionEntry?> EnsureConnectionAsync(string root, string language, bool pinActive, CancellationToken ct)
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
            if (Volatile.Read(ref _disposed) != 0 || !_isLanguageAllowed(spec.CanonicalLanguage) || _disabledRoots.Contains(normalizedRoot))
                return null;
            if (_connections.TryGetValue(key, out var existing) && existing.Connection.IsAlive)
            {
                AcquireOrRefreshLocked(key, existing, pinActive);
                return existing;
            }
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
            LspConnection? deadExisting = null;
            List<Task> bucketDrainTasks = [];
            long stopAllGen;
            long stopLangGen;
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0 || !_isLanguageAllowed(spec.CanonicalLanguage) || _disabledRoots.Contains(normalizedRoot))
                    return null;

                if (_connections.TryGetValue(key, out var existing))
                {
                    if (existing.Connection.IsAlive)
                    {
                        AcquireOrRefreshLocked(key, existing, pinActive);
                        return existing;
                    }
                    _connections.Remove(key);
                    CancelIdleLocked(existing);
                    deadExisting = existing.Connection;
                }

                stopAllGen = _stopAllGeneration;
                stopLangGen = GetStopLanguageGenerationLocked(spec.CanonicalLanguage);
                foreach (var run in _idleRuns)
                {
                    if (run.ServerBucket == spec.ServerBucket && (run.IsEvicting || run.Cts.IsCancellationRequested))
                        bucketDrainTasks.Add(run.Task);
                }
            }

            if (deadExisting is not null)
                await deadExisting.DisposeAsync();
            if (bucketDrainTasks.Count > 0)
            {
                try
                {
                    await Task.WhenAll(bucketDrainTasks).WaitAsync(linked.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return null;
                }
            }

            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0 ||
                    !_isLanguageAllowed(spec.CanonicalLanguage) ||
                    _disabledRoots.Contains(normalizedRoot) ||
                    _stopAllGeneration != stopAllGen ||
                    GetStopLanguageGenerationLocked(spec.CanonicalLanguage) != stopLangGen)
                    return null;
            }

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

            ConnectionEntry? entry = null;
            List<LspConnection> evicted = [];
            List<Task> evictedIdleTasks = [];
            string? disabledDetail = null;
            lock (_gate)
            {
                var disposed = Volatile.Read(ref _disposed) != 0;
                var disallowed = !_isLanguageAllowed(spec.CanonicalLanguage);
                var workspaceDisabled = _disabledRoots.Contains(normalizedRoot);
                var stopAllChanged = _stopAllGeneration != stopAllGen;
                var stopLangChanged = GetStopLanguageGenerationLocked(spec.CanonicalLanguage) != stopLangGen;

                if (disposed || disallowed || workspaceDisabled || stopAllChanged || stopLangChanged)
                {
                    if (!disposed)
                    {
                        disabledDetail = workspaceDisabled
                            ? "Language intelligence is off for this workspace."
                            : stopAllChanged
                                ? "Language servers are switched off in Settings."
                                : $"The {started.ServerName} language server is switched off in Settings.";
                    }
                }
                else
                {
                    var evictedRoots = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var old in _connections.Where(kv => kv.Key.ServerBucket == spec.ServerBucket && kv.Key.Root != normalizedRoot).ToArray())
                    {
                        _connections.Remove(old.Key);
                        CancelIdleLocked(old.Value);
                        evictedRoots.Add(old.Key.Root);
                        evicted.Add(old.Value.Connection);
                    }
                    if (evictedRoots.Count > 0)
                        CollectAndCancelIdleRunsLocked(run => run.ServerBucket == spec.ServerBucket && evictedRoots.Contains(run.Root), evictedIdleTasks, evictingRuns: null);

                    entry = new ConnectionEntry(started) { ActiveOperations = pinActive ? 1 : 0 };
                    _connections[key] = entry;
                    if (!pinActive)
                        RefreshIdleLocked(key, entry);
                }
            }

            if (entry is null)
            {
                await started.DisposeAsync();
                if (disabledDetail is not null && Volatile.Read(ref _disposed) == 0)
                {
                    PublishStatus(normalizedRoot, started.LanguageId, "disabled", disabledDetail);
                    PublishDiagnostics(normalizedRoot);
                }
                return null;
            }

            try
            {
                if (evictedIdleTasks.Count > 0)
                    await Task.WhenAll(evictedIdleTasks);
                foreach (var old in evicted)
                {
                    await old.DisposeAsync();
                    if (Volatile.Read(ref _disposed) == 0)
                    {
                        PublishStatus(old.Root, old.LanguageId, "not-running", "Released when switching to another workspace.");
                        PublishDiagnostics(old.Root);
                    }
                }
                return entry;
            }
            catch
            {
                if (pinActive)
                    ReleaseActiveOperation(key, entry);
                throw;
            }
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
                .Select(kv => kv.Value.Connection.ProcessId)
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
