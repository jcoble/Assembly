using System.Text.Json;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Projects;
using Assembly.Domain.Rows;
using Assembly.Engine.Sessions;
using Assembly.Infrastructure.Chat;
using Assembly.Infrastructure.Chat.Attachments;
using Assembly.Infrastructure.Chat.Files;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.SessionContext;
using Assembly.Infrastructure.Transcript;
using Assembly.Tests.Features.Chat.Sessions;
using Microsoft.Extensions.Time.Testing;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Infrastructure.SessionContext;

public sealed class SessionContextAndImportCancellationTests
{
    [Fact]
    public async Task SessionContext_and_importProviderConversation_honor_cancellation_and_enforce_containment_and_idempotency()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-ctx-import-");
        try
        {
            var providerHome = Path.Combine(temp.FullName, "provider-home");
            var outsideDir = Path.Combine(temp.FullName, "outside");
            var workspaceDir = Path.Combine(temp.FullName, "workspace");
            var attachmentsRoot = Path.Combine(temp.FullName, "attachments");
            Directory.CreateDirectory(providerHome);
            Directory.CreateDirectory(outsideDir);
            Directory.CreateDirectory(workspaceDir);
            Directory.CreateDirectory(attachmentsRoot);

            var validTranscript = Path.Combine(providerHome, "session-abc.jsonl");
            await File.WriteAllLinesAsync(validTranscript,
            [
                """{"type":"user","timestamp":"2026-11-29T10:00:00Z","message":{"role":"user","content":"Check build status"}}""",
                """{"type":"assistant","timestamp":"2026-11-29T10:00:05Z","message":{"role":"assistant","content":[{"type":"text","text":"Build is green."}]}}"""
            ]);
            var outsideTranscript = Path.Combine(outsideDir, "secret.jsonl");
            await File.WriteAllTextAsync(outsideTranscript, """{"role":"user","text":"nope"}""");

            var topics = new TopicSet();
            var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(10_000));
            using var db = AppDatabase.Open(Path.Combine(temp.FullName, "app.db"), time, topics);
            var sessions = SessionStore.Open(db, time, workspaceDir);
            var rows = RowStore.Open(db);
            _ = new ProjectStore(db, time);
            var attachments = new AttachmentStore(attachmentsRoot);
            var launcher = new FakeLauncher
            {
                Agents =
                [
                    new AgentDescriptor(
                        "claude",
                        "Claude Code",
                        "claude-agent-acp",
                        [],
                        new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = providerHome },
                        VendorFamily: "claude")
                ]
            };
            var cutover = new SessionCutover(db, sessions, launcher, workspaceDir, time, owningHome: temp.FullName);
            await using var engine = EngineRuntime.Start(db, topics, time, new SessionLimits(() => 4, () => 8), cutover: cutover);

            var contextFeature = new SessionContextFeature(
                db, engine, rows, sessions, attachments, new DiskPathProbe(), temp.FullName, attachmentsRoot);
            var importFeature = new ProviderImportFeature(db, engine, sessions, launcher, time, owningHome: temp.FullName);

            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            var cancelledCall = new CallContext(cancelled.Token, "t", Peer: new OwnerPeer());
            var ownerCall = new CallContext(default, "t", Peer: new OwnerPeer());

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                contextFeature.TouchedFilesAsync(new("s1", workspaceDir), cancelledCall));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                contextFeature.AttachmentsAsync(new("s1"), cancelledCall));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                importFeature.PrepareImportAsync(
                    new("claude", "native-1", validTranscript, workspaceDir, "Imported"), cancelledCall));

            // Traversal and outside-root transcript paths must be refused.
            await Assert.ThrowsAsync<CallBadArguments>(() =>
                importFeature.PrepareImportAsync(
                    new("claude", "native-1", providerHome + "/../outside/secret.jsonl", workspaceDir), ownerCall));
            var outsideErr = await Assert.ThrowsAsync<CallFailed>(() =>
                importFeature.PrepareImportAsync(
                    new("claude", "native-1", outsideTranscript, workspaceDir), ownerCall));
            Assert.Equal("path_outside_root", outsideErr.Reason);

            // First import creates a session and inserts parsed rows; second import is idempotent.
            var applyFirst = await importFeature.PrepareImportAsync(
                new("claude", "native-1", validTranscript, workspaceDir, "Imported title"), ownerCall);
            var first = db.Writer.Write("test.import.1", applyFirst);
            Assert.False(first.AlreadyExisted);
            Assert.Equal(2, first.ImportedRows);
            Assert.False(string.IsNullOrWhiteSpace(first.SessionId));

            var applySecond = await importFeature.PrepareImportAsync(
                new("claude", "native-1", validTranscript, workspaceDir, "Imported title"), ownerCall);
            var second = db.Writer.Write("test.import.2", applySecond);
            Assert.True(second.AlreadyExisted);
            Assert.Equal(first.SessionId, second.SessionId);
            Assert.Equal(0, second.ImportedRows);

            // Touched files and attachments return structured summaries for the session.
            db.Writer.Write("test.seed.rows", scope =>
            {
                var toolPayload = JsonSerializer.Serialize(
                    new ToolPayload("Edit", "completed", "Updated app.ts", Path.Combine(workspaceDir, "src/app.ts"), 1, 0, false, Kind: "edit"),
                    RowJsonContext.Rows.ToolPayload);
                scope.Execute("""
                    INSERT INTO rows(session_id, seq, run_id, item_id, kind, payload, created_at)
                    VALUES($s, 10, NULL, 't1', 'tool', $p, 20000)
                    """, new SqlArg("$s", first.SessionId), new("$p", toolPayload));
                return scope.Execute("UPDATE sessions SET next_seq=11 WHERE session_id=$s", new SqlArg("$s", first.SessionId));
            });

            var touched = await contextFeature.TouchedFilesAsync(new(first.SessionId, workspaceDir), ownerCall);
            Assert.Single(touched.Files);
            Assert.Equal("src/app.ts", touched.Files[0].Path);
            Assert.Equal(1, touched.Files[0].Count);
            Assert.Equal(20000, touched.Files[0].LastTouchedMs);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
