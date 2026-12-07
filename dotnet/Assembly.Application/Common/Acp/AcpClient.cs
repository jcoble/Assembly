using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Assembly.Application.Common.Acp.JsonRpc;
using Assembly.Application.Common.Acp.Messages;
using Assembly.Application.Common.Acp.Quirks;
using Assembly.Application.Common.Acp.V1;
using Assembly.Application.Common.Acp.V2;

namespace Assembly.Application.Common.Acp;

/// <summary>
/// One ACP connection, read as version 2. A version 1 agent's traffic is turned into the version 2 shape here
/// (<c>AcpClient.V1.cs</c>), and per-provider adapter quirks are resolved at the boundary (<c>Common/Acp/Quirks/</c>),
/// so nothing above the client learns the protocol version or adapter quirks.
/// </summary>
public sealed partial class AcpClient : IJsonRpcTarget, IAsyncDisposable
{
    private readonly IPermissionPolicy _permissions;
    private readonly IAcpPolicyDirectory? _policyDirectory;
    private readonly ConcurrentDictionary<string, IPermissionPolicy> _sessionPolicies = new();
    private sealed record NativeParent(string Id, bool Conflicted = false);
    private readonly ConcurrentDictionary<string, NativeParent> _nativeParents = new();
    private readonly ConcurrentDictionary<string, Foreground> _foreground = new();
    private readonly Channel<SessionNotification> _updates =
        Channel.CreateUnbounded<SessionNotification>(new UnboundedChannelOptions { SingleWriter = true });
    private readonly JsonRpcConnection _rpc;
    private sealed class ResumeState(bool replaying)
    {
        public bool Replaying { get; } = replaying;
        public SessionNotification? Snapshot;
        public readonly ConcurrentDictionary<string, byte> SuppressedChildren = new(StringComparer.Ordinal);
    }
    private readonly ConcurrentDictionary<string, ResumeState> _resuming = new();
    public event Action<string>? SessionResumed;
    private readonly BackgroundWork _prompts = new(TimeProvider.System, Console.Error);
    private AcpQuirk _quirk = AcpQuirk.Default;
    private SteerRoute _steering;
    /// <summary>The update kind of a steer's insertion, written in pipe order where its reply sat; never on the wire.</summary>
    public const string SteerInsertedKind = "_assembly/steer_inserted";

    public AcpClient(Stream fromAgent, Stream toAgent, IPermissionPolicy permissions, TranscriptLog transcript,
        IAcpPolicyDirectory? policyDirectory = null)
    {
        _permissions = permissions;
        _policyDirectory = policyDirectory;
        _updatesV1 = new UpdateNormalizer(_sessionsV1, _subagentsV1, _terminalsV1);
        _rpc = new JsonRpcConnection(fromAgent, toAgent, this, transcript, error => _quirk.FormatError(error));
    }

    public ChannelReader<SessionNotification> Updates => _updates.Reader;

    public void SetSessionPolicy(string sessionId, IPermissionPolicy? policy)
    {
        if (policy is not null)
        {
            _nativeParents.TryRemove(sessionId, out _); // an independently installed root is never a child alias
            _sessionPolicies[sessionId] = policy;
        }
        else
        {
            _sessionPolicies.TryRemove(sessionId, out _);
            ForgetNativeChildren(sessionId);
        }
    }

    public Task<InitializeResponse> InitializeAsync(Implementation clientInfo, CancellationToken cancellationToken) =>
        InitializeAsync(clientInfo, false, null, cancellationToken);

    public Task<InitializeResponse> InitializeAsync(Implementation clientInfo, bool terminalAuthentication,
        CancellationToken cancellationToken) =>
        InitializeAsync(clientInfo, terminalAuthentication, null, cancellationToken);

    public Task<InitializeResponse> InitializeAsync(Implementation clientInfo, bool terminalAuthentication,
        string? vendorHint, CancellationToken cancellationToken) =>
        InitializeCoreAsync(
            JsonSerializer.SerializeToElement(
                new InitializeRequest(AcpProtocol.Version, clientInfo, ClientCapabilities.WithTerminalAuthentication(terminalAuthentication)),
                AcpJsonContext.Default.InitializeRequest),
            vendorHint, cancellationToken);

