using System.Text.Json;

namespace Assembly.Infrastructure.SourceIntelligence;

/// <summary>Stdio transport loops, request cancellation, server notifications, and diagnostics waiting for <see cref="LspConnection"/>.</summary>
internal sealed partial class LspConnection
{
    private IReadOnlyList<SourceDiagnosticDto> PublishedDiagnosticsForUri(string uri)
    {
        lock (_stateGate)
            return _diagnosticsByUri.TryGetValue(uri, out var items) ? items : [];
    }

    private async Task<IReadOnlyList<SourceDiagnosticDto>?> WaitForFreshDiagnosticsAsync(
        string uri, long beforeCount, CancellationToken ct, TimeSpan? waitTimeout = null)
    {
        TaskCompletionSource<bool> waiter;
        lock (_stateGate)
        {
            if (_publishCountByUri.GetValueOrDefault(uri) > beforeCount)
                return _diagnosticsByUri.TryGetValue(uri, out var ready) ? ready : [];
            waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_diagnosticWaiters.TryGetValue(uri, out var list))
                _diagnosticWaiters[uri] = list = [];
            list.Add(waiter);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        linked.CancelAfter(waitTimeout ?? DiagnosticsWaitTimeout);
        using var reg = linked.Token.Register(() => waiter.TrySetResult(false));
        var arrived = await waiter.Task;
        ct.ThrowIfCancellationRequested();
        lock (_stateGate)
        {
            if (_diagnosticWaiters.TryGetValue(uri, out var list))
            {
                list.Remove(waiter);
                if (list.Count == 0) _diagnosticWaiters.Remove(uri);
            }
            return arrived && _diagnosticsByUri.TryGetValue(uri, out var items) ? items : null;
        }
    }

    private async Task<JsonElement> SendRawRequestAsync(long id, byte[] frame, TimeSpan timeout, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        linked.CancelAfter(timeout);

        using var cancelReg = linked.Token.Register(() =>
        {
            if (_pending.TryRemove(id, out var removed))
            {
                // Always send $/cancelRequest so the server stops computing superseded work.
                _writeQueue.Writer.TryWrite(BuildCancelRequest(id));
                if (ct.IsCancellationRequested)
                    removed.TrySetCanceled(ct);
                else if (_stop.IsCancellationRequested)
                    removed.TrySetException(new OperationCanceledException("Language server stopped."));
                else
                    removed.TrySetException(new TimeoutException("Language server request timed out."));
            }
        });

        if (!_writeQueue.Writer.TryWrite(frame))
        {
            _pending.TryRemove(id, out _);
            throw new InvalidOperationException("Language server input closed.");
        }

        return await tcs.Task;
    }

    private static byte[] BuildCancelRequest(long id) => LspProtocol.BuildJsonFrame(w =>
    {
        w.WriteStartObject();
        w.WriteString("jsonrpc", "2.0");
        w.WriteString("method", "$/cancelRequest");
        w.WritePropertyName("params");
        w.WriteStartObject();
        w.WriteNumber("id", id);
        w.WriteEndObject();
        w.WriteEndObject();
    });

