using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Projects;
using Assembly.Engine.Sessions;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Remote;
using Assembly.Infrastructure.Transcript;
using Assembly.Tests.Features.Chat.Sessions;
using Assembly.Tests.Infrastructure.Remote;
using Microsoft.Extensions.Time.Testing;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Infrastructure.Transcript;

public sealed class ProviderConversationDedupTests
{
    [Fact]
    public async Task Remote_fanout_preserves_ownedSessionId_and_local_delete_clears_ownedSessionId_on_rescan()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-remote-dedup-");
        try
        {
            var codexHome = Path.Combine(temp.FullName, "codex-home");
            var sessionsDir = Path.Combine(codexHome, "sessions", "2026", "12", "06");
            var localCwd = Path.Combine(temp.FullName, "notes-repo");
            var checkouts = Path.Combine(temp.FullName, "checkouts");
            Directory.CreateDirectory(sessionsDir);
            Directory.CreateDirectory(localCwd);
            Directory.CreateDirectory(checkouts);

            var cwdJson = System.Text.Json.JsonSerializer.Serialize(localCwd);
            var localRollout = Path.Combine(sessionsDir, "rollout-2026-12-06T12-00-00-local-codex-1.jsonl");
            await File.WriteAllLinesAsync(localRollout,
            [
                $$$"""{"type":"session_meta","timestamp":"2026-12-06T12:00:00Z","payload":{"id":"local-codex-1","cwd":{{{cwdJson}}},"source":"cli"}}""",
                """{"type":"event_msg","timestamp":"2026-12-06T12:00:05Z","payload":{"type":"user_message","message":"Local prompt"}}"""
            ]);

            var launcher = new FakeLauncher
            {
                Agents =
                [
                    new AgentDescriptor(
                        "codex",
                        "Codex",
                        "codex-acp",
                        [],
                        new Dictionary<string, string> { ["CODEX_HOME"] = codexHome },
                        VendorFamily: "codex")
                ]
            };

            var topics = new TopicSet();
            var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(10_000));
            using var db = AppDatabase.Open(Path.Combine(temp.FullName, "app.db"), time, topics);
            var sessions = SessionStore.Open(db, time, checkouts);
            _ = RowStore.Open(db);
            _ = new ProjectStore(db, time);
            var cutover = new SessionCutover(db, sessions, launcher, checkouts, time, owningHome: temp.FullName);
            await using var engine = EngineRuntime.Start(db, topics, time, new SessionLimits(() => 4, () => 8), cutover: cutover);

            var remoteOwnedSession = new DiscoveredExternalSession(
                NativeSessionId: "remote-codex-1",
                Provider: "codex",
                Icon: "icons/square-terminal.svg",
                TranscriptPath: "/home/blackcolours/.codex/sessions/rollout-remote-codex-1.jsonl",
                Cwd: "/home/blackcolours/notes-repo",
                Title: "Remote imported CLI session",
                Model: "gpt-5.4-codex",
                BranchHint: "main",
                UpdatedAtMs: DateTimeOffset.Parse("2026-12-06T12:05:00Z").ToUnixTimeMilliseconds(),
                MessageCount: 2,
                LatestTurnPreview: "Agent: VERIFY-TSK1768-OK",
                ResumeCommand: "cd /home/blackcolours/notes-repo && codex resume remote-codex-1",
                Machine: "local",
                OwnedSessionId: "remote-owned-guid-1");

            IReadOnlyList<(string Name, ProviderConversationDiscoveryFeature.RemoteListQuery Query)> Remotes() =>
            [
                ("workbox-test", (_, _) => Task.FromResult(new ListProviderConversationsResult([remoteOwnedSession])))
            ];

            var discovery = new ProviderConversationDiscoveryFeature(db, engine, launcher, remoteSources: Remotes);
            var import = new ProviderImportFeature(db, engine, sessions, launcher, time);
            var ownerCall = new CallContext(default, "t", Peer: new OwnerPeer());