    /// <summary>Sends a canonical ACP v1 initialize request for opt-in V1 reconnect when V1 clientCapabilities are needed.</summary>
    public Task<InitializeResponse> InitializeV1Async(Implementation clientInfo, bool terminalAuthentication,
        string? vendorHint, CancellationToken cancellationToken) =>
        InitializeCoreAsync(
            InitializeNormalizer.BuildV1InitializeRequest(clientInfo, terminalAuthentication),
            vendorHint, cancellationToken);

    private async Task<InitializeResponse> InitializeCoreAsync(JsonElement requestParams, string? vendorHint,
        CancellationToken cancellationToken)
    {
        var reply = await _rpc.RequestAsync(AcpMethods.Initialize, requestParams, cancellationToken);
        _version = ProtocolShape.Of(reply);
        if (_version != ProtocolShape.Version1 && _version != AcpProtocol.Version)
            throw new JsonRpcException(-32022, $"ACP version {_version} is unsupported; Assembly accepts versions 1 and 2.");

        JsonElement normalized;
        if (_version == ProtocolShape.Version1)
            (normalized, _v1Caps) = InitializeNormalizer.NormalizeWithCapabilities(reply);
        else
        {
            normalized = reply;
            _v1Caps = V1Capabilities.Empty;
        }

        _quirk = AcpQuirksRegistry.For(normalized, vendorHint, _policyDirectory);
        normalized = _quirk.NormalizeInitialize(normalized, _version);

        var response = normalized.Deserialize(AcpJsonContext.Default.InitializeResponse)
            ?? throw new JsonRpcException(JsonRpcException.InternalError, $"{AcpMethods.Initialize} returned no result.");
        if (_version != ProtocolShape.Version1 && response.ProtocolVersion != AcpProtocol.Version)
            throw new JsonRpcException(-32022, $"ACP version {response.ProtocolVersion} is unsupported; Assembly accepts versions 1 and 2.");
        _authMethods = response.AuthMethods;
        _authCanLogout = response.CanLogout;
        _logoutV1 = _version == ProtocolShape.Version1 && (_v1Caps.CanLogout || response.CanLogout);
        _steering = response.Steering;
        return response;
    }

    public async Task<NewSessionResponse> NewSessionAsync(NewSessionRequest request, CancellationToken cancellationToken)
    {
        if (_version == ProtocolShape.Version1)
            return await NewSessionV1Async(request, cancellationToken);
        var parameters = _quirk.NormalizeNewSessionRequest(
            JsonSerializer.SerializeToElement(request, AcpJsonContext.Default.NewSessionRequest));
        var result = await _rpc.RequestAsync(AcpMethods.SessionNew, parameters, cancellationToken);
        return result.Deserialize(AcpJsonContext.Default.NewSessionResponse)
            ?? throw new JsonRpcException(JsonRpcException.InternalError, $"{AcpMethods.SessionNew} returned no result.");
    }

    public async Task<ResumeSessionResponse> ResumeSessionAsync(ResumeSessionRequest request, CancellationToken cancellationToken)
    {
        if (!_resuming.TryAdd(request.SessionId, new ResumeState(request.ReplayFrom is not null)))
            throw new InvalidOperationException("This session is already resuming.");
        try
        {
            if (_version == ProtocolShape.Version1)
                return await ResumeSessionV1Async(request, cancellationToken);
            var parameters = _quirk.NormalizeResumeSessionRequest(
                JsonSerializer.SerializeToElement(request, AcpJsonContext.Default.ResumeSessionRequest));
            var result = await _rpc.RequestAsync(AcpMethods.SessionResume, parameters, cancellationToken, _ =>
            {
                _resuming.TryRemove(request.SessionId, out var resumed);
                SessionResumed?.Invoke(request.SessionId);
                if (resumed?.Snapshot is { } snapshot)
                {
                    For(request.SessionId).Read(snapshot, () => _updates.Writer.TryWrite(snapshot));
                }
            });
            return result.Deserialize(AcpJsonContext.Default.ResumeSessionResponse)
                ?? throw new JsonRpcException(JsonRpcException.InternalError, $"{AcpMethods.SessionResume} returned no result.");
        }
        finally { _resuming.TryRemove(request.SessionId, out _); }
    }