    private async Task WriteLoopAsync(CancellationToken ct)
    {
        try
        {
            var stdin = _process.StandardInput.BaseStream;
            await foreach (var frame in _writeQueue.Reader.ReadAllAsync(ct))
            {
                await stdin.WriteAsync(frame, ct);
                await stdin.FlushAsync(ct);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private async Task ReadStdoutLoopAsync(CancellationToken ct)
    {
        try
        {
            var stdout = _process.StandardOutput.BaseStream;
            while (!ct.IsCancellationRequested)
            {
                using var doc = await LspProtocol.ReadMessageAsync(stdout, ct);
                if (doc is null) break;
                Deliver(doc.RootElement.Clone());
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException or InvalidDataException or JsonException or InvalidOperationException)
        {
        }
        finally
        {
            FailPending("Language server stopped.");
            Report("not-running", "The language server stopped running.");
        }
    }

    private async Task ReadStderrLoopAsync(CancellationToken ct)
    {
        try
        {
            var stderr = _process.StandardError;
            while (!ct.IsCancellationRequested)
            {
                var line = await stderr.ReadLineAsync(ct);
                if (line is null) break;
                lock (_stateGate)
                {
                    if (_stderrLog.Count >= MaxLogLines) _stderrLog.Dequeue();
                    _stderrLog.Enqueue(line);
                }
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private void Deliver(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object) return;
        var hasMethod = message.TryGetProperty("method", out var methodEl) && methodEl.ValueKind == JsonValueKind.String;
        var hasId = message.TryGetProperty("id", out var idEl);

        if (!hasMethod)
        {
            if (hasId && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt64(out var id) &&
                _pending.TryRemove(id, out var waiter))
                waiter.TrySetResult(message);
            return;
        }

        var method = methodEl.GetString()!;
        if (hasId)
        {
            AnswerServerRequest(idEl, method, message.TryGetProperty("params", out var p) ? p : null);
            return;
        }

        if (method == "textDocument/publishDiagnostics")
            RecordDiagnostics(message);
        else if (method == "$/progress")
            RecordProgress(message);
        else if (method == "workspace/projectInitializationComplete")
            Report("ready", $"{_server.Spec.ServerName} has loaded the project and is answering questions.");
    }

    private void AnswerServerRequest(JsonElement id, string method, JsonElement? paramsEl)
    {
        if (method == "client/registerCapability" && paramsEl is { ValueKind: JsonValueKind.Object } regParams)
            RecordCapabilityRegistrations(regParams);

        var reply = method == "workspace/configuration"
            ? LspProtocol.BuildJsonFrame(w => LspProtocol.WriteWorkspaceConfigurationReply(w, id, paramsEl))
            : LspProtocol.BuildJsonFrame(w =>
            {
                w.WriteStartObject();
                w.WriteString("jsonrpc", "2.0");
                w.WritePropertyName("id");
                id.WriteTo(w);
                w.WriteNull("result");
                w.WriteEndObject();
            });
        _writeQueue.Writer.TryWrite(reply);
    }

    private void RecordCapabilityRegistrations(JsonElement regParams)
    {
        if (!regParams.TryGetProperty("registrations", out var regs) || regs.ValueKind != JsonValueKind.Array)
            return;

        lock (_stateGate)
        {
            foreach (var reg in regs.EnumerateArray())
            {
                if (reg.ValueKind != JsonValueKind.Object) continue;
                if (!reg.TryGetProperty("method", out var mEl) || mEl.GetString() != "textDocument/diagnostic") continue;
                if (!reg.TryGetProperty("registerOptions", out var opts) || opts.ValueKind != JsonValueKind.Object) continue;
                if (!opts.TryGetProperty("identifier", out var idEl) || idEl.ValueKind != JsonValueKind.String) continue;
                var ident = idEl.GetString()!;
                if (string.IsNullOrWhiteSpace(ident) ||
                    ident is "enc" or "HotReloadDiagnostics" or "XamlDiagnostics")
                    continue;
                if (opts.TryGetProperty("documentSelector", out var sel) && sel.ValueKind == JsonValueKind.Array &&
                    sel.GetArrayLength() > 0 && IsRazorOnlySelector(sel))
                    continue;
                if (!_dynamicDiagnosticIdentifiers.Contains(ident, StringComparer.Ordinal))
                    _dynamicDiagnosticIdentifiers.Add(ident);
            }
        }
    }

    private static bool IsRazorOnlySelector(JsonElement selector)
    {
        foreach (var item in selector.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) return false;
            var lang = item.TryGetProperty("language", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : "";
            if (!string.Equals(lang, "aspnetcorerazor", StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private void RecordDiagnostics(JsonElement message)
    {
        if (!message.TryGetProperty("params", out var paramsEl) || paramsEl.ValueKind != JsonValueKind.Object ||
            !paramsEl.TryGetProperty("uri", out var uriEl) || uriEl.ValueKind != JsonValueKind.String ||
            !paramsEl.TryGetProperty("diagnostics", out var diagsEl))
            return;

        var uri = uriEl.GetString()!;
        var items = LspResponseParsers.ParseDiagnosticsArray(diagsEl, uri);
        List<TaskCompletionSource<bool>>? waitersToWake = null;
        lock (_stateGate)
        {
            _hasReceivedPushDiagnostics = true;
            _diagnosticsByUri[uri] = items;
            _publishCountByUri[uri] = _publishCountByUri.GetValueOrDefault(uri) + 1;
            if (_diagnosticWaiters.TryGetValue(uri, out var waiters))
                waitersToWake = [.. waiters];
        }
        if (waitersToWake is not null)
            foreach (var waiter in waitersToWake) waiter.TrySetResult(true);
        _onDiagnosticsChanged(_root);
    }

    private void RecordProgress(JsonElement message)
    {
        if (!message.TryGetProperty("params", out var paramsEl) || paramsEl.ValueKind != JsonValueKind.Object ||
            !paramsEl.TryGetProperty("token", out var tokEl) ||
            !paramsEl.TryGetProperty("value", out var valEl) || valEl.ValueKind != JsonValueKind.Object ||
            !valEl.TryGetProperty("kind", out var kindEl) || kindEl.ValueKind != JsonValueKind.String)
            return;

        var token = tokEl.ValueKind == JsonValueKind.String ? tokEl.GetString()! : tokEl.GetRawText();
        var kind = kindEl.GetString()!;
        string? runningDetail;
        lock (_stateGate)
        {
            if (kind is "begin" or "report")
            {
                var title = valEl.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : null;
                var msg = valEl.TryGetProperty("message", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() : null;
                int? pct = valEl.TryGetProperty("percentage", out var pEl) && pEl.TryGetInt32(out var pv) ? pv : null;
                var existing = _jobs.Find(j => j.Token == token);
                if (existing is not null)
                {
                    if (!string.IsNullOrWhiteSpace(title)) existing.Title = title;
                    if (msg is not null) existing.Message = msg;
                    if (pct is not null) existing.Percentage = pct;
                }
                else
                {
                    _jobs.Add(new ProgressJob(token, title ?? "", msg, pct));
                }
            }
            else if (kind == "end")
            {
                _jobs.RemoveAll(j => j.Token == token);
            }
            else
            {
                return;
            }
            runningDetail = _jobs.Count > 0 ? _jobs[0].Describe() : null;
        }

        if (runningDetail is not null)
            Report("indexing", runningDetail);
        else
            Report("ready", null);
    }

    private void Report(string state, string? detail)
    {
        if (Volatile.Read(ref _reporting) == 0) return;
        _onStatus(_root, _server.Spec.LanguageId, state, detail);
    }

    private void FailPending(string reason)
    {
        foreach (var (id, waiter) in _pending)
            if (_pending.TryRemove(id, out _))
                waiter.TrySetException(new InvalidOperationException(reason));
        lock (_stateGate)
        {
            foreach (var list in _diagnosticWaiters.Values)
                foreach (var waiter in list)
                    waiter.TrySetResult(false);
            _diagnosticWaiters.Clear();
        }
    }
}
