using Assembly.Application.Common.Database;

namespace Assembly.Tests.Infrastructure.Remote;

public sealed class EngineMirrorTests
{
    [Fact]
    public async Task Mac_catches_up_after_remote_work_while_it_was_off()
    {
        await using var h = new TwoHosts();
        await h.Start();
        await h.StartMirror();
        await h.StopMac();
        for (var i = 0; i < 50; i++) h.Remote.Commit(1, "fifty");
        await h.StartMac();
        Assert.Equal("fifty", h.RowTitle);
        Assert.Equal(h.Remote.Through, h.Mac.Fixture.Number("SELECT through FROM engine_mirror WHERE state='live'"));
    }

    [Fact]
    public async Task Reconnect_resumes_from_cursor_without_repeat()
    {
        await using var h = new TwoHosts();
        await h.Start();
        await h.StartMirror();
        h.Remote.Commit(20);
        await h.Reached(20);
        await h.StopMirror();
        h.Remote.Commit(10, "thirty");
        await h.StartMirror();
        Assert.Equal(Enumerable.Range(1, 30).Select(i => (long)i), h.Mac.Fixture.Db.Query(
            "SELECT seq FROM engine_event WHERE machine=$m ORDER BY seq", r => r.Long(0), default,
            new SqlArg("$m", h.Remote.Fixture.Machine)));
        Assert.Equal("thirty", h.RowTitle);
    }

    [Fact]
    public async Task Compacted_past_cursor_resnapshots()
    {
        await using var h = new TwoHosts();
        await h.Start();
        h.Remote.Commit(1);
        await h.StartMirror();
        await h.StopMirror();
        h.Remote.Commit(30, "compacted");
        h.Remote.Fixture.Db.Writer.Write("test.compact", s => s.Execute(
            "DELETE FROM engine_event WHERE seq<25; UPDATE engine_meta SET retained_after=24"));
        await h.StartMirror();
        Assert.Equal("compacted", h.RowTitle);
        Assert.Equal(31, h.Mac.Fixture.Number("SELECT retained_after FROM engine_mirror WHERE state='live'"));
    }

    [Fact]
    public async Task Restored_remote_that_got_busy_resnapshots_and_keeps_no_old_events()
    {
        await using var h = new TwoHosts();
        await h.Start();
        await h.StartMirror();
        h.Remote.Commit(100, "backup");
        await h.Reached(100);
        using var backup = new TempDatabase();
        h.Remote.Fixture.BackupTo(backup.Path);
        h.Remote.Commit(80, "old history");
        await h.Reached(180);
        await h.StopMirror();
        var machine = h.Remote.Fixture.Machine;
        Assert.Equal(180, h.Mac.Fixture.Number("SELECT COUNT(*) FROM engine_event WHERE machine=$m", new SqlArg("$m", machine)));
        await h.Remote.Restore(backup.Path);
        Assert.Equal(machine, h.Remote.Fixture.Machine);
        Assert.Equal(100, h.Remote.Through);
        h.Remote.Commit(100, "restored", "session.restored");
        await h.StartMirror();
        Assert.Equal("restored", h.RowTitle);
        Assert.Equal(0, h.Mac.Fixture.Number("SELECT COUNT(*) FROM engine_event WHERE machine=$m", new SqlArg("$m", machine)));
        Assert.Equal(200, h.Mac.Fixture.Number("SELECT retained_after FROM engine_mirror WHERE state='live'"));
    }

    [Fact]
    public async Task Replaced_remote_starts_new_mirror_and_retires_old_machine()
    {
        await using var h = new TwoHosts();
        await h.Start();
        await h.StartMirror();
        h.Remote.Commit(2);
        await h.Reached(2);
        var old = h.Remote.Fixture.Machine;
        await h.StopMirror();
        await h.ReplaceRemote();
        h.Remote.Commit(1, "new machine");
        await h.StartMirror();
        Assert.Equal("retired", h.Mac.Fixture.Text("SELECT state FROM engine_mirror WHERE machine=$m", new SqlArg("$m", old)));
        Assert.Equal(0, h.Mac.Fixture.Number("SELECT COUNT(*) FROM engine_mirror_row WHERE machine=$m", new SqlArg("$m", old)));
        Assert.Equal(0, h.Mac.Fixture.Number("SELECT COUNT(*) FROM engine_event WHERE machine=$m", new SqlArg("$m", old)));
        Assert.Equal("new machine", h.RowTitle);
    }