    public async Task CloseSessionAsync(string sessionId, CancellationToken cancellationToken)
    {
        try
        {
            await RequestAsync(AcpMethods.SessionClose, new CloseSessionRequest(sessionId),
                AcpJsonContext.Default.CloseSessionRequest, AcpJsonContext.Default.CloseSessionResponse, cancellationToken);
        }
        catch (JsonRpcException error) when (_version == ProtocolShape.Version1 && error.Code == JsonRpcException.MethodNotFound)
        {
            // Some version 1 adapters do not implement session/close; the session is closed on our side all the same.
        }
        finally
        {
            if (_foreground.TryRemove(sessionId, out var foreground)) foreground.Dispose();
            SetSessionPolicy(sessionId, null);
            if (_version == ProtocolShape.Version1) ClearSessionV1(sessionId);
            _quirk.OnSessionClosed(sessionId);
        }
    }

    public Task<SetConfigOptionResponse> SetConfigOptionAsync(string sessionId, string configId, string value, CancellationToken cancellationToken) =>
        _version == ProtocolShape.Version1
            ? SetConfigOptionV1Async(sessionId, configId, value, cancellationToken)
            : RequestAsync(AcpMethods.SessionSetConfigOption, new SetConfigOptionRequest(sessionId, configId, value),
                AcpJsonContext.Default.SetConfigOptionRequest, AcpJsonContext.Default.SetConfigOptionResponse, cancellationToken);

