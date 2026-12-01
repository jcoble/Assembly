using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Assistance;
using Assembly.Infrastructure.Socket;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Infrastructure.Assistance;

/// <summary>
/// Kind 1 (cancellation, invalid JSON / disallowed field / shell-fragment rejection, audit redaction) and
/// Kind 3 (WebSocket round-trip for <c>assistance/requestStructuredOutput</c> &amp; <c>assistance/readFeed</c>) tests.
/// </summary>
public sealed class AssistanceFeatureTests
{
    [Fact]
    public async Task Request_structured_output_cancels_in_flight_and_rejects_invalid_or_unsafe_model_output()
    {
        using var dbFile = new TempDatabase();
        using var db = TestDatabase.Open(dbFile.Path);
        var now = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        var time = new FakeTimeProvider(now);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // 1. Cancellation mid-flight unblocks cleanly.
        var slowUtility = new StubUtilityModel(async (_, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new UtilityResult(UtilityStatus.Succeeded, "{}", null);
        });
        var cancelFeature = new AssistanceFeature(db, slowUtility, time, default);
        using var cts = new CancellationTokenSource();
        var pending = cancelFeature.RequestStructuredOutputAsync(
            BuildCommitRequest("req-cancel", now),
            new CallContext(cts.Token, "c1", Peer: new OwnerPeer()));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        // 2. Invalid JSON rejected.
        var badJsonFeature = new AssistanceFeature(
            db,
            new StubUtilityModel((_, _) => Task.FromResult(new UtilityResult(UtilityStatus.Succeeded, "not valid json {{{", null))),
            time,
            default);
        var jsonErr = await Assert.ThrowsAsync<CallFailed>(() =>
            badJsonFeature.RequestStructuredOutputAsync(BuildCommitRequest("req-badjson", now), new(default, "c1", Peer: new OwnerPeer())));
        Assert.Equal("invalid_output", jsonErr.Reason);

        // 3. Shell fragment in patch value rejected.
        var shellFeature = new AssistanceFeature(
            db,
            new StubUtilityModel((_, _) => Task.FromResult(new UtilityResult(UtilityStatus.Succeeded, """
                {"confidence": 0.9, "patches": [{"id": "p1", "surface": "git", "field": "commitMessage", "value": "fix && rm -rf /", "expectedValueHash": "hash-1"}]}
                """, null))),
            time,
            default);
        var shellErr = await Assert.ThrowsAsync<CallFailed>(() =>
            shellFeature.RequestStructuredOutputAsync(BuildCommitRequest("req-shell", now), new(default, "c1", Peer: new OwnerPeer())));
        Assert.Equal("invalid_output", shellErr.Reason);

        // 4. Patches returned for read-only recipe (`mutation: "none"`) rejected.
        var readOnlyReq = new AssistanceStructuredOutputRequestArgs(
            "req-readonly",
            "diff-explanation",
            1,
            new AssistanceContextDto(
                OwnedId: "sess-1",
                Generation: 1,
                Surface: "diff",
                Target: new AssistanceTargetRefDto("diff", "diff-1", "diff", "hash-1"),
                Facts: [new AssistanceFactRefDto("summary", "fnv1a-00000001", "diff")],
                FactsHash: "fnv1a-00000002",
                BoundedFacts: new Dictionary<string, string> { ["summary"] = "[diff:summary]\nchanged 2 lines" },
                CapturedAt: now.ToUnixTimeMilliseconds(),
                ExpiresAt: now.AddMinutes(5).ToUnixTimeMilliseconds()));
        var readOnlyFeature = new AssistanceFeature(
            db,
            new StubUtilityModel((_, _) => Task.FromResult(new UtilityResult(UtilityStatus.Succeeded, """
                {"confidence": 0.8, "patches": [{"id": "p1", "surface": "diff", "field": "summary", "value": "should fail", "expectedValueHash": "hash-1"}]}
                """, null))),
            time,
            default);
        var roErr = await Assert.ThrowsAsync<CallFailed>(() =>
            readOnlyFeature.RequestStructuredOutputAsync(readOnlyReq, new(default, "c1", Peer: new OwnerPeer())));
        Assert.Equal("invalid_output", roErr.Reason);

        // 5. Secret redaction helper scrubs tokens from audit details.
        var redacted = AssistanceSchemaValidator.RedactAuditText("Failed with api_key=sk-live-secret, token: abc123");
        Assert.DoesNotContain("sk-live-secret", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123", redacted, StringComparison.Ordinal);
        Assert.Contains("api_key=[redacted]", redacted, StringComparison.Ordinal);

        // 6. Missing/null surface in deserialized target returns CallBadArguments rather than ArgumentNullException.
        var missingSurfaceReq = readOnlyReq with
        {
            RequestId = "req-null-surface",
            Context = readOnlyReq.Context with { Target = new AssistanceTargetRefDto(null!, "diff-1", "diff", "hash-1") }
        };
        await Assert.ThrowsAsync<CallBadArguments>(() =>
            readOnlyFeature.RequestStructuredOutputAsync(missingSurfaceReq, new(default, "c1", Peer: new OwnerPeer())));

        // 7. Mismatched context.Surface != recipe.Surface and target.Surface != context.Surface rejected before calling utility model.
        var modelCalled = false;
        var guardFeature = new AssistanceFeature(
            db,
            new StubUtilityModel((_, _) =>
            {
                modelCalled = true;
                return Task.FromResult(new UtilityResult(UtilityStatus.Succeeded, """{"confidence":0.9,"patches":[]}""", null));
            }),
            time,
            default);
        var wrongRecipeSurfaceReq = readOnlyReq with
        {
            RequestId = "req-wrong-recipe-surface",
            RecipeId = "pr-draft",
            Context = readOnlyReq.Context with
            {
                Surface = "editor",
                Target = new AssistanceTargetRefDto("editor", "file-1", "editor", "hash-1")
            }
        };
        await Assert.ThrowsAsync<CallBadArguments>(() =>
            guardFeature.RequestStructuredOutputAsync(wrongRecipeSurfaceReq, new(default, "c1", Peer: new OwnerPeer())));

        var wrongTargetSurfaceReq = readOnlyReq with
        {
            RequestId = "req-wrong-target-surface",
            Context = readOnlyReq.Context with
            {
                Surface = "diff",
                Target = new AssistanceTargetRefDto("editor", "file-1", "editor", "hash-1")
            }
        };
        await Assert.ThrowsAsync<CallBadArguments>(() =>
            guardFeature.RequestStructuredOutputAsync(wrongTargetSurfaceReq, new(default, "c1", Peer: new OwnerPeer())));
        Assert.False(modelCalled);
    }

    [Fact]
    public async Task Socket_round_trip_generates_valid_proposal_persists_feed_and_refuses_non_owner()
    {
        using var dbFile = new TempDatabase();
        using var db = TestDatabase.Open(dbFile.Path);
        var now = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        var time = new FakeTimeProvider(now);
        var utility = new StubUtilityModel((_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new UtilityResult(UtilityStatus.Succeeded, """
                ```json
                {
                  "confidence": 0.85,
                  "patches": [
                    {
                      "id": "patch-1",
                      "surface": "git",
                      "field": "commitMessage",
                      "value": "feat(usage): add SQL usage aggregation",
                      "expectedValueHash": "hash-commit-1",
                      "targetId": "commit-box"
                    }
                  ]
                }
                ```
                """, null));
        });

        var feature = new AssistanceFeature(db, utility, time, default);
        var forbidden = await Assert.ThrowsAsync<CallFailed>(() =>
            feature.ReadFeedAsync(new(), new(default, "p", Peer: new PhonePeer("p1"))));
        Assert.Equal("forbidden", forbidden.Reason);

        var calls = new SocketDispatcher(db.Writer, new TopicSet(), time, new Assembly.Tests.Infrastructure.Socket.SocketTests.FakeLog());
        feature.Register(calls);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.UseWebSockets();
        var endpoint = new SocketEndpoint("assist-tok", calls, "local-machine", time);
        app.Map("/socket", endpoint.HandleAsync);
        app.Lifetime.ApplicationStopping.Register(endpoint.CloseAll);
        await app.StartAsync();
        var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());

