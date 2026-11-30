using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Phone;
using Microsoft.Extensions.Time.Testing;

namespace Assembly.Tests.Infrastructure.Phone;

/// <summary>Kind 1: Pairing code lifecycle/lockout, Bearer admission before body read, token isolation, owner-only admin RPCs, and fail-soft bind.</summary>
public sealed class PhonePairingAndAuthTests
{
    [Fact]
    public void Pairing_code_is_single_use_expires_after_ten_minutes_replaces_old_and_locks_out_after_five_wrong_guesses()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var pairing = new PhonePairing(time);

        var (first, firstExpiry) = pairing.Issue();
        Assert.Equal(12, first.Length);
        Assert.Equal(time.GetUtcNow().ToUnixTimeMilliseconds() + 10L * 60 * 1000, firstExpiry);

        // Issuing a second code invalidates the first immediately.
        var (second, _) = pairing.Issue();
        Assert.False(pairing.Redeem(first));
        Assert.True(pairing.Redeem(second));
        // Single-use: a replay fails.
        Assert.False(pairing.Redeem(second));

        // 10-minute TTL expiry.
        var (expiring, _) = pairing.Issue();
        time.Advance(TimeSpan.FromMinutes(10));
        Assert.False(pairing.Redeem(expiring));

        // 5 wrong attempts lock out and clear the active code.
        var (locked, _) = pairing.Issue();
        for (var i = 0; i < 5; i++)
            Assert.False(pairing.Redeem("AAAA-BBBB-CCCC"));
        Assert.False(pairing.Redeem(locked));
    }

    [Fact]
    public async Task Bad_device_name_does_not_burn_pairing_code_and_unauthenticated_or_foreign_tokens_fail_before_reading_body()
    {
        await using var h = await PhoneServerHarness.StartAsync();
        h.Host.Devices.NameMachine("Workbox");
        var (code, _) = h.Host.Pairing.Issue();

        // Empty deviceName must fail 400 without consuming the pairing code.
        using var badName = await h.Http.PostAsJsonAsync("/phone/v1/pair", new { code, deviceName = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, badName.StatusCode);

        // Same code still redeems cleanly.
        using var paired = await h.Http.PostAsJsonAsync("/phone/v1/pair", new { code = $"{code[..4]}-{code[4..8]}-{code[8..]}", deviceName = "Pixel 9" });
        Assert.Equal(HttpStatusCode.OK, paired.StatusCode);
        var pairBody = await paired.Content.ReadFromJsonAsync<JsonElement>();
        var token = pairBody.GetProperty("deviceToken").GetString()!;
        Assert.Equal("Workbox", pairBody.GetProperty("machine").GetProperty("name").GetString());

        // Missing, fake owner, and fake MCP tokens are rejected with 401 BEFORE reading an oversized body (> 64 KiB).
        var oversized = new string('x', 80 * 1024);
        foreach (var badToken in new string?[] { null, "owner-secret-token", "mcp-session-token" })
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/phone/v1/push-token")
            {
                Content = new StringContent(oversized, Encoding.UTF8, "application/json"),
            };
            if (badToken is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", badToken);
            using var res = await h.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            var body = await res.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("This phone was removed — pair again", body.GetProperty("error").GetString());
        }

        // Phone-only listener never exposes desktop /socket or /mcp.
        foreach (var forbiddenPath in new[] { "/socket", "/socket/bulk", "/socket/terminal", "/mcp" })
        {
            using var req = h.Authed(HttpMethod.Get, forbiddenPath, token);
            using var res = await h.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }
    }

    [Fact]
    public async Task Admin_rpcs_refuse_non_owner_peers_and_fail_soft_on_invalid_or_busy_bind()
    {
        await using var h = await PhoneServerHarness.StartAsync();
        var calls = new RecordingCallRegistry();
        h.Host.AdminCalls.Register(calls);

        var phoneCall = new CallContext(CancellationToken.None, "conn-1", Peer: new PhonePeer("dev-1"));
        var err = await Assert.ThrowsAsync<CallFailed>(() =>
            calls.InvokeWriteAsync("phone", "pairing", JsonSerializer.SerializeToElement(new { machineName = "Workbox" }), phoneCall));
        Assert.Equal("forbidden", err.Reason);

        var ownerCall = new CallContext(CancellationToken.None, "conn-2", Peer: new OwnerPeer());
        var issued = await calls.InvokeWriteAsync("phone", "pairing",
            JsonSerializer.SerializeToElement(new { machineName = "Workbox" }), ownerCall);
        Assert.Equal(12, issued.GetProperty("code").GetString()!.Length);
        Assert.Equal("https://workbox.example.ts.net", issued.GetProperty("url").GetString());

        // Busy port logs and returns null instead of throwing.
        using var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var busyPort = ((IPEndPoint)blocker.LocalEndpoint).Port;
        var log = new StringWriter();
        var services = new PhoneServerServices(h.Db, h.Host.Devices, h.Host.Pairing, h.Engine,
            new Assembly.Infrastructure.Engine.EngineDoor(h.Engine, h.Sessions,
                new Assembly.Application.Common.Machines.MachineSet(
                    new Assembly.Infrastructure.Machines.LocalMachine(h.Hub, h.Sessions, h.Registry, h.Attachments)),
                h.Attachments, h.Time, h.Answers, h.Hub),
            h.Answers, h.Hub, h.Rows, h.Sessions, h.Summaries, h.Attachments,
            new Assembly.Infrastructure.Machines.LocalMachine(h.Hub, h.Sessions, h.Registry, h.Attachments),
            h.Terminals, h.Git, new Assembly.Infrastructure.Git.CheckoutWrites(),
            new Assembly.Application.Features.Chat.SourceControl.PullRequests.PullRequestReader(
                h.Git, Assembly.Application.Common.GitHub.UnavailableGitHubApi.Instance, new Assembly.Infrastructure.Git.GitTextPatch(h.Git)),
            h.Topics, h.Time, log);

        var busy = await PhoneServer.TryStartAsync(new PhoneConfig($"127.0.0.1:{busyPort}", "https://x.example", null), services, CancellationToken.None);
        Assert.Null(busy);
        Assert.Contains("Phone listener not started", log.ToString());

        var invalid = await PhoneServer.TryStartAsync(new PhoneConfig("not-a-valid-bind", "https://x.example", null), services, CancellationToken.None);
        Assert.Null(invalid);
    }

    private sealed class RecordingCallRegistry : ICallRegistry
    {
        private readonly Dictionary<string, Func<JsonElement, CallContext, Task<JsonElement>>> _writes = [];

        public void Read<TArgs, TResult>(string feature, string method, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TArgs> args,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> result, Func<TArgs, CallContext, Task<TResult>> handle, bool bulk = false)
        { }

        public void Write<TArgs, TResult>(string feature, string method, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TArgs> args,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> result,
            Func<TArgs, CallContext, Task<Func<Assembly.Application.Common.Database.IWriteScope, TResult>>> handle,
            Func<TArgs, string?>? order = null, Action<TArgs, CallContext>? failed = null, bool bulk = false)
        {
            _writes[$"{feature}/{method}"] = async (raw, ctx) =>
            {
                var typed = raw.Deserialize(args)!;
                var make = await handle(typed, ctx);
                return JsonSerializer.SerializeToElement(make(null!), result);
            };
        }

        public void Save<TValue>(string feature, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TValue> value,
            Action<string, TValue, Assembly.Application.Common.Database.IWriteScope> save)
        { }

        public void Closed(Action<string> connection) { }

        public void Topic<TItem>(string topic, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TItem> item,
            Func<TItem, string> key, Func<string?, CallContext, IReadOnlyList<TItem>> state, bool terminal = false)
        { }

        public void Rows(string topic, Func<string, long?, CallContext, (long Seq, IReadOnlyList<string> Rows)> state,
            Action<string, CallContext>? opened = null)
        { }

        public Task<JsonElement> InvokeWriteAsync(string feature, string method, JsonElement args, CallContext ctx) =>
            _writes[$"{feature}/{method}"](args, ctx);
    }
}
