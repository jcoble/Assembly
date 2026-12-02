using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Domain.Rows;

namespace Assembly.Tests.Infrastructure.Phone;

/// <summary>Kind 3: End-to-end phone HTTP + WebSocket workflow across pairing, chat, live stream, files, git, terminal, runs, and self-revoke.</summary>
public sealed class PhoneEndToEndApiTests
{
    private static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    [Fact]
    public async Task End_to_end_phone_flow_pairs_chats_streams_edits_commits_runs_terminal_and_self_revokes()
    {
        await using var h = await PhoneServerHarness.StartAsync();
        var repo = await h.InitGitRepoAsync();
        var sessionId = h.CreateLocalSession(repo, "Phone E2E");
        var (deviceId, token) = await h.PairAsync("Pixel 9", "Workbox");

        // 1. /me & /push-token
        using (var meRes = await h.Http.SendAsync(h.Authed(HttpMethod.Get, "/phone/v1/me", token)))
        {
            Assert.Equal(HttpStatusCode.OK, meRes.StatusCode);
            var me = await meRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(deviceId, me.GetProperty("deviceId").GetString());
            Assert.Equal("Workbox", me.GetProperty("machine").GetProperty("name").GetString());
        }
        using (var pushRes = await h.Http.SendAsync(h.Authed(HttpMethod.Post, "/phone/v1/push-token", token, JsonContent.Create(new { fcmToken = "fcm-tok-1" }))))
            Assert.Equal(HttpStatusCode.NoContent, pushRes.StatusCode);
        Assert.Equal(["fcm-tok-1"], h.Host.Devices.PushTokens());

        // 2. /sessions, /attachments, /chat send + read + tool detail + /live stream
        using (var sessRes = await h.Http.SendAsync(h.Authed(HttpMethod.Get, "/phone/v1/sessions", token)))
        {
            Assert.Equal(HttpStatusCode.OK, sessRes.StatusCode);
            var list = await sessRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Contains(list.GetProperty("sessions").EnumerateArray(), s => s.GetProperty("ownedId").GetString() == sessionId);
        }

        string attachmentId;
        using (var imgContent = new ByteArrayContent(TinyPng))
        {
            imgContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            using var attRes = await h.Http.SendAsync(h.Authed(HttpMethod.Post, $"/phone/v1/sessions/{sessionId}/attachments", token, imgContent));
            Assert.Equal(HttpStatusCode.OK, attRes.StatusCode);
            attachmentId = (await attRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attachmentId").GetString()!;
        }

        const string clientId = "11111111-2222-4333-8444-555555555555";
        using (var sendRes = await h.Http.SendAsync(h.Authed(HttpMethod.Post, $"/phone/v1/sessions/{sessionId}/chat", token,
            JsonContent.Create(new { text = "hello from phone", clientId, attachmentIds = new[] { attachmentId } }))))
        {
            Assert.Equal(HttpStatusCode.OK, sendRes.StatusCode);
            var ack = await sendRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal($"prompt/{sessionId}/{clientId}", ack.GetProperty("messageId").GetString());
        }

        // Open /phone/v1/live, watch sessionId, then commit rows into LiveHub and assert live frames + GET /chat projection.
        using var liveWs = await h.ConnectWsAsync("/phone/v1/live", token);
        using var liveTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.Contains("\"open\"", await PhoneServerHarness.ReceiveTextAsync(liveWs, liveTimeout.Token));
        var watched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnWatched(string? id) { if (id == sessionId) watched.TrySetResult(); }
        h.Host.Sockets!.Watched += OnWatched;
        try
        {
            var watchBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "watch", ownedId = sessionId }));
            await liveWs.SendAsync(watchBytes, WebSocketMessageType.Text, endOfMessage: true, liveTimeout.Token);
            await watched.Task.WaitAsync(liveTimeout.Token);
        }
        finally { h.Host.Sockets.Watched -= OnWatched; }

        var now = h.Time.GetUtcNow().ToUnixTimeMilliseconds();
        var batch = new RowBatch();
        batch.Rows.Add(new NewRow("run-1", null, RowKind.User,
            JsonSerializer.SerializeToElement(new UserPayload("hello from phone", null, clientId, AttachmentIds: [attachmentId]), RowJsonContext.Rows.UserPayload), now));
        batch.Rows.Add(new NewRow("run-1", "msg-1", RowKind.Delta, JsonDocument.Parse("""{"text":"Hi "}""").RootElement.Clone(), now + 1));
        batch.Rows.Add(new NewRow("run-1", "msg-1", RowKind.Message, JsonDocument.Parse("""{"text":"Hi there"}""").RootElement.Clone(), now + 2));
        batch.Rows.Add(new NewRow("run-1", "tool-1", RowKind.Tool,
            JsonSerializer.SerializeToElement(new ToolPayload("bash", "completed", "Run echo", null, null, null, HasDetail: true), RowJsonContext.Rows.ToolPayload), now + 3));
        batch.Rows.Add(new NewRow("run-1", null, RowKind.Context, JsonDocument.Parse("""{"used":1200,"size":200000}""").RootElement.Clone(), now + 4));
        batch.Details.Add(new ToolDetail("tool-1", Input: """{"cmd":"echo ok"}""", Output: "ok-output"));
        h.Hub.Publish(sessionId, batch);

        // Drain frames until we observe chatDelta + final chat for msg-1.
        var sawDelta = false;
        var sawFinal = false;
        while (!sawDelta || !sawFinal)
        {
            var frame = await PhoneServerHarness.ReceiveTextAsync(liveWs, liveTimeout.Token);
            Assert.NotNull(frame);
            if (frame!.Contains("\"chatDelta\"") && frame.Contains("\"Hi \"")) sawDelta = true;
            if (frame.Contains("\"chat\"") && frame.Contains("\"Hi there\"")) sawFinal = true;
        }

        using (var chatRes = await h.Http.SendAsync(h.Authed(HttpMethod.Get, $"/phone/v1/sessions/{sessionId}/chat", token)))
        {
            Assert.Equal(HttpStatusCode.OK, chatRes.StatusCode);
            var chat = await chatRes.Content.ReadFromJsonAsync<JsonElement>();
            var items = chat.GetProperty("items").EnumerateArray().ToArray();
            Assert.Equal($"prompt/{sessionId}/{clientId}", items[0].GetProperty("id").GetString());
            Assert.Equal(1, items[0].GetProperty("images").GetInt32());
            Assert.Equal("Hi there", items[1].GetProperty("text").GetString());
            Assert.True(items[2].GetProperty("hasDetail").GetBoolean());
            Assert.Equal(1200, chat.GetProperty("usage").GetProperty("usedTokens").GetInt64());
        }

        using (var detailRes = await h.Http.SendAsync(h.Authed(HttpMethod.Get, $"/phone/v1/sessions/{sessionId}/items/tool-1", token)))
        {
            Assert.Equal(HttpStatusCode.OK, detailRes.StatusCode);
            var detail = await detailRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("ok-output", detail.GetProperty("output").GetString());
        }

        // 3. Files: list, read, save, stale hash 409
        using (var listRes = await h.Http.SendAsync(h.Authed(HttpMethod.Get, $"/phone/v1/sessions/{sessionId}/files", token)))
        {
            Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
            var listing = await listRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Contains(listing.GetProperty("entries").EnumerateArray(), e => e.GetProperty("name").GetString() == "README.md");
        }

        string version;
        using (var readRes = await h.Http.SendAsync(h.Authed(HttpMethod.Get, $"/phone/v1/sessions/{sessionId}/file?path=README.md", token)))
        {
            Assert.Equal(HttpStatusCode.OK, readRes.StatusCode);
            var file = await readRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("hello\n", file.GetProperty("text").GetString());
            version = file.GetProperty("version").GetString()!;
        }

        using (var saveRes = await h.Http.SendAsync(h.Authed(HttpMethod.Put, $"/phone/v1/sessions/{sessionId}/file", token,
            JsonContent.Create(new { path = "README.md", text = "hello phone\n", version }))))
            Assert.Equal(HttpStatusCode.NoContent, saveRes.StatusCode);

        using (var staleRes = await h.Http.SendAsync(h.Authed(HttpMethod.Put, $"/phone/v1/sessions/{sessionId}/file", token,
            JsonContent.Create(new { path = "README.md", text = "conflict\n", version }))))
            Assert.Equal(HttpStatusCode.Conflict, staleRes.StatusCode);

        // 4. Git: status, diff, changes, stage-all, commit, branches, switch
        using (var gitRes = await h.Http.SendAsync(h.Authed(HttpMethod.Get, $"/phone/v1/sessions/{sessionId}/git", token)))
        {
            Assert.Equal(HttpStatusCode.OK, gitRes.StatusCode);
            var git = await gitRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("main", git.GetProperty("branch").GetString());
            Assert.Contains(git.GetProperty("files").EnumerateArray(), f => f.GetProperty("path").GetString() == "README.md");
        }
        using (var diffRes = await h.Http.SendAsync(h.Authed(HttpMethod.Get, $"/phone/v1/sessions/{sessionId}/git/diff?path=README.md", token)))
            Assert.Contains("+hello phone", (await diffRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("diff").GetString());
        using (var changesRes = await h.Http.SendAsync(h.Authed(HttpMethod.Get, $"/phone/v1/sessions/{sessionId}/changes", token)))
            Assert.Equal(HttpStatusCode.OK, changesRes.StatusCode);
        using (var stageRes = await h.Http.SendAsync(h.Authed(HttpMethod.Post, $"/phone/v1/sessions/{sessionId}/git/stage-all", token)))
            Assert.Equal(HttpStatusCode.NoContent, stageRes.StatusCode);
        using (var commitRes = await h.Http.SendAsync(h.Authed(HttpMethod.Post, $"/phone/v1/sessions/{sessionId}/git/commit", token,
            JsonContent.Create(new { message = "phone edit" }))))
            Assert.Equal(HttpStatusCode.OK, commitRes.StatusCode);
        await h.RunGitAsync(repo, "branch", "feat/phone");
        using (var branchRes = await h.Http.SendAsync(h.Authed(HttpMethod.Get, $"/phone/v1/sessions/{sessionId}/git/branches", token)))
            Assert.Equal("main", (await branchRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("current").GetString());
        using (var switchRes = await h.Http.SendAsync(h.Authed(HttpMethod.Post, $"/phone/v1/sessions/{sessionId}/git/switch", token,
            JsonContent.Create(new { name = "feat/phone" }))))
            Assert.Equal(HttpStatusCode.NoContent, switchRes.StatusCode);

        // 5. Terminal: start, WS stream I/O, close
        using var termStart = await h.Http.SendAsync(h.Authed(HttpMethod.Post, $"/phone/v1/sessions/{sessionId}/terminal", token,
            JsonContent.Create(new { cols = 80, rows = 24 })));
        Assert.Equal(HttpStatusCode.OK, termStart.StatusCode);
        var terminalId = (await termStart.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("terminalId").GetString()!;
        using (var termWs = await h.ConnectWsAsync($"/phone/v1/terminals/{terminalId}/stream", token))
        {
            using var termTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var scrollback = await PhoneServerHarness.ReceiveTextAsync(termWs, termTimeout.Token);
            Assert.Contains("\"scrollback\"", scrollback);
            var inputFrame = Encoding.UTF8.GetBytes("""{"input":"echo hi\n"}""");
            await termWs.SendAsync(inputFrame, WebSocketMessageType.Text, true, termTimeout.Token);
            h.Pty.Started[0].Emit("hi\r\n"u8.ToArray());
            var outputFrame = await PhoneServerHarness.ReceiveTextAsync(termWs, termTimeout.Token);
            Assert.Contains("\"output\"", outputFrame);
            Assert.Contains("hi\\r\\n", outputFrame);
        }
        using (var termDel = await h.Http.SendAsync(h.Authed(HttpMethod.Delete, $"/phone/v1/terminals/{terminalId}", token)))
            Assert.Equal(HttpStatusCode.NoContent, termDel.StatusCode);

        // 6. Runs: seed a running workflow, list/detail/pause/resume/cancel
        const string runId = "run-phone-1";
        h.SeedRunningWorkflow(runId, sessionId);

        using (var runsRes = await h.Http.SendAsync(h.Authed(HttpMethod.Get, "/phone/v1/runs", token)))
            Assert.Contains((await runsRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("active").EnumerateArray(), r => r.GetProperty("id").GetString() == runId);
        using (var detailRes = await h.Http.SendAsync(h.Authed(HttpMethod.Get, $"/phone/v1/runs/{runId}", token)))
            Assert.Equal("TSK-1698", (await detailRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("taskTitle").GetString());
        using (var pauseRes = await h.Http.SendAsync(h.Authed(HttpMethod.Post, $"/phone/v1/runs/{runId}/pause", token)))
            Assert.Equal("paused", (await pauseRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());
        using (var resumeRes = await h.Http.SendAsync(h.Authed(HttpMethod.Post, $"/phone/v1/runs/{runId}/resume", token)))
            Assert.Equal("running", (await resumeRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());
        using (var cancelRes = await h.Http.SendAsync(h.Authed(HttpMethod.Post, $"/phone/v1/runs/{runId}/cancel", token)))
            Assert.Equal("cancelled", (await cancelRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());

        // 7. Self-revoke: DELETE /phone/v1/me revokes token immediately.
        using (var delMe = await h.Http.SendAsync(h.Authed(HttpMethod.Delete, "/phone/v1/me", token)))
            Assert.Equal(HttpStatusCode.NoContent, delMe.StatusCode);
        using (var afterMe = await h.Http.SendAsync(h.Authed(HttpMethod.Get, "/phone/v1/me", token)))
            Assert.Equal(HttpStatusCode.Unauthorized, afterMe.StatusCode);
    }
}