            var initial = await discovery.ListAsync(new ListProviderConversationsArgs(), ownerCall);
            var remoteDiscovered = Assert.Single(initial.Sessions, s => s.Machine == "workbox-test");
            Assert.Equal("remote-owned-guid-1", remoteDiscovered.OwnedSessionId);

            var localDiscovered = Assert.Single(initial.Sessions, s => s.Machine == "local");
            Assert.Null(localDiscovered.OwnedSessionId);

            // Importing the local CLI session binds OwnedSessionId on subsequent scans.
            var applyImport = await import.PrepareImportAsync(
                new ImportProviderConversationArgs(
                    localDiscovered.Provider,
                    localDiscovered.NativeSessionId,
                    localDiscovered.TranscriptPath,
                    localDiscovered.Cwd,
                    localDiscovered.Title),
                ownerCall);
            var imported = db.Writer.Write("test.import.dedup", applyImport);

            var afterImport = await discovery.ListAsync(new ListProviderConversationsArgs(Machine: "local"), ownerCall);
            var localAfterImport = Assert.Single(afterImport.Sessions);
            Assert.Equal(imported.SessionId, localAfterImport.OwnedSessionId);

            // Deleting the Assembly session clears OwnedSessionId so the CLI transcript reappears as Resumable.
            db.Writer.Write("test.delete.dedup", scope =>
                scope.Execute("DELETE FROM session_info WHERE session_id=$id", new SqlArg("$id", imported.SessionId)));

            var afterDelete = await discovery.ListAsync(new ListProviderConversationsArgs(Machine: "local"), ownerCall);
            var localAfterDelete = Assert.Single(afterDelete.Sessions);
            Assert.Null(localAfterDelete.OwnedSessionId);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void SessionStore_ApplyRemote_persists_AcpSessionId_and_preserves_existing_value_on_null_push()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-apply-remote-acp-");
        try
        {
            var checkouts = Path.Combine(temp.FullName, "checkouts");
            Directory.CreateDirectory(checkouts);
            var topics = new TopicSet();
            var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(10_000));
            using var db = AppDatabase.Open(Path.Combine(temp.FullName, "app.db"), time, topics);
            var sessions = SessionStore.Open(db, time, checkouts);

            const string remoteMachine = "workbox-test";
            const string sessionId = "remote-session-1";
            sessions.Add(sessionId, "codex", "/home/blackcolours/notes-repo", remoteMachine);
            Assert.Null(sessions.Get(sessionId)!.AcpSessionId);

            var baseItem = sessions.Item(sessions.Get(sessionId)!);
            var applied = sessions.ApplyRemote(
                baseItem with { AcpSessionId = "native-codex-remote-42", UpdatedAt = 20_000 },
                remoteMachine);
            Assert.True(applied);
            Assert.Equal("native-codex-remote-42", sessions.Get(sessionId)!.AcpSessionId);

            // A follow-up push without AcpSessionId must keep the persisted AcpSessionId via COALESCE.
            var appliedNull = sessions.ApplyRemote(
                baseItem with { AcpSessionId = null, Title = "Updated remote title", UpdatedAt = 30_000 },
                remoteMachine);
            Assert.True(appliedNull);
            var updated = sessions.Get(sessionId)!;
            Assert.Equal("native-codex-remote-42", updated.AcpSessionId);
            Assert.Equal("Updated remote title", updated.Title);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task WaitForMirroredSessionCoreAsync_wakes_on_applied_signal_handles_lost_wakeup_timeout_stop_and_cancellation()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-mirror-wait-");
        try
        {
            var topics = new TopicSet();
            var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(10_000));
            using var db = AppDatabase.Open(Path.Combine(temp.FullName, "app.db"), time, topics);
            var sessions = SessionStore.Open(db, time, temp.FullName);
            _ = RowStore.Open(db);
            var cutover = new SessionCutover(db, sessions, new FakeLauncher(), temp.FullName, time, owningHome: temp.FullName);
            await using var engine = EngineRuntime.Start(db, topics, time, new SessionLimits(() => 4, () => 8), cutover: cutover);

