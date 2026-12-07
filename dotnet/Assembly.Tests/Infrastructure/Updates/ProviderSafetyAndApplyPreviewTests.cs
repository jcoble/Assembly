using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Terminal;
using Assembly.Domain.Rows;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Remote.Install;
using Assembly.Infrastructure.Topics;
using Assembly.Infrastructure.Updates;
using Assembly.Tests.Features.Chat.Sessions;

namespace Assembly.Tests.Infrastructure.Updates;

public sealed class ProviderSafetyAndApplyPreviewTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("assembly-safety-tests-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    [Fact]
    public void SessionSummaries_local_filter_excludes_remote_sessions_from_local_activity()
    {
        var topics = new Topics();
        using var db = AppDatabase.Open(Path.Combine(_root, "assembly.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts"), summaries);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);

        sessions.Add("remote-s1", "claude", "/repo", "workbox");
        hub.Publish("remote-s1", BatchTurnStarted("r1"));

        Assert.True(summaries.AnyRunOpen);
        Assert.False(summaries.AnyRunOpenWhere(id => sessions.Get(id) is not { Machine: not null }),
            "Remote open runs must not hold local TurnActivity / App Nap.");

        var local = sessions.Create("codex", "/repo");
        hub.Publish(local.SessionId, BatchTurnStarted("l1"));
        Assert.True(summaries.AnyRunOpenWhere(id => sessions.Get(id) is not { Machine: not null }));
    }

    [Fact]
    public async Task ProviderSafetyService_separates_terminals_from_agent_turns_and_blocks_provider_when_busy()
    {
        var topics = new Topics();
        using var db = AppDatabase.Open(Path.Combine(_root, "assembly.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts"), summaries);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        await using var registry = new SessionRegistry(hub, sessions, new FakeLauncher(), TimeProvider.System, TextWriter.Null, work);
        var ptyStarter = new TestPtyStarter();
        await using var terminals = new TerminalHost(ptyStarter, topics, TimeProvider.System, ("/bin/sh", null));
        var termDir = Directory.CreateDirectory(Path.Combine(_root, "term")).FullName;
        var startedTerminal = await terminals.StartAsync(new Assembly.Application.Features.Terminal.StartArgs(Cwd: termDir, Cols: 80, Rows: 24));

        var safety = new ProviderSafetyService(db, sessions, summaries, registry, terminals, null, null);
        Assert.True(await safety.IsProviderIdleAsync("local", "claude", CancellationToken.None));

        var session = sessions.Create("claude", "/repo");
        hub.Publish(session.SessionId, BatchTurnStarted("run-1"));
        Assert.False(await safety.IsProviderIdleAsync("local", "claude", CancellationToken.None));
        Assert.True(await safety.IsProviderIdleAsync("local", "codex", CancellationToken.None));

        var preview = await safety.BuildApplyPreviewAsync("local", [("local", "0.2.0")], CancellationToken.None);
        Assert.False(preview.CanApplyImmediately);
        Assert.Single(preview.ActiveAgentSessions);
        Assert.Single(preview.OpenTerminals);
        Assert.Equal(startedTerminal.Id, preview.OpenTerminals[0].TerminalId);

        // Ending turn removes ActiveAgentSessions while terminal remains listed separately.
        hub.Publish(session.SessionId, BatchTurnEnded("run-1"));
        var previewTerminalsOnly = await safety.BuildApplyPreviewAsync("local", [("local", "0.2.0")], CancellationToken.None);
        Assert.False(previewTerminalsOnly.CanApplyImmediately);
        Assert.Empty(previewTerminalsOnly.ActiveAgentSessions);
        Assert.Single(previewTerminalsOnly.OpenTerminals);
    }

    [Fact]
    public async Task TwoTrack_defers_busy_cli_update_until_NotifyActivityChanged_and_resumes_with_zero_polling()
    {
        var topics = new Topics();
        using var db = AppDatabase.Open(Path.Combine(_root, "assembly.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts"), summaries);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        await using var registry = new SessionRegistry(hub, sessions, new FakeLauncher(), TimeProvider.System, TextWriter.Null, work);
        var status = new MachineStatus(topics, ["box-a"]);
        var barrier = new ApplyBarrier();
        var progress = new UpdateProgress(status);
        var safety = new ProviderSafetyService(db, sessions, summaries, registry, null, null, null);

        var session = sessions.Create("claude", "/repo");
        hub.Publish(session.SessionId, BatchTurnStarted("r-busy"));

        var updatedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stageCalled = 0;

        var coordinator = new TwoTrackUpdateCoordinator(
            status, safety, barrier, progress, work, TextWriter.Null,
            autoUpdateToolsEnabled: () => true,
            autoDownloadUpdatesEnabled: () => true,
            isProviderProvisionedAndEnabled: _ => true,
            isProviderDisabledOrHeld: (_, _, _) => Task.FromResult(false),
            updateAdaptersSideBySideAsync: (_, _, _, _) => Task.CompletedTask,
            updateSingleCliAsync: (_, provider, ver, _) => { updatedTcs.TrySetResult($"{provider}@{ver}"); return Task.FromResult<string?>(null); },
            stageRemoteBackendAsync: (_, _, _) => { Interlocked.Increment(ref stageCalled); return Task.FromResult(new StagedRemoteRelease("0.2.0", "abc", "sha", "/stage", new(false, "t", "s"))); },
            applyStagedRemoteAsync: (_, _, _, _) => Task.CompletedTask,
            stageDesktopAsync: (_, _, _) => Task.CompletedTask,
            restartDesktopAsync: (_, _) => Task.CompletedTask,
            desktopReadyVersion: () => null,
            recheckMachine: _ => { },
            canStageDesktop: false);

        coordinator.AfterCheck(null, true, [new UpdateItem("cli", "claude", "1.0.0", "2.0.0", UpdateItem.Behind, ManagedBy: "native")]);

        // Wait briefly for initial deferral state to publish synchronously/off BackgroundWork.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (status.Items[0].Updates?.FirstOrDefault(u => u.Name == "claude")?.StageState != "waiting_idle")
            await Task.Delay(10, deadline.Token);
        Assert.False(updatedTcs.Task.IsCompleted);

        // End active run and notify event-driven coordinator.
        hub.Publish(session.SessionId, BatchTurnEnded("r-busy"));
        coordinator.NotifyActivityChanged();

        Assert.Equal("claude@2.0.0", await updatedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        // Verify Track 2 remote check stages without ever auto-applying.
        status.Reachable("box-a");
        coordinator.AfterCheck("box-a", true, [new UpdateItem("backend", "Backend", "0.1.0", "0.2.0", UpdateItem.Behind)]);
        while (status.Items.First(i => i.Name == "box-a").Updates?.First(u => u.Kind == "backend").StageState != "staged")
            await Task.Delay(10, deadline.Token);
        Assert.Equal(1, stageCalled);
    }

    [Fact]
    public async Task TwoTrack_does_not_report_waiting_for_active_session_during_transient_probe_and_resumes_on_notify()
    {
        var topics = new Topics();
        using var db = AppDatabase.Open(Path.Combine(_root, "assembly.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts"), summaries);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        var launchEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLaunch = new TaskCompletionSource<IAgentLink>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launcher = new FakeLauncher
        {
            Launch = async ct =>
            {
                launchEntered.TrySetResult(true);
                return await releaseLaunch.Task.WaitAsync(ct);
            }
        };
        await using var registry = new SessionRegistry(hub, sessions, launcher, TimeProvider.System, TextWriter.Null, work);
        var status = new MachineStatus(topics, []);
        var barrier = new ApplyBarrier();
        var progress = new UpdateProgress(status);
        var safety = new ProviderSafetyService(db, sessions, summaries, registry, null, null, null);
        var updatedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Start a transient probe_provider (no active chat turns) so SharedAdapter holds live probe work briefly.
        var probeDir = Directory.CreateDirectory(Path.Combine(_root, "probe")).FullName;
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var descriptor = launcher.Agents[0] with { Env = env };
        var targetId = ConfigTargetIdentity.Of(descriptor, env);
        var probeTask = ((IProviderAdapters)registry).ProbeAsync(descriptor, targetId, probeDir, CancellationToken.None);
        await launchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var coordinator = new TwoTrackUpdateCoordinator(
            status, safety, barrier, progress, work, TextWriter.Null,
            autoUpdateToolsEnabled: () => true,
            autoDownloadUpdatesEnabled: () => false,
            isProviderProvisionedAndEnabled: _ => true,
            isProviderDisabledOrHeld: (_, _, _) => Task.FromResult(false),
            updateAdaptersSideBySideAsync: (_, _, _, _) => Task.CompletedTask,
            updateSingleCliAsync: (_, provider, ver, _) => { updatedTcs.TrySetResult($"{provider}@{ver}"); return Task.FromResult<string?>(null); },
            stageRemoteBackendAsync: (_, _, _) => throw new InvalidOperationException(),
            applyStagedRemoteAsync: (_, _, _, _) => Task.CompletedTask,
            stageDesktopAsync: (_, _, _) => Task.CompletedTask,
            restartDesktopAsync: (_, _) => Task.CompletedTask,
            desktopReadyVersion: () => null,
            recheckMachine: _ => { },
            canStageDesktop: false);

        coordinator.AfterCheck(null, true, [new UpdateItem("cli", "claude", "1.0.0", "2.0.0", UpdateItem.Behind, ManagedBy: "native")]);

        // Wait for AutoToolsStatus update (~3 x 250ms retry ceiling) with zero active sessions: must NOT say Waiting for active session!
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (status.Items[0].AutoToolsStatus is null)
            await Task.Delay(25, deadline.Token);

        var autoStatus = status.Items[0].AutoToolsStatus!;
        Assert.Equal(0, autoStatus.DeferredCount);
        Assert.False(autoStatus.Summary?.Contains("active session", StringComparison.OrdinalIgnoreCase) ?? false,
            $"Unexpected active-session deferral summary during probe: {autoStatus.Summary}");
        Assert.NotEqual("waiting_idle", status.Items[0].Updates?.First(u => u.Name == "claude").StageState);
        Assert.False(updatedTcs.Task.IsCompleted);

        // Complete the transient probe and fire NotifyActivityChanged (as DesktopBackend effectCompleted does).
        releaseLaunch.SetException(new System.ComponentModel.Win32Exception(2));
        await probeTask;
        coordinator.NotifyActivityChanged();

        Assert.Equal("claude@2.0.0", await updatedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task ApplyBarrier_blocks_new_turns_during_apply_and_ApplyAll_respects_open_terminals()
    {
        var topics = new Topics();
        using var db = AppDatabase.Open(Path.Combine(_root, "assembly.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts"), summaries);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        await using var registry = new SessionRegistry(hub, sessions, new FakeLauncher(), TimeProvider.System, TextWriter.Null, work);
        var status = new MachineStatus(topics, ["box-a"]);
        status.Reachable("box-a");
        var barrier = new ApplyBarrier();
        var progress = new UpdateProgress(status);
        var openRemoteTerminals = new List<TerminalInfo> { new("t1", "/home/u", "bash", "bash", 80, 24, 1, null, DateTimeOffset.UtcNow, null) };
        var appliedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var safety = new ProviderSafetyService(db, sessions, summaries, registry, null,
            (_, _) => Task.FromResult<IReadOnlyList<TerminalInfo>>(openRemoteTerminals),
            (_, _) => { openRemoteTerminals.Clear(); return Task.CompletedTask; });

        var coordinator = new TwoTrackUpdateCoordinator(
            status, safety, barrier, progress, work, TextWriter.Null,
            autoUpdateToolsEnabled: () => false,
            autoDownloadUpdatesEnabled: () => true,
            isProviderProvisionedAndEnabled: _ => false,
            isProviderDisabledOrHeld: (_, _, _) => Task.FromResult(false),
            updateAdaptersSideBySideAsync: (_, _, _, _) => Task.CompletedTask,
            updateSingleCliAsync: (_, _, _, _) => Task.FromResult<string?>(null),
            stageRemoteBackendAsync: (_, _, _) => Task.FromResult(new StagedRemoteRelease("0.2.0", "abc", "sha", "/stage", new(false, "t", "s"))),
            applyStagedRemoteAsync: (m, _, _, _) =>
            {
                Assert.True(barrier.IsBlocked(m));
                appliedTcs.TrySetResult(m);
                return Task.CompletedTask;
            },
            stageDesktopAsync: (_, _, _) => Task.CompletedTask,
            restartDesktopAsync: (_, _) => Task.CompletedTask,
            desktopReadyVersion: () => null,
            recheckMachine: _ => { },
            canStageDesktop: false);

        coordinator.AfterCheck("box-a", true, [new UpdateItem("backend", "Backend", "0.1.0", "0.2.0", UpdateItem.Behind)]);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (status.Items.First(i => i.Name == "box-a").Updates?.First(u => u.Kind == "backend").StageState != "staged")
            await Task.Delay(10, deadline.Token);

        // Without AllowCloseTerminals, now_if_idle must refuse safely.
        var refused = await coordinator.ApplyAllAsync(new ApplyAllArgs("box-a", "now_if_idle", false), CancellationToken.None);
        Assert.False(refused.Started);
        Assert.Equal("open_terminals", refused.Reason);

        // Wait-idle arms and fires when terminal closes + barrier protects the swap.
        var waitReply = await coordinator.ApplyAllAsync(new ApplyAllArgs("box-a", "wait_idle", false), CancellationToken.None);
        Assert.False(waitReply.Started);
        Assert.True(waitReply.WaitingIdle);

        openRemoteTerminals.Clear();
        coordinator.NotifyActivityChanged();
        Assert.Equal("box-a", await appliedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        while (barrier.IsBlocked("box-a"))
            await Task.Delay(10, deadline.Token);
    }

    [Fact]
    public async Task CancelApplyWait_from_single_machine_clears_global_wait_and_blocks_later_resume()
    {
        var topics = new Topics();
        using var db = AppDatabase.Open(Path.Combine(_root, "assembly.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts"), summaries);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        await using var registry = new SessionRegistry(hub, sessions, new FakeLauncher(), TimeProvider.System, TextWriter.Null, work);
        var status = new MachineStatus(topics, ["box-a"]);
        status.Reachable("box-a");
        var barrier = new ApplyBarrier();
        var progress = new UpdateProgress(status);
        var openRemoteTerminals = new List<TerminalInfo> { new("t1", "/home/u", "bash", "bash", 80, 24, 1, null, DateTimeOffset.UtcNow, null) };
        var appliedLocal = 0;
        var appliedRemote = 0;

        var localSession = sessions.Create("claude", "/repo");
        hub.Publish(localSession.SessionId, BatchTurnStarted("r-local"));

        var safety = new ProviderSafetyService(db, sessions, summaries, registry, null,
            (_, _) => Task.FromResult<IReadOnlyList<TerminalInfo>>(openRemoteTerminals),
            (_, _) => { openRemoteTerminals.Clear(); return Task.CompletedTask; });

        var coordinator = new TwoTrackUpdateCoordinator(
            status, safety, barrier, progress, work, TextWriter.Null,
            autoUpdateToolsEnabled: () => false,
            autoDownloadUpdatesEnabled: () => true,
            isProviderProvisionedAndEnabled: _ => false,
            isProviderDisabledOrHeld: (_, _, _) => Task.FromResult(false),
            updateAdaptersSideBySideAsync: (_, _, _, _) => Task.CompletedTask,
            updateSingleCliAsync: (_, _, _, _) => Task.FromResult<string?>(null),
            stageRemoteBackendAsync: (_, _, _) => Task.FromResult(new StagedRemoteRelease("0.2.0", "abc", "sha", "/stage", new(false, "t", "s"))),
            applyStagedRemoteAsync: (_, _, _, _) => { Interlocked.Increment(ref appliedRemote); return Task.CompletedTask; },
            stageDesktopAsync: (_, _, _) => Task.CompletedTask,
            restartDesktopAsync: (_, _) => { Interlocked.Increment(ref appliedLocal); return Task.CompletedTask; },
            desktopReadyVersion: () => "0.2.0",
            recheckMachine: _ => { },
            canStageDesktop: true);

        coordinator.AfterCheck("box-a", true, [new UpdateItem("backend", "Backend", "0.1.0", "0.2.0", UpdateItem.Behind)]);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (status.Items.First(i => i.Name == "box-a").Updates?.First(u => u.Kind == "backend").StageState != "staged")
            await Task.Delay(10, deadline.Token);

        var waitReply = await coordinator.ApplyAllAsync(new ApplyAllArgs(null, "wait_idle", false), CancellationToken.None);
        Assert.True(waitReply.WaitingIdle);
        Assert.True(status.Items.First(i => i.Name is null).ApplyWaitingIdle);
        Assert.True(status.Items.First(i => i.Name == "box-a").ApplyWaitingIdle);

        // Cancelling from a single machine row clears ALL waiting rows from the global wait.
        Assert.True(coordinator.CancelApplyWait("box-a"));
        Assert.All(status.Items, item => Assert.False(item.ApplyWaitingIdle));

        // Becoming idle later must NOT resume the cancelled global wait.
        hub.Publish(localSession.SessionId, BatchTurnEnded("r-local"));
        openRemoteTerminals.Clear();
        coordinator.NotifyActivityChanged();
        await work.DisposeAsync();
        Assert.Equal(0, Volatile.Read(ref appliedLocal));
        Assert.Equal(0, Volatile.Read(ref appliedRemote));
    }

    [Fact]
    public async Task TryStartStage_unexpected_timeout_marks_failed_clears_bytes_and_allows_retry()
    {
        var topics = new Topics();
        using var db = AppDatabase.Open(Path.Combine(_root, "stage-timeout.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts-st"), summaries);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        await using var registry = new SessionRegistry(hub, sessions, new FakeLauncher(), TimeProvider.System, TextWriter.Null, work);
        var status = new MachineStatus(topics, []);
        var progress = new UpdateProgress(status);
        var safety = new ProviderSafetyService(db, sessions, summaries, registry, null, null, null);
        var attempts = 0;
        var ready = (string?)null;
        var coordinator = new TwoTrackUpdateCoordinator(
            status, safety, new ApplyBarrier(), progress, work, TextWriter.Null,
            () => false, () => true, _ => false, (_, _, _) => Task.FromResult(false),
            (_, _, _, _) => Task.CompletedTask, (_, _, _, _) => Task.FromResult<string?>(null),
            (_, _, _) => throw new InvalidOperationException(), (_, _, _, _) => Task.CompletedTask,
            (ver, _, _) =>
            {
                var n = Interlocked.Increment(ref attempts);
                status.DownloadBytes(null, 50, 500);
                if (n == 1) throw new OperationCanceledException("timed out");
                ready = ver;
                return Task.CompletedTask;
            },
            (_, _) => Task.CompletedTask, () => ready, _ => { }, canStageDesktop: true);

        UpdateItem[] items = [new("desktop", "Desktop", "0.1.0", "0.2.0", UpdateItem.Behind)];
        coordinator.AfterCheck(null, true, items);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (status.Items[0].Updates?.First(u => u.Kind == "desktop").StageState != "failed" || status.Items[0].Updating)
            await Task.Delay(10, deadline.Token);

        Assert.Null(status.Items[0].BytesDownloaded);
        Assert.Null(status.Items[0].BytesTotal);

        // Retry was NOT suppressed in _cancelledStageKeys because it was not user-cancelled.
        coordinator.AfterCheck(null, true, items);
        while (status.Items[0].Updates?.First(u => u.Kind == "desktop").StageState != "staged")
            await Task.Delay(10, deadline.Token);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task ApplyAll_cancel_and_cancelApplyWait_abort_WhenIdle_and_Restart_and_restore_wait_on_late_turn()
    {
        var topics = new Topics();
        using var db = AppDatabase.Open(Path.Combine(_root, "apply-cancel.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts-ac"), summaries);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        await using var registry = new SessionRegistry(hub, sessions, new FakeLauncher(), TimeProvider.System, TextWriter.Null, work);
        var status = new MachineStatus(topics, ["box-a"]);
        status.Reachable("box-a");
        var barrier = new ApplyBarrier();
        var progress = new UpdateProgress(status);
        var lateBlockerInjected = false;
        var remoteTerms = new List<TerminalInfo>();
        var injectOnRecheck = false;
        var recheckCount = 0;
        var s1 = sessions.Create("claude", "/repo");
        var safety = new ProviderSafetyService(db, sessions, summaries, registry, null,
            (_, _) =>
            {
                if (injectOnRecheck && Interlocked.Increment(ref recheckCount) == 2 && !lateBlockerInjected)
                {
                    lateBlockerInjected = true;
                    return Task.FromResult<IReadOnlyList<TerminalInfo>>([new("t-late", "/u", "bash", "bash", 80, 24, 1, null, DateTimeOffset.UtcNow, null)]);
                }
                return Task.FromResult<IReadOnlyList<TerminalInfo>>(remoteTerms);
            }, null);
        var remoteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remoteSecondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remoteCalls = 0;
        var restartEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarts = 0;

        var coordinator = new TwoTrackUpdateCoordinator(
            status, safety, barrier, progress, work, TextWriter.Null,
            () => false, () => true, _ => false, (_, _, _) => Task.FromResult(false),
            (_, _, _, _) => Task.CompletedTask, (_, _, _, _) => Task.FromResult<string?>(null),
            (_, _, _) => Task.FromResult(new StagedRemoteRelease("0.2.0", "abc", "sha", "/stage", new(false, "t", "s"))),
            async (_, _, _, ct) =>
            {
                if (Interlocked.Increment(ref remoteCalls) == 1) remoteEntered.TrySetResult();
                else remoteSecondEntered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            },
            (_, _, _) => Task.CompletedTask,
            async (_, ct) => { Interlocked.Increment(ref restarts); restartEntered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); },
            () => "0.2.0", _ => { }, canStageDesktop: true);
        var updates = new MachineUpdates(new FakeRestartSource(), status, new InstalledCalls(new FakeLauncher(), TimeProvider.System),
            (_, _) => Task.FromResult<InstalledTools?>(null), null, work, TextWriter.Null, progress);
        updates.EnableTwoTrack(coordinator);

        coordinator.AfterCheck("box-a", true, [new UpdateItem("backend", "Backend", "0.1.0", "0.2.0", UpdateItem.Behind)]);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (status.Items.First(i => i.Name == "box-a").Updates?.First(u => u.Kind == "backend").StageState != "staged")
            await Task.Delay(10, deadline.Token);

        // 1. Cancel mid-WhenIdleAtAsync via updates.Cancel("box-a"): clears barrier, Updating, and restores StageState=staged.
        var r1 = await coordinator.ApplyAllAsync(new ApplyAllArgs("box-a", "now_if_idle", false), CancellationToken.None);
        Assert.True(r1.Started);
        await remoteEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(barrier.IsBlocked("box-a"));
        Assert.True(updates.Cancel("box-a"));
        while (barrier.IsBlocked("box-a") || status.Items[1].Updating || status.Items[1].Updates![0].StageState != "staged")
            await Task.Delay(10, deadline.Token);

        // 2. Cancel mid-RestartAsync via updates.Cancel("local"): clears Restarting & barrier, allows subsequent apply.
        var r2 = await coordinator.ApplyAllAsync(new ApplyAllArgs("local", "now_if_idle", false), CancellationToken.None);
        Assert.True(r2.Started);
        await restartEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(status.Items[0].Restarting);
        Assert.True(status.Items[0].UpdateCancellable);
        Assert.True(updates.Cancel("local"));
        while (barrier.IsBlocked(null) || status.Items[0].Restarting || status.Items[0].UpdateCancellable)
            await Task.Delay(10, deadline.Token);

        // 3. Cancel wait_idle via updates.Cancel(): clears ApplyWaitingIdle and does NOT fire when turn finishes.
        var restartsBefore = Volatile.Read(ref restarts);
        hub.Publish(s1.SessionId, BatchTurnStarted("turn-0"));
        var rWait = await coordinator.ApplyAllAsync(new ApplyAllArgs("local", "wait_idle", false), CancellationToken.None);
        Assert.True(rWait.WaitingIdle);
        Assert.True(updates.Cancel());
        Assert.False(status.Items[0].ApplyWaitingIdle);
        hub.Publish(s1.SessionId, BatchTurnEnded("turn-0"));
        coordinator.NotifyActivityChanged();
        await Task.Delay(50, deadline.Token);
        Assert.Equal(restartsBefore, Volatile.Read(ref restarts));

        // 4. Late blocker appearing during ExecuteApplyAsync recheck before ApplyBarrier restores wait_idle instead of dropping it.
        remoteTerms.Add(new("t-busy", "/u", "bash", "bash", 80, 24, 1, null, DateTimeOffset.UtcNow, null));
        var r3 = await coordinator.ApplyAllAsync(new ApplyAllArgs("box-a", "wait_idle", false), CancellationToken.None);
        Assert.True(r3.WaitingIdle);
        remoteTerms.Clear();
        injectOnRecheck = true;
        coordinator.NotifyActivityChanged();
        while (!lateBlockerInjected || !status.Items[1].ApplyWaitingIdle) await Task.Delay(10, deadline.Token);
        Assert.False(remoteSecondEntered.Task.IsCompleted);

        coordinator.NotifyActivityChanged();
        await remoteSecondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(coordinator.CancelApplyWait("box-a"));
        while (barrier.IsBlocked("box-a") || status.Items[1].Updating) await Task.Delay(10, deadline.Token);
    }

    private sealed class FakeRestartSource : IUpdateSource
    {
        public Task<UpdateWanted> WantedAsync(CancellationToken ct, bool fresh = false) =>
            Task.FromResult(new UpdateWanted(null, "0.2.0", new Dictionary<string, string?>(), null, new Dictionary<string, string?>()));
        public bool StartsRemoteUpdates(string machine) => false;
        public Task InstallAsync(string machine, Action<string> progress, CancellationToken ct) => Task.CompletedTask;
        public Task UpdateAsync(IReadOnlyList<MachineBehind> machines, bool automatic, Action<string> progress, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public void HasLocalRunOpen_ignores_remote_turns_and_covers_local_runs_helpers_and_asks()
    {
        var topics = new Topics();
        using var db = AppDatabase.Open(Path.Combine(_root, "local-open.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts-lo"), summaries);
        var activity = new Assembly.Infrastructure.Diagnostics.TurnActivity();
        using var hub = new LiveHub(store, topics: topics, summaries: summaries,
            summaryChanged: _ => activity.Hold(Assembly.Desktop.Serve.DesktopBackend.HasLocalRunOpen(summaries, sessions)));

        sessions.Add("remote-s1", "claude", "/repo", "workbox");
        hub.Publish("remote-s1", BatchTurnStarted("r1"));
        Assert.False(Assembly.Desktop.Serve.DesktopBackend.HasLocalRunOpen(summaries, sessions));
        Assert.False(activity.Held);

        var local = sessions.Create("codex", "/repo");
        hub.Publish(local.SessionId, new RowBatch { Rows = { new NewRow(null, "a1", RowKind.Ask, JsonDocument.Parse("{\"state\":\"open\"}").RootElement.Clone(), 1000) } });
        Assert.True(Assembly.Desktop.Serve.DesktopBackend.HasLocalRunOpen(summaries, sessions));
        Assert.True(activity.Held);
    }

    private static RowBatch BatchTurnStarted(string runId) => new()
    {
        Rows = { new NewRow(runId, null, RowKind.Turn, JsonDocument.Parse("{\"state\":\"started\"}").RootElement.Clone(), 1000) }
    };

    private static RowBatch BatchTurnEnded(string runId) => new()
    {
        Rows = { new NewRow(runId, null, RowKind.Turn, JsonDocument.Parse("{\"state\":\"completed\"}").RootElement.Clone(), 2000) }
    };

    private sealed class TestPtyStarter : IPtyStarter
    {
        public IPty Start(PtyRequest request) => new FakePty();

        private sealed class FakePty : IPty
        {
            private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public int Pid => 99999;
            public Task<int> Exited => _exit.Task;
            public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            {
                try { await _exit.Task.WaitAsync(cancellationToken); }
                catch (OperationCanceledException) { }
                return 0;
            }
            public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken) => ValueTask.CompletedTask;
            public void Resize(int cols, int rows) { }
            public ValueTask DisposeAsync() { _exit.TrySetResult(0); return ValueTask.CompletedTask; }
        }
    }
}
