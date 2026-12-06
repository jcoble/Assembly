using System.Text.Json;
using Assembly.Desktop.Serve;
using Assembly.Tests.Features.Chat.Sessions;
using Assembly.Tests.Infrastructure.Http;

namespace Assembly.Tests.Integration;

/// <summary>
/// Kind 3 end-to-end flow: add project -&gt; create local session -&gt; send prompt -&gt; stream tool + text rows
/// -&gt; cancel mid-turn -&gt; resume with follow-up prompt -&gt; restart <see cref="DesktopBackend"/> and verify
/// persisted project, session rail, and transcript survive intact.
/// </summary>
public sealed class WorkspaceSessionLifecycleFlowTests
{
    private const string Token = "integration-workspace-token";

    [Fact]
    public async Task Project_session_prompt_stream_cancel_resume_and_backend_restart_round_trip()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-int-lifecycle-");
        try
        {
            var home = Path.Combine(temp.FullName, "home");
            var repo = Path.Combine(temp.FullName, "repo");
            Directory.CreateDirectory(home);
            await IntegrationSocket.InitGitRepoAsync(repo);

            string projectId;
            string sessionId;
            var launcher = new FakeLauncher();

            await using (var backend = await DesktopBackend.StartAsync(home, Token, port: 0, launcher, TextWriter.Null))
            {
                using var control = await IntegrationSocket.ConnectAsync(backend.Address, "/socket", Token);
                using var bulk = await IntegrationSocket.ConnectAsync(backend.Address, "/socket/bulk", Token);

                // 1. Register local project and create a session attached to it.
                var added = await IntegrationSocket.CallAsync(control, 1, "projects", "add", new { machine = "local", path = repo });
                projectId = added.GetProperty("project").GetProperty("id").GetString()!;
                Assert.Equal(repo, added.GetProperty("project").GetProperty("rootPath").GetString());

                var created = await IntegrationSocket.CallAsync(control, 2, "sessions", "create", new
                {
                    agent = "claude",
                    clientId = "flow-session-1",
                    projectId,
                    title = "Lifecycle Flow"
                });
                sessionId = created.GetProperty("sessionId").GetString()!;
                Assert.Equal(projectId, created.GetProperty("projectId").GetString());

                // 2. Send first prompt, stream tool_call + text rows, and verify committed transcript on /socket/bulk.
                var firstClientId = await IntegrationSocket.QueueTurnAsync(control, 10, sessionId, "Inspect README");
                var agent = await launcher.NextAsync();
                await agent.StartAsync(acpSessionId: "acp-lifecycle-1");
                var prompt1 = await agent.ReadAsync("session/prompt");
                await agent.InsertAsync(prompt1, "p1-inserted");
                await agent.UpdateAsync(
                    """{"sessionUpdate":"tool_call","toolCallId":"t1","title":"Read README","kind":"read","status":"in_progress"}""",
                    "acp-lifecycle-1");
                await agent.UpdateAsync(
                    """{"sessionUpdate":"tool_call_update","toolCallId":"t1","status":"completed","rawOutput":"done"}""",
                    "acp-lifecycle-1");
                await agent.TextAsync("README inspected cleanly.", messageId: "m1", acpSessionId: "acp-lifecycle-1");
                await agent.UpdateAsync("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn"}""", "acp-lifecycle-1");

                using var liveRows = await ApiTests.OpenRowsAsync(backend.Address, Token, sessionId, after: 0);
                var turn1Rows = await ApiTests.ReadUntilTurnEndsAsync(liveRows);
                var run1 = ApiTests.RunOfPrompt(turn1Rows, sessionId, firstClientId);
                Assert.Contains(turn1Rows, r => r.GetProperty("kind").GetString() == "tool");
                Assert.Contains(turn1Rows, r =>
                    r.GetProperty("kind").GetString() == "message" &&
                    r.GetProperty("payload").GetProperty("text").GetString() == "README inspected cleanly.");
                Assert.Equal(run1, turn1Rows[^1].GetProperty("runId").GetString());
                var seqAfterTurn1 = turn1Rows[^1].GetProperty("seq").GetInt64();
                // Disposable idle adapter closes once the turn settles.
                Assert.Equal("acp-lifecycle-1", await agent.CloseAsync());

                // 3. Start a second turn (resuming the ACP session on the shared adapter), cancel via send/stop, then resume with a third turn.
                await IntegrationSocket.QueueTurnAsync(control, 11, sessionId, "Long running task");
                var open2 = await agent.OpenAsync(acpSessionId: "acp-lifecycle-1");
                Assert.Equal("session/resume", open2.GetProperty("method").GetString());
                var prompt2 = await agent.ReadAsync("session/prompt");
                await agent.InsertAsync(prompt2, "p2-inserted");
                var startedRows = await ApiTests.ReadRowsAsync(liveRows, 2);
                var run2 = startedRows.Single(r => r.GetProperty("kind").GetString() == "turn").GetProperty("runId").GetString()!;

                var stopped = await IntegrationSocket.CallAsync(control, 3, "send", "stop", new { session = sessionId, runId = run2 });
                Assert.True(stopped.GetProperty("ok").GetBoolean());
                var cancel = await agent.ReadAsync("session/cancel");
                Assert.Equal("acp-lifecycle-1", cancel.GetProperty("params").GetProperty("sessionId").GetString());
                await agent.UpdateAsync("""{"sessionUpdate":"state_update","state":"idle","stopReason":"cancelled"}""", "acp-lifecycle-1");
                var cancelledRows = await ApiTests.ReadUntilTurnEndsAsync(liveRows);
                Assert.Equal("cancelled", cancelledRows[^1].GetProperty("payload").GetProperty("state").GetString());
                Assert.Equal("acp-lifecycle-1", await agent.CloseAsync());

                // Follow-up turn resumes cleanly on the same session.
                await IntegrationSocket.QueueTurnAsync(control, 12, sessionId, "Follow up after cancel");
                var open3 = await agent.OpenAsync(acpSessionId: "acp-lifecycle-1");
                Assert.Equal("session/resume", open3.GetProperty("method").GetString());
                var prompt3 = await agent.ReadAsync("session/prompt");
                await agent.TextAsync("Resumed after cancel.", messageId: "m3", acpSessionId: "acp-lifecycle-1");
                await agent.FinishAsync(prompt3, """{"stopReason":"end_turn"}""");
                var resumedRows = await ApiTests.ReadUntilTurnEndsAsync(liveRows);
                Assert.Contains(resumedRows, r =>
                    r.GetProperty("kind").GetString() == "message" &&
                    r.GetProperty("payload").GetProperty("text").GetString() == "Resumed after cancel.");
                Assert.True(resumedRows[^1].GetProperty("seq").GetInt64() > seqAfterTurn1);

                var closedAcp = await agent.CloseAsync();
                Assert.Equal("acp-lifecycle-1", closedAcp);
            }

            // 4. Restart DesktopBackend on the same home and verify projects, rail, and full transcript persist.
            await using (var reopened = await DesktopBackend.StartAsync(home, Token, port: 0, new FakeLauncher(), TextWriter.Null))
            {
                using var control = await IntegrationSocket.ConnectAsync(reopened.Address, "/socket", Token);
                using var bulk = await IntegrationSocket.ConnectAsync(reopened.Address, "/socket/bulk", Token);

                var projects = await IntegrationSocket.CallAsync(control, 1, "projects", "list", new { });
                Assert.Contains(projects.GetProperty("projects").EnumerateArray(),
                    item => item.GetProperty("id").GetString() == projectId);

                var sessionsState = await IntegrationSocket.SubscribeStateAsync(control, 2, "sessions");
                Assert.Contains(sessionsState.GetProperty("items").EnumerateArray(),
                    item => item.GetProperty("key").GetString() == sessionId);

                var page = await IntegrationSocket.CallAsync(bulk, 3, "rows", "page", new { session = sessionId, limit = 100 });
                var texts = page.GetProperty("rows").EnumerateArray()
                    .Where(r => r.GetProperty("kind").GetString() == "message")
                    .Select(r => r.GetProperty("payload").GetProperty("text").GetString())
                    .ToArray();
                Assert.Contains("README inspected cleanly.", texts);
                Assert.Contains("Resumed after cancel.", texts);
            }
        }
        finally
        {
            Directory.Delete(temp.FullName, recursive: true);
        }
    }
}
