using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Desktop.Serve;
using Assembly.Infrastructure.Socket;
using Assembly.Infrastructure.SourceIntelligence;
using Assembly.Tests.Features.Chat.Sessions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Infrastructure.SourceIntelligence;

public sealed class SourceIntelligenceTests
{
    [Fact]
    public async Task Disabling_stops_running_servers_persists_across_restart_and_refuses_unknown_language()
    {
        using var dbFile = new TempDatabase();
        using var db = TestDatabase.Open(dbFile.Path);
        var runtime = new FakeRuntime();
        var feature = new SourceIntelligenceFeature(db, runtime);

        var calls = new SocketDispatcher(db.Writer, new TopicSet(), TimeProvider.System, new Assembly.Tests.Infrastructure.Socket.SocketTests.FakeLog());
        feature.Register(calls);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.UseWebSockets();
        var endpoint = new SocketEndpoint("si-tok", calls, "local-machine", TimeProvider.System);
        app.Map("/socket", endpoint.HandleAsync);
        app.Lifetime.ApplicationStopping.Register(endpoint.CloseAll);
        await app.StartAsync();
        var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());

        using var socket = await Open(address, "si-tok");

        // Disable rust -> stops running rust server immediately.
        await Send(socket, new { t = "call", id = 1, feature = "sourceIntelligence", method = "setLanguageServerEnabled", args = new { language = "rust", enabled = false } });
        var rustOff = await Read(socket);
        Assert.Equal("result", rustOff.GetProperty("t").GetString());
        Assert.Equal("rust", rustOff.GetProperty("result").GetProperty("language").GetString());
        Assert.False(rustOff.GetProperty("result").GetProperty("enabled").GetBoolean());
        Assert.Equal(1, rustOff.GetProperty("result").GetProperty("stoppedServers").GetInt32());
        Assert.Equal("The rust language server is off and has been stopped.", rustOff.GetProperty("result").GetProperty("message").GetString());
        Assert.Equal(["rust"], runtime.StoppedLanguages);
        Assert.False(feature.IsEnabled("rust"));
        Assert.True(feature.IsEnabled("csharp"));

        // Disable global -> stops all remaining running servers immediately.
        await Send(socket, new { t = "call", id = 2, feature = "sourceIntelligence", method = "setLanguageServersEnabled", args = new { enabled = false } });
        var allOff = await Read(socket);
        Assert.Equal("result", allOff.GetProperty("t").GetString());
        Assert.False(allOff.GetProperty("result").GetProperty("enabled").GetBoolean());
        Assert.Equal(2, allOff.GetProperty("result").GetProperty("stoppedServers").GetInt32());
        Assert.Equal("Language servers are off and the 2 running ones have been stopped. Files still open with colouring and the built-in index.",
            allOff.GetProperty("result").GetProperty("message").GetString());
        Assert.Equal(1, runtime.StopAllCalls);
        Assert.False(feature.IsEnabled("csharp"));

        // Disable csharp -> matches mac-command-bar C# off wording.
        await Send(socket, new { t = "call", id = 4, feature = "sourceIntelligence", method = "setLanguageServerEnabled", args = new { language = "csharp", enabled = false } });
        var csOff = await Read(socket);
        Assert.Equal("The C# language server is off and the running one has been stopped, freeing its memory. Reference counts and project search still work; mistake squiggles and precise go-to-definition do not.",
            csOff.GetProperty("result").GetProperty("message").GetString());

        // Re-enable csharp so persisted check below stays identical.
        await Send(socket, new { t = "call", id = 5, feature = "sourceIntelligence", method = "setLanguageServerEnabled", args = new { language = "csharp", enabled = true } });
        var csOn = await Read(socket);
        Assert.Equal("The C# language server is back on. It starts the next time you open a C# file, and takes a minute to read the solution.",
            csOn.GetProperty("result").GetProperty("message").GetString());

        // Unsupported language returns bad_args.
        await Send(socket, new { t = "call", id = 3, feature = "sourceIntelligence", method = "setLanguageServerEnabled", args = new { language = "cobol", enabled = false } });
        var bad = await Read(socket);
        Assert.Equal("error", bad.GetProperty("t").GetString());
        Assert.Equal("bad_args", bad.GetProperty("code").GetString());

        // Reopen on same DB -> persisted settings survive restart.
        var restarted = new SourceIntelligenceFeature(db);
        Assert.False(restarted.Snapshot.Enabled);
        Assert.False(restarted.Snapshot.Servers["rust"]);
        Assert.True(restarted.Snapshot.Servers["csharp"]);
        Assert.True(restarted.Snapshot.Servers["typescript"]);

        socket.Abort();
    }

    [Fact]
    public async Task Real_DesktopBackend_socket_round_trips_language_server_toggles()
    {
        var home = Directory.CreateTempSubdirectory("assembly-si-desktop-").FullName;
        try
        {
            await using var backend = await DesktopBackend.StartAsync(home, "si-desktop-token", 0, new FakeLauncher(), TextWriter.Null);
            using var socket = await Open(backend.Address, "si-desktop-token");

            await Send(socket, new { t = "call", id = 1, feature = "sourceIntelligence", method = "setLanguageServersEnabled", args = new { enabled = false } });
            var master = await Read(socket);
            Assert.Equal("result", master.GetProperty("t").GetString());
            Assert.False(master.GetProperty("result").GetProperty("enabled").GetBoolean());

            await Send(socket, new { t = "call", id = 2, feature = "sourceIntelligence", method = "setLanguageServerEnabled", args = new { language = "typescript", enabled = false } });
            var ts = await Read(socket);
            Assert.Equal("result", ts.GetProperty("t").GetString());
            Assert.Equal("typescript", ts.GetProperty("result").GetProperty("language").GetString());
            Assert.False(ts.GetProperty("result").GetProperty("enabled").GetBoolean());

            socket.Abort();
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    private static async Task<ClientWebSocket> Open(Uri address, string token)
    {
        var socket = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await socket.ConnectAsync(new Uri($"ws://{address.Authority}/socket"), timeout.Token);
        await Send(socket, new { t = "hello", protocol = 1, token });
        Assert.Equal("welcome", (await Read(socket)).GetProperty("t").GetString());
        return socket;
    }

    private static Task Send(ClientWebSocket socket, object value) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value)), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<JsonElement> Read(ClientWebSocket socket)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        WebSocketReceiveResult part;
        do
        {
            part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), stop.Token);
            output.Write(buffer, 0, part.Count);
        } while (!part.EndOfMessage);
        using var json = JsonDocument.Parse(output.ToArray());
        return json.RootElement.Clone();
    }

    private sealed class FakeRuntime : ILanguageServerRuntime
    {
        public int StopAllCalls { get; private set; }
        public List<string> StoppedLanguages { get; } = [];

        public Task<int> StopAllAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            StopAllCalls++;
            return Task.FromResult(2);
        }

        public Task<int> StopLanguageAsync(string canonicalLanguage, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            StoppedLanguages.Add(canonicalLanguage);
            return Task.FromResult(1);
        }
    }
}
