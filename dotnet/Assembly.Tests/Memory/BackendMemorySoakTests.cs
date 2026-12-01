using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Desktop.Serve;
using Assembly.Domain.Rows;
using Assembly.Infrastructure.Chat.Files;
using Assembly.Infrastructure.Persistence;
using Assembly.Tests.Features.Chat.Sessions;
using Assembly.Tests.Infrastructure.Remote;
using Microsoft.Data.Sqlite;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Memory;

/// <summary>
/// Tier 3B opt-in in-process .NET backend memory soak suite (<c>--filter "Tier=Memory"</c>).
/// Excluded from default PR CI; drives realistic multi-session, files/watcher, and remote relay cycles
/// and asserts bounded steady-state managed + Linux PSS+SwapPss slopes and zero leaked leases/watchers.
/// </summary>
[Collection(MemorySoakCollection.Name)]
[Trait("Tier", "Memory")]
public sealed class BackendMemorySoakTests
{
    private const long MiB = 1024L * 1024L;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task Session_switching_and_transcript_reads_stay_bounded_across_soak_rounds()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-mem-sessions-");
        try
        {
            var home = Path.Combine(temp.FullName, "home");
            var repo = Path.Combine(temp.FullName, "repo");
            Directory.CreateDirectory(home);
            Directory.CreateDirectory(repo);

            const int sessionCount = 20;
            const int rowsPerSession = 200;
            var token = "mem-soak-token";
            List<string> sessionIds = [];
            List<string> childIds = [];

            SeedSessionsAndTranscripts(home, repo, sessionCount, rowsPerSession, sessionIds, childIds);
            await using var backend = await DesktopBackend.StartAsync(home, token, port: 0, new FakeLauncher(), TextWriter.Null);

            using var control = await ConnectAsync(backend.Address, "/socket", token);
            using var bulk = await ConnectAsync(backend.Address, "/socket/bulk", token);

            var callId = 1;
            const int warmupRounds = 2;
            const int measuredRounds = 6;
            List<MemorySample> samples = [];

            for (var round = 0; round < warmupRounds + measuredRounds; round++)
            {
                for (var i = 0; i < sessionCount; i++)
                {
                    var page = await CallAsync(bulk, callId++, "rows", "page", new { session = sessionIds[i], limit = 100 });
                    Assert.True(page.GetProperty("rows").GetArrayLength() >= 50);

                    var child = await CallAsync(control, callId++, "agents", "readChildTranscript", new
                    {
                        parentSessionId = sessionIds[i],
                        childId = childIds[i],
                        limit = 20
                    });
                    Assert.Equal(childIds[i], child.GetProperty("childId").GetString());
                    Assert.True(child.GetProperty("entries").GetArrayLength() > 0);
                }

                var resourceSample = await CallAsync(control, callId++, "resource-manager", "readSample", new { });
                Assert.True(resourceSample.GetProperty("diagnostics").GetProperty("gc").GetProperty("totalMemoryBytes").GetInt64() > 0);

                if (round >= warmupRounds)
                    samples.Add(MemoryProbe.CaptureAfterFullGc());
            }

            AssertBoundedMemory("session-switching", samples, maxManagedSlopeBytes: 2 * MiB, maxManagedDeltaBytes: 16 * MiB, maxPssSlopeBytes: 4 * MiB);
        }
        finally
        {
            Directory.Delete(temp.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task Files_batch_observe_and_search_cycles_release_all_watchers_and_stay_bounded()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-mem-files-");
        try
        {
            var repo = Path.Combine(temp.FullName, "repo");
            Directory.CreateDirectory(repo);
            var dirs = new List<string>(13) { "" };
            for (var d = 0; d < 12; d++)
            {
                var dirName = $"pkg-{d:D2}";
                dirs.Add(dirName);
                var fullDir = Path.Combine(repo, dirName);
                Directory.CreateDirectory(fullDir);
                for (var f = 0; f < 25; f++)
                    await File.WriteAllTextAsync(Path.Combine(fullDir, $"module-{f:D2}.ts"), $"export const needle_{d}_{f} = '{new string('x', 256)}';\n");
            }

            using var dbFile = new TempDatabase();
            using var db = AppDatabase.Open(dbFile.Path, TimeProvider.System, new TopicSet());
            var checkouts = Path.Combine(temp.FullName, "checkouts");
            Directory.CreateDirectory(checkouts);
            var sessions = SessionStore.Open(db, TimeProvider.System, checkouts);
            global::Assembly.Engine.Persistence.EngineSchema.Open(db, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var session = sessions.Create("claude", "", workingFolder: repo);
            await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
            var owners = new FileOwner(sessions, db);
            var feature = new FilesFeature(sessions, owners, work);
            var harness = new DirectFilesHarness(feature);

            var watchersBefore = DirectoryGeneration.Shared.ActiveWatcherCount;
            var leasesBefore = DirectoryGeneration.Shared.ActiveLeaseCount;

            const int warmupRounds = 2;
            const int measuredRounds = 6;
            List<MemorySample> samples = [];

            for (var round = 0; round < warmupRounds + measuredRounds; round++)
            {
                var conn = $"conn-{round}";
                var listed = await harness.CallAsync("list", $$"""{"session":"{{session.SessionId}}","dir":""}""", conn);
                Assert.True(listed.GetProperty("entries").GetArrayLength() >= 12);

                var batch = await harness.CallAsync("listBatch", JsonSerializer.Serialize(new { session = session.SessionId, dirs }), conn);
                Assert.Equal(dirs.Count, batch.GetProperty("directories").EnumerateObject().Count());

                var obs = await harness.CallAsync("observe", $$"""{"session":"{{session.SessionId}}"}""", conn);
                var leaseId = obs.GetProperty("lease").GetString()!;
                Assert.True(feature.ActiveObservationCount >= 1);

                var nameSearch = await harness.CallAsync("search", $$"""{"session":"{{session.SessionId}}","query":"module-","mode":"name","pageSize":10}""", conn);
                var nameSearchId = nameSearch.GetProperty("searchId").GetString()!;
                Assert.True(nameSearch.GetProperty("more").GetBoolean());
                await harness.CallAsync("releaseSearch", $$"""{"searchId":"{{nameSearchId}}"}""", conn);

                var contentSearch = await harness.CallAsync("search", $$"""{"session":"{{session.SessionId}}","query":"needle_","mode":"content","pageSize":10}""", conn);
                var contentSearchId = contentSearch.GetProperty("searchId").GetString()!;
                Assert.True(contentSearch.GetProperty("more").GetBoolean());

                // Unobserve one explicitly and let connection close release the still-open search.
                var unobs = await harness.CallAsync("unobserve", $$"""{"lease":"{{leaseId}}"}""", conn);
                Assert.True(unobs.GetProperty("released").GetBoolean());
                harness.CloseConnection(conn);
                _ = contentSearchId;

                if (round >= warmupRounds)
                    samples.Add(MemoryProbe.CaptureAfterFullGc());
            }

            // Wait briefly for any async SearchRun cleanup triggered by CloseConnection to dispose its lease.
            await WaitUntilAsync(() => !DirectoryGeneration.Shared.IsWatching(repo), Wait);
            Assert.Equal(0, feature.ActiveObservationCount);
            Assert.Equal(0, feature.ActiveSearchCount);
            Assert.False(DirectoryGeneration.Shared.IsWatching(repo));
            Assert.Equal(watchersBefore, DirectoryGeneration.Shared.ActiveWatcherCount);
            Assert.Equal(leasesBefore, DirectoryGeneration.Shared.ActiveLeaseCount);

            AssertBoundedMemory("files-observe-search", samples, maxManagedSlopeBytes: 2 * MiB, maxManagedDeltaBytes: 12 * MiB, maxPssSlopeBytes: 4 * MiB);
        }
        finally
        {
            Directory.Delete(temp.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task Remote_relay_connect_disconnect_cycles_release_sockets_and_stay_bounded()
    {
        const int warmupRounds = 2;
        const int measuredRounds = 5;
        List<MemorySample> samples = [];

        for (var round = 0; round < warmupRounds + measuredRounds; round++)
        {
            await using (var hosts = new TwoHosts(forwardCommands: true))
            {
                await hosts.Start();
                await hosts.StartMirror();
                hosts.Remote.Commit(25, $"round-{round}");
                await hosts.Reached(hosts.Remote.Through);
                Assert.Equal($"round-{round}", hosts.RowTitle);
                await hosts.StopMirror();
            }

            if (round >= warmupRounds)
                samples.Add(MemoryProbe.CaptureAfterFullGc());
        }

        AssertBoundedMemory("remote-relay-cycles", samples, maxManagedSlopeBytes: 3 * MiB, maxManagedDeltaBytes: 20 * MiB, maxPssSlopeBytes: 6 * MiB);
    }

    private static void AssertBoundedMemory(
        string scenario,
        IReadOnlyList<MemorySample> samples,
        long maxManagedSlopeBytes,
        long maxManagedDeltaBytes,
        long maxPssSlopeBytes)
    {
        var managed = samples.Select(s => s.ManagedBytes).ToArray();
        var managedSlope = MemoryProbe.SlopeBytesPerRound(managed);
        var managedDelta = managed[^1] - managed[0];
        Assert.True(
            managedSlope <= maxManagedSlopeBytes,
            $"[{scenario}] Managed heap slope {managedSlope / MiB:F2} MiB/round exceeded {maxManagedSlopeBytes / MiB:F2} MiB/round. Samples: [{string.Join(", ", managed.Select(b => $"{b / MiB:F1}M"))}]");
        Assert.True(
            managedDelta <= maxManagedDeltaBytes,
            $"[{scenario}] Managed heap grew by {managedDelta / MiB:F2} MiB (limit {maxManagedDeltaBytes / MiB:F2} MiB). Samples: [{string.Join(", ", managed.Select(b => $"{b / MiB:F1}M"))}]");

        var pss = samples.Where(s => s.LinuxFootprintBytes.HasValue).Select(s => s.LinuxFootprintBytes!.Value).ToArray();
        if (pss.Length >= 2)
        {
            var pssSlope = MemoryProbe.SlopeBytesPerRound(pss);
            Assert.True(
                pssSlope <= maxPssSlopeBytes,
                $"[{scenario}] Linux PSS+SwapPss slope {pssSlope / MiB:F2} MiB/round exceeded {maxPssSlopeBytes / MiB:F2} MiB/round. Samples: [{string.Join(", ", pss.Select(b => $"{b / MiB:F1}M"))}]");
        }
    }

    private static void SeedSessionsAndTranscripts(
        string home,
        string repo,
        int sessionCount,
        int rowsPerSession,
        List<string> sessionIds,
        List<string> childIds)
    {
        var dbPath = Path.Combine(home, "assembly.db");
        var checkouts = Path.Combine(home, "sessions");
        Directory.CreateDirectory(checkouts);
        using (var db = AppDatabase.Open(dbPath, TimeProvider.System, new TopicSet()))
        {
            var rows = RowStore.Open(db);
            var sessions = SessionStore.Open(db, TimeProvider.System, checkouts);
            global::Assembly.Engine.Persistence.EngineSchema.Open(db, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var payloadPad = new string('p', 512);

            for (var i = 0; i < sessionCount; i++)
            {
                var parent = sessions.Create("claude", "", workingFolder: repo);
                sessions.SetTitle(parent.SessionId, $"Soak session {i}", "owner");
                var child = sessions.Helper(parent, "claude", $"Soak helper {i}");
                sessionIds.Add(parent.SessionId);
                childIds.Add(child.SessionId);

                var batch = new RowBatch();
                for (var r = 1; r <= rowsPerSession; r++)
                {
                    var kind = (r % 2 == 1) ? RowKind.User : RowKind.Message;
                    var json = kind == RowKind.User
                        ? JsonSerializer.Serialize(new { text = $"Prompt {i}-{r}: {payloadPad}" })
                        : JsonSerializer.Serialize(new { text = $"Answer {i}-{r}: {payloadPad}" });
                    using var doc = JsonDocument.Parse(json);
                    batch.Rows.Add(new NewRow($"run-{r}", $"item-{r}", kind, doc.RootElement.Clone(), now + r));
                }
                rows.Commit(parent.SessionId, batch);

                var childBatch = new RowBatch();
                using var uDoc = JsonDocument.Parse(JsonSerializer.Serialize(new { text = $"Inspect child {i}" }));
                using var mDoc = JsonDocument.Parse(JsonSerializer.Serialize(new { text = $"Helper {i} finished cleanly." }));
                childBatch.Rows.Add(new NewRow("cr1", "cu1", RowKind.User, uDoc.RootElement.Clone(), now + 1));
                childBatch.Rows.Add(new NewRow("cr1", "cm1", RowKind.Message, mDoc.RootElement.Clone(), now + 2));
                rows.Commit(child.SessionId, childBatch);
            }
        }
        SqliteConnection.ClearAllPools();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition did not settle within timeout.");
            await Task.Delay(15);
        }
    }

    private static async Task<ClientWebSocket> ConnectAsync(Uri address, string path, string token)
    {
        var ws = new ClientWebSocket();
        using var limit = new CancellationTokenSource(Wait);
        await ws.ConnectAsync(new Uri($"ws://{address.Authority}{path}"), limit.Token);
        await SendAsync(ws, new { t = "hello", protocol = 1, token }, limit.Token);
        var welcome = await ReceiveAsync(ws, limit.Token);
        Assert.Equal("welcome", welcome.GetProperty("t").GetString());
        return ws;
    }

    private static async Task<JsonElement> CallAsync(ClientWebSocket ws, int id, string feature, string method, object args)
    {
        using var limit = new CancellationTokenSource(Wait);
        await SendAsync(ws, new { t = "call", id, feature, method, args }, limit.Token);
        while (true)
        {
            var frame = await ReceiveAsync(ws, limit.Token);
            if (!frame.TryGetProperty("id", out var frameId) || frameId.GetInt32() != id) continue;
            Assert.Equal("result", frame.GetProperty("t").GetString());
            return frame.GetProperty("result").Clone();
        }
    }

    private static Task SendAsync(ClientWebSocket ws, object payload, CancellationToken ct) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)), WebSocketMessageType.Text, true, ct);

    private static async Task<JsonElement> ReceiveAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buffer, ct);
            ms.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        using var doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }

