using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Assembly.Application.Features.Terminal;
using Assembly.Infrastructure.Http;
using Microsoft.AspNetCore.Http;
using CallFailed = Assembly.Application.Common.Calls.CallFailed;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Infrastructure.Phone;

/// <summary>Phone terminal start, close, and WebSocket stream endpoints, rejecting <c>signin:</c>/program/foreign terminals.</summary>
internal sealed class PhoneTerminalHandlers(
    PhoneReadHandlers reads,
    PhoneDevices devices,
    ITerminals terminals,
    TopicSet topics,
    PhoneSocketTracker sockets)
{
    private const string NoTerminal = "No such terminal on this machine";
    private const int MaxReplayBytes = 1024 * 1024;
    private const int MaxClientFrameBytes = 64 * 1024;

    public async Task StartAsync(HttpContext context)
    {
        var sessionId = PhoneReadHandlers.RouteId(context, "id");
        if (reads.LocalSession(sessionId) is not { } session)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status404NotFound, PhoneReadHandlers.NoSession);
            return;
        }
        var (body, tooLarge) = await PhonePairRoutes.ReadBoundedJsonAsync(context, PhonePairRoutes.MaxBodyBytes);
        if (tooLarge) { await JsonReply.ErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "The request body is over 64 KiB"); return; }
        if (body is null || !TryReadSize(body.Value, out var cols, out var rows))
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "The request body is not valid");
            return;
        }
        var cwd = reads.ResolveRoot(session);
        if (cwd is null)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status409Conflict, "This session's folder is not ready");
            return;
        }
        try
        {
            var info = await terminals.StartAsync(
                new StartArgs(Cwd: cwd, Shell: null, Command: null, Cols: cols, Rows: rows, Owner: sessionId),
                context.RequestAborted);
            await JsonReply.WriteAsync(context, StatusCodes.Status200OK, json =>
            {
                json.WriteStartObject();
                json.WriteString("terminalId", info.Id);
                json.WriteEndObject();
            });
        }
        catch (CallFailed error)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status409Conflict, error.Message);
        }
    }

    public async Task CloseAsync(HttpContext context)
    {
        var terminalId = Uri.UnescapeDataString(PhoneReadHandlers.RouteId(context, "id"));
        if (!await IsAllowedSessionTerminalAsync(terminalId, context.RequestAborted))
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status404NotFound, NoTerminal);
            return;
        }
        await terminals.CloseAsync(terminalId, context.RequestAborted);
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    public async Task StreamAsync(HttpContext context)
    {
        var terminalId = Uri.UnescapeDataString(PhoneReadHandlers.RouteId(context, "id"));
        if (!await IsAllowedSessionTerminalAsync(terminalId, context.RequestAborted))
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status404NotFound, NoTerminal);
            return;
        }
        if (!context.WebSockets.IsWebSocketRequest)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "Expected a WebSocket upgrade");
            return;
        }
        var device = PhonePairRoutes.DeviceOf(context)!;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, sockets.Stopping);
        // Subscribed before re-checking active status so a concurrent revocation never slips past the upgrade.
        using var revoked = topics.Subscribe(PhoneDevices.RevokedTopic, device.Id, _ => { }, (_, _) => stop.Cancel());
        if (!devices.IsActive(device.Id))
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status401Unauthorized, PhonePairRoutes.RemovedError);
            return;
        }

        var outgoing = Channel.CreateBounded<string>(new BoundedChannelOptions(256) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        long replayEnd = 0;
        var replayed = false;
        var preReplay = new List<OutputRow>();
        var replayGate = new Lock();

        void EnqueueOutput(OutputRow row)
        {
            if (row.Seq is { } seq && seq <= replayEnd) return;
            var frame = EncodeOutputFrame(row);
            if (frame is not null && !outgoing.Writer.TryWrite(frame)) stop.Cancel();
        }

        // Subscribe before reading scrollback so no output falls between the replay and the live stream.
        using var outputSub = topics.Subscribe(TerminalFeature.OutputTopic, terminalId, _ => { }, (_, json) =>
        {
            var row = JsonSerializer.Deserialize(json, TerminalJson.Default.OutputRow);
            if (row is null) return;
            lock (replayGate)
            {
                if (!replayed) { preReplay.Add(row); return; }
            }
            EnqueueOutput(row);
        });

        OutputPiece piece;
        try { piece = await terminals.ReadAsync(terminalId, 0, stop.Token); }
        catch (CallFailed)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status404NotFound, NoTerminal);
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var tracked = sockets.Track(socket, stop);
        try
        {
            var replayText = DecodeScrollbackTail(piece.Data);
            var replayFrame = Encoding.UTF8.GetString(JsonReply.Encode(json =>
            {
                json.WriteStartObject();
                json.WriteString("type", "scrollback");
                json.WriteString("data", replayText);
                json.WriteEndObject();
            }).Span);
            await SendTextAsync(socket, replayFrame, stop.Token);

            List<OutputRow> buffered;
            lock (replayGate)
            {
                replayEnd = piece.End;
                replayed = true;
                buffered = preReplay;
            }
            foreach (var row in buffered) EnqueueOutput(row);

            using var recvStop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            var sendLoop = PumpOutgoingAsync(socket, outgoing.Reader, stop.Token);
            var receiveLoop = PumpIncomingAsync(socket, terminalId, recvStop.Token);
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
        }
        finally
        {
            outgoing.Writer.TryComplete();
        }
    }

    private async Task PumpOutgoingAsync(WebSocket socket, ChannelReader<string> reader, CancellationToken ct)
    {
        await foreach (var frame in reader.ReadAllAsync(ct))
            await SendTextAsync(socket, frame, ct);
    }

    private async Task PumpIncomingAsync(WebSocket socket, string terminalId, CancellationToken ct)
    {
        var buffer = new byte[8192];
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
            await HandleClientFrameAsync(terminalId, message.ToArray(), ct);
        }
    }

    private async Task HandleClientFrameAsync(string terminalId, byte[] bytes, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            if (doc.RootElement.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.String)
            {
                var data = Encoding.UTF8.GetBytes(input.GetString()!);
                await terminals.WriteAsync(terminalId, data, ct);
                return;
            }
            if (doc.RootElement.TryGetProperty("resize", out var resize) && resize.ValueKind == JsonValueKind.Object &&
                resize.TryGetProperty("cols", out var colsEl) && colsEl.TryGetInt32(out var cols) && cols is > 0 and <= 65535 &&
                resize.TryGetProperty("rows", out var rowsEl) && rowsEl.TryGetInt32(out var rows) && rows is > 0 and <= 65535)
            {
                await terminals.ResizeAsync(terminalId, cols, rows, ct);
            }
        }
        catch (Exception error) when (error is JsonException or CallFailed)
        {
            // Ignore malformed client frames or ended terminal writes cleanly.
        }
    }

    /// <summary>Only interactive shells belonging to a local session on this machine are exposed; never <c>signin:</c> or command terminals.</summary>
    internal async Task<bool> IsAllowedSessionTerminalAsync(string terminalId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(terminalId)) return false;
        var list = await terminals.ListAsync(null, ct);
        var info = list.FirstOrDefault(t => t.Id == terminalId);
        if (info is null || info.Command is not null || string.IsNullOrWhiteSpace(info.Owner)) return false;
        if (info.Owner.StartsWith("signin:", StringComparison.Ordinal)) return false;
        return reads.LocalSession(info.Owner) is not null;
    }

    private static bool TryReadSize(JsonElement body, out int cols, out int rows)
    {
        cols = 0;
        rows = 0;
        var hasCols = false;
        var hasRows = false;
        // Refuse any unknown field such as shell or command: the phone never chooses what runs.
        foreach (var prop in body.EnumerateObject())
        {
            if (prop.Name == "cols" && prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out var c) && c is > 0 and <= 65535)
            { cols = c; hasCols = true; }
            else if (prop.Name == "rows" && prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out var r) && r is > 0 and <= 65535)
            { rows = r; hasRows = true; }
            else return false;
        }
        return hasCols && hasRows;
    }

    private static string DecodeScrollbackTail(byte[] data)
    {
        if (data.Length == 0) return "";
        var start = data.Length > MaxReplayBytes ? data.Length - MaxReplayBytes : 0;
        while (start < data.Length && (data[start] & 0xC0) == 0x80) start++;
        return Encoding.UTF8.GetString(data, start, data.Length - start);
    }

    private static string? EncodeOutputFrame(OutputRow row)
    {
        if (row.Data is null && row.Exit is null) return null;
        var text = row.Data is { Length: > 0 } bytes ? Encoding.UTF8.GetString(bytes) : "";
        return Encoding.UTF8.GetString(JsonReply.Encode(json =>
        {
            json.WriteStartObject();
            json.WriteString("type", "output");
            json.WriteString("data", text);
            json.WriteBoolean("terminated", row.Exit is not null);
            if (row.Exit is { } exit) json.WriteNumber("exitCode", exit);
            else json.WriteNull("exitCode");
            json.WriteEndObject();
        }).Span);
    }

    private static ValueTask SendTextAsync(WebSocket socket, string text, CancellationToken ct) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text).AsMemory(), WebSocketMessageType.Text, endOfMessage: true, ct);
}
