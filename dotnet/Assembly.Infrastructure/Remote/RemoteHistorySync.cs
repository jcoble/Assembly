using System.Net.WebSockets;
using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Application.Common.Topics;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Rows.History;
using Assembly.Domain.Rows;
using Assembly.Infrastructure.Engine;

namespace Assembly.Infrastructure.Remote;

/// <summary>
/// Owns background gzipped history downloads for remote sessions, mirroring old-app behavior:
/// pulls 512 KB gzipped chunks newest-first (with <c>tool_details</c>) into local SQLite <see cref="RemoteHistoryStore"/>,
/// marks a session <c>Ready</c> at 20% (<c>ceil(totalBytes / 5)</c>) while the rest finishes quietly in the background,
/// performs one gap verification pass on completion, and preserves cached rows across disconnects.
/// </summary>
internal sealed class RemoteHistorySync(
    RemoteHistoryStore store,
    ITopics topics,
    TimeProvider time,
    TextWriter log) : IHistoryDownloadController, IAsyncDisposable
{
    private readonly RemoteHistoryStore _store = store;
    private readonly ITopics _topics = topics;
    private readonly TimeProvider _time = time;
    private readonly TextWriter _log = log;
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Machine, string SessionId), DownloadJob> _jobs = [];
    private readonly CancellationTokenSource _disposing = new();
    private bool _disposed;

    internal RemoteHistoryStore Store => _store;

    private sealed class DownloadJob
    {
        internal required string Machine { get; init; }
        internal required string RouteMachine { get; init; }
        internal required string SessionId { get; init; }
        internal required CancellationTokenSource Stop { get; init; }
        internal TaskCompletionSource ReadySignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> StepSignal { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Work { get; set; } = Task.CompletedTask;
        internal HistoryDownloadProgress Current { get; set; } = null!;
        internal long? LowestSaved { get; set; }
        internal bool Active { get; set; } = true;
    }

    public HistoryDownloadProgress? GetProgress(string sessionId, string? machine = null)
    {
        lock (_gate)
        {
            if (machine is { Length: > 0 } && _jobs.TryGetValue((machine, sessionId), out var exact))
                return exact.Current;
            foreach (var job in _jobs.Values)
                if (job.SessionId == sessionId) return job.Current;
        }
        return null;
    }

    public IReadOnlyList<HistoryDownloadProgress> AllProgress()
    {
        lock (_gate)
            return [.. _jobs.Values.Select(job => job.Current)];
    }

    /// <summary>Ensures a background download is running (or already complete) for this remote session.</summary>
    internal HistoryDownloadProgress EnsureStarted(
        RemoteMachine machine,
        EngineMirror.LiveMirrorBinding live,
        string sessionId)
    {
        var routeMachine = machine.Name ?? live.Machine;
        var key = (live.Machine, sessionId);
        lock (_gate)
        {
            if (_disposed)
                return new HistoryDownloadProgress(live.Machine, routeMachine, sessionId, 0, 0, "paused", Ready: false);
            if (_jobs.TryGetValue(key, out var existing) && existing.Active)
                return existing.Current;

            var saved = _store.GetCoverage(live.Machine, sessionId);
            var initialTotal = saved?.TotalBytes ?? 0;
            var initialCovered = saved?.CoveredBytes ?? 0;
            var initialReady = saved is not null && (saved.DownloadComplete || (saved.TotalBytes > 0 && HistoryDownloadProgress.IsReady(initialCovered, initialTotal)));
            var initial = new HistoryDownloadProgress(
                live.Machine,
                routeMachine,
                sessionId,
                initialTotal,
                initialCovered,
                saved?.DownloadComplete == true ? "complete" : "downloading",
                initialReady);

            var stop = CancellationTokenSource.CreateLinkedTokenSource(_disposing.Token, live.Invalidated, live.OwnerBinding.Invalidated);
            var job = new DownloadJob
            {
                Machine = live.Machine,
                RouteMachine = routeMachine,
                SessionId = sessionId,
                Stop = stop,
                Current = initial,
                LowestSaved = saved?.LowSeq,
                Active = true,
            };
            if (initialReady) job.ReadySignal.TrySetResult();
            _jobs[key] = job;
            Publish(initial);
            job.Work = Task.Run(() => RunJobAsync(job, machine, live), CancellationToken.None);
            return initial;
        }
    }

    /// <summary>Waits until this session's local cache reaches the 20% readiness threshold (or finishes).</summary>
    internal async Task WaitReadyAsync(
        RemoteMachine machine,
        EngineMirror.LiveMirrorBinding live,
        string sessionId,
        CancellationToken ct)
    {
        _ = EnsureStarted(machine, live, sessionId);
        Task wait;
        lock (_gate)
        {
            if (!_jobs.TryGetValue((live.Machine, sessionId), out var job)) return;
            wait = job.ReadySignal.Task;
        }
        await wait.WaitAsync(ct);
    }

    /// <summary>
    /// Waits for an active download to cover older rows below <paramref name="beforeSeq"/> (or finish/pause),
    /// used when the reader scrolls above the initial 20% while the background download is still catching up.
    /// </summary>
    internal async Task WaitForOlderAsync(string machine, string sessionId, long beforeSeq, CancellationToken ct)
    {
        while (true)
        {
            Task<bool> step;
            lock (_gate)
            {
                if (!_jobs.TryGetValue((machine, sessionId), out var job)) return;
                if (!job.Active || job.Current.Phase is "complete" or "paused" or "error") return;
                if (job.LowestSaved is { } low && low < beforeSeq) return;
                step = job.StepSignal.Task;
            }
            if (!await step.WaitAsync(ct)) return;
        }
    }

    /// <summary>Persists a live-pushed remote row into the owner-scoped cache immediately.</summary>
    internal void SaveLiveRow(string machine, string routeMachine, StoredRow row) =>
        _store.SaveLiveRow(machine, routeMachine, row, _time.GetUtcNow().ToUnixTimeMilliseconds());

    /// <summary>Pauses active downloads for a disconnecting machine without purging any cached SQLite history.</summary>
    internal void PauseMachine(string routeMachine)
    {
        List<DownloadJob> toPause = [];
        lock (_gate)
        {
            foreach (var job in _jobs.Values)
            {
                if (job.RouteMachine == routeMachine && job.Active)
                {
                    toPause.Add(job);
                    var paused = job.Current with { Phase = "paused" };
                    job.Current = paused;
                    job.Active = false;
                    SignalStep(job, false);
                }
            }
        }
        foreach (var job in toPause)
        {
            try { job.Stop.Cancel(); } catch (ObjectDisposedException) { }
            Publish(job.Current);
        }
    }

    private async Task RunJobAsync(DownloadJob job, RemoteMachine machine, EngineMirror.LiveMirrorBinding live)
    {
        var ct = job.Stop.Token;
        var ownerSource = new ExpectedSource(live.Machine, 0, null);
        try
        {
            HistoryFacts facts;
            try
            {
                var factsJson = await machine.CallAsync("rows", "history_facts",
                    JsonSerializer.SerializeToElement(new RowsFeature.SessionArgs(job.SessionId, ownerSource), RowJsonContext.Rows.SessionArgs),
                    bulk: true, ct, live.Machine, expectedOwner: live.OwnerBinding, expectedMirror: live);
                facts = factsJson.Deserialize(RowJsonContext.Rows.HistoryFacts)
                    ?? new HistoryFacts(null, null, 0, 0);
            }
            catch (CallFailed error) when (error.Reason == "not_found")
            {
                // Older Assembly.Remote without history_facts/history_chunk: degrade cleanly to rows/after.
                await RunLegacyFallbackAsync(job, machine, live, ct);
                return;
            }

            var local = _store.GetCoverage(live.Machine, job.SessionId, ct);
            if (local?.HighSeq is { } savedHigh && (facts.HighSeq is null || savedHigh > facts.HighSeq.Value))
            {
                // Remote journal shrank or was restored from an older backup: drop stale cache and re-download.
                _store.PurgeSession(live.Machine, job.SessionId);
                local = null;
            }

            if (facts.RowCount == 0 || facts.HighSeq is null)
            {
                _store.MarkComplete(live.Machine, job.RouteMachine, job.SessionId, null, null, 0, 0, NowMs);
                UpdateJob(job, job.Current with { TotalBytes = 0, CoveredBytes = 0, Phase = "complete", Ready = true, Error = null }, null, active: false);
                return;
            }

            if (local is { DownloadComplete: true } && local.HighSeq == facts.HighSeq)
            {
                UpdateJob(job, job.Current with
                {
                    TotalBytes = facts.TotalBytes,
                    CoveredBytes = facts.TotalBytes,
                    Phase = "complete",
                    Ready = true,
                    Error = null,
                }, local.LowSeq, active: false);
                return;
            }

            var totalBytes = Math.Max(facts.TotalBytes, local?.CoveredBytes ?? 0);
            var coveredBytes = local?.CoveredBytes ?? 0;
            UpdateJob(job, job.Current with
            {
                TotalBytes = totalBytes,
                CoveredBytes = coveredBytes,
                Phase = "downloading",
                Ready = HistoryDownloadProgress.IsReady(coveredBytes, totalBytes) && (local?.HighSeq is not null),
                Error = null,
            }, local?.LowSeq, active: true);

            // 1. Catch up any newer tail above our previously cached high_seq first so newest rows appear immediately.
            if (local?.HighSeq is { } tailAfter && facts.HighSeq.Value > tailAfter)
            {
                var afterCursor = tailAfter;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var replyJson = await machine.CallAsync("rows", "history_after",
                        JsonSerializer.SerializeToElement(new HistoryAfterArgs(job.SessionId, afterCursor, RemoteHistoryStore.DefaultDownloadChunkBytes, ownerSource), RowJsonContext.Rows.HistoryAfterArgs),
                        bulk: true, ct, live.Machine, expectedOwner: live.OwnerBinding, expectedMirror: live);
                    var reply = replyJson.Deserialize(RowJsonContext.Rows.HistoryChunkReply)
                        ?? throw new IOException("Invalid history_after reply.");
                    var payload = HistoryGzip.Decompress(reply.GzipBase64);
                    ct.ThrowIfCancellationRequested();
                    coveredBytes = Math.Min(totalBytes, coveredBytes + reply.ChunkBytes);
                    local = _store.SaveChunk(live.Machine, job.RouteMachine, job.SessionId, payload,
                        facts.HighSeq.Value, facts.RowCount, totalBytes, coveredBytes, NowMs, ct);
                    UpdateJob(job, job.Current with
                    {
                        TotalBytes = totalBytes,
                        CoveredBytes = coveredBytes,
                        Phase = "downloading",
                        Ready = HistoryDownloadProgress.IsReady(coveredBytes, totalBytes),
                    }, local.LowSeq, active: true);
                    if (!reply.HasMore || reply.HighSeq is null || reply.HighSeq.Value <= afterCursor)
                        break;
                    afterCursor = reply.HighSeq.Value;
                }
            }

            // 2. Download missing older chunks newest-first (512 KB gzipped) down to seq 1.
            if (local?.StartComplete != true)
            {
                var beforeCursor = local?.LowSeq ?? long.MaxValue;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var replyJson = await machine.CallAsync("rows", "history_chunk",
                        JsonSerializer.SerializeToElement(new HistoryChunkArgs(job.SessionId, beforeCursor, RemoteHistoryStore.DefaultDownloadChunkBytes, ownerSource), RowJsonContext.Rows.HistoryChunkArgs),
                        bulk: true, ct, live.Machine, expectedOwner: live.OwnerBinding, expectedMirror: live);
                    var reply = replyJson.Deserialize(RowJsonContext.Rows.HistoryChunkReply)
                        ?? throw new IOException("Invalid history_chunk reply.");
                    var payload = HistoryGzip.Decompress(reply.GzipBase64);
                    ct.ThrowIfCancellationRequested();
                    if (payload.Rows.Count > 0)
                    {
                        coveredBytes = Math.Min(totalBytes, coveredBytes + reply.ChunkBytes);
                        local = _store.SaveChunk(live.Machine, job.RouteMachine, job.SessionId, payload,
                            facts.HighSeq.Value, facts.RowCount, totalBytes, coveredBytes, NowMs, ct);
                        UpdateJob(job, job.Current with
                        {
                            TotalBytes = totalBytes,
                            CoveredBytes = coveredBytes,
                            Phase = "downloading",
                            Ready = HistoryDownloadProgress.IsReady(coveredBytes, totalBytes),
                        }, local.LowSeq, active: true);
                    }
                    if (!reply.HasMore || reply.LowSeq is null || reply.LowSeq.Value >= beforeCursor)
                        break;
                    beforeCursor = reply.LowSeq.Value;
                }
            }

            // 3. One-time gap/count check: if a reconnect left any hole between low_seq and high_seq, repair once.
            if (facts.LowSeq is { } lowSeq && facts.HighSeq is { } highSeq)
            {
                var savedCount = _store.RowCountInRange(live.Machine, job.SessionId, lowSeq, highSeq, ct);
                if (savedCount < facts.RowCount)
                {
                    var repairCursor = lowSeq - 1;
                    while (repairCursor < highSeq)
                    {
                        ct.ThrowIfCancellationRequested();
                        var replyJson = await machine.CallAsync("rows", "history_after",
                            JsonSerializer.SerializeToElement(new HistoryAfterArgs(job.SessionId, repairCursor, RemoteHistoryStore.DefaultDownloadChunkBytes, ownerSource), RowJsonContext.Rows.HistoryAfterArgs),
                            bulk: true, ct, live.Machine, expectedOwner: live.OwnerBinding, expectedMirror: live);
                        var reply = replyJson.Deserialize(RowJsonContext.Rows.HistoryChunkReply);
                        if (reply is null || reply.HighSeq is null || reply.HighSeq.Value <= repairCursor) break;
                        var payload = HistoryGzip.Decompress(reply.GzipBase64);
                        ct.ThrowIfCancellationRequested();
                        if (payload.Rows.Count > 0)
                            _store.SaveChunk(live.Machine, job.RouteMachine, job.SessionId, payload,
                                highSeq, facts.RowCount, totalBytes, totalBytes, NowMs, ct);
                        repairCursor = reply.HighSeq.Value;
                        if (!reply.HasMore) break;
                    }
                }
            }

            _store.MarkComplete(live.Machine, job.RouteMachine, job.SessionId,
                facts.LowSeq, facts.HighSeq, facts.RowCount, totalBytes, NowMs, ct);
            UpdateJob(job, job.Current with
            {
                TotalBytes = totalBytes,
                CoveredBytes = totalBytes,
                Phase = "complete",
                Ready = true,
                Error = null,
            }, facts.LowSeq, active: false);
        }
        catch (Exception error) when (error is OperationCanceledException or MachineUnreachable or IOException or WebSocketException or ObjectDisposedException
            || error is CallFailed { Reason: "source_changed" })
        {
            // Keep all cached chunks on disconnect; mark paused so reconnect resumes cleanly from low_seq.
            var hasSome = _store.HasRows(live.Machine, job.SessionId);
            UpdateJob(job, job.Current with { Phase = "paused", Ready = job.Current.Ready || hasSome }, job.LowestSaved, active: false);
        }
        catch (Exception error)
        {
            _log.WriteLine($"remote history {job.RouteMachine}/{job.SessionId}: {error.Message}");
            UpdateJob(job, job.Current with { Phase = "error", Ready = true, Error = error.Message }, job.LowestSaved, active: false);
        }
        finally
        {
            // Release linked cancellation registrations on live machine/owner bindings as soon as the job settles.
            try { job.Stop.Dispose(); } catch (ObjectDisposedException) { }
            lock (_gate)
            {
                if (_jobs.TryGetValue((job.Machine, job.SessionId), out var current) && ReferenceEquals(current, job))
                    job.Work = Task.CompletedTask;
            }
        }
    }

    private async Task RunLegacyFallbackAsync(DownloadJob job, RemoteMachine machine, EngineMirror.LiveMirrorBinding live, CancellationToken ct)
    {
        var cursor = _store.LastSeq(live.Machine, job.SessionId, ct);
        long? low = null;
        long? high = null;
        long count = 0;
        long bytes = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var args = JsonDocument.Parse($"{{\"session\":{JsonSerializer.Serialize(job.SessionId, RowJsonContext.Rows.String)},\"after\":{cursor},\"limit\":500}}").RootElement.Clone();
            var reply = await machine.CallAsync("rows", "after", args, bulk: true, ct, live.Machine, expectedOwner: live.OwnerBinding, expectedMirror: live);
            var rows = reply.GetProperty("rows").EnumerateArray().Select(RowWire.Read).ToArray();
            if (rows.Length == 0) break;
            var chunkRows = rows.Select(r => new HistoryChunkRow(r.Seq, r.RunId, r.ItemId, r.Kind, r.Payload, r.CreatedAt)).ToArray();
            var chunkBytes = rows.Sum(r => (long)System.Text.Encoding.UTF8.GetByteCount(r.Payload.GetRawText()) + 96L);
            low ??= rows[0].Seq;
            high = rows[^1].Seq;
            count += rows.Length;
            bytes += chunkBytes;
            _store.SaveChunk(live.Machine, job.RouteMachine, job.SessionId, new HistoryChunkPayload(chunkRows, []),
                high.Value, count, bytes, bytes, NowMs, ct);
            cursor = high.Value;
        }
        _store.MarkComplete(live.Machine, job.RouteMachine, job.SessionId, low, high, count, bytes, NowMs, ct);
        UpdateJob(job, job.Current with { TotalBytes = bytes, CoveredBytes = bytes, Phase = "complete", Ready = true, Error = null }, low, active: false);
    }

    private void UpdateJob(DownloadJob job, HistoryDownloadProgress next, long? lowestSaved, bool active)
    {
        lock (_gate)
        {
            job.Current = next;
            job.LowestSaved = lowestSaved;
            job.Active = active;
            if (next.Ready || !active) job.ReadySignal.TrySetResult();
            SignalStep(job, active);
        }
        Publish(next);
    }

    private static void SignalStep(DownloadJob job, bool active)
    {
        var previous = job.StepSignal;
        job.StepSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.TrySetResult(active);
    }

    private void Publish(HistoryDownloadProgress progress) =>
        _topics.Publish(RowsFeature.HistoryDownloadTopic, progress.SessionId,
            JsonSerializer.Serialize(progress, RowJsonContext.Rows.HistoryDownloadProgress));

    private long NowMs => _time.GetUtcNow().ToUnixTimeMilliseconds();

    public async ValueTask DisposeAsync()
    {
        DownloadJob[] jobs;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            jobs = [.. _jobs.Values];
        }
        await _disposing.CancelAsync();
        foreach (var job in jobs)
        {
            try { job.Stop.Cancel(); } catch (ObjectDisposedException) { }
            SignalStep(job, false);
            job.ReadySignal.TrySetResult();
        }
        await Task.WhenAll(jobs.Select(job => job.Work));
        foreach (var job in jobs) job.Stop.Dispose();
        _disposing.Dispose();
    }
}
