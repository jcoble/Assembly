using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Acp;

namespace Assembly.Application.Common.Acp.JsonRpc;

/// <summary>
/// JSON-RPC 2.0 over newline-delimited JSON (one message per line), the transport ACP uses on stdio.
/// One read loop dispatches what arrives; writes are serialized so lines never interleave.
/// </summary>
public sealed class JsonRpcConnection : IAsyncDisposable
{
    private static readonly byte[] NewLine = "\n"u8.ToArray();

    private readonly Stream _input;
    private readonly Stream _output;
    private readonly IJsonRpcTarget _target;
    private readonly TranscriptLog _transcript;
    private readonly Func<JsonElement, JsonRpcException?>? _formatError;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    // Each request's reply, and what to run on the reader thread as a success reply arrives (see RequestAsync).
    private readonly record struct Pending(TaskCompletionSource<JsonElement> Reply, Action<JsonElement>? OnReply, Action? OnSettled);
    private readonly ConcurrentDictionary<long, Pending> _pending = new();
    // Taken to remove a pending request, so a caller that gave up never sees its OnReply run after it returns.
    private readonly Lock _removing = new();
    private readonly CancellationTokenSource _stopping = new();
    // The answers to the agent's requests still running, waited for as it's disposed.
    private readonly BackgroundWork _answers = new(TimeProvider.System, Console.Error);
    private volatile Exception? _closedReason;
    private long _lastId;
    private readonly string _connectionId = Guid.NewGuid().ToString("N");

    public JsonRpcConnection(Stream input, Stream output, IJsonRpcTarget target, TranscriptLog transcript,
        Func<JsonElement, JsonRpcException?>? formatError = null)
    {
        _input = input;
        _output = output;
        _target = target;
        _transcript = transcript;
        _formatError = formatError;
        Completion = Task.Run(ReadLoopAsync);
    }

    /// <summary>Completes when the read loop has ended and every pending request has failed.</summary>
    public Task Completion { get; }