    private sealed class DirectFilesHarness : ICallRegistry
    {
        private readonly Dictionary<string, Func<string, CallContext, Task<JsonElement>>> _calls = [];
        private readonly List<Action<string>> _closed = [];

        public DirectFilesHarness(FilesFeature feature) => feature.Register(this);

        public Task<JsonElement> CallAsync(string method, string argsJson, string connection) =>
            _calls[method](argsJson, new CallContext(CancellationToken.None, connection, Peer: new OwnerPeer()));

        public void CloseConnection(string connection)
        {
            foreach (var handler in _closed) handler(connection);
        }

        public void Read<TArgs, TResult>(string feature, string method,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TArgs> args,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> result,
            Func<TArgs, CallContext, Task<TResult>> handler, bool bulk = false) =>
            _calls[method] = async (json, call) =>
                JsonSerializer.SerializeToElement(await handler(JsonSerializer.Deserialize(json, args)!, call), result);

        public void Write<TArgs, TResult>(string feature, string method,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TArgs> args,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> result,
            Func<TArgs, CallContext, Task<Func<IWriteScope, TResult>>> handler,
            Func<TArgs, string?>? order = null, Action<TArgs, CallContext>? failed = null, bool bulk = false) =>
            _calls[method] = async (json, call) =>
                JsonSerializer.SerializeToElement((await handler(JsonSerializer.Deserialize(json, args)!, call))(null!), result);

        public void Save<TValue>(string feature, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TValue> value, Action<string, TValue, IWriteScope> save) { }
        public void Closed(Action<string> connection) => _closed.Add(connection);
        public void Topic<TItem>(string topic, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TItem> item, Func<TItem, string> key, Func<string?, CallContext, IReadOnlyList<TItem>> state, bool terminal = false) { }
        public void Rows(string topic, Func<string, long?, CallContext, (long Seq, IReadOnlyList<string> Rows)> state, Action<string, CallContext>? opened = null) { }
    }
}
