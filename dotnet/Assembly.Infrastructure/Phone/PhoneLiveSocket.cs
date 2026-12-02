using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Engine.Contracts;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Http;
using Microsoft.AspNetCore.Http;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Infrastructure.Phone;

/// <summary>
/// <c>GET /phone/v1/live</c> WebSocket: subscribes to <see cref="LiveHub"/>, <see cref="TopicSet"/>,
/// <see cref="EngineRuntime.Publisher"/>, and <see cref="PhoneDevices.RevokedTopic"/>; switches watched session on
/// <c>{type:"watch", ownedId}</c>; closes immediately when the device is revoked or falls behind.
/// </summary>
internal sealed class PhoneLiveSocket(
    PhoneDevices devices,
    PhoneReadHandlers reads,
    LiveHub hub,
    TopicSet topics,
    EngineRuntime engine,
    PhoneSocketTracker sockets)
{
    private const int MaxClientFrameBytes = 64 * 1024;
    private const int MaxQueuedFrames = 256;

    public async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "Expected a WebSocket upgrade");
            return;
        }
        var device = PhonePairRoutes.DeviceOf(context)!;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, sockets.Stopping);
        // Subscribe to revocation before re-checking active status so a concurrent revoke is never missed.
        using var revoked = topics.Subscribe(PhoneDevices.RevokedTopic, device.Id, _ => { }, (_, _) => stop.Cancel());
        if (!devices.IsActive(device.Id))
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status401Unauthorized, PhonePairRoutes.RemovedError);
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var tracked = sockets.Track(socket, stop);
        var outgoing = Channel.CreateBounded<string>(new BoundedChannelOptions(MaxQueuedFrames)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        void Enqueue(string frame)
        {
            if (!outgoing.Writer.TryWrite(frame)) stop.Cancel();
        }

        var defaultOrchestrator = reads.FindOrchestrator(stop.Token)?.SessionId;
        var watchedLock = new Lock();
        string? watchedSession = defaultOrchestrator;

        void OnRowsCommitted(string sessionId, IReadOnlyList<StoredRow> committed)
        {
            string? watched;
            lock (watchedLock) watched = watchedSession;
            foreach (var row in committed)
            {
                foreach (var frame in PhoneChatProjection.LiveFrames(row, watched))
                    Enqueue(frame);
            }
        }

        void OnEngineEvent(EngineEvent ev)
        {
            switch (ev.EntityKind)
            {
                case "needs_me":
                    Enqueue("""{"type":"changed","entity":"inbox"}""");
                    break;
                case "run":
                    Enqueue("""{"type":"changed","entity":"runs"}""");
                    Enqueue(EncodeRunChanged(ev.EntityId));
                    break;
                case "step":
                    Enqueue("""{"type":"changed","entity":"runs"}""");
                    if (ev.Data.RunId is { Length: > 0 } runId) Enqueue(EncodeRunChanged(runId));
                    if (ev.Data.State is "waiting" or "failed")
                        Enqueue("""{"type":"changed","entity":"inbox"}""");
                    break;
            }
        }

        hub.Committed += OnRowsCommitted;
        using var engineSub = engine.Publisher.Register(OnEngineEvent, out _);
        using var sessionsSub = topics.Subscribe(SessionsFeature.Topic, null, _ => { },
            (_, _) => Enqueue("""{"type":"changed","entity":"sessions"}"""));
        using var recvStop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        try
        {
            Enqueue("""{"type":"open"}""");
            var sendLoop = PumpOutgoingAsync(socket, outgoing.Reader, stop.Token);
            var receiveLoop = PumpIncomingAsync(socket, ownedId =>
            {
                string? active;
                lock (watchedLock) active = watchedSession = ownedId ?? defaultOrchestrator;
                sockets.NotifyWatched(active);
            }, recvStop.Token);
            await Task.WhenAny(sendLoop, receiveLoop);
            await stop.CancelAsync();
            try { await sendLoop; }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException) { }
            // Send the WebSocket close frame before cancelling ReceiveAsync, otherwise Kestrel aborts with TCP RST.
            await PhoneSocketTracker.CloseQuietlyAsync(socket);
            await recvStop.CancelAsync();
            try { await receiveLoop; }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException) { }
        }
        catch (Exception error) when (error is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
        {
            await PhoneSocketTracker.CloseQuietlyAsync(socket);
            await recvStop.CancelAsync();
        }
        finally
        {
            hub.Committed -= OnRowsCommitted;
            outgoing.Writer.TryComplete();
        }
    }

    private static async Task PumpOutgoingAsync(WebSocket socket, ChannelReader<string> reader, CancellationToken ct)
    {
        await foreach (var frame in reader.ReadAllAsync(ct))
        {
            var bytes = Encoding.UTF8.GetBytes(frame);
            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, endOfMessage: true, ct);
        }
    }

    private static async Task PumpIncomingAsync(WebSocket socket, Action<string?> onWatch, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var message = new MemoryStream();
        while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            message.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) return;
                if (message.Length + result.Count > MaxClientFrameBytes) return;
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Text) continue;
            if (TryParseWatch(message.ToArray(), out var ownedId)) onWatch(ownedId);
        }
    }

    internal static bool TryParseWatch(byte[] bytes, out string? ownedId)
    {
        ownedId = null;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (JsonReply.String(doc.RootElement, "type") != "watch") return false;
            if (doc.RootElement.TryGetProperty("ownedId", out var prop))
            {
                if (prop.ValueKind == JsonValueKind.String) { ownedId = prop.GetString(); return true; }
                if (prop.ValueKind == JsonValueKind.Null) { ownedId = null; return true; }
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string EncodeRunChanged(string runId) => Encoding.UTF8.GetString(JsonReply.Encode(json =>
    {
        json.WriteStartObject();
        json.WriteString("type", "changed");
        json.WriteString("entity", "run");
        json.WriteString("id", runId);
        json.WriteEndObject();
    }).Span);
}