    /// <summary>
    /// Sends a request and waits for its reply. <paramref name="onReply"/>, if given, runs on the reader thread as a
    /// success reply arrives, with the reply's result, before any later line is read, so it falls in pipe order with
    /// the notifications around it. The request hook registers the numeric ID before any write; the settled hook
    /// fences it exactly once, including errors and local removal, before a later line can be dispatched. Hooks must
    /// not block; a reply hook that throws faults only its own request. A reply that comes after the caller gave up
    /// runs nothing.
    /// </summary>
    public async Task<JsonElement> RequestAsync(string method, JsonElement parameters, CancellationToken cancellationToken, Action<JsonElement>? onReply = null,
        Action<long>? onRequest = null, Action? onSettled = null)
    {
        var id = Interlocked.Increment(ref _lastId);
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            lock (_removing)
            {
                if (_closedReason is { } closed) throw new IOException("The connection is closed.", closed);
                _pending[id] = new(reply, onReply, onSettled);
                onRequest?.Invoke(id);
            }

            await WriteAsync(json =>
            {
                json.WriteNumber("id", id);
                json.WriteString("method", method);
                json.WritePropertyName("params");
                parameters.WriteTo(json);
            }, cancellationToken);

            return await reply.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            lock (_removing)
                if (_pending.TryRemove(id, out var pending)) pending.OnSettled?.Invoke();
        }
    }

    public Task NotifyAsync(string method, JsonElement parameters, CancellationToken cancellationToken) =>
        WriteAsync(json =>
        {
            json.WriteString("method", method);
            json.WritePropertyName("params");
            parameters.WriteTo(json);
        }, cancellationToken);

    private async Task ReadLoopAsync()
    {
        Exception reason = new IOException("The agent closed its output.");
        try
        {
            using var reader = new StreamReader(_input, new UTF8Encoding(false));
            while (await reader.ReadLineAsync(_stopping.Token) is { } line)
            {
                if (line.Length == 0)
                    continue;
                _transcript.Received(line);
                Dispatch(line);
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            reason = new ObjectDisposedException(nameof(JsonRpcConnection));
        }
        catch (Exception ex)
        {
            reason = ex;
        }

        Close(reason);
    }

    private void Close(Exception reason)
    {
        lock (_removing)
        {
            if (_closedReason is not null) return;
            _closedReason = reason;
            foreach (var id in _pending.Keys)
            {
                if (!_pending.TryRemove(id, out var pending)) continue;
                pending.OnSettled?.Invoke();
                pending.Reply.TrySetException(new IOException("The connection closed before the agent answered.", reason));
            }
        }
        _target.OnClosed(reason);
    }

    private void Dispatch(string line)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return; // Not JSON. It's already in the transcript, which is where we'd look.
        }

        using (document)
        {
            var root = document.RootElement;
            var hasMethod = root.TryGetProperty("method", out var method);
            var hasId = root.TryGetProperty("id", out var id);
            var parameters = root.TryGetProperty("params", out var p) ? p.Clone() : default;

            if (hasMethod && hasId)
            {
                var (request, name) = (id.Clone(), method.GetString() ?? "");
                _answers.Start("answer " + name, _ => AnswerAsync(request, name, parameters));
            }
            else if (hasMethod)
                _target.OnNotification(method.GetString() ?? "", parameters);
            else if (hasId && id.TryGetInt64(out var number))
            {
                Pending pending;
                Exception? hookFailed = null;
                lock (_removing)
                {
                    if (!_pending.TryRemove(number, out pending))
                        return;
                    if (!root.TryGetProperty("error", out _))
                        hookFailed = RunReplyHook(pending, root);
                    pending.OnSettled?.Invoke();
                }
                if (hookFailed is not null) pending.Reply.TrySetException(hookFailed);
                else Settle(pending.Reply, root);
            }
        }
    }

    private static Exception? RunReplyHook(Pending pending, JsonElement response)
    {
        try
        {
            pending.OnReply?.Invoke(response.TryGetProperty("result", out var result) ? result : default);
            return null;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"A JSON-RPC reply hook failed: {error}");
            return error;
        }
    }

    private void Settle(TaskCompletionSource<JsonElement> reply, JsonElement response)
    {
        if (response.TryGetProperty("error", out var error))
            reply.TrySetException(_formatError?.Invoke(error) ?? JsonRpcException.FromError(error));
        else
            reply.TrySetResult(response.TryGetProperty("result", out var result) ? result.Clone() : default);
    }

    // Runs off the read loop, so a request that waits (a permission prompt) doesn't stall the stream.
    private async Task AnswerAsync(JsonElement id, string method, JsonElement parameters)
    {
        try
        {
            var result = await _target.OnRequestAsync(method, parameters, new JsonRpcRequestContext(_connectionId, id, Guid.NewGuid()), _stopping.Token);
            await WriteAsync(json =>
            {
                json.WritePropertyName("id");
                id.WriteTo(json);
                json.WritePropertyName("result");
                result.WriteTo(json);
            }, CancellationToken.None);
        }
        catch (JsonRpcException ex)
        {
            await TryWriteErrorAsync(id, ex.Code, ex.Message);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await TryWriteErrorAsync(id, JsonRpcException.InternalError, ex.Message);
        }
    }

    private async Task TryWriteErrorAsync(JsonElement id, int code, string message)
    {
        try
        {
            await WriteAsync(json =>
            {
                json.WritePropertyName("id");
                id.WriteTo(json);
                json.WriteStartObject("error");
                json.WriteNumber("code", code);
                json.WriteString("message", message);
                json.WriteEndObject();
            }, CancellationToken.None);
        }
        catch (Exception)
        {
            // The pipe is gone; there's no one left to tell.
        }
    }

    private async Task WriteAsync(Action<Utf8JsonWriter> body, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("jsonrpc", "2.0");
            body(json);
            json.WriteEndObject();
        }

        var bytes = buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
        _transcript.Sent(Encoding.UTF8.GetString(bytes.Span));

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await _output.WriteAsync(bytes, cancellationToken);
            await _output.WriteAsync(NewLine, cancellationToken);
            await _output.FlushAsync(cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// Stops reading. A blocked pipe read may not notice cancellation, so the owner closes the
    /// agent process first; its exit ends the stream and lets the loop finish.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        _stopping.Cancel();
        Close(new ObjectDisposedException(nameof(JsonRpcConnection)));
        // The read loop ends first, so no answer starts after the answers' stop has looked; the answers end on
        // _stopping, which is disposed only after they have.
        try
        {
            await Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
        }
        await _answers.StopAsync(TimeSpan.FromSeconds(5));
        _stopping.Dispose();
    }
}