            const string remoteMachineId = "remote-engine-1";
            const string remoteName = "workbox-test";
            db.Writer.Write("test.seed.mirror", scope => scope.Execute("""
                INSERT INTO engine_mirror(machine, name, generation, state, through, retained_after, updated_ms)
                VALUES($m, $name, 1, 'live', 1, 0, 10000);
                """, new SqlArg("$m", remoteMachineId), new("$name", remoteName)));

            void InsertMirroredSession(string sessionId) =>
                db.Writer.Write("test.insert.mirror.row", scope => scope.Execute("""
                    INSERT INTO engine_mirror_row(machine, generation, entity_kind, entity_id, version, row_json)
                    VALUES($m, 1, 'session', $id, 1, '{}');
                    """, new SqlArg("$m", remoteMachineId), new("$id", sessionId)));

            Action? applied = null;
            var activeSubs = 0;
            void Subscribe(Action handler) { applied += handler; activeSubs++; }
            void Unsubscribe(Action handler) { applied -= handler; activeSubs--; }

            // 1. Fast path: already present -> returns true immediately with zero subscriptions.
            InsertMirroredSession("already-present");
            var immediate = await RemoteConnections.WaitForMirroredSessionCoreAsync(
                () => RemoteConnections.HasLiveMirroredSession(db, remoteName, "already-present", CancellationToken.None),
                Subscribe, Unsubscribe, CancellationToken.None, TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.True(immediate);
            Assert.Equal(0, activeSubs);

            // 2. Async push arrival: wakes immediately when row commits and Applied fires, then unsubscribes.
            var waiting = RemoteConnections.WaitForMirroredSessionCoreAsync(
                () => RemoteConnections.HasLiveMirroredSession(db, remoteName, "arrives-async", CancellationToken.None),
                Subscribe, Unsubscribe, CancellationToken.None, TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.False(waiting.IsCompleted);
            Assert.Equal(1, activeSubs);
            InsertMirroredSession("arrives-async");
            applied?.Invoke();
            Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(0, activeSubs);

            // 3. Lost-wakeup guard: row commits during subscribe before Check() runs -> returns true immediately.
            var lostWakeup = await RemoteConnections.WaitForMirroredSessionCoreAsync(
                () => RemoteConnections.HasLiveMirroredSession(db, remoteName, "arrives-during-sub", CancellationToken.None),
                handler => { Subscribe(handler); InsertMirroredSession("arrives-during-sub"); },
                Unsubscribe, CancellationToken.None, TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.True(lostWakeup);
            Assert.Equal(0, activeSubs);

            // 4. Timeout: never arrives -> returns false cleanly and unsubscribes without throwing.
            var timedOut = await RemoteConnections.WaitForMirroredSessionCoreAsync(
                () => RemoteConnections.HasLiveMirroredSession(db, remoteName, "never-arrives", CancellationToken.None),
                Subscribe, Unsubscribe, CancellationToken.None, TimeSpan.FromMilliseconds(100), CancellationToken.None);
            Assert.False(timedOut);
            Assert.Equal(0, activeSubs);

            // 5. Mirror stopping: exits promptly with false and unsubscribes.
            using var mirrorStop = new CancellationTokenSource();
            var stopWait = RemoteConnections.WaitForMirroredSessionCoreAsync(
                () => RemoteConnections.HasLiveMirroredSession(db, remoteName, "mirror-stopped", CancellationToken.None),
                Subscribe, Unsubscribe, mirrorStop.Token, TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.Equal(1, activeSubs);
            await mirrorStop.CancelAsync();
            Assert.False(await stopWait.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(0, activeSubs);

            // 6. Caller cancellation: throws OperationCanceledException promptly and unsubscribes.
            using var callerCts = new CancellationTokenSource();
            var cancelWait = RemoteConnections.WaitForMirroredSessionCoreAsync(
                () => RemoteConnections.HasLiveMirroredSession(db, remoteName, "caller-cancelled", CancellationToken.None),
                Subscribe, Unsubscribe, CancellationToken.None, TimeSpan.FromSeconds(5), callerCts.Token);
            Assert.Equal(1, activeSubs);
            await callerCts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelWait.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(0, activeSubs);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Remote_importProviderConversation_waits_for_EngineMirror_before_returning_so_engine_entity_is_immediately_readable()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-remote-import-mirror-");
        try
        {
            var codexHome = Path.Combine(temp.FullName, "codex-home");
            var sessionsDir = Path.Combine(codexHome, "sessions", "2026", "12", "06");
            var remoteCwd = Path.Combine(temp.FullName, "notes-repo");
            var checkouts = Path.Combine(temp.FullName, "checkouts");
            Directory.CreateDirectory(sessionsDir);
            Directory.CreateDirectory(remoteCwd);
            Directory.CreateDirectory(checkouts);

            var cwdJson = System.Text.Json.JsonSerializer.Serialize(remoteCwd);
            var rolloutPath = Path.Combine(sessionsDir, "rollout-2026-12-06T12-30-00-remote-race-1.jsonl");
            await File.WriteAllLinesAsync(rolloutPath,
            [
                $$$"""{"type":"session_meta","timestamp":"2026-12-06T12:30:00Z","payload":{"id":"remote-race-1","cwd":{{{cwdJson}}},"source":"cli"}}""",
                """{"type":"event_msg","timestamp":"2026-12-06T12:30:05Z","payload":{"type":"user_message","message":"Verify mirror readiness before open"}}""",
                """{"type":"event_msg","timestamp":"2026-12-06T12:30:06Z","payload":{"type":"agent_message","message":"Mirrored cleanly."}}"""
            ]);

            var launcher = new FakeLauncher
            {
                Agents =
                [
                    new AgentDescriptor(
                        "codex",
                        "Codex",
                        "codex-acp",
                        [],
                        new Dictionary<string, string> { ["CODEX_HOME"] = codexHome },
                        VendorFamily: "codex")
                ]
            };

            await using var h = new TwoHosts(
                forwardCommands: true,
                machineLauncher: launcher,
                checkouts: checkouts,
                owningHome: temp.FullName);
            h.Remote.AdditionalFeatures = calls =>
            {
                _ = new ProjectStore(h.Remote.Fixture.Db, h.Remote.Fixture.Time);
                new ProviderImportFeature(
                    h.Remote.Fixture.Db,
                    h.Remote.Runtime,
                    h.Remote.Sessions,
                    launcher,
                    h.Remote.Fixture.Time).Register(calls);
            };
            await h.Start();
            await h.StartMirror();

            var macImport = new ProviderImportFeature(
                h.Mac.Fixture.Db,
                h.Mac.Runtime,
                h.Mac.Sessions,
                launcher,
                h.Mac.Fixture.Time,
                h.Connections);
            var ownerCall = new CallContext(default, "t", Peer: new OwnerPeer());

            var apply = await macImport.PrepareImportAsync(
                new ImportProviderConversationArgs(
                    "codex",
                    "remote-race-1",
                    rolloutPath,
                    remoteCwd,
                    "Remote mirror race test",
                    Machine: "workbox-test"),
                ownerCall);
            var imported = h.Mac.Fixture.Db.Writer.Write("test.remote.import", apply);

            Assert.False(imported.AlreadyExisted);
            Assert.Equal("workbox-test", imported.Machine);
            Assert.False(string.IsNullOrWhiteSpace(imported.SessionId));

            // Immediately after import returns (zero sleep/retry), Desktop's EngineMirror must already hold the live session row.
            Assert.True(RemoteConnections.HasLiveMirroredSession(h.Mac.Fixture.Db, "workbox-test", imported.SessionId, CancellationToken.None));
            var entity = h.Mac.Runtime.Reader.Entity("session", imported.SessionId, CancellationToken.None, source: h.Remote.Fixture.Machine);
            Assert.True(entity.HasValue, "Desktop engine/entity must find the mirrored remote session immediately after import returns.");
            Assert.Equal("Remote mirror race test", entity.Value.GetProperty("title").GetString());
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
