using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Terminals;
using Assembly.Application.Features.Terminal;
using Assembly.Infrastructure.Phone;
using Microsoft.Extensions.Time.Testing;

namespace Assembly.Tests.Infrastructure.Phone;

/// <summary>Kind 1: Live WebSocket revocation, file/symlink/terminal/config containment, and FCM push quota/privacy/reminders.</summary>
public sealed class PhoneSecurityAndPushTests
{
    [Fact]
    public async Task Revoking_a_device_immediately_closes_active_live_and_terminal_websockets()
    {
        await using var h = await PhoneServerHarness.StartAsync();
        var repo = await h.InitGitRepoAsync();
        var sessionId = h.CreateLocalSession(repo);
        var (deviceId, token) = await h.PairAsync();

        // Start a session terminal first.
        using var termRes = await h.Http.SendAsync(h.Authed(HttpMethod.Post, $"/phone/v1/sessions/{sessionId}/terminal", token,
            JsonContent.Create(new { cols = 80, rows = 24 })));
        Assert.Equal(HttpStatusCode.OK, termRes.StatusCode);
        var terminalId = (await termRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("terminalId").GetString()!;

        using var liveWs = await h.ConnectWsAsync("/phone/v1/live", token);
        using var termWs = await h.ConnectWsAsync($"/phone/v1/terminals/{terminalId}/stream", token);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var openFrame = await PhoneServerHarness.ReceiveTextAsync(liveWs, timeout.Token);
        Assert.Contains("\"open\"", openFrame);

        // Revoke device while both sockets are open; both must close promptly.
        Assert.True(h.Host.Devices.Revoke(deviceId));
        var liveClosed = await PhoneServerHarness.ReceiveTextAsync(liveWs, timeout.Token);
        Assert.Null(liveClosed);

        var buf = new byte[1024];
        WebSocketReceiveResult termClose;
        do { termClose = await termWs.ReceiveAsync(buf, timeout.Token); }
        while (termClose.MessageType != WebSocketMessageType.Close);
        Assert.Equal(WebSocketMessageType.Close, termClose.MessageType);
    }

    [Fact]
    public async Task Files_block_traversal_and_symlinks_terminals_block_signin_and_config_blocks_unknown_fields()
    {
        await using var h = await PhoneServerHarness.StartAsync();
        var repo = await h.InitGitRepoAsync();
        var outside = Path.Combine(Path.GetDirectoryName(repo)!, "outside-secret.txt");
        await File.WriteAllTextAsync(outside, "top-secret");
        File.CreateSymbolicLink(Path.Combine(repo, "escape.txt"), outside);
        var sessionId = h.CreateLocalSession(repo);
        var (_, token) = await h.PairAsync();

        // Traversal -> 400
        using var traversal = await h.Http.SendAsync(h.Authed(HttpMethod.Get,
            $"/phone/v1/sessions/{sessionId}/file?path={Uri.EscapeDataString("../outside-secret.txt")}", token));
        Assert.Equal(HttpStatusCode.BadRequest, traversal.StatusCode);

        // Symlink outside root -> 403
        using var symlink = await h.Http.SendAsync(h.Authed(HttpMethod.Get,
            $"/phone/v1/sessions/{sessionId}/file?path=escape.txt", token));
        Assert.Equal(HttpStatusCode.Forbidden, symlink.StatusCode);

        // Sign-in and program terminals are invisible to phones (404).
        var signIn = await h.Terminals.StartProgramAsync(new ProgramStart("/bin/sh", [], new Dictionary<string, string?>(), repo, "signin:claude"), CancellationToken.None);
        var prog = await h.Terminals.StartProgramAsync(new ProgramStart("/bin/sh", [], new Dictionary<string, string?>(), repo, "prog:worker"), CancellationToken.None);
        foreach (var forbiddenId in new[] { signIn.Id, prog.Id })
        {
            using var del = await h.Http.SendAsync(h.Authed(HttpMethod.Delete, $"/phone/v1/terminals/{Uri.EscapeDataString(forbiddenId)}", token));
            Assert.Equal(HttpStatusCode.NotFound, del.StatusCode);
        }

        // Unknown session config fields (e.g. approvalPolicy) are rejected with 400.
        using var badConfig = await h.Http.SendAsync(h.Authed(HttpMethod.Post, $"/phone/v1/sessions/{sessionId}/config", token,
            JsonContent.Create(new { approvalPolicy = "never" })));
        Assert.Equal(HttpStatusCode.BadRequest, badConfig.StatusCode);
    }

    [Fact]
    public async Task Push_enforces_3_in_30m_and_5_in_60m_quota_sends_kind_only_clears_unregistered_and_reminds_unanswered_after_30m()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var quota = new PhonePushQuota(time);
        Assert.True(quota.TryTake());
        Assert.True(quota.TryTake());
        Assert.True(quota.TryTake());
        Assert.False(quota.TryTake()); // 4th in 30m blocked
        time.Advance(TimeSpan.FromMinutes(30));
        Assert.True(quota.TryTake());
        Assert.True(quota.TryTake());
        Assert.False(quota.TryTake()); // 6th in 60m blocked
        time.Advance(TimeSpan.FromMinutes(30));
        Assert.True(quota.TryTake()); // oldest 3 aged out

        // Fail-soft on missing or invalid key file.
        Assert.Null(PhonePush.TryCreateFromKeyFile(null, time, TextWriter.Null));
        Assert.Null(PhonePush.TryCreateFromKeyFile("/nonexistent/fcm.json", time, TextWriter.Null));

        // Fake FCM HTTP server via delegating handler: verifies RS256 token exchange, kind-only body, UNREGISTERED cleanup, and 30m reminder.
        await using var h = await PhoneServerHarness.StartAsync();
        var (d1, _) = await h.PairAsync("Phone A");
        var (d2, _) = await h.PairAsync("Phone B");
        h.Host.Devices.SetPushToken(d1, "fcm-good");
        h.Host.Devices.SetPushToken(d2, "fcm-stale");

        var sentBodies = new List<string>();
        using var rsa = RSA.Create(2048);
        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.EndsWith("/token"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"tok-1","expires_in":3600}""", Encoding.UTF8, "application/json"),
                };
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            sentBodies.Add(body);
            if (body.Contains("fcm-stale"))
                return new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("""{"error":{"details":[{"errorCode":"UNREGISTERED"}]}}""", Encoding.UTF8, "application/json"),
                };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        });
        using var http = new HttpClient(handler);
        var account = new PhonePush.ServiceAccount("svc@test.iam.gserviceaccount.com", "", "proj-1", "https://oauth.test/token");
        await using var push = new PhonePush(account, RSA.Create(rsa.ExportParameters(true)), http, ownsHttp: false, h.Time, TextWriter.Null, "https://fcm.test");

        var machine = h.Host.Devices.Machine()!;
        await push.SendInboxPushAsync(h.Host.Devices, machine, "item-1", "gate", "TSK-1698", CancellationToken.None);
        Assert.Equal(2, sentBodies.Count);
        Assert.Contains("Approval needed · TSK-1698", sentBodies[0]);
        Assert.DoesNotContain("secret", sentBodies[0]);
        // Stale UNREGISTERED token was cleared from SQLite, good token kept.
        Assert.Equal(["fcm-good"], h.Host.Devices.PushTokens());

        // 30-minute unanswered Build Board reminder fires once after 30m, never for answered questions.
        var startedAt = h.Time.GetUtcNow().ToUnixTimeMilliseconds();
        var askedAt = startedAt + 1000;
        h.Db.Writer.Write("test.seed-board", scope =>
        {
            scope.Execute("""
                INSERT INTO board_tasks (machine_id, task_key, creator_session_id, project, title, summary, state, started_at, updated_at, revision)
                VALUES ('local', 'TSK-1698', 's1', 'Assembly', 'Sensitive task body', '', 'waiting', $now, $now, 1),
                       ('local', 'TSK-1699', 's1', 'Assembly', 'Already answered', '', 'waiting', $now, $now, 1)
                """, new SqlArg("$now", askedAt));
            return scope.Execute("""
                INSERT INTO board_questions (machine_id, task_key, question_key, generation, kind, prompt, asked_at, answer_json, delivery_state)
                VALUES ('local', 'TSK-1698', 'q1', 1, 'text', 'Secret agent question', $now, NULL, 'pending'),
                       ('local', 'TSK-1699', 'q1', 1, 'text', 'Answered', $now, '{"answer":"yes"}', 'delivered')
                """, new SqlArg("$now", askedAt));
        });

        sentBodies.Clear();
        var reminded = new HashSet<(string Key, long AskedAt)>();
        var remindQuota = new PhonePushQuota(h.Time);
        // Before 30m: nothing sent.
        h.Time.Advance(TimeSpan.FromMinutes(20));
        await push.RemindUnansweredAsync(h.Db, h.Host.Devices, startedAt, reminded, remindQuota, CancellationToken.None);
        Assert.Empty(sentBodies);

        // At 31m: fires once for unanswered TSK-1698 only, never leaking question text or task title.
        h.Time.Advance(TimeSpan.FromMinutes(11));
        await push.RemindUnansweredAsync(h.Db, h.Host.Devices, startedAt, reminded, remindQuota, CancellationToken.None);
        var reminder = Assert.Single(sentBodies);
        Assert.Contains("TSK-1698", reminder);
        Assert.DoesNotContain("Sensitive task body", reminder);
        Assert.DoesNotContain("Secret agent question", reminder);

        // Running again does not duplicate the reminder.
        sentBodies.Clear();
        await push.RemindUnansweredAsync(h.Db, h.Host.Devices, startedAt, reminded, remindQuota, CancellationToken.None);
        Assert.Empty(sentBodies);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
