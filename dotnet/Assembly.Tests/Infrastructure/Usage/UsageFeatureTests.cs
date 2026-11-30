using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Infrastructure.Usage;
using Assembly.Infrastructure.Socket;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Infrastructure.Usage;

/// <summary>
/// Kind 1 (SQLite usage aggregation without cached-token double-counting + unpriced null cost handling +
/// provider quota discovery/degradation) and Kind 3 (WebSocket round-trip) tests for <see cref="UsageFeature"/>.
/// </summary>
public sealed class UsageFeatureTests
{
    [Fact]
    public async Task Sql_aggregation_avoids_cached_token_double_counting_and_computes_unpriced_null_cost_shares()
    {
        using var dbFile = new TempDatabase();
        using var db = TestDatabase.Open(dbFile.Path);
        SeedMinimalEngineTables(db);

        var day1Ms = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var day2Ms = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

        db.Writer.Write("seed.usage", scope =>
        {
            scope.Execute("""
                INSERT INTO engine_session(id, provider, model, project_id, provider_session_id)
                VALUES
                    ('s-a', 'alpha', NULL, 'proj-1', NULL),
                    ('s-b', 'beta', NULL, 'proj-1', NULL);
                """);
            // EngineFeed.Complete stores input_tokens = uncached + cached.
            // alpha turn 1: 800 input (includes 300 cached) + 200 output = 1000 total, cost = 200_000 micros.
            // alpha turn 2: 700 input (0 cached) + 300 output = 1000 total, cost = NULL (unpriced -> 50% of alpha).
            // beta turn 1: 1500 input (includes 500 cached) + 500 output = 2000 total, cost = NULL (100% unpriced).
            scope.Execute("""
                INSERT INTO engine_usage(id, created_ms, updated_ms, session_id, run_id, provider_turn_id, input_tokens, output_tokens, cached_tokens, cost_nanodollars)
                VALUES
                    ('u-a1', $day1, $day1, 's-a', 'run-1', 't-1', 800, 200, 300, 200000000),
                    ('u-a2', $day2, $day2, 's-a', NULL, 't-2', 700, 300, 0, NULL),
                    ('u-b1', $day2, $day2, 's-b', NULL, 't-3', 1500, 500, 500, NULL);
                """,
                new SqlArg("$day1", day1Ms),
                new SqlArg("$day2", day2Ms));
            return 0;
        });

        var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(day2Ms));
        using var http = new HttpClient(new FakeQuotaHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        using var feature = new UsageFeature(db, http, () => [], time, userHome: "");
        var owner = new CallContext(default, "c1", Peer: new OwnerPeer());

        // Total tokens = (800+200) + (700+300) + (1500+500) = 4000 (NEVER 4800).
        // Uncached input = (800-300) + 700 + (1500-500) = 2200; output = 1000; cached = 800; cacheShare = 800/4000 = 20%.
        var summary = await feature.ReadSummaryAsync(new(), owner);
        Assert.Equal(4000, summary.TotalTokens);
        Assert.Equal(2200, summary.InputTokens);
        Assert.Equal(1000, summary.OutputTokens);
        Assert.Equal(800, summary.CacheReadTokens);
        Assert.Equal(20, summary.CacheSharePercent);
        Assert.Equal(200_000, summary.EstimatedCostMicros);
        Assert.Equal(2, summary.ProviderCount);
        Assert.Equal(2, summary.SessionCount);
        Assert.Equal(1, summary.WorkflowCount);

        // Provider summary: alpha 50% unpriced (200_000 micros), beta 100% unpriced (null cost), range 75% unpriced.
        var providers = await feature.ReadProviderSummaryAsync(new(), owner);
        var alpha = Assert.Single(providers, p => p.Provider == "alpha");
        var beta = Assert.Single(providers, p => p.Provider == "beta");
        Assert.Equal(2000, alpha.TotalTokens);
        Assert.Equal(200_000, alpha.EstimatedCostMicros);
        Assert.Equal(50, alpha.UnpricedPercent);
        Assert.Equal(50, alpha.RangeSharePercent);
        Assert.Equal(2000, beta.TotalTokens);
        Assert.Null(beta.EstimatedCostMicros);
        Assert.Equal(100, beta.UnpricedPercent);
        Assert.Equal(200_000, alpha.RangeEstimatedCostMicros);
        Assert.Equal(75, alpha.RangeUnpricedPercent);
        Assert.Equal(75, beta.RangeUnpricedPercent);

        // Daily totals: day2 has 3000 tokens (bestDay), day1 has 1000 tokens.
        var dailyTotals = await feature.ReadDailyTotalsAsync(new(), owner);
        Assert.Equal(2, dailyTotals.Count);
        var expectedBestDay = DateTimeOffset.FromUnixTimeMilliseconds(day2Ms).ToLocalTime().ToString("yyyy-MM-dd");
        Assert.Equal(3000, dailyTotals[0].RangeMaxTokens);
        Assert.Equal(expectedBestDay, dailyTotals[0].BestDay);

        // Token breakdown matches summary totals exactly.
        var tokens = await feature.ReadTokenBreakdownAsync(new(), owner);
        Assert.Equal(4000, tokens.TotalTokens);
        Assert.Equal(2200, tokens.InputTokens);
        Assert.Equal(800, tokens.CacheReadTokens);
    }

