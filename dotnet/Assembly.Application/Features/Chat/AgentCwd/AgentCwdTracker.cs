using System.Text.Json;
using Assembly.Application.Common.Topics;
using Assembly.Domain.Events;

namespace Assembly.Application.Features.Chat.AgentCwd;

/// <summary>
/// Tracks live, ephemeral working-directory drift per owning session and publishes coalesced, anti-flapped changes on
/// the in-memory <c>agentCwd</c> topic. All timers and probe tasks are owned here and awaited in <see cref="DisposeAsync"/>.
/// </summary>
public sealed class AgentCwdTracker : IAsyncDisposable
{
    public static readonly TimeSpan CoalesceDelay = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan AntiFlapCooldown = TimeSpan.FromMilliseconds(2000);

    private readonly ITopics _topics;
    private readonly IAgentCwdProbe _probe;
    private readonly TimeProvider _time;
    private readonly string _machine;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);
    private readonly List<(CancellationTokenSource Cts, Task Work)> _draining = [];
    private bool _disposed;

    public AgentCwdTracker(ITopics topics, IAgentCwdProbe probe, TimeProvider time, string machine = "local")
    {
        _topics = topics;
        _probe = probe;
        _time = time;
        _machine = machine;
    }

    private sealed class SessionState(string sessionId, string sessionFolder)
    {
        internal string SessionId { get; } = sessionId;
        internal string SessionFolder { get; set; } = sessionFolder;
        internal string? AcpSessionId { get; set; }
        internal string PersistentShellCwd { get; set; } = sessionFolder;
        internal Dictionary<string, AgentCwdParser.ToolCommandState> ProcessedTools { get; } = new(StringComparer.Ordinal);
        internal long Generation { get; set; }
        internal CancellationTokenSource? PendingCts { get; set; }
        internal Task? PendingTask { get; set; }
        internal AgentCwdChange? Published { get; set; }
        internal DateTimeOffset? LastPublishAt { get; set; }
    }

    public IReadOnlyList<AgentCwdChange> SnapshotAll()
    {
        lock (_gate)
            return _sessions.Values.Select(s => s.Published).Where(p => p is not null).ToArray()!;
    }

    public void ObserveBatch(string sessionId, string sessionFolder, string? acpSessionId, IReadOnlyList<AgentEvent> events)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(sessionFolder) || events.Count == 0)
            return;

        AgentCwdChange? immediateClear = null;
        string? candidatePath = null;
        var candidateIsFile = false;

        lock (_gate)
        {
            if (_disposed) return;
            PruneDrainingLocked();
            if (!_sessions.TryGetValue(sessionId, out var state))
                _sessions[sessionId] = state = new SessionState(sessionId, sessionFolder);

            if (!string.Equals(state.SessionFolder, sessionFolder, StringComparison.Ordinal))
            {
                immediateClear = ClearLocked(state, sessionFolder, resetAcp: false);
            }
            else if (acpSessionId is not null && state.AcpSessionId is not null
                && !string.Equals(state.AcpSessionId, acpSessionId, StringComparison.Ordinal))
            {
                // Provider session restarted under a different ACP session id: clear previous drift.
                immediateClear = ClearLocked(state, sessionFolder, resetAcp: true);
            }
            if (acpSessionId is not null)
                state.AcpSessionId = acpSessionId;

            foreach (var evt in events)
            {
                if (evt is AgentLost)
                {
                    immediateClear ??= ClearLocked(state, state.SessionFolder, resetAcp: true);
                    candidatePath = null;
                    continue;
                }
                if (evt is TerminalChanged term && acpSessionId is not null && term.AcpSessionId is not null
                    && !string.Equals(term.AcpSessionId, acpSessionId, StringComparison.Ordinal))
                    continue;
                if (evt is ToolCallChanged tool && acpSessionId is not null && tool.Fields.AcpSessionId is not null
                    && !string.Equals(tool.Fields.AcpSessionId, acpSessionId, StringComparison.Ordinal))
                    continue;

                var extracted = AgentCwdParser.Extract(evt, state.SessionFolder, state.PersistentShellCwd, state.ProcessedTools);
                if (extracted is null) continue;
                if (extracted.NextPersistentCwd is not null)
                    state.PersistentShellCwd = extracted.NextPersistentCwd;
                if (extracted.CandidatePath is not null)
                {
                    candidatePath = extracted.CandidatePath;
                    candidateIsFile = extracted.IsFilePath;
                }
            }

            if (candidatePath is not null)
                ScheduleProbeLocked(state, candidatePath, candidateIsFile);
        }

        if (immediateClear is not null)
            Publish(immediateClear);
    }

    public void OnSessionConnected(string sessionId, string acpSessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(acpSessionId))
            return;
        AgentCwdChange? cleared = null;
        lock (_gate)
        {
            if (_disposed || !_sessions.TryGetValue(sessionId, out var state)) return;
            // New adapter process always starts its shell at sessionFolder.
            state.PersistentShellCwd = state.SessionFolder;
            state.ProcessedTools.Clear();
            if (state.AcpSessionId is not null && !string.Equals(state.AcpSessionId, acpSessionId, StringComparison.Ordinal))
                cleared = ClearLocked(state, state.SessionFolder, resetAcp: true);
            state.AcpSessionId = acpSessionId;
        }
        if (cleared is not null) Publish(cleared);
    }

    public void OnSessionRestarted(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        AgentCwdChange? cleared = null;
        lock (_gate)
        {
            if (_disposed || !_sessions.TryGetValue(sessionId, out var state)) return;
            cleared = ClearLocked(state, state.SessionFolder, resetAcp: true);
        }
        if (cleared is not null) Publish(cleared);
    }

    public void OnSessionFolderChanged(string sessionId, string newSessionFolder)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(newSessionFolder)) return;
        AgentCwdChange? cleared = null;
        lock (_gate)
        {
            if (_disposed || !_sessions.TryGetValue(sessionId, out var state)) return;
            cleared = ClearLocked(state, newSessionFolder, resetAcp: false);
        }
        if (cleared is not null) Publish(cleared);
    }

    public void OnFolderDeleted(string deletedPath)
    {
        if (string.IsNullOrWhiteSpace(deletedPath)) return;
        List<AgentCwdChange> cleared = [];
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var state in _sessions.Values)
            {
                if (state.Published?.ObservedFolder is { } observed && _probe.Overlaps(observed, deletedPath))
                {
                    if (ClearLocked(state, state.SessionFolder, resetAcp: false) is { } change)
                        cleared.Add(change);
                }
                else if (_probe.Overlaps(state.PersistentShellCwd, deletedPath))
                {
                    state.PersistentShellCwd = state.SessionFolder;
                }
            }
        }
        foreach (var change in cleared) Publish(change);
    }

    private void ScheduleProbeLocked(SessionState state, string candidatePath, bool isFilePath)
    {
        CancelPendingLocked(state);
        var generation = ++state.Generation;
        var now = _time.GetUtcNow();
        var delay = CoalesceDelay;
        if (state.LastPublishAt is { } last)
        {
            var remainingCooldown = AntiFlapCooldown - (now - last);
            if (remainingCooldown > delay)
                delay = remainingCooldown;
        }
        var cts = new CancellationTokenSource();
        state.PendingCts = cts;
        var sessionFolder = state.SessionFolder;
        state.PendingTask = RunPendingAsync(state.SessionId, generation, sessionFolder, candidatePath, isFilePath, delay, cts.Token);
    }

    private async Task RunPendingAsync(
        string sessionId,
        long generation,
        string sessionFolder,
        string candidatePath,
        bool isFilePath,
        TimeSpan delay,
        CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, _time, ct).ConfigureAwait(false);
            var result = await _probe.ProbeAsync(sessionFolder, candidatePath, isFilePath, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            AgentCwdChange? toPublish = null;
            lock (_gate)
            {
                if (_disposed || !_sessions.TryGetValue(sessionId, out var state)) return;
                if (state.Generation != generation || !string.Equals(state.SessionFolder, sessionFolder, StringComparison.Ordinal))
                    return;

                var now = _time.GetUtcNow();
                switch (result.Kind)
                {
                    case AgentCwdProbeKind.Ignored:
                        return;

                    case AgentCwdProbeKind.ReturnedToSession:
                        if (state.Published is not null)
                        {
                            state.Published = null;
                            state.LastPublishAt = now;
                            toPublish = new AgentCwdChange(sessionId, _machine, sessionFolder, null, null, null, SameRepo: true, IsWorktree: false, now);
                        }
                        break;

                    case AgentCwdProbeKind.Observed:
                        var next = new AgentCwdChange(
                            sessionId,
                            _machine,
                            sessionFolder,
                            result.ObservedFolder,
                            result.ObservedBranch,
                            result.ObservedRepoRoot,
                            result.SameRepo,
                            result.IsWorktree,
                            now);
                        if (SameObserved(state.Published, next))
                            return;
                        state.Published = next;
                        state.LastPublishAt = now;
                        toPublish = next;
                        break;
                }
            }

            if (toPublish is not null)
                Publish(toPublish);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private AgentCwdChange? ClearLocked(SessionState state, string nextSessionFolder, bool resetAcp)
    {
        CancelPendingLocked(state);
        state.Generation++;
        state.SessionFolder = nextSessionFolder;
        state.PersistentShellCwd = nextSessionFolder;
        state.ProcessedTools.Clear();
        if (resetAcp) state.AcpSessionId = null;
        if (state.Published is null) return null;
        state.Published = null;
        var now = _time.GetUtcNow();
        state.LastPublishAt = now;
        return new AgentCwdChange(state.SessionId, _machine, nextSessionFolder, null, null, null, SameRepo: true, IsWorktree: false, now);
    }

    private void CancelPendingLocked(SessionState state)
    {
        if (state.PendingCts is not { } cts) return;
        var work = state.PendingTask ?? Task.CompletedTask;
        state.PendingCts = null;
        state.PendingTask = null;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        _draining.Add((cts, work));
    }

    private void PruneDrainingLocked()
    {
        for (var i = _draining.Count - 1; i >= 0; i--)
        {
            if (_draining[i].Work.IsCompleted)
            {
                _draining[i].Cts.Dispose();
                _draining.RemoveAt(i);
            }
        }
    }

    private void Publish(AgentCwdChange change) =>
        _topics.Publish(AgentCwdFeature.Topic, change.SessionId,
            JsonSerializer.Serialize(change, AgentCwdJson.Default.AgentCwdChange));

    private static bool SameObserved(AgentCwdChange? prior, AgentCwdChange next) =>
        prior is not null
        && string.Equals(prior.ObservedFolder, next.ObservedFolder, StringComparison.Ordinal)
        && string.Equals(prior.ObservedBranch, next.ObservedBranch, StringComparison.Ordinal)
        && string.Equals(prior.ObservedRepoRoot, next.ObservedRepoRoot, StringComparison.Ordinal)
        && prior.SameRepo == next.SameRepo
        && prior.IsWorktree == next.IsWorktree;

    public async ValueTask DisposeAsync()
    {
        List<(CancellationTokenSource Cts, Task Work)> toAwait;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var state in _sessions.Values)
                CancelPendingLocked(state);
            toAwait = [.. _draining];
            _draining.Clear();
            _sessions.Clear();
        }

        if (toAwait.Count > 0)
        {
            try { await Task.WhenAll(toAwait.Select(item => item.Work)).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            foreach (var item in toAwait)
                item.Cts.Dispose();
        }
    }
}
