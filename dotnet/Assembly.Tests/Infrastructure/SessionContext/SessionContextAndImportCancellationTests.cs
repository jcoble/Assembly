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
using Assembly.Infrastructure.Projects;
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
            var importFeature = new ProviderImportFeature(db, engine, sessions, launcher, time);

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

    [Fact]
    public async Task SessionContext_parses_labeled_attached_image_lines_and_Codex_truncated_transcript_checks_header_and_Agents_reports_real_total()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-b2b-regressions-");
        try
        {
            var workspaceDir = Path.Combine(temp.FullName, "workspace");
            var attachmentsRoot = Path.Combine(temp.FullName, "attachments");
            Directory.CreateDirectory(workspaceDir);
            Directory.CreateDirectory(attachmentsRoot);

            var topics = new TopicSet();
            var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(10_000));
            using var db = AppDatabase.Open(Path.Combine(temp.FullName, "app.db"), time, topics);
            var sessions = SessionStore.Open(db, time, workspaceDir);
            var rows = RowStore.Open(db);
            _ = new ProjectStore(db, time);
            var attachments = new AttachmentStore(attachmentsRoot);
            var launcher = new FakeLauncher();
            var cutover = new SessionCutover(db, sessions, launcher, workspaceDir, time, owningHome: temp.FullName);
            await using var engine = EngineRuntime.Start(db, topics, time, new SessionLimits(() => 4, () => 8), cutover: cutover);

            var contextFeature = new SessionContextFeature(
                db, engine, rows, sessions, attachments, new DiskPathProbe(), temp.FullName, attachmentsRoot);
            var agentsFeature = new AgentsTranscriptFeature(db, engine, sessions, launcher);
            var ownerCall = new CallContext(default, "t", Peer: new OwnerPeer());

            // 1. Regression: "Attached image: <path> (annotated-page.png)" resolves owned file, label, size, and thumbnail.
            byte[] tinyPng =
            [
                0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
                0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x08, 0x02, 0x00, 0x00, 0x00, 0x90, 0x77, 0x53,
                0xDE, 0x00, 0x00, 0x00, 0x0C, 0x49, 0x44, 0x41, 0x54, 0x08, 0xD7, 0x63, 0xF8, 0xCF, 0xC0, 0x00,
                0x00, 0x03, 0x01, 0x01, 0x00, 0x18, 0xDD, 0x8D, 0xB0, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E,
                0x44, 0xAE, 0x42, 0x60, 0x82
            ];
            var sessionId = "s-labeled-attach";
            var childId = "s-child-truncated";
            var savedPath = await attachments.SaveAsync(
                sessionId, Assembly.Application.Common.Images.ImageType.ForExtension("png")!, tinyPng, CancellationToken.None);

            db.Writer.Write("test.seed.regressions", scope =>
            {
                scope.Execute("""
                    INSERT INTO sessions(session_id, next_seq) VALUES($s, 2), ($c, 6);
                    INSERT INTO session_info(session_id, agent, repo_url, title, created_at, updated_at, working_folder)
                    VALUES($s, 'claude', $w, 'Parent', 1000, 2000, $w);
                    INSERT INTO session_info(session_id, agent, repo_url, title, created_at, updated_at, parent_session_id, helper, working_folder)
                    VALUES($c, 'claude', $w, 'Child', 1000, 2000, $s, 1, $w);
                    """, new SqlArg("$s", sessionId), new("$c", childId), new("$w", workspaceDir));

                var promptPayload = JsonSerializer.Serialize(
                    new UserPayload($"See markup\nAttached image: {savedPath} (annotated-page.png)"),
                    RowJsonContext.Rows.UserPayload);
                scope.Execute("""
                    INSERT INTO rows(session_id, seq, run_id, item_id, kind, payload, created_at)
                    VALUES($s, 1, NULL, NULL, 'user', $p, 2000)
                    """, new SqlArg("$s", sessionId), new("$p", promptPayload));

                for (var seq = 1; seq <= 5; seq++)
                {
                    var p = JsonSerializer.Serialize(new UserPayload($"Entry #{seq}"), RowJsonContext.Rows.UserPayload);
                    scope.Execute("""
                        INSERT INTO rows(session_id, seq, run_id, item_id, kind, payload, created_at)
                        VALUES($c, $seq, NULL, NULL, 'user', $p, $at)
                        """, new SqlArg("$c", childId), new("$seq", seq), new("$p", p), new("$at", 3000 + seq));
                }
                return 0;
            });

            var attachResult = await contextFeature.AttachmentsAsync(new(sessionId), ownerCall);
            var item = Assert.Single(attachResult.Attachments);
            Assert.Equal("annotated-page.png", item.Name);
            Assert.Equal(savedPath, item.Path);
            Assert.Equal(tinyPng.Length, item.ByteLength);
            Assert.StartsWith("data:image/png;base64,", item.PreviewDataUrl);

            // 2. Regression: AgentsTranscriptFeature reports actual total row count when truncated.
            var childSnap = await agentsFeature.ReadChildTranscriptAsync(new(sessionId, childId, Limit: 2), ownerCall);
            Assert.True(childSnap.Truncated);
            Assert.Equal(2, childSnap.Entries.Count);
            Assert.Equal(5, childSnap.TotalEntries);

            // 3. Regression: CodexTranscriptAdapter enforces session_meta id and recovers model even when tail-truncated.
            var codexPath = Path.Combine(temp.FullName, "codex-large.jsonl");
            var lines = new List<string>
            {
                """{"type":"session_meta","timestamp":"2026-11-29T10:00:00Z","payload":{"id":"codex-real-id"}}""",
                """{"type":"turn_context","timestamp":"2026-11-29T10:00:01Z","payload":{"model":"gpt-5.4-codex"}}"""
            };
            var pad = new string('x', 200);
            for (var i = 0; i < 40; i++)
                lines.Add($$$"""{"type":"event_msg","timestamp":"2026-11-29T10:00:02Z","payload":{"type":"user_message","message":"msg {{{i}}} {{{pad}}}"}}""");
            await File.WriteAllLinesAsync(codexPath, lines);

            var adapter = ProviderTranscriptRegistry.ForVendorFamily("codex");
            var mismatch = Assert.Throws<CallFailed>(() =>
                adapter.ReadEntries(codexPath, expectedSessionId: "wrong-id", maxEntries: 10, maxBytes: 2048, maxTextChars: 500, CancellationToken.None));
            Assert.Equal("transcript_mismatch", mismatch.Reason);

            var parsed = adapter.ReadEntries(codexPath, expectedSessionId: "codex-real-id", maxEntries: 10, maxBytes: 2048, maxTextChars: 500, CancellationToken.None);
            Assert.True(parsed.Truncated);
            Assert.Equal("gpt-5.4-codex", parsed.DerivedModel);
            Assert.NotEmpty(parsed.Entries);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ImportProviderConversation_preserves_exact_validated_cwd_in_Engine_location_for_outside_and_subdirectory_cwds()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-import-cwd-");
        try
        {
            var providerHome = Path.Combine(temp.FullName, "provider-home");
            var projectRoot = Path.Combine(temp.FullName, "added-project");
            var projectSubdir = Path.Combine(projectRoot, "packages", "subapp");
            var outsideCwd = Path.Combine(temp.FullName, "standalone-outside-repo");
            var checkoutsDir = Path.Combine(temp.FullName, "checkouts");
            Directory.CreateDirectory(providerHome);
            Directory.CreateDirectory(projectSubdir);
            Directory.CreateDirectory(outsideCwd);
            Directory.CreateDirectory(checkoutsDir);

            var canonicalSubdir = Assembly.Infrastructure.Engine.Workflows.WorkflowPaths.Canonical(projectSubdir, "cwd");
            var canonicalOutside = Assembly.Infrastructure.Engine.Workflows.WorkflowPaths.Canonical(outsideCwd, "cwd");

            var transcriptOutside = Path.Combine(providerHome, "outside.jsonl");
            var transcriptSubdir = Path.Combine(providerHome, "subdir.jsonl");
            const string sampleTranscript = """
                {"type":"user","timestamp":"2026-11-29T10:00:00Z","message":{"role":"user","content":"Check directory"}}
                {"type":"assistant","timestamp":"2026-11-29T10:00:01Z","message":{"role":"assistant","content":[{"type":"text","text":"Checked."}]}}
                """;
            await File.WriteAllTextAsync(transcriptOutside, sampleTranscript);
            await File.WriteAllTextAsync(transcriptSubdir, sampleTranscript);

            var topics = new TopicSet();
            var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(10_000));
            using var db = AppDatabase.Open(Path.Combine(temp.FullName, "app.db"), time, topics);
            var sessions = SessionStore.Open(db, time, checkoutsDir);
            _ = RowStore.Open(db);
            var projects = new ProjectStore(db, time);
            var addedProject = db.Writer.Write("test.add.project",
                scope => projects.AddOrRestore(scope, "local", projectRoot, "Added Project", null).Project);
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
            var projectRoots = new ProjectRoots(projects);
            var cutover = new SessionCutover(db, sessions, launcher, checkoutsDir, time,
                projectRoots: projectRoots, projectUse: projectRoots, owningHome: temp.FullName);
            await using var engine = EngineRuntime.Start(db, topics, time, new SessionLimits(() => 4, () => 8), cutover: cutover);

            var importFeature = new ProviderImportFeature(db, engine, sessions, launcher, time);
            var ownerCall = new CallContext(default, "t", Peer: new OwnerPeer());

            // 1. Conversation whose cwd is completely outside any added project.
            var applyOutside = await importFeature.PrepareImportAsync(
                new("claude", "native-outside", transcriptOutside, outsideCwd, "Outside chat"), ownerCall);
            var importedOutside = db.Writer.Write("test.import.outside", applyOutside);
            var outsideSession = sessions.Get(importedOutside.SessionId)!;
            var outsideEngineFolder = db.QueryFirst(
                "SELECT folder FROM engine_session WHERE id=$id",
                r => r.Text(0), CancellationToken.None, new SqlArg("$id", importedOutside.SessionId));
            var outsideLocation = sessions.Location(outsideSession);

            Assert.Equal(canonicalOutside, outsideEngineFolder);
            Assert.NotNull(outsideLocation);
            Assert.Equal(canonicalOutside, outsideLocation!.Folder);
            Assert.True(outsideLocation.Ready);
            Assert.Equal(canonicalOutside, sessions.Root(outsideSession));
            Assert.Equal(canonicalOutside, outsideSession.CheckoutRoot);
            Assert.Equal(canonicalOutside, outsideSession.WorkingFolder);
            Assert.Null(outsideSession.ProjectId);

            // 2. Conversation whose cwd is a subdirectory of an added project (must keep subdir, not project root).
            var applySubdir = await importFeature.PrepareImportAsync(
                new("claude", "native-subdir", transcriptSubdir, projectSubdir, "Subdir chat"), ownerCall);
            var importedSubdir = db.Writer.Write("test.import.subdir", applySubdir);
            var subdirSession = sessions.Get(importedSubdir.SessionId)!;
            var subdirEngineFolder = db.QueryFirst(
                "SELECT folder FROM engine_session WHERE id=$id",
                r => r.Text(0), CancellationToken.None, new SqlArg("$id", importedSubdir.SessionId));
            var subdirLocation = sessions.Location(subdirSession);

            Assert.Equal(canonicalSubdir, subdirEngineFolder);
            Assert.NotNull(subdirLocation);
            Assert.Equal(canonicalSubdir, subdirLocation!.Folder);
            Assert.True(subdirLocation.Ready);
            Assert.Equal(canonicalSubdir, sessions.Root(subdirSession));
            Assert.Equal(canonicalSubdir, subdirSession.CheckoutRoot);
            Assert.Equal(canonicalSubdir, subdirSession.WorkingFolder);
            Assert.Equal(addedProject.Id, subdirSession.ProjectId);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SessionContext_parses_attached_image_line_with_trailing_thumbnail_suffix()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-attach-thumb-");
        try
        {
            var workspaceDir = Path.Combine(temp.FullName, "workspace");
            var attachmentsRoot = Path.Combine(temp.FullName, "attachments");
            Directory.CreateDirectory(workspaceDir);
            Directory.CreateDirectory(attachmentsRoot);

            var topics = new TopicSet();
            var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(10_000));
            using var db = AppDatabase.Open(Path.Combine(temp.FullName, "app.db"), time, topics);
            var sessions = SessionStore.Open(db, time, workspaceDir);
            var rows = RowStore.Open(db);
            var attachments = new AttachmentStore(attachmentsRoot);
            var launcher = new FakeLauncher();
            var cutover = new SessionCutover(db, sessions, launcher, workspaceDir, time, owningHome: temp.FullName);
            await using var engine = EngineRuntime.Start(db, topics, time, new SessionLimits(() => 4, () => 8), cutover: cutover);

            var contextFeature = new SessionContextFeature(
                db, engine, rows, sessions, attachments, new DiskPathProbe(), temp.FullName, attachmentsRoot);
            var ownerCall = new CallContext(default, "t", Peer: new OwnerPeer());

            byte[] tinyPng =
            [
                0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
                0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x08, 0x02, 0x00, 0x00, 0x00, 0x90, 0x77, 0x53,
                0xDE, 0x00, 0x00, 0x00, 0x0C, 0x49, 0x44, 0x41, 0x54, 0x08, 0xD7, 0x63, 0xF8, 0xCF, 0xC0, 0x00,
                0x00, 0x03, 0x01, 0x01, 0x00, 0x18, 0xDD, 0x8D, 0xB0, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E,
                0x44, 0xAE, 0x42, 0x60, 0x82
            ];
            var sessionId = "s-thumb-attach";
            var savedPath = await attachments.SaveAsync(
                sessionId, Assembly.Application.Common.Images.ImageType.ForExtension("png")!, tinyPng, CancellationToken.None);

            db.Writer.Write("test.seed.thumb", scope =>
            {
                scope.Execute("""
                    INSERT INTO sessions(session_id, next_seq) VALUES($s, 2);
                    INSERT INTO session_info(session_id, agent, repo_url, title, created_at, updated_at, working_folder)
                    VALUES($s, 'claude', $w, 'Thumb test', 1000, 2000, $w);
                    """, new SqlArg("$s", sessionId), new("$w", workspaceDir));

                var promptPayload = JsonSerializer.Serialize(
                    new UserPayload($"See legacy markup\nAttached image: {savedPath} (legacy-shot.png) thumbnail: /tmp/legacy-thumb.png"),
                    RowJsonContext.Rows.UserPayload);
                return scope.Execute("""
                    INSERT INTO rows(session_id, seq, run_id, item_id, kind, payload, created_at)
                    VALUES($s, 1, NULL, NULL, 'user', $p, 2000)
                    """, new SqlArg("$s", sessionId), new("$p", promptPayload));
            });

            var result = await contextFeature.AttachmentsAsync(new(sessionId), ownerCall);
            var item = Assert.Single(result.Attachments);
            Assert.Equal("legacy-shot.png", item.Name);
            Assert.Equal(savedPath, item.Path);
            Assert.Equal(tinyPng.Length, item.ByteLength);
            Assert.StartsWith("data:image/png;base64,", item.PreviewDataUrl);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