    [Fact]
    public async Task Provider_quota_reads_local_rate_limits_oauth_windows_and_degrades_cleanly()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-usage-quota-").FullName;
        var claudeDir = Directory.CreateDirectory(Path.Combine(temp, ".claude")).FullName;
        var codexDir = Directory.CreateDirectory(Path.Combine(temp, ".codex", "sessions")).FullName;
        try
        {
            const string secretToken = "oauth-secret-token-never-echo";
            var now = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
            var expiresMs = now.AddHours(2).ToUnixTimeMilliseconds();
            await File.WriteAllTextAsync(Path.Combine(claudeDir, ".credentials.json"), $$"""
                {
                  "claudeAiOauth": {
                    "accessToken": "{{secretToken}}",
                    "expiresAt": {{expiresMs}},
                    "scopes": ["user:profile"],
                    "subscriptionType": "max_5x"
                  }
                }
                """);

            await File.WriteAllTextAsync(Path.Combine(codexDir, "rollout-1.jsonl"), """
                {"timestamp": 1795867200, "type": "event_msg", "payload": {"type": "token_count", "rate_limits": {"plan_type": "plus", "primary": {"used_percent": 28.5, "window_minutes": 300, "resets_at": 1795885200}, "secondary": {"used_percent": 12.0, "window_minutes": 10080, "resets_at": 1796472000}}}}
                """);

            using var dbFile = new TempDatabase();
            using var db = TestDatabase.Open(dbFile.Path);
            var time = new FakeTimeProvider(now);
            using var http = new HttpClient(new FakeQuotaHandler(req =>
            {
                Assert.Equal($"Bearer {secretToken}", req.Headers.Authorization?.ToString());
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {
                          "five_hour": { "utilization": 42.0, "resets_at": "2026-11-29T17:00:00Z" },
                          "seven_day": { "utilization": 19.5, "resets_at": "2026-12-06T00:00:00Z" }
                        }
                        """, Encoding.UTF8, "application/json")
                };
            }));

            IReadOnlyList<AgentDescriptor> agents =
            [
                new("claude", "Claude Code", "/bin/true", [], null, VendorFamily: "claude"),
                new("codex", "Codex", "/bin/true", [], null, VendorFamily: "codex"),
                new("antigravity", "Antigravity", "/bin/true", [], null, VendorFamily: "antigravity")
            ];

            using var feature = new UsageFeature(db, http, () => agents, time, userHome: temp, env: _ => null);
            var owner = new CallContext(default, "c1", Peer: new OwnerPeer());

            var claudeSnap = await feature.ReadCurrentProviderUsageAsync(new("claude", "local"), owner);
            Assert.Equal("available", claudeSnap.State);
            Assert.Equal("Max 5x", claudeSnap.Account);
            Assert.Equal(2, claudeSnap.Windows.Count);
            Assert.Equal("Session", claudeSnap.Windows[0].Label);
            Assert.Equal(42.0, claudeSnap.Windows[0].UsedPercent);
            Assert.DoesNotContain(secretToken, JsonSerializer.Serialize(claudeSnap, UsageJson.Default.ProviderUsageSnapshotDto), StringComparison.Ordinal);

            var codexSnap = await feature.ReadCurrentProviderUsageAsync(new("codex", "local"), owner);
            Assert.Equal("available", codexSnap.State);
            Assert.Equal("Plus", codexSnap.Account);
            Assert.Equal(2, codexSnap.Windows.Count);
            Assert.Equal("5-hour", codexSnap.Windows[0].Label);
            Assert.Equal(28.5, codexSnap.Windows[0].UsedPercent);
            Assert.Equal("Weekly", codexSnap.Windows[1].Label);

            var antiSnap = await feature.ReadCurrentProviderUsageAsync(new("antigravity", "local"), owner);
            Assert.Equal("unavailable", antiSnap.State);
            Assert.Empty(antiSnap.Windows);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task Socket_round_trip_exercises_usage_endpoints_and_incremental_refreshHistory()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-usage-sock-").FullName;
        var claudeProjects = Directory.CreateDirectory(Path.Combine(temp, ".claude", "projects", "demo")).FullName;
        var jsonlPath = Path.Combine(claudeProjects, "session-1.jsonl");
        await File.WriteAllTextAsync(jsonlPath, """
            {"timestamp":"2026-11-29T12:00:00Z","sessionId":"sess-local-1","parentUuid":"turn-1","cwd":"/work/demo","message":{"id":"msg-1","model":"claude-sonnet-4-6-20260514","usage":{"input_tokens":100000,"output_tokens":20000,"cache_read_input_tokens":50000,"cache_creation_input_tokens":0}}}
            """ + "\n");

        try
        {
            using var dbFile = new TempDatabase();
            using var db = TestDatabase.Open(dbFile.Path);
            var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 14, 0, 0, TimeSpan.Zero));
            using var http = new HttpClient(new FakeQuotaHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
            using var feature = new UsageFeature(db, http, () => [], time, userHome: temp, env: _ => null);

            var calls = new SocketDispatcher(db.Writer, new TopicSet(), time, new Assembly.Tests.Infrastructure.Socket.SocketTests.FakeLog());
            feature.Register(calls);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            await using var app = builder.Build();
            app.UseWebSockets();
            var endpoint = new SocketEndpoint("usage-tok", calls, "local-machine", time);
            app.Map("/socket", endpoint.HandleAsync);
            app.Lifetime.ApplicationStopping.Register(endpoint.CloseAll);
            await app.StartAsync();
            var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());

            using var socket = await OpenSocketAsync(address, "usage-tok");

            // First refreshHistory indexes 1 event; second incremental pass indexes 0.
            var refresh1 = await CallAsync(socket, 1, "usage", "refreshHistory", new { });
            Assert.Equal("result", refresh1.GetProperty("t").GetString());
            Assert.Equal(1, refresh1.GetProperty("result").GetProperty("indexed").GetInt32());

            var refresh2 = await CallAsync(socket, 2, "usage", "refreshHistory", new { });
            Assert.Equal(0, refresh2.GetProperty("result").GetProperty("indexed").GetInt32());

            // Verify SQL pricing via date-suffix normalized claude-sonnet-4-6 rate:
            // 100k * 3 + 20k * 15 + 50k * 0.3 = 300_000 + 300_000 + 15_000 = 615_000 micros.
            var summary = await CallAsync(socket, 3, "usage", "readSummary", new { });
            Assert.Equal(170_000, summary.GetProperty("result").GetProperty("totalTokens").GetInt64());
            Assert.Equal(615_000, summary.GetProperty("result").GetProperty("estimatedCostMicros").GetInt64());

            var breakdown = await CallAsync(socket, 4, "usage", "readBreakdown", new { });
            Assert.Single(breakdown.GetProperty("result").EnumerateArray());

            var daily = await CallAsync(socket, 5, "usage", "readDaily", new { });
            Assert.Single(daily.GetProperty("result").EnumerateArray());

            var provDaily = await CallAsync(socket, 6, "usage", "readProviderDailyTotals", new { });
            Assert.Single(provDaily.GetProperty("result").EnumerateArray());

            var costInputs = await CallAsync(socket, 7, "usage", "readCostInputs", new { });
            Assert.Single(costInputs.GetProperty("result").EnumerateArray());

            var current = await CallAsync(socket, 8, "usage", "readCurrentProviderUsage", new { provider = "unknown", instanceId = "local" });
            Assert.Equal("unavailable", current.GetProperty("result").GetProperty("state").GetString());

            socket.Abort();
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task Incremental_codex_append_keeps_distinct_turn_ids_and_event_ids()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-usage-append-").FullName;
        var codexDir = Directory.CreateDirectory(Path.Combine(temp, ".codex", "sessions", "2026", "11")).FullName;
        var transcriptPath = Path.Combine(codexDir, "rollout-append.jsonl");
        try
        {
            using var dbFile = new TempDatabase();
            using var db = TestDatabase.Open(dbFile.Path);
            SeedMinimalEngineTables(db);
            var now = new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero);
            var time = new FakeTimeProvider(now);
            using var http = new HttpClient(new FakeQuotaHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
            using var feature = new UsageFeature(db, http, () => [], time, userHome: temp, env: _ => null);
            var owner = new CallContext(default, "c1", Peer: new OwnerPeer());

            const string tokenLine = """{"type":"event_msg","timestamp":"2026-11-29T14:30:00Z","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":2000,"cached_input_tokens":500,"output_tokens":300}}}}""";
            await File.WriteAllTextAsync(transcriptPath,
                """{"type":"session_meta","payload":{"id":"codex-sess-1","cwd":"/work/repo"}}""" + "\n" +
                """{"type":"turn_context","payload":{"model":"gpt-5.4"}}""" + "\n" +
                tokenLine + "\n");

            var write1 = await feature.RefreshHistoryAsync(new(), owner);
            var refresh1 = db.Writer.Write("test.usage.append1", write1);
            Assert.Equal(1, refresh1.Indexed);

            var summary1 = await feature.ReadSummaryAsync(new(null, null, null, null, null, null, null), owner);
            Assert.Equal(1, summary1.EventCount);
            Assert.Equal(1, summary1.TurnCount);

            // Append a second identical token_count line; byte-offset IDs must keep both events and turns distinct.
            await File.AppendAllTextAsync(transcriptPath, tokenLine + "\n");

            var write2 = await feature.RefreshHistoryAsync(new(), owner);
            var refresh2 = db.Writer.Write("test.usage.append2", write2);
            Assert.Equal(1, refresh2.Indexed);

            var summary2 = await feature.ReadSummaryAsync(new(null, null, null, null, null, null, null), owner);
            Assert.Equal(2, summary2.EventCount);
            Assert.Equal(2, summary2.TurnCount);
            Assert.Equal(3_000, summary2.InputTokens);
            Assert.Equal(1_000, summary2.CacheReadTokens);
            Assert.Equal(600, summary2.OutputTokens);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task Incremental_codex_model_switch_persists_across_refresh_without_repeating_turn_context()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-usage-model-").FullName;
        var codexDir = Directory.CreateDirectory(Path.Combine(temp, ".codex", "sessions", "2026", "11")).FullName;
        var transcriptPath = Path.Combine(codexDir, "rollout-switch.jsonl");
        try
        {
            using var dbFile = new TempDatabase();
            using var db = TestDatabase.Open(dbFile.Path);
            SeedMinimalEngineTables(db);
            var now = new DateTimeOffset(2026, 11, 29, 16, 0, 0, TimeSpan.Zero);
            var time = new FakeTimeProvider(now);
            using var http = new HttpClient(new FakeQuotaHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
            using var feature = new UsageFeature(db, http, () => [], time, userHome: temp, env: _ => null);
            var owner = new CallContext(default, "c1", Peer: new OwnerPeer());

            await File.WriteAllTextAsync(transcriptPath,
                """{"type":"session_meta","payload":{"id":"codex-switch-1","cwd":"/work/repo"}}""" + "\n" +
                """{"type":"turn_context","payload":{"model":"model-a"}}""" + "\n" +
                """{"type":"event_msg","timestamp":"2026-11-29T15:00:00Z","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":1000,"cached_input_tokens":0,"output_tokens":100}}}}""" + "\n" +
                """{"type":"turn_context","payload":{"model":"model-b"}}""" + "\n");

            var write1 = await feature.RefreshHistoryAsync(new(), owner);
            db.Writer.Write("test.usage.switch1", write1);

            // Append a new token_count line without repeating turn_context; it must inherit model-b.
            await File.AppendAllTextAsync(transcriptPath,
                """{"type":"event_msg","timestamp":"2026-11-29T15:05:00Z","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":2000,"cached_input_tokens":0,"output_tokens":200}}}}""" + "\n");

            var write2 = await feature.RefreshHistoryAsync(new(), owner);
            var res2 = db.Writer.Write("test.usage.switch2", write2);
            Assert.Equal(1, res2.Indexed);

            var breakdown = await feature.ReadBreakdownAsync(new(), owner);
            var modelA = Assert.Single(breakdown, row => row.Model == "model-a");
            var modelB = Assert.Single(breakdown, row => row.Model == "model-b");
            Assert.Equal(1_000, modelA.InputTokens);
            Assert.Equal(100, modelA.OutputTokens);
            Assert.Equal(2_000, modelB.InputTokens);
            Assert.Equal(200, modelB.OutputTokens);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task Resumed_session_preserves_pre_assembly_transcript_turns_and_deduplicates_overlapping_turn()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-usage-resume-").FullName;
        var claudeDir = Directory.CreateDirectory(Path.Combine(temp, ".claude", "projects", "repo")).FullName;
        var codexDir = Directory.CreateDirectory(Path.Combine(temp, ".codex", "sessions", "2026", "11")).FullName;
        try
        {
            using var dbFile = new TempDatabase();
            using var db = TestDatabase.Open(dbFile.Path);
            SeedMinimalEngineTables(db);

            var day1 = new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
            var day2Pre = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
            var day2Resumed = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

            // Claude transcript: 2 pre-Assembly turns + 1 resumed turn matching engine_usage.provider_turn_id.
            await File.WriteAllTextAsync(Path.Combine(claudeDir, "claude-resume.jsonl"),
                """{"sessionId":"claude-ext-1","parentUuid":"pre-1","cwd":"/work/repo","timestamp":"2026-11-28T10:00:00Z","message":{"id":"msg-pre-1","model":"claude-sonnet-4-6","usage":{"input_tokens":1000,"output_tokens":200,"cache_read_input_tokens":0,"cache_creation_input_tokens":0}}}""" + "\n" +
                """{"sessionId":"claude-ext-1","parentUuid":"pre-2","cwd":"/work/repo","timestamp":"2026-11-29T10:00:00Z","message":{"id":"msg-pre-2","model":"claude-sonnet-4-6","usage":{"input_tokens":1500,"output_tokens":300,"cache_read_input_tokens":0,"cache_creation_input_tokens":0}}}""" + "\n" +
                """{"sessionId":"claude-ext-1","parentUuid":"turn-resumed-c","cwd":"/work/repo","timestamp":"2026-11-29T12:00:00Z","message":{"id":"msg-resumed-c","model":"claude-sonnet-4-6","usage":{"input_tokens":2000,"output_tokens":400,"cache_read_input_tokens":500,"cache_creation_input_tokens":0}}}""" + "\n");

            // Codex transcript: 1 pre-Assembly turn + 1 resumed turn with synthetic token-count-* turn_id matching timestamp+tokens.
            await File.WriteAllTextAsync(Path.Combine(codexDir, "codex-resume.jsonl"),
                """{"type":"session_meta","payload":{"id":"codex-ext-1","cwd":"/work/repo"}}""" + "\n" +
                """{"type":"turn_context","payload":{"model":"gpt-5.4"}}""" + "\n" +
                """{"type":"event_msg","timestamp":"2026-11-28T10:05:00Z","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":3000,"cached_input_tokens":500,"output_tokens":500}}}}""" + "\n" +
                """{"type":"event_msg","timestamp":"2026-11-29T11:59:55Z","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":4000,"cached_input_tokens":1000,"output_tokens":600}}}}""" + "\n");

            db.Writer.Write("seed.resumed", scope =>
            {
                scope.Execute("""
                    INSERT INTO engine_session(id, provider, model, project_id, provider_session_id)
                    VALUES
                        ('asm-claude-1', 'claude', 'claude-sonnet-4-6', 'repo', 'claude-ext-1'),
                        ('asm-codex-1', 'codex', 'gpt-5.4', 'repo', 'codex-ext-1');
                    """);
                scope.Execute("""
                    INSERT INTO engine_usage(id, created_ms, updated_ms, session_id, run_id, provider_turn_id, input_tokens, output_tokens, cached_tokens, cost_nanodollars)
                    VALUES
                        ('eu-c1', $resumed, $resumed, 'asm-claude-1', NULL, 'turn-resumed-c', 2500, 400, 500, NULL),
                        ('eu-x1', $resumed, $resumed, 'asm-codex-1', NULL, 'acp-turn-codex-1', 4000, 600, 1000, NULL);
                    """,
                    new SqlArg("$resumed", day2Resumed.ToUnixTimeMilliseconds()));
                return 0;
            });

            var time = new FakeTimeProvider(day2Resumed.AddMinutes(10));
            using var http = new HttpClient(new FakeQuotaHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
            using var feature = new UsageFeature(db, http, () => [], time, userHome: temp, env: _ => null);
            var owner = new CallContext(default, "c1", Peer: new OwnerPeer());

            var refreshWrite = await feature.RefreshHistoryAsync(new(), owner);
            db.Writer.Write("test.usage.resumed.refresh", refreshWrite);

            // Claude: pre-1 (1200) + pre-2 (1800) + resumed eu-c1 (2900) = 5900 tokens, 3 events, 1 session.
            // Codex: pre (3500) + resumed eu-x1 (4600) = 8100 tokens, 2 events, 1 session.
            var summary = await feature.ReadSummaryAsync(new(), owner);
            Assert.Equal(5, summary.EventCount);
            Assert.Equal(2, summary.SessionCount);
            Assert.Equal(14_000, summary.TotalTokens);

            var daily = await feature.ReadDailyAsync(new(), owner);
            var provDaily = await feature.ReadProviderDailyTotalsAsync(new(), owner);
            var day1Key = day1.ToLocalTime().ToString("yyyy-MM-dd");
            var day2Key = day2Pre.ToLocalTime().ToString("yyyy-MM-dd");
            Assert.Contains(daily, row => row.Day == day1Key && row.Provider == "claude" && row.EventCount == 1);
            Assert.Contains(daily, row => row.Day == day2Key && row.Provider == "claude" && row.EventCount == 2);
            Assert.Contains(provDaily, row => row.Day == day1Key && row.Provider == "claude" && row.TotalTokens == 1_200);
            Assert.Contains(provDaily, row => row.Day == day1Key && row.Provider == "codex" && row.TotalTokens == 3_500);
            Assert.Contains(provDaily, row => row.Day == day2Key && row.Provider == "claude" && row.TotalTokens == 4_700);
            Assert.Contains(provDaily, row => row.Day == day2Key && row.Provider == "codex" && row.TotalTokens == 4_600);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private static void SeedMinimalEngineTables(IAppDatabase db)
    {
        db.Writer.Write("test.engine.tables", scope =>
        {
            scope.Execute("""
                CREATE TABLE IF NOT EXISTS engine_session (
                    id TEXT PRIMARY KEY,
                    provider TEXT NOT NULL,
                    model TEXT NULL,
                    project_id TEXT NULL,
                    provider_session_id TEXT NULL
                );
                CREATE TABLE IF NOT EXISTS engine_usage (
                    id TEXT PRIMARY KEY,
                    created_ms INTEGER NOT NULL,
                    updated_ms INTEGER NOT NULL,
                    session_id TEXT NOT NULL,
                    run_id TEXT NULL,
                    provider_turn_id TEXT NOT NULL,
                    input_tokens INTEGER NULL,
                    output_tokens INTEGER NULL,
                    cached_tokens INTEGER NULL,
                    cost_nanodollars INTEGER NULL
                );
                """);
            return 0;
        });
    }

    private sealed class FakeQuotaHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request));
        }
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

    private static Task SendAsync(ClientWebSocket ws, object payload) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)), WebSocketMessageType.Text, true, default);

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
