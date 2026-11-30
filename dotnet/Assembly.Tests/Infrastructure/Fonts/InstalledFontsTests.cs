using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Desktop.Serve;
using Assembly.Infrastructure.Fonts;
using Assembly.Tests.Features.Chat.Sessions;
using Microsoft.Extensions.Time.Testing;

namespace Assembly.Tests.Infrastructure.Fonts;

public sealed class InstalledFontsTests
{
    [Fact]
    public void ParseFcList_deduplicates_sorts_excludes_hidden_and_classifies_monospaced_subset()
    {
        const string sample = """
            .SF NS	
            Quicksand	
            DejaVu Sans,DejaVu Sans Light	
            dejavu sans	
            Liberation Mono	100
            Noto Color Emoji	100
            Noto Sans Mono	
            Unifont\-JP	90
            FreeMono	100
            """;

        var result = InstalledFonts.ParseFcList(sample);

        Assert.DoesNotContain(".SF NS", result.Families);
        Assert.Equal(
            ["DejaVu Sans", "FreeMono", "Liberation Mono", "Noto Color Emoji", "Noto Sans Mono", "Quicksand", "Unifont-JP"],
            result.Families);
        Assert.Equal(["FreeMono", "Liberation Mono", "Noto Sans Mono"], result.MonospacedFamilies);
        Assert.All(result.MonospacedFamilies, mono => Assert.Contains(mono, result.Families));
    }

    [Fact]
    public async Task Caches_enumeration_within_ttl_refuses_non_owner_and_propagates_cancellation()
    {
        var time = new FakeTimeProvider();
        var calls = 0;
        using var feature = new InstalledFontsFeature(time, ct =>
        {
            ct.ThrowIfCancellationRequested();
            calls++;
            return Task.FromResult(new InstalledFontsResult(["Inter", "Menlo"], ["Menlo"]));
        }, cacheDuration: TimeSpan.FromMinutes(5));

        var forbidden = await Assert.ThrowsAsync<CallFailed>(() =>
            feature.ListAsync(new(), new(default, "t", Peer: new PhonePeer("p1"))));
        Assert.Equal("forbidden", forbidden.Reason);
        Assert.Equal(0, calls);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            feature.ListAsync(new(), new(cancelled.Token, "t", Peer: new OwnerPeer())));

        var first = await feature.ListAsync(new(), new(default, "t", Peer: new OwnerPeer()));
        var second = await feature.ListAsync(new(), new(default, "t", Peer: new OwnerPeer()));
        Assert.Equal(1, calls);
        Assert.Equal(first.Families, second.Families);

        time.Advance(TimeSpan.FromMinutes(6));
        var refreshed = await feature.ListAsync(new(), new(default, "t", Peer: new OwnerPeer()));
        Assert.Equal(first.Families, refreshed.Families);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Real_DesktopBackend_socket_returns_installed_font_families()
    {
        var home = Directory.CreateTempSubdirectory("assembly-fonts-socket-").FullName;
        try
        {
            await using var backend = await DesktopBackend.StartAsync(home, "fonts-token", 0, new FakeLauncher(), TextWriter.Null);
            using var socket = new ClientWebSocket();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await socket.ConnectAsync(new Uri($"ws://{backend.Address.Authority}/socket"), timeout.Token);
            await Send(socket, new { t = "hello", protocol = 1, token = "fonts-token" });
            Assert.Equal("welcome", (await Read(socket)).GetProperty("t").GetString());

            await Send(socket, new { t = "call", id = 1, feature = "fonts", method = "listInstalledFamilies", args = new { } });
            var frame = await Read(socket);
            Assert.Equal("result", frame.GetProperty("t").GetString());
            var result = frame.GetProperty("result");
            Assert.Equal(JsonValueKind.Array, result.GetProperty("families").ValueKind);
            Assert.Equal(JsonValueKind.Array, result.GetProperty("monospacedFamilies").ValueKind);
            socket.Abort();
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    private static Task Send(ClientWebSocket socket, object value) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value)), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<JsonElement> Read(ClientWebSocket socket)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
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
}
