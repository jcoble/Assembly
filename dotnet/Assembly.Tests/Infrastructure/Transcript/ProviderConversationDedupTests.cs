using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Projects;
using Assembly.Engine.Sessions;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Transcript;
using Assembly.Tests.Features.Chat.Sessions;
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
}