        using var socket = await OpenSocketAsync(address, "assist-tok");

        var req = BuildCommitRequest("req-live-1", now);
        var reply = await CallAsync(socket, 1, "assistance", "requestStructuredOutput", req);
        Assert.Equal("result", reply.GetProperty("t").GetString());
        var result = reply.GetProperty("result");
        Assert.Equal("provider-native", result.GetProperty("provenance").GetString());
        Assert.Equal(0.85, result.GetProperty("confidence").GetDouble(), 4);
        var outputHash = result.GetProperty("outputHash").GetString();
        Assert.Equal("fnv1a-981c3d8d", outputHash);
        var patch = Assert.Single(result.GetProperty("patches").EnumerateArray());
        Assert.Equal("commitMessage", patch.GetProperty("field").GetString());

        // Feed returns persisted proposal for owning session, and empty for unrelated session.
        var feedOwned = await CallAsync(socket, 2, "assistance", "readFeed", new { ownedId = "sess-1" });
        var proposal = Assert.Single(feedOwned.GetProperty("result").EnumerateArray());
        Assert.Equal("req-live-1", proposal.GetProperty("requestId").GetString());
        Assert.Equal(outputHash, proposal.GetProperty("outputHash").GetString());

        var feedOther = await CallAsync(socket, 3, "assistance", "readFeed", new { ownedId = "sess-other" });
        Assert.Empty(feedOther.GetProperty("result").EnumerateArray().ToArray());

