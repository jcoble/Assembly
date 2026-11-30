using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Agents;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Workflows;
using Assembly.Application.Features.Workflows.Contracts;
using Assembly.Desktop.Serve;
using Assembly.Domain.Rows;
using Assembly.Infrastructure.Persistence;
using Assembly.Tests.Features.Chat.Sessions;
using Microsoft.Data.Sqlite;

namespace Assembly.Tests.Infrastructure.Socket;

public sealed class Backend2BSocketTests
{
    private static readonly byte[] TinyPng =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x02, 0x00, 0x00, 0x00, 0x90, 0x77, 0x53,
        0xDE, 0x00, 0x00, 0x00, 0x0C, 0x49, 0x44, 0x41,
        0x54, 0x08, 0xD7, 0x63, 0xF8, 0xCF, 0xC0, 0x00,
        0x00, 0x03, 0x01, 0x01, 0x00, 0x18, 0xDD, 0x8D,
        0xB0, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E,
        0x44, 0xAE, 0x42, 0x60, 0x82
    ];

    [Fact]
    public async Task DesktopBackend_socket_round_trips_all_Backend2B_RPCs()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-b2b-socket-");
        try
        {
            var home = Path.Combine(temp.FullName, "home");
            var repo = Path.Combine(temp.FullName, "repo");
            var providerHome = Path.Combine(temp.FullName, "provider-home");
            Directory.CreateDirectory(home);
            Directory.CreateDirectory(Path.Combine(repo, ".assembly", "workflows"));
            Directory.CreateDirectory(providerHome);

            await File.WriteAllTextAsync(
                Path.Combine(repo, ".assembly", "workflows", "smoke.yml"),
                "name: Smoke\nsteps:\n  approve: {gate: {}}\n");
            var proofFile = Path.Combine(repo, "proof.png");
            await File.WriteAllBytesAsync(proofFile, TinyPng);

            var transcriptPath = Path.Combine(providerHome, "ext-42.jsonl");
            await File.WriteAllLinesAsync(transcriptPath,
            [
                """{"type":"user","timestamp":"2026-11-29T12:00:00Z","message":{"role":"user","content":"Summarize this repo"}}""",
                """{"type":"assistant","timestamp":"2026-11-29T12:00:02Z","message":{"role":"assistant","content":[{"type":"text","text":"All systems look ready."}]}}"""
            ]);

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

            await using var backend = await DesktopBackend.StartAsync(home, "b2b-token", 0, launcher, TextWriter.Null);
            using var control = await ConnectAsync(backend.Address, "/socket", "b2b-token");
            using var bulk = await ConnectAsync(backend.Address, "/socket/bulk", "b2b-token");

            // 1. Add project and import provider conversation (creates an owner session + rows).
            var projectReply = await CallAsync(control, 1, "projects", "add", new { machine = "local", path = repo });
            var projectId = projectReply.GetProperty("project").GetProperty("id").GetString()!;

            var imported = await CallAsync(control, 2, "sessions", "importProviderConversation", new
            {
                provider = "claude",
                nativeSessionId = "ext-42",
                transcriptPath,
                cwd = repo,
                title = "Imported smoke chat"
            });
            var parentSessionId = imported.GetProperty("sessionId").GetString()!;
            Assert.Equal(2, imported.GetProperty("importedRows").GetInt32());
            Assert.False(imported.GetProperty("alreadyExisted").GetBoolean());

            // Seed a child helper session, touched tool row, attachment file, and board task in SQLite.
            var dbPath = Path.Combine(home, "assembly.db");
            var childSessionId = "child-helper-1";
            var attachDir = Path.Combine(home, "attachments", parentSessionId);
            Directory.CreateDirectory(attachDir);
            var attachName = $"{Guid.NewGuid()}.png";
            var attachFile = Path.Combine(attachDir, attachName);
            await File.WriteAllBytesAsync(attachFile, TinyPng);
            SeedAuxiliaryRows(dbPath, parentSessionId, childSessionId, repo, attachFile, attachName);

            // 2. agents/readChildTranscript
            var childTranscript = await CallAsync(control, 3, "agents", "readChildTranscript", new
            {
                parentSessionId,
                childId = childSessionId,
                limit = 20
            });
            Assert.Equal(childSessionId, childTranscript.GetProperty("childId").GetString());
            Assert.Equal(2, childTranscript.GetProperty("entries").GetArrayLength());
            Assert.Equal("Inspect helper target", childTranscript.GetProperty("entries")[0].GetProperty("text").GetString());

            // 3. workflow/createRun
            var createdRun = await CallAsync(control, 4, "workflow", "createRun", new
            {
                workflowPath = ".assembly/workflows/smoke.yml",
                projectId,
                repoRoot = repo,
                ownerSessionId = parentSessionId,
                requestKey = "b2b-smoke-key",
                task = new { key = "TSK-1740", title = "Smoke workflow", body = "Verify createRun" },
                inputs = new { }
            });
            Assert.False(string.IsNullOrWhiteSpace(createdRun.GetProperty("run").GetProperty("id").GetString()));
            Assert.Equal(1, createdRun.GetProperty("steps").GetArrayLength());

            // 4. workflow/readProofImage (on /socket/bulk)
            var proof = await CallAsync(bulk, 5, "workflow", "readProofImage", new { path = proofFile });
            Assert.Equal("image/png", proof.GetProperty("mimeType").GetString());
            Assert.Equal(TinyPng.Length, proof.GetProperty("byteLength").GetInt64());
            Assert.Equal(TinyPng, Convert.FromBase64String(proof.GetProperty("dataBase64").GetString()!));

            // 5. board/changeCard, board/addNote, board/ownerState
            var changed = await CallAsync(control, 6, "board", "changeCard", new
            {
                machineId = "local",
                key = "TSK-1740",
                action = "snooze",
                at = 9_999_999L
            });
            Assert.True(changed.GetProperty("changed").GetBoolean());

            var note = await CallAsync(control, 7, "board", "addNote", new
            {
                machineId = "local",
                target = "card:TSK-1740",
                body = "Checked live via socket",
                nowMs = 123_456L
            });
            Assert.True(note.GetProperty("added").GetBoolean());

            var ownerState = await CallAsync(control, 8, "board", "ownerState", new { machineId = "local" });
            Assert.Equal(9_999_999L, ownerState.GetProperty("cardOverrides")[0].GetProperty("snoozedUntilMs").GetInt64());
            Assert.Equal("Checked live via socket", ownerState.GetProperty("notes")[0].GetProperty("body").GetString());

            // 6. sessionContext/touchedFiles & sessionContext/attachments
            var touched = await CallAsync(control, 9, "sessionContext", "touchedFiles", new
            {
                sessionId = parentSessionId,
                root = repo
            });
            Assert.Equal("README.md", touched.GetProperty("files")[0].GetProperty("path").GetString());

            var attachments = await CallAsync(control, 10, "sessionContext", "attachments", new
            {
                sessionId = parentSessionId
            });
            Assert.Equal(attachName, attachments.GetProperty("attachments")[0].GetProperty("name").GetString());
            Assert.StartsWith("data:image/png;base64,", attachments.GetProperty("attachments")[0].GetProperty("previewDataUrl").GetString());

            // 7. native/openPath registered & enforces path validation on real socket
            var badOpen = await CallRawAsync(control, 11, "native", "openPath", new { path = repo + "/../etc/passwd" });
            Assert.Equal("error", badOpen.GetProperty("t").GetString());
            Assert.Equal("bad_args", badOpen.GetProperty("code").GetString());

            var missingOpen = await CallRawAsync(control, 12, "native", "openPath", new { path = Path.Combine(repo, "nope.txt") });
            Assert.Equal("error", missingOpen.GetProperty("t").GetString());
            Assert.Equal("not_found", missingOpen.GetProperty("code").GetString());

            // 8. sessions/delete (Backend 1A live handler) deletes the imported session
            var deleted = await CallAsync(control, 13, "sessions", "delete", new { session = parentSessionId });
            Assert.True(deleted.GetProperty("deleted").GetBoolean());

            control.Abort();
            bulk.Abort();
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void SeedAuxiliaryRows(string dbPath, string parentSessionId, string childSessionId, string repo, string attachFile, string attachName)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadWrite");
        conn.Open();
        using var tx = conn.BeginTransaction();

        void Exec(string sql, params (string Name, object? Value)[] args)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            foreach (var (name, value) in args)
                cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        Exec("""
            INSERT INTO sessions(session_id, next_seq)
            VALUES($child, 3)
            """, ("$child", childSessionId));

        Exec("""
            INSERT INTO session_info(session_id, agent, repo_url, title, acp_session_id, created_at, updated_at, parent_session_id, helper, working_folder)
            VALUES($child, 'claude', $repo, 'Helper child', 'child-acp-1', 1000, 2000, $parent, 1, $repo)
            """, ("$child", childSessionId), ("$repo", repo), ("$parent", parentSessionId));

        var childUser = JsonSerializer.Serialize(new UserPayload("Inspect helper target"), RowJsonContext.Rows.UserPayload);
        var childMsg = JsonSerializer.Serialize(new MessagePayload([], "Found 0 issues."), RowJsonContext.Rows.MessagePayload);
        Exec("""
            INSERT INTO rows(session_id, seq, run_id, item_id, kind, payload, created_at)
            VALUES($child, 1, NULL, NULL, 'user', $u, 2001),
                  ($child, 2, NULL, 'm1', 'message', $m, 2002)
            """, ("$child", childSessionId), ("$u", childUser), ("$m", childMsg));

        var toolJson = JsonSerializer.Serialize(
            new ToolPayload("Edit", "completed", "Edited README.md", Path.Combine(repo, "README.md"), 3, 1, false, Kind: "edit"),
            RowJsonContext.Rows.ToolPayload);
        Exec("""
            INSERT INTO rows(session_id, seq, run_id, item_id, kind, payload, created_at)
            VALUES($parent, 20, NULL, 'tool-readme', 'tool', $tool, 3000)
            """, ("$parent", parentSessionId), ("$tool", toolJson));

        var userAttachJson = JsonSerializer.Serialize(
            new UserPayload("Attached screenshot", Attached: [new AttachedImage(attachFile, attachName)]),
            RowJsonContext.Rows.UserPayload);
        Exec("""
            INSERT INTO rows(session_id, seq, run_id, item_id, kind, payload, created_at)
            VALUES($parent, 21, NULL, NULL, 'user', $u, 3001)
            """, ("$parent", parentSessionId), ("$u", userAttachJson));
        Exec("UPDATE sessions SET next_seq=22 WHERE session_id=$parent", ("$parent", parentSessionId));

        Exec("""
            INSERT INTO board_tasks(machine_id, task_key, creator_session_id, project, title, summary, state, task_url, pr_url, started_at, ended_at, updated_at, revision)
            VALUES('local', 'TSK-1740', $c, $repo, 'Backend 2B', 'Summary', 'waiting', NULL, NULL, 1000, NULL, 1000, 1)
            """, ("$c", parentSessionId), ("$repo", repo));

        tx.Commit();
    }

    private static async Task<ClientWebSocket> ConnectAsync(Uri address, string path, string token)
    {
        var socket = new ClientWebSocket();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await socket.ConnectAsync(new Uri($"ws://{address.Authority}{path}"), stop.Token);
        await SendAsync(socket, new { t = "hello", protocol = 1, token });
        var welcome = await ReadAsync(socket);
        Assert.Equal("welcome", welcome.GetProperty("t").GetString());
        return socket;
    }

    private static async Task<JsonElement> CallAsync(ClientWebSocket socket, int id, string feature, string method, object args)
    {
        var frame = await CallRawAsync(socket, id, feature, method, args);
        Assert.True(
            frame.GetProperty("t").GetString() == "result",
            $"Expected result for {feature}/{method}, got: {frame.GetRawText()}");
        return frame.GetProperty("result");
    }

    private static async Task<JsonElement> CallRawAsync(ClientWebSocket socket, int id, string feature, string method, object args)
    {
        await SendAsync(socket, new { t = "call", id, feature, method, args });
        while (true)
        {
            var frame = await ReadAsync(socket);
            if (frame.TryGetProperty("id", out var frameId) && frameId.GetInt32() == id)
                return frame;
        }
    }

    private static Task SendAsync(ClientWebSocket socket, object value) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value)), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<JsonElement> ReadAsync(ClientWebSocket socket)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        WebSocketReceiveResult part;
        do
        {
            part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), stop.Token);
            output.Write(buffer, 0, part.Count);
        } while (!part.EndOfMessage);
        using var doc = JsonDocument.Parse(output.ToArray());
        return doc.RootElement.Clone();
    }
}
