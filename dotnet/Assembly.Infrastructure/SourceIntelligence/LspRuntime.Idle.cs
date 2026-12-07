namespace Assembly.Infrastructure.SourceIntelligence;

/// <summary>Bounded idle eviction, active-operation leases, and stop-generation tracking for <see cref="LspRuntime"/>.</summary>
internal sealed partial class LspRuntime
{
    private sealed class ConnectionEntry(LspConnection connection)
    {
        public LspConnection Connection { get; } = connection;
        public int ActiveOperations { get; set; }
        public IdleRun? CurrentIdle { get; set; }
    }

    private sealed class IdleRun(
        string serverBucket,
        string canonicalLanguage,
        string root,
        string languageId,
        string serverName,
        CancellationTokenSource cts)
    {
        public string ServerBucket { get; } = serverBucket;
        public string CanonicalLanguage { get; } = canonicalLanguage;
        public string Root { get; } = root;
        public string LanguageId { get; } = languageId;
        public string ServerName { get; } = serverName;
        public CancellationTokenSource Cts { get; } = cts;
        public Task Task { get; set; } = Task.CompletedTask;
        public bool IsEvicting { get; set; }
    }

    internal int ActiveIdleRunCount
    {
        get { lock (_gate) return _idleRuns.Count; }
    }

    internal async Task WaitForIdleRunsAsync(CancellationToken ct = default)
    {
        Task[] tasks;
        lock (_gate)
            tasks = _idleRuns.Select(r => r.Task).ToArray();
        if (tasks.Length > 0)
            await Task.WhenAll(tasks).WaitAsync(ct);
    }

    private long GetStopLanguageGenerationLocked(string canonicalLanguage) =>
        _stopLanguageGenerations.GetValueOrDefault(canonicalLanguage);

    private void IncrementStopLanguageGenerationLocked(string canonicalLanguage) =>
        _stopLanguageGenerations[canonicalLanguage] = GetStopLanguageGenerationLocked(canonicalLanguage) + 1;

    private void AcquireOrRefreshLocked((string ServerBucket, string Root) key, ConnectionEntry entry, bool pinActive)
    {
        if (pinActive)
        {
            entry.ActiveOperations++;
            CancelIdleLocked(entry);
        }
        else
        {
            RefreshIdleLocked(key, entry);
        }
    }

    private void ReleaseActiveOperation((string ServerBucket, string Root) key, ConnectionEntry entry)
    {
        lock (_gate)
        {
            if (entry.ActiveOperations > 0)
                entry.ActiveOperations--;
            RefreshIdleLocked(key, entry);
        }
    }

    private static void CancelIdleLocked(ConnectionEntry entry)
    {
        if (entry.CurrentIdle is not { } idle) return;
        entry.CurrentIdle = null;
        if (!idle.IsEvicting && !idle.Cts.IsCancellationRequested)
            idle.Cts.Cancel();
    }

    private void CollectAndCancelIdleRunsLocked(
        Func<IdleRun, bool> predicate,
        List<Task> drainTasks,
        List<IdleRun>? evictingRuns)
    {
        List<IdleRun> matched = [];
        foreach (var run in _idleRuns)
        {
            if (predicate(run))
                matched.Add(run);
        }

        foreach (var run in matched)
        {
            drainTasks.Add(run.Task);
            if (run.IsEvicting)
                evictingRuns?.Add(run);
            else if (!run.Cts.IsCancellationRequested)
                run.Cts.Cancel();
        }
    }

    private async Task DisposeAndDrainStoppedAsync(
        List<LspConnection> stopping,
        List<Task> drainTasks,
        List<IdleRun> evictingRuns,
        Func<string, string> disabledDetailForServer)
    {
        var roots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var conn in stopping)
        {
            roots.Add(conn.Root);
            await conn.DisposeAsync();
            if (Volatile.Read(ref _disposed) == 0)
                PublishStatus(conn.Root, conn.LanguageId, "disabled", disabledDetailForServer(conn.ServerName));
        }
        if (drainTasks.Count > 0)
            await Task.WhenAll(drainTasks);
        if (Volatile.Read(ref _disposed) == 0)
        {
            foreach (var run in evictingRuns)
            {
                roots.Add(run.Root);
                PublishStatus(run.Root, run.LanguageId, "disabled", disabledDetailForServer(run.ServerName));
            }
            foreach (var root in roots)
                PublishDiagnostics(root);
        }
    }

    private void RefreshIdleLocked((string ServerBucket, string Root) key, ConnectionEntry entry)
    {
        CancelIdleLocked(entry);
        if (Volatile.Read(ref _disposed) != 0 || _idleTimeout == Timeout.InfiniteTimeSpan)
            return;
        if (!_connections.TryGetValue(key, out var current) || !ReferenceEquals(current, entry))
            return;
        if (!entry.Connection.IsAlive || entry.ActiveOperations > 0 || entry.Connection.OpenDocumentCount > 0)
            return;

        var conn = entry.Connection;
        var run = new IdleRun(
            conn.ServerBucket,
            conn.CanonicalLanguage,
            conn.Root,
            conn.LanguageId,
            conn.ServerName,
            new CancellationTokenSource());
        entry.CurrentIdle = run;
        _idleRuns.Add(run);
        run.Task = RunIdleEvictionAsync(key, entry, run);
    }

    private async Task RunIdleEvictionAsync((string ServerBucket, string Root) key, ConnectionEntry entry, IdleRun run)
    {
        try
        {
            try
            {
                if (_idleTimeout == TimeSpan.Zero)
                    await Task.Yield();
                else
                    await Task.Delay(_idleTimeout, _time, run.Cts.Token);
            }
            catch (OperationCanceledException) when (run.Cts.IsCancellationRequested)
            {
                return;
            }

            LspConnection? conn;
            long stopAllGen;
            long stopLangGen;
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0 ||
                    run.Cts.IsCancellationRequested ||
                    !ReferenceEquals(entry.CurrentIdle, run) ||
                    !_connections.TryGetValue(key, out var current) ||
                    !ReferenceEquals(current, entry) ||
                    entry.ActiveOperations != 0 ||
                    entry.Connection.OpenDocumentCount != 0)
                {
                    return;
                }

                entry.CurrentIdle = null;
                _connections.Remove(key);
                run.IsEvicting = true;
                conn = entry.Connection;
                stopAllGen = _stopAllGeneration;
                stopLangGen = GetStopLanguageGenerationLocked(conn.CanonicalLanguage);
            }

            var wasAlive = conn.IsAlive;
            await conn.DisposeAsync();

            bool superseded;
            lock (_gate)
            {
                superseded = Volatile.Read(ref _disposed) != 0 ||
                    _disabledRoots.Contains(conn.Root) ||
                    !_isLanguageAllowed(conn.CanonicalLanguage) ||
                    _stopAllGeneration != stopAllGen ||
                    GetStopLanguageGenerationLocked(conn.CanonicalLanguage) != stopLangGen;
            }

            if (!superseded)
            {
                if (wasAlive)
                    PublishStatus(conn.Root, conn.LanguageId, "not-running", "Stopped after being idle with no open documents.");
                PublishDiagnostics(conn.Root);
            }
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(entry.CurrentIdle, run))
                    entry.CurrentIdle = null;
                _idleRuns.Remove(run);
            }
            run.Cts.Dispose();
        }
    }
}
