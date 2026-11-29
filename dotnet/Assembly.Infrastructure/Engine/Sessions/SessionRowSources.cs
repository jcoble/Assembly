using System.Runtime.CompilerServices;
using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Rows.Context;
using Assembly.Application.Features.Chat.Rows.History;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Domain.Sessions;
using Assembly.Infrastructure.Remote;

namespace Assembly.Infrastructure.Engine.Sessions;

/// <summary>One captured owner for the rows protocol: live remotes read from their owner-scoped local SQLite cache once downloaded, and offline cached remotes open read-only from the same cache.</summary>
internal sealed class SessionRowSources(IAppDatabase db, SessionStore sessions, MachineSet machines,
    RemoteConnections? connections = null, RemoteHistorySync? historySync = null) : IRowSourceBindings
{
    private readonly RemoteHistorySync? _historySync = historySync ?? connections?.HistorySync;
    private readonly RemoteHistoryStore _historyCache = (historySync ?? connections?.HistorySync)?.Store ?? new RemoteHistoryStore(db);
    public async Task<IExpectedSourceGuard> CaptureEngineAsync(ExpectedSource source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(source.Machine)) throw Changed();
        EngineGuard guard;
        var local = db.QueryFirst("SELECT machine_id FROM engine_meta WHERE singleton=1", row => row.Text(0), ct);
        if (source.Machine == local)
        {
            if (source.Generation != 0 || source.RouteMachine is not null) throw Changed();
            guard = new(() =>
            {
                if (db.QueryFirst("SELECT machine_id FROM engine_meta WHERE singleton=1", row => row.Text(0), default) != source.Machine)
                    throw Changed();
            }, null);
        }
        else
        {
            if (connections is null) throw Changed();
            var captured = await connections.CaptureSessionOpenSourceAsync(db, source, ct);
            guard = new(captured.EnsureCurrent, captured.Live);
        }
        try { ct.ThrowIfCancellationRequested(); guard.EnsureCurrent(); return guard; }
        catch { guard.Dispose(); throw; }
    }

    private sealed class EngineGuard : IExpectedSourceGuard
    {
        private readonly Action _check;
        private readonly EngineMirror.LiveMirrorBinding? _live;
        private readonly CancellationTokenSource? _changed;
        private readonly CancellationToken _token;
        private int _disposed;
        internal EngineGuard(Action check, EngineMirror.LiveMirrorBinding? live)
        {
            (_check, _live) = (check, live);
            _changed = live is null ? null : CancellationTokenSource.CreateLinkedTokenSource(live.Invalidated, live.OwnerBinding.Invalidated);
            _token = _changed?.Token ?? CancellationToken.None;
        }
        public CancellationToken Changed => _token;
        public void EnsureCurrent()
        {
            if (Volatile.Read(ref _disposed) != 0 || _token.IsCancellationRequested || _live?.IsInvalidated == true) throw SessionRowSources.Changed();
            _check();
        }
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) _changed?.Dispose(); }
    }

    internal sealed record CommandBinding(RowSourceBinding Guard, SessionInfo Session, IMachine Machine,
        EngineMirror.LiveMirrorBinding? Live);

    internal async Task<CommandBinding> CaptureCommandAsync(ExpectedSource source, string session, CancellationToken ct)
    {
        var guard = await CaptureAsync(source, session, ct);
        try
        {
            guard.EnsureDisplayCurrent();
            var info = sessions.Get(session) ?? throw Changed();
            return guard switch
            {
                LocalBinding local => new(guard, info, local.CapturedMachine, null),
                RemoteBinding remote => new(guard, info, remote.CapturedMachine, remote.Live),
                _ => throw Changed()
            };
        }
        catch { guard.Dispose(); throw; }
    }

    public async Task<RowSourceBinding> CaptureAsync(ExpectedSource source, string session, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(source.Machine) || string.IsNullOrWhiteSpace(session)) throw Changed();
        void CheckDisplay(IReadScope? scope)
        {
            using var snapshot = scope is null ? db.OpenSnapshot(default) : null;
            var read = scope ?? snapshot!;
            if (source.RouteMachine is null
                ? source.Generation != 0 || read.QueryFirst("SELECT machine_id FROM engine_meta WHERE singleton=1", row => row.Text(0)) != source.Machine
                : source.Generation <= 0 || read.QueryFirst("""
                    SELECT COUNT(*) FROM engine_mirror WHERE machine=$machine AND name=$name
                        AND generation=$generation AND state='live'
                    """, row => row.Long(0), new SqlArg("$machine", source.Machine), new("$name", source.RouteMachine),
                    new("$generation", source.Generation)) != 1)
                throw Changed();
            var info = sessions.Get(read, session);
            if (info is null || info.SessionId != session || info.Machine != source.RouteMachine ||
                read.QueryFirst("SELECT machine FROM engine_session WHERE id=$id", row => row.Text(0),
                    new SqlArg("$id", session)) is { } owner && owner != source.Machine)
                throw Changed();
        }
        var local = db.QueryFirst("SELECT machine_id FROM engine_meta WHERE singleton=1", row => row.Text(0), ct);
        if (source.Machine == local)
        {
            if (source.Generation != 0 || source.RouteMachine is not null) throw Changed();
            var info = sessions.Get(session) ?? throw new CallFailed("Unknown session.", "unknown_session");
            var machine = machines.Named(null) ?? throw Changed();
            void Check()
            {
                if (sessions.Get(session) is not { Machine: null } ||
                    db.QueryFirst("SELECT machine_id FROM engine_meta WHERE singleton=1", row => row.Text(0), default) != source.Machine ||
                    db.QueryFirst("SELECT machine FROM engine_session WHERE id=$id", row => row.Text(0),
                        default, new SqlArg("$id", session)) is { } owner && owner != source.Machine)
                    throw Changed();
            }
            Check();
            return new LocalBinding(machine, info, Check, CheckDisplay);
        }
        if (source.Generation == 0 && source.RouteMachine is { Length: > 0 } cachedRoute)
        {
            var coverage = _historyCache.GetCoverage(source.Machine, session, ct);
            if (coverage is not null && coverage.RouteMachine == cachedRoute && _historyCache.HasRows(source.Machine, session, ct))
                return new CachedRemoteBinding(session, source, _historyCache);
            throw Changed();
        }
        if (connections is null) throw Changed();
        var captured = await connections.CaptureSessionOpenSourceAsync(db, source, ct);
        ct.ThrowIfCancellationRequested();
        return CapturedRemote(session, captured.Machine, captured.Live, captured.EnsureCurrent, CheckDisplay, source, _historySync, _historyCache);
    }

    internal static RowSourceBinding CapturedRemote(string session, RemoteMachine machine,
        EngineMirror.LiveMirrorBinding live, Action ensureCurrent, Action<IReadScope?>? certifyDisplay = null,
        ExpectedSource? source = null, RemoteHistorySync? historySync = null, RemoteHistoryStore? historyCache = null) =>
        new RemoteBinding(session, machine, live, ensureCurrent, certifyDisplay, source, historySync, historyCache);

    private sealed class LocalBinding(IMachine machine, SessionInfo session, Action check, Action<IReadScope?> certifyDisplay) : RowSourceBinding
    {
        internal IMachine CapturedMachine => machine;
        public override bool Remote => false;
        public override CancellationToken Changed => CancellationToken.None;
        public override void EnsureCurrent() => check();
        public override void EnsureDisplayCurrent(IReadScope? scope = null) { EnsureCurrent(); certifyDisplay(scope); }
        public override void Watch() { EnsureCurrent(); machine.Watch(session); }
        public override string? ActiveRun { get { EnsureCurrent(); return machine.ActiveRun(session); } }
        public override Task<JsonElement> PageAsync(long before, int limit, CancellationToken ct) => throw SessionRowSources.Changed();
        public override Task<SubagentPage> SubagentsAsync(string? after, int limit, CancellationToken ct) => throw SessionRowSources.Changed();
        public override IAsyncEnumerable<JsonElement> WatchAsync(long? after, CancellationToken ct) => throw SessionRowSources.Changed();
        public override void Dispose() { }
    }

    private sealed class CachedRemoteBinding(string session, ExpectedSource source, RemoteHistoryStore cache) : RowSourceBinding
    {
        public override bool Remote => true;
        public override CancellationToken Changed => CancellationToken.None;
        public override void EnsureCurrent() { }
        public override void Watch() { }
        public override string? ActiveRun => null;
        public override Task<JsonElement> PageAsync(long before, int limit, CancellationToken ct) =>
            PageAsync(before, limit, null, ct);
        public override Task<JsonElement> PageAsync(long before, int limit, int? maxBytes, CancellationToken ct)
        {
            var page = cache.PageBefore(source.Machine, session, before, limit, maxBytes, ct, localOnly: true);
            return Task.FromResult(RowsFeature.PageJson(page, activeRun: null));
        }
        public override Task<SubagentPage> SubagentsAsync(string? after, int limit, CancellationToken ct) =>
            Task.FromResult(new SubagentPage([], null));
        public override Task<IReadOnlyList<FileTouched>> FilesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<FileTouched>>([]);
        public override Task<SessionTokens> TokensAsync(CancellationToken ct) =>
            Task.FromResult(new SessionTokens(null));
        public override Task<SessionAttachments> AttachmentsAsync(CancellationToken ct) =>
            Task.FromResult(new SessionAttachments(source.RouteMachine, [], false));
        public override async IAsyncEnumerable<JsonElement> WatchAsync(long? after, [EnumeratorCancellation] CancellationToken ct)
        {
            var seq = cache.LastSeq(source.Machine, session, ct);
            using var state = JsonDocument.Parse($"{{\"t\":\"state\",\"sub\":0,\"seq\":{seq},\"items\":[]}}");
            yield return state.RootElement.Clone();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            catch (OperationCanceledException) { }
        }
        public override void Dispose() { }
    }

    private sealed class RemoteBinding : RowSourceBinding
    {
        internal RemoteMachine CapturedMachine => _machine;
        internal EngineMirror.LiveMirrorBinding Live => _live;
        private readonly string _session;
        private readonly RemoteMachine _machine;
        private readonly EngineMirror.LiveMirrorBinding _live;
        private readonly Action _check;
        private readonly Action<IReadScope?>? _certifyDisplay;
        private readonly ExpectedSource? _source;
        private readonly RemoteHistorySync? _historySync;
        private readonly RemoteHistoryStore? _historyCache;
        private readonly CancellationTokenSource _changed;
        private readonly CancellationToken _token;
        private int _disposed;
        public RemoteBinding(string session, RemoteMachine machine, EngineMirror.LiveMirrorBinding live, Action check,
            Action<IReadScope?>? certifyDisplay, ExpectedSource? source, RemoteHistorySync? historySync, RemoteHistoryStore? historyCache)
        {
            (_session, _machine, _live, _check) = (session, machine, live, check);
            _certifyDisplay = certifyDisplay;
            _source = source;
            _historySync = historySync;
            _historyCache = historyCache;
            _changed = CancellationTokenSource.CreateLinkedTokenSource(live.Invalidated, live.OwnerBinding.Invalidated);
            _token = _changed.Token;
        }
        public override bool Remote => true;
        public override CancellationToken Changed => _token;
        public override void EnsureCurrent()
        {
            if (Volatile.Read(ref _disposed) != 0 || _live.IsInvalidated || _token.IsCancellationRequested) throw SessionRowSources.Changed();
            _check();
        }
        public override void EnsureDisplayCurrent(IReadScope? scope = null)
        {
            EnsureCurrent();
            if (_certifyDisplay is null) throw SessionRowSources.Changed();
            _certifyDisplay(scope);
        }
        public override void Watch() => throw SessionRowSources.Changed(); // Never starts the unqualified copy follower.
        public override string? ActiveRun => null;
        private ExpectedSource OwnerSource => new(_live.Machine, 0, null);
        public override Task<JsonElement> PageAsync(long before, int limit, CancellationToken ct) =>
            PageAsync(before, limit, null, ct);

        public override async Task<JsonElement> PageAsync(long before, int limit, int? maxBytes, CancellationToken ct)
        {
            EnsureCurrent();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, Changed);
            if (_historyCache is not null && _historySync is not null)
            {
                var coverage = _historyCache.GetCoverage(_live.Machine, _session, stop.Token);
                if (coverage is not null)
                {
                    if (!coverage.StartComplete && coverage.LowSeq is { } low && before <= low)
                    {
                        await _historySync.WaitForOlderAsync(_live.Machine, _session, before, stop.Token);
                        coverage = _historyCache.GetCoverage(_live.Machine, _session, stop.Token);
                    }
                    EnsureCurrent();
                    // Only serve the local cache if its tail already reaches the requested cut; otherwise
                    // a reopened session that gained remote rows while closed fetches the live owner's page
                    // while the background tail catch-up brings the cache up to date.
                    var tailCoversCut = before <= 1
                        || (coverage is { HighSeq: { } hi } && (before == long.MaxValue ? hi >= coverage.RemoteHighSeq : hi >= before - 1));
                    if (coverage is not null && tailCoversCut && (coverage.StartComplete || _historyCache.HasRows(_live.Machine, _session, stop.Token)))
                    {
                        var cached = _historyCache.PageBefore(_live.Machine, _session, before, limit, maxBytes, stop.Token);
                        if (cached.Rows.Count > 0 || coverage.StartComplete)
                            return RowsFeature.PageJson(cached, _historyCache.OpenRun(_live.Machine, _session, stop.Token));
                    }
                }
            }
            var args = new RowsFeature.PageArgs(_session, before, limit, OwnerSource, maxBytes);
            var page = await _machine.CallAsync("rows", "page", JsonSerializer.SerializeToElement(args, RowJsonContext.Rows.PageArgs),
                true, stop.Token, _live.Machine, expectedOwner: _live.OwnerBinding, expectedMirror: _live);
            EnsureCurrent(); return page;
        }
        public override async Task<SubagentPage> SubagentsAsync(string? after, int limit, CancellationToken ct)
        {
            EnsureCurrent();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, Changed);
            var source = _source ?? throw SessionRowSources.Changed();
            var ownerAfter = SubagentCursor.Rebind(after, _session, source, OwnerSource);
            var args = new RowsFeature.SubagentArgs(_session, ownerAfter, limit, OwnerSource);
            var value = await _machine.CallAsync("rows", "subagents", JsonSerializer.SerializeToElement(args, RowJsonContext.Rows.SubagentArgs),
                true, stop.Token, _live.Machine, expectedOwner: _live.OwnerBinding, expectedMirror: _live);
            EnsureCurrent();
            var page = value.Deserialize(RowJsonContext.Rows.SubagentPage) ?? throw new CallFailed("Invalid subagent page.");
            return page with { Next = SubagentCursor.Rebind(page.Next, _session, OwnerSource, source) };
        }
        public override async Task<IReadOnlyList<FileTouched>> FilesAsync(CancellationToken ct)
        {
            EnsureCurrent();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, Changed);
            var args = new RowsFeature.SessionArgs(_session, OwnerSource);
            var value = await _machine.CallAsync("rows", "files", JsonSerializer.SerializeToElement(args, RowJsonContext.Rows.SessionArgs),
                false, stop.Token, _live.Machine, expectedOwner: _live.OwnerBinding, expectedMirror: _live);
            EnsureCurrent();
            return value.Deserialize(RowJsonContext.Rows.IReadOnlyListFileTouched) ?? throw new CallFailed("Invalid file context reply.");
        }
        public override async Task<SessionTokens> TokensAsync(CancellationToken ct)
        {
            EnsureCurrent();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, Changed);
            var args = new RowsFeature.SessionArgs(_session, OwnerSource);
            var value = await _machine.CallAsync("rows", "tokens", JsonSerializer.SerializeToElement(args, RowJsonContext.Rows.SessionArgs),
                false, stop.Token, _live.Machine, expectedOwner: _live.OwnerBinding, expectedMirror: _live);
            EnsureCurrent();
            return value.Deserialize(RowJsonContext.Rows.SessionTokens) ?? throw new CallFailed("Invalid token context reply.");
        }
        public override async Task<SessionAttachments> AttachmentsAsync(CancellationToken ct)
        {
            EnsureCurrent();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, Changed);
            var args = new RowsFeature.SessionArgs(_session, OwnerSource);
            var value = await _machine.CallAsync("rows", "attachments", JsonSerializer.SerializeToElement(args, RowJsonContext.Rows.SessionArgs),
                false, stop.Token, _live.Machine, expectedOwner: _live.OwnerBinding, expectedMirror: _live);
            EnsureCurrent();
            var result = value.Deserialize(RowJsonContext.Rows.SessionAttachments) ?? throw new CallFailed("Invalid attachment context reply.");
            if (result.Machine is not null || _source is null) throw SessionRowSources.Changed();
            return result with { Machine = _source.RouteMachine };
        }
        public override async IAsyncEnumerable<JsonElement> WatchAsync(long? after, [EnumeratorCancellation] CancellationToken ct)
        {
            EnsureCurrent();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, Changed);
            var routeName = _source?.RouteMachine ?? _machine.Name ?? _live.Machine;
            await foreach (var frame in _machine.BoundRowsAsync(_session, after, _live.OwnerBinding, _live, stop.Token))
            {
                EnsureCurrent();
                if (_historySync is not null
                    && frame.TryGetProperty("t", out var kind) && kind.GetString() == "rows"
                    && frame.TryGetProperty("row", out var wireRow))
                {
                    _historySync.SaveLiveRow(_live.Machine, routeName, RowWire.Read(wireRow));
                }
                yield return frame;
            }
        }
        public override void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) _changed.Dispose();
        }
    }

    private static CallFailed Changed() => new("The selected row source changed.", "source_changed");
}