    [Fact]
    [Trait("Tier", "Heavy")]
    public async Task Thirty_megabyte_snapshot_completes_without_filling_queue()
    {
        await using var h = new TwoHosts();
        await h.Start();
        var body = new string('x', 20000);
        h.Remote.Fixture.Db.Writer.Write("test.large", s =>
        {
            for (var i = 0; i < 1600; i++)
                s.Execute("""
                    INSERT INTO engine_message(id,version,machine,created_ms,updated_ms,sender_kind,to_session_id,text,mode,state,sender_label,framed)
                    SELECT $id,0,machine,1000,1000,'system',id,$body,'prompt','failed','Assembly',1
                    FROM engine_session WHERE id='s'
                    """, new("$id", $"large-{i:D4}"), new("$body", body));
            return 0;
        });
        await h.StartMirror();
        Assert.Equal(1601, h.Mac.Fixture.Count("engine_mirror_row"));
        Assert.True(h.Mac.Fixture.Number("SELECT SUM(length(row_json)) FROM engine_mirror_row") > 30 * 1024 * 1024);
        Assert.Equal(1600, h.Mac.Fixture.Number("""
            SELECT COUNT(*) FROM engine_mirror_row WHERE entity_kind='message'
                AND json_extract(row_json,'$.text')=$body AND json_extract(row_json,'$.textComplete')=1
                AND json_extract(row_json,'$.textUtf8Bytes')=20000 AND json_extract(row_json,'$.framed')=1
                AND json_extract(row_json,'$.senderLabel')='Assembly' AND json_extract(row_json,'$.toSessionId')='s'
                AND json_extract(row_json,'$.state')='failed'
            """, new SqlArg("$body", body)));
    }

    [Fact]
    public async Task Socket_drop_reopens_and_catches_up_without_mirror_timer()
    {
        await using var h = new TwoHosts();
        await h.Start();
        await h.StartMirror();
        h.Remote.Endpoint.DropAll();
        h.Remote.Commit(4, "reconnected");
        await h.Reached(4);
        Assert.Equal("reconnected", h.RowTitle);
    }

