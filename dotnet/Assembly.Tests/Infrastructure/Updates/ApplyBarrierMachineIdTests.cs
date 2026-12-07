using Assembly.Application.Common;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Remote.Install;
using Assembly.Infrastructure.Topics;
using Assembly.Infrastructure.Updates;
using Assembly.Tests.Features.Chat.Sessions;

namespace Assembly.Tests.Infrastructure.Updates;

public sealed class ApplyBarrierMachineIdTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("assembly-barrier-id-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task TwoTrack_apply_acquires_barrier_for_both_saved_name_and_remote_engine_machine_id()
    {
        var topics = new Topics();
        using var db = AppDatabase.Open(Path.Combine(_root, "barrier-engine-id.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts-barrier"), summaries);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        await using var registry = new SessionRegistry(hub, sessions, new FakeLauncher(), TimeProvider.System, TextWriter.Null, work);
        db.Writer.Write("mirror.barrier", scope =>
        {
            scope.Execute("CREATE TABLE IF NOT EXISTS engine_mirror(machine TEXT PRIMARY KEY, name TEXT NOT NULL, generation INTEGER NOT NULL DEFAULT 0, through INTEGER NOT NULL DEFAULT 0, at_json TEXT, retained_after INTEGER NOT NULL DEFAULT 0, state TEXT NOT NULL, updated_ms INTEGER NOT NULL DEFAULT 0);");
            scope.Execute("INSERT INTO engine_mirror(machine,name,generation,through,retained_after,state,updated_ms) VALUES('engine-wb-apply','workbox-apply',1,0,0,'live',1000);");
            return 0;
        });

        var status = new MachineStatus(topics, ["workbox-apply"]);
        status.Reachable("workbox-apply");
        var barrier = new ApplyBarrier();
        var safety = new ProviderSafetyService(db, sessions, summaries, registry, null, null, null);
        string? seenByName = null;
        string? seenByEngineId = null;

        var coordinator = new TwoTrackUpdateCoordinator(
            status, safety, barrier, new UpdateProgress(status), work, TextWriter.Null,
            autoUpdateToolsEnabled: () => false, autoDownloadUpdatesEnabled: () => true,
            isProviderProvisionedAndEnabled: _ => false, isProviderDisabledOrHeld: (_, _, _) => Task.FromResult(false),
            updateAdaptersSideBySideAsync: (_, _, _, _) => Task.CompletedTask,
            updateSingleCliAsync: (_, _, _, _) => Task.FromResult<string?>(null),
            stageRemoteBackendAsync: (_, _, _) => Task.FromResult(new StagedRemoteRelease("0.2.0", "abc", "sha", "/stage", new(false, "t", "s"))),
            applyStagedRemoteAsync: (_, _, _, _) =>
            {
                seenByName = barrier.RejectionReason("workbox-apply");
                seenByEngineId = barrier.RejectionReason("engine-wb-apply");
                return Task.CompletedTask;
            },
            stageDesktopAsync: (_, _, _) => Task.CompletedTask,
            restartDesktopAsync: (_, _) => Task.CompletedTask,
            desktopReadyVersion: () => null, recheckMachine: _ => { }, canStageDesktop: false);

        coordinator.AfterCheck("workbox-apply", true, [new UpdateItem("backend", "assembly-host", "0.1.0", "0.2.0", UpdateItem.Behind)]);
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (status.Items.Single(i => i.Name == "workbox-apply").Updates?.Any(u => u.StageState == "staged") != true)
            await Task.Delay(15, wait.Token);

        var reply = await coordinator.ApplyAllAsync(new ApplyAllArgs("workbox-apply", "now_if_idle"), CancellationToken.None);
        Assert.True(reply.Started);
        await work.DisposeAsync();
        Assert.Equal("updating_restart", seenByName);
        Assert.Equal("updating_restart", seenByEngineId);
        Assert.Null(barrier.RejectionReason("workbox-apply"));
        Assert.Null(barrier.RejectionReason("engine-wb-apply"));
    }
}