        socket.Abort();
    }

    private static AssistanceStructuredOutputRequestArgs BuildCommitRequest(string requestId, DateTimeOffset now) =>
        new(
            RequestId: requestId,
            RecipeId: "commit",
            RecipeVersion: 1,
            Context: new AssistanceContextDto(
                OwnedId: "sess-1",
                Generation: 1,
                Surface: "git",
                Target: new AssistanceTargetRefDto("git", "commit-box", "input", "hash-commit-1"),
                Facts: [new AssistanceFactRefDto("staged", "fnv1a-00000010", "git")],
                FactsHash: "fnv1a-00000020",
                BoundedFacts: new Dictionary<string, string> { ["staged"] = "[git:staged]\n3 files changed" },
                CapturedAt: now.ToUnixTimeMilliseconds(),
                ExpiresAt: now.AddMinutes(5).ToUnixTimeMilliseconds()));

    private sealed class StubUtilityModel(Func<string, CancellationToken, Task<UtilityResult>> handler) : IUtilityModel
    {
        public Task<UtilityResult> CompleteAsync(string prompt, CancellationToken cancellationToken) =>
            handler(prompt, cancellationToken);
    }

    private static async Task<ClientWebSocket> OpenSocketAsync(Uri address, string token)
    {
        var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{address.Port}/socket"), default);
        await SendAsync(ws, new { t = "hello", protocol = 1, token });
        var welcome = await ReadAsync(ws);
        Assert.Equal("welcome", welcome.GetProperty("t").GetString());
        return ws;
    }

    private static async Task<JsonElement> CallAsync(ClientWebSocket ws, int id, string feature, string method, object args)
    {
        await SendAsync(ws, new { t = "call", id, feature, method, args });
        return await ReadAsync(ws);
    }

    private static readonly JsonSerializerOptions CamelJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static Task SendAsync(ClientWebSocket ws, object payload) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, CamelJson)), WebSocketMessageType.Text, true, default);

    private static async Task<JsonElement> ReadAsync(ClientWebSocket ws)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buffer, default);
            ms.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        using var doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }
}