    [Fact]
    public async Task Mirror_has_no_timer_of_its_own()
    {
        await using var h = new TwoHosts();
        await h.Start();
        var time = new MirrorClock();
        await h.StartMirror(time);
        var calls = h.Remote.MachineCalls;
        time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, time.TimerRequests);
        Assert.Equal(calls, h.Remote.MachineCalls);
    }

    [Fact]
    public async Task A_burst_past_the_buffer_with_a_slow_mirror_keeps_the_connection_and_applies_every_event_once()
    {
        var remoteLog = new SharedLog();
        await using var h = new TwoHosts(remoteLog: remoteLog);
        await h.Start();
        var writer = new HeldWriter(h.Mac.Fixture.Db.Writer);
        await h.StartMirror(mirrorWriter: writer);
        writer.Hold();
        try
        {
            h.Remote.Commit(1);
            await writer.Held.WaitAsync(TimeSpan.FromSeconds(30));
            // One frame per event, far more than the stream's 16-frame buffer, while the mirror is stuck on the first.
            for (var i = 0; i < 40; i++) h.Remote.Commit(1, "burst");
            await remoteLog.WrittenAsync("engine stream fell behind").WaitAsync(TimeSpan.FromSeconds(30));

            // The same connection still answers calls while the mirror is behind.
            var answer = await h.ConnectedMachine.CallAsync("sessions", "page", System.Text.Json.JsonDocument.Parse("""{"limit":10}""").RootElement, false, default)
                .WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(System.Text.Json.JsonValueKind.Array, answer.GetProperty("sessions").ValueKind);
        }
        finally { writer.Release(); }
        await h.Reached(h.Remote.Through);
        Assert.Equal(Enumerable.Range(1, 41).Select(i => (long)i), h.Mac.Fixture.Db.Query(
            "SELECT seq FROM engine_event WHERE machine=$m ORDER BY seq", r => r.Long(0), default,
            new SqlArg("$m", h.Remote.Fixture.Machine)));
        Assert.Equal("burst", h.RowTitle);
        Assert.DoesNotContain("socket lost", remoteLog.ToString());
    }

    [Fact]
    public async Task Deleting_a_session_tree_propagates_over_engine_stream_and_drops_mirrored_rows_without_reconnect()
    {
        await using var h = new TwoHosts();
        await h.Start();
        h.Remote.Fixture.SeedSession("keep-s");
        h.Remote.Fixture.Db.Writer.Write("test.seed-tree", s =>
        {
            var machine = h.Remote.Fixture.Machine;
            s.Execute("""
                INSERT INTO engine_session(id,version,machine,created_ms,updated_ms,provider,folder,title,state,activity_state,parent_id,holder,epoch,cancel_requested)
                VALUES('child-s',0,$m,1000,1000,'claude','/tmp','Child','idle','idle','s','local',0,0);
                INSERT INTO engine_run(id,version,machine,created_ms,updated_ms,owner_session_id,state,owner_loss_limit_ms)
                VALUES('run-1',0,$m,1000,1000,'s','running',300000);
                INSERT INTO engine_step(id,version,machine,created_ms,updated_ms,run_id,name,session_id,state,attempt,max_attempts,required,rule_skippable)
                VALUES('step-1',0,$m,1000,1000,'run-1','build','child-s','running',1,1,1,0);
                INSERT INTO engine_needs_me(id,version,machine,created_ms,updated_ms,session_id,run_id,step_id,kind,text,options_json,state,display_number)
                VALUES('need-1',0,$m,1000,1000,'s','run-1','step-1','question','Confirm?','[]','open',1);
                """, new SqlArg("$m", machine));
            return 0;
        });
        await h.StartMirror();

        var machine = h.Remote.Fixture.Machine;
        var beforeGeneration = h.Mac.Fixture.Number("SELECT generation FROM engine_mirror WHERE machine=$m", new SqlArg("$m", machine));
        var beforeThrough = h.Remote.Through;
        Assert.Equal(1, h.Mac.Fixture.Number("SELECT COUNT(*) FROM engine_mirror_row WHERE machine=$m AND entity_kind='session' AND entity_id='s'", new SqlArg("$m", machine)));
        Assert.Equal(1, h.Mac.Fixture.Number("SELECT COUNT(*) FROM engine_mirror_row WHERE machine=$m AND entity_kind='session' AND entity_id='child-s'", new SqlArg("$m", machine)));
        Assert.Equal(1, h.Mac.Fixture.Number("SELECT COUNT(*) FROM engine_mirror_row WHERE machine=$m AND entity_kind='session' AND entity_id='keep-s'", new SqlArg("$m", machine)));
        Assert.Equal(1, h.Mac.Fixture.Number("SELECT COUNT(*) FROM engine_mirror_row WHERE machine=$m AND entity_kind='run' AND entity_id='run-1'", new SqlArg("$m", machine)));
        Assert.Equal(1, h.Mac.Fixture.Number("SELECT COUNT(*) FROM engine_mirror_row WHERE machine=$m AND entity_kind='step' AND entity_id='step-1'", new SqlArg("$m", machine)));
        Assert.Equal(1, h.Mac.Fixture.Number("SELECT COUNT(*) FROM engine_mirror_row WHERE machine=$m AND entity_kind='needs_me' AND entity_id='need-1'", new SqlArg("$m", machine)));

        var deleted = h.Remote.Fixture.Db.Writer.Write("test.delete-tree",
            s => h.Remote.Runtime.Commands.DeleteSessionTree(s, ["s"], 5000));
        Assert.Equal(["child-s", "s"], deleted.Order().ToArray());
        Assert.True(h.Remote.Through > beforeThrough);

        await h.Reached(h.Remote.Through);

        Assert.Equal(beforeGeneration, h.Mac.Fixture.Number("SELECT generation FROM engine_mirror WHERE machine=$m", new SqlArg("$m", machine)));
        Assert.Equal(0, h.Mac.Fixture.Number("SELECT COUNT(*) FROM engine_mirror_row WHERE machine=$m AND entity_kind='session' AND entity_id IN ('s','child-s')", new SqlArg("$m", machine)));
        Assert.Equal(0, h.Mac.Fixture.Number("SELECT COUNT(*) FROM engine_mirror_row WHERE machine=$m AND entity_kind='run' AND entity_id='run-1'", new SqlArg("$m", machine)));
        Assert.Equal(0, h.Mac.Fixture.Number("SELECT COUNT(*) FROM engine_mirror_row WHERE machine=$m AND entity_kind='step' AND entity_id='step-1'", new SqlArg("$m", machine)));
        Assert.Equal(0, h.Mac.Fixture.Number("SELECT COUNT(*) FROM engine_mirror_row WHERE machine=$m AND entity_kind='needs_me' AND entity_id='need-1'", new SqlArg("$m", machine)));
        Assert.Equal(1, h.Mac.Fixture.Number("SELECT COUNT(*) FROM engine_mirror_row WHERE machine=$m AND entity_kind='session' AND entity_id='keep-s'", new SqlArg("$m", machine)));
        var kinds = h.Mac.Fixture.Db.Query(
            "SELECT kind FROM engine_event WHERE machine=$m AND seq>$after ORDER BY seq",
            r => r.Text(0), default, new SqlArg("$m", machine), new("$after", beforeThrough));
        Assert.Contains("session.deleted", kinds);
        Assert.Contains("run.deleted", kinds);
        Assert.Contains("step.deleted", kinds);
        Assert.Contains("needs_me.deleted", kinds);
    }

    /// <summary>Holds the mirror's event writes (not its snapshot or bookkeeping) until released: a slow consumer.</summary>
    private sealed class HeldWriter(IAtomicWriter inner) : IAtomicWriter
    {
        private readonly ManualResetEventSlim _open = new(true);
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Held => _held.Task;
        public void Hold() => _open.Reset();
        public void Release() => _open.Set();
        public T Write<T>(string what, Func<IWriteScope, T> write)
        {
            if (what == "engine.mirror.events" && !_open.IsSet)
            {
                _held.TrySetResult();
                if (!_open.Wait(TimeSpan.FromSeconds(60))) throw new TimeoutException("the held mirror write was never released");
            }
            return inner.Write(what, write);
        }
    }

    private sealed class MirrorClock : TimeProvider
    {
        private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider _time = new();
        public int TimerRequests;
        public override DateTimeOffset GetUtcNow() => _time.GetUtcNow();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref TimerRequests);
            return _time.CreateTimer(callback, state, dueTime, period);
        }
        public void Advance(TimeSpan by) => _time.Advance(by);
    }
}