    public PromptRun PromptAsync(string sessionId, IReadOnlyList<ContentBlock> prompt, CancellationToken cancellationToken)
    {
        if (_version == ProtocolShape.Version1) return PromptV1(sessionId, prompt, cancellationToken);
        var foreground = For(sessionId);
        var pending = foreground.Begin();
        _prompts.Start("ACP prompt " + sessionId, SendPromptAsync);
        return new PromptRun(pending.Inserted.Task, pending.Ended.Task);

        async Task SendPromptAsync(CancellationToken closing)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closing);
            try
            {
                var response = await RequestAsync(AcpMethods.SessionPrompt, new PromptRequest(sessionId, prompt),
                    AcpJsonContext.Default.PromptRequest, AcpJsonContext.Default.PromptResponse, lifetime.Token);
                if (string.IsNullOrEmpty(response.MessageId))
                    throw new JsonRpcException(JsonRpcException.InternalError, "session/prompt returned no messageId.");
                foreground.Inserted(pending, response.MessageId);
                await pending.Ended.Task.WaitAsync(lifetime.Token);
            }
            catch (Exception error)
            {
                foreground.Failed(pending, error);
            }
        }
    }

    /// <summary>
    /// Sends a message into the session's running turn by the route the agent advertised at initialize: the
    /// <c>_session/steering</c> call, or a <c>session/prompt</c> the agent queues into its turn. The request itself is
    /// never cancelled from here, so the agent's answer is always read; <paramref name="cancellationToken"/> ends only
    /// the caller's wait. Only the agent's refusal (<c>promptRequired</c>, or -32800 for a queued prompt) is
    /// <see cref="SteerOutcome.PromptRequired"/>; a cancelled wait is never a refusal.
    /// </summary>
    public SteerRun Steer(string sessionId, IReadOnlyList<ContentBlock> prompt, CancellationToken cancellationToken)
    {
        var delivered = new TaskCompletionSource<SteerOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = Guid.NewGuid().ToString("N");
        switch (_steering)
        {
            case SteerRoute.SteeringCall:
                _prompts.Start("ACP steer " + sessionId, closing => SteerCallAsync(sessionId, id, prompt, delivered, closing));
                break;
            case SteerRoute.PromptQueue:
                var foreground = For(sessionId);
                var pending = foreground.Begin();
                _prompts.Start("ACP queued prompt " + sessionId, closing => QueuePromptAsync(sessionId, id, prompt, foreground, pending, delivered, closing));
                break;
            default:
                throw new InvalidOperationException("This agent takes no message while a turn runs.");
        }
        return new SteerRun(id, delivered.Task.WaitAsync(cancellationToken));
    }

    private async Task SteerCallAsync(string sessionId, string steerId, IReadOnlyList<ContentBlock> prompt, TaskCompletionSource<SteerOutcome> delivered, CancellationToken closing)
    {
        try
        {
            var response = await RequestAsync(AcpMethods.SessionSteering,
                new SteerRequest(sessionId, prompt, new SteerMeta(new SteerOptions("promptRequired"))),
                AcpJsonContext.Default.SteerRequest, AcpJsonContext.Default.SteerResponse, closing, result =>
                {
                    if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("outcome", out var outcome) && outcome.ValueKind == JsonValueKind.String
                        && outcome.GetString() == "injected")
                        PublishInsertion(sessionId, steerId);
                });
            delivered.TrySetResult(response.Outcome switch
            {
                "injected" => SteerOutcome.Injected,
                "promptRequired" => SteerOutcome.PromptRequired,
                _ => throw new JsonRpcException(JsonRpcException.InternalError,
                    $"Unexpected steering outcome with idleBehavior promptRequired: {response.Outcome}.")
            });
        }
        catch (Exception error) { Fail(delivered, error); }
    }

    private async Task QueuePromptAsync(string sessionId, string steerId, IReadOnlyList<ContentBlock> prompt, Foreground foreground, Foreground.Pending pending,
        TaskCompletionSource<SteerOutcome> delivered, CancellationToken closing)
    {
        try
        {
            // The reply is the insertion: bind it and mark it where it sits in the pipe.
            var response = await RequestAsync(AcpMethods.SessionPrompt, new PromptRequest(sessionId, prompt),
                AcpJsonContext.Default.PromptRequest, AcpJsonContext.Default.PromptResponse, closing, result =>
                {
                    if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("messageId", out var bound)
                        || bound.ValueKind != JsonValueKind.String || bound.GetString() is not { Length: > 0 } messageId) return;
                    foreground.Inserted(pending, messageId);
                    PublishInsertion(sessionId, steerId);
                });
            if (string.IsNullOrEmpty(response.MessageId))
                throw new JsonRpcException(JsonRpcException.InternalError, "session/prompt returned no messageId.");
            delivered.TrySetResult(SteerOutcome.Injected);
            // Nothing decides a run from a queued prompt's end; it is awaited only so its fault is observed.
            try { await pending.Ended.Task.WaitAsync(closing); } catch { }
        }
        catch (JsonRpcException refused) when (refused.Code == JsonRpcException.RequestCancelled)
        {
            foreground.Failed(pending, refused);
            _ = pending.Ended.Task.Exception;
            delivered.TrySetResult(SteerOutcome.PromptRequired);
        }
        catch (Exception error)
        {
            foreground.Failed(pending, error);
            _ = pending.Ended.Task.Exception;
            Fail(delivered, error);
        }
    }

    private void PublishInsertion(string sessionId, string steerId)
    {
        using var update = JsonDocument.Parse($$"""{"sessionUpdate":"{{SteerInsertedKind}}","steerId":"{{steerId}}"}""");
        _updates.Writer.TryWrite(new SessionNotification(sessionId, update.RootElement.Clone()));
    }

    // The caller may have stopped waiting; the fault is still observed here.
    private static void Fail(TaskCompletionSource<SteerOutcome> delivered, Exception error)
    {
        delivered.TrySetException(error);
        _ = delivered.Task.Exception;
    }

    public async Task CancelAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (_version == ProtocolShape.Version1)
        {
            await CancelV1Async(sessionId, cancellationToken);
            return;
        }
        if (_nativeParents.TryGetValue(sessionId, out var parent) && !parent.Conflicted
            && _sessionPolicies.TryGetValue(parent.Id, out var policy))
            policy.Cancelling(sessionId);
        _quirk.OnCancel(sessionId);
        var foreground = For(sessionId);
        var waiting = foreground.Cancelling();
        try
        {
            await _rpc.NotifyAsync(AcpMethods.SessionCancel,
                JsonSerializer.SerializeToElement(new CancelNotification(sessionId), AcpJsonContext.Default.CancelNotification), cancellationToken);
            await waiting.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            foreground.RemoveCancel(waiting);
        }
    }

    Task<JsonElement> IJsonRpcTarget.OnRequestAsync(string method, JsonElement parameters, CancellationToken cancellationToken) =>
        OnRequestAsync(method, parameters, null, cancellationToken);

    Task<JsonElement> IJsonRpcTarget.OnRequestAsync(string method, JsonElement parameters, JsonRpcRequestContext request,
        CancellationToken cancellationToken) => OnRequestAsync(method, parameters, request, cancellationToken);

    private async Task<JsonElement> OnRequestAsync(string method, JsonElement parameters, JsonRpcRequestContext? context,
        CancellationToken cancellationToken)
    {
        switch (method)
        {
            case AcpMethods.SessionRequestPermission:
                var normalized = _version == ProtocolShape.Version1 ? PermissionNormalizer.Normalize(parameters) : parameters;
                normalized = _quirk.NormalizePermission(normalized);
                var request = normalized.Deserialize(AcpJsonContext.Default.RequestPermissionRequest)
                    ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "Missing permission request.");
                if (_version == ProtocolShape.Version1) Taken(request.SessionId);
                var outcome = await AskAsync(request.SessionId, PermissionOutcome.Cancelled,
                    (policy, token) => policy.AllowAutomaticBoardUpdates && request.ToolTitle == "mcp__assembly__board_update"
                        && request.Options.FirstOrDefault(option => option.Kind == "allow_once") is { } allow
                        ? Task.FromResult(PermissionOutcome.Selected(allow.OptionId))
                        : context is null ? policy.DecideAsync(request, token) : policy.DecideAsync(request, context, token),
                    cancellationToken, context, method, value => JsonSerializer.SerializeToElement(value, AcpJsonContext.Default.PermissionOutcome));
                // Noted before the answer goes out, so adapter quirks can correlate the call that runs next.
                _quirk.AfterPermissionAnswered(request.SessionId, parameters, outcome.Outcome == "selected"
                    && request.Options.Any(option => option.OptionId == outcome.OptionId && option.Kind is "allow_once" or "allow_always"));
                return JsonSerializer.SerializeToElement(new RequestPermissionResponse(outcome), AcpJsonContext.Default.RequestPermissionResponse);
            case AcpMethods.ElicitationCreate:
                var question = parameters.Deserialize(AcpJsonContext.Default.ElicitationRequest)
                    ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "Missing elicitation request.");
                var session = !string.IsNullOrEmpty(question.SessionId);
                var requestId = question.RequestId is { ValueKind: JsonValueKind.String or JsonValueKind.Number };
                if (session == requestId)
                    throw new JsonRpcException(JsonRpcException.InvalidParams, "Elicitation requires exactly one of sessionId or requestId.");
                if (question.Mode == "url")
                {
                    var response = await AnswerUrlAsync(question, context, cancellationToken);
                    return JsonSerializer.SerializeToElement(response, AcpJsonContext.Default.ElicitationResponse);
                }
                var answer = question.Mode != "form" || !session
                    ? ElicitationResponse.Cancel
                    : await AskAsync(question.SessionId!, ElicitationResponse.Cancel,
                        (policy, token) => context is null ? policy.ElicitAsync(question, token) : policy.ElicitAsync(question, context, token),
                        cancellationToken, context, method, value => JsonSerializer.SerializeToElement(value, AcpJsonContext.Default.ElicitationResponse));
                return JsonSerializer.SerializeToElement(answer, AcpJsonContext.Default.ElicitationResponse);
            default:
                throw new JsonRpcException(JsonRpcException.MethodNotFound, $"Method not found: {method}");
        }
    }

    private async Task<T> AskAsync<T>(string sessionId, T cancelled,
        Func<IPermissionPolicy, CancellationToken, Task<T>> ask, CancellationToken connectionClosing,
        JsonRpcRequestContext? context, string method, Func<T, JsonElement> serialize)
    {
        try
        {
            IPermissionPolicy policy;
            Foreground? foreground;
            if (_nativeParents.TryGetValue(sessionId, out var parent))
            {
                if (parent.Conflicted || !_sessionPolicies.TryGetValue(parent.Id, out var parentPolicy)) return cancelled;
                policy = parentPolicy;
                // Prefer the child's own foreground when active so child asks still work after parent prompt ends.
                if (!(_foreground.TryGetValue(sessionId, out foreground) && foreground.Running)
                    && !(_foreground.TryGetValue(parent.Id, out foreground) && foreground.Running))
                    return cancelled;
            }
            else
            {
                policy = _sessionPolicies.GetValueOrDefault(sessionId) ?? _permissions;
                if (!_foreground.TryGetValue(sessionId, out foreground) || !foreground.Running)
                    return cancelled;
            }
            // This selection runs inline in request arrival order. Retain both through the await.
            using var either = CancellationTokenSource.CreateLinkedTokenSource(connectionClosing, foreground.Work);
            var result = await ask(policy, either.Token);
            if (context is not null) policy.Decided(method, sessionId, context, serialize(result));
            return result;
        }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException)
        {
            return cancelled;
        }
    }

    void IJsonRpcTarget.OnNotification(string method, JsonElement parameters)
    {
        if (method == AcpMethods.ElicitationComplete) { CompleteElicitation(parameters); return; }
        if (method == AcpMethods.AuthStatusUpdate) { AuthStatusUpdated(parameters); return; }
        if (method != AcpMethods.SessionUpdate ||
            parameters.Deserialize(AcpJsonContext.Default.SessionNotification) is not { } update)
            return;
        if (_version == ProtocolShape.Version1)
        {
            OnUpdateV1(update);
            return;
        }
        if (_quirk.NormalizeUpdate(update) is not { } canonical)
            return;
        if (_resuming.TryGetValue(canonical.SessionId, out var resuming) && !resuming.Replaying)
        {
            // Replay text is not live traffic, but v2's required current-state snapshot remains authoritative.
            if (canonical.Kind == "state_update") resuming.Snapshot = canonical;
            return;
        }
        if (canonical.Kind == "state_update")
            For(canonical.SessionId).Read(canonical, () => PublishAccepted(canonical), () => PublishAccepted(canonical with { EndsPrompt = true }));
        else if (_foreground.TryGetValue(canonical.SessionId, out var foreground))
            foreground.Read(canonical, () => PublishAccepted(canonical));
        else PublishAccepted(canonical);
    }

    private void PublishAccepted(SessionNotification update)
    {
        if (update.Kind == "subagent_update" && _sessionPolicies.ContainsKey(update.SessionId)
            && update.Update.TryGetProperty("sessionId", out var child) && child.ValueKind == JsonValueKind.String
            && child.GetString() is { Length: > 0 } id && id != update.SessionId && !_sessionPolicies.ContainsKey(id))
            _nativeParents.AddOrUpdate(id, new NativeParent(update.SessionId), (_, known) =>
                known.Id == update.SessionId ? known : known with { Conflicted = true });
        _updates.Writer.TryWrite(update);
    }

    private void ForgetNativeChildren(string parent)
    {
        foreach (var entry in _nativeParents.Where(p => p.Value.Id == parent).ToArray())
            _nativeParents.TryRemove(entry);
    }

    void IJsonRpcTarget.OnClosed(Exception reason)
    {
        CloseAuthentication();
        _nativeParents.Clear();
        foreach (var foreground in _foreground.Values) foreground.Close(reason);
        _updates.Writer.TryComplete();
    }

    private Foreground For(string sessionId) => _foreground.GetOrAdd(sessionId, _ => new Foreground());

    private async Task<TResponse> RequestAsync<TRequest, TResponse>(string method, TRequest request,
        JsonTypeInfo<TRequest> requestType, JsonTypeInfo<TResponse> responseType, CancellationToken cancellationToken, Action<JsonElement>? onReply = null)
    {
        var result = await _rpc.RequestAsync(method, JsonSerializer.SerializeToElement(request, requestType), cancellationToken, onReply);
        return result.Deserialize(responseType)
            ?? throw new JsonRpcException(JsonRpcException.InternalError, $"{method} returned no result.");
    }

    public async ValueTask DisposeAsync()
    {
        await _rpc.DisposeAsync();
        await _prompts.DisposeAsync();
        await _authWork.DisposeAsync();
        _authClosing.Dispose();
        foreach (var foreground in _foreground.Values) foreground.Dispose();
        _foreground.Clear();
        _nativeParents.Clear();
        _sessionPolicies.Clear();
        ClearAllV1();
        _quirk.Clear();
    }
}
