using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Assembly.Application.Common.Acp.JsonRpc;
using Assembly.Application.Common.Acp.Messages;
using Assembly.Application.Common.Acp.V1;
using Assembly.Application.Common.Acp.V2;

namespace Assembly.Application.Common.Acp;

/// <summary>
/// A version 1 connection in the version 2 shape. Version 1 has no message id, no insertion and no end-of-turn
/// update: the reply to <c>session/prompt</c> ends the turn. So the client makes up the id, counts the prompt as taken
/// at the agent's first sign of life (<see cref="SignOfLife"/>), normalizes all V1 requests, responses, updates,
/// sub-agents, terminals, and modes into canonical V2, and ends the turn from the reply.
/// </summary>
public sealed partial class AcpClient
{
    /// <summary>Made-up message ids start with this, so they never match an agent's own id.</summary>
    public const string Version1MessageIdPrefix = "v1:";

    private int _version = AcpProtocol.Version;
    private V1Capabilities _v1Caps = V1Capabilities.Empty;
    private sealed record UntakenPrompt(Foreground Foreground, Foreground.Pending Pending, string MessageId);
    // Sent but not yet taken, by session. A version 1 agent runs one prompt per session at a time.
    private readonly ConcurrentDictionary<string, UntakenPrompt> _untaken = new();
    private readonly OpenTools _openTools = new();
    private readonly SessionNormalizer _sessionsV1 = new();
    private readonly SubagentNormalizer _subagentsV1 = new();
    private readonly TerminalNormalizer _terminalsV1 = new();
    private readonly UpdateNormalizer _updatesV1;
    private bool _logoutV1;

    /// <summary>The ACP protocol version detected from the agent's <c>initialize</c> response (1 or 2).</summary>
    public int DetectedProtocolVersion => _version;

    /// <summary>Version 1 has no sign-out method of its own: <c>logout</c> is sent only when the agent advertised it.</summary>
    private async Task LogoutV1Async(CancellationToken ct)
    {
        if (!_logoutV1) return;
        await RequestAsync(AcpMethods.Logout, new AuthLogoutRequest(), AcpJsonContext.Default.AuthLogoutRequest, AcpJsonContext.Default.AuthResponse, ct);
    }

    private async Task<NewSessionResponse> NewSessionV1Async(NewSessionRequest request, CancellationToken cancellationToken)
    {
        var parameters = _quirk.NormalizeNewSessionRequest(SessionNormalizer.NormalizeNewSessionRequest(request));
        var result = await _rpc.RequestAsync(AcpMethods.SessionNew, parameters, cancellationToken);
        var normalized = _sessionsV1.NormalizeNewSessionResponse(result);
        return normalized.Deserialize(AcpJsonContext.Default.NewSessionResponse)
            ?? throw new JsonRpcException(JsonRpcException.InternalError, $"{AcpMethods.SessionNew} returned no result.");
    }

    private async Task<ResumeSessionResponse> ResumeSessionV1Async(ResumeSessionRequest request, CancellationToken cancellationToken)
    {
        var priorChildren = ForgetV1Children(request.SessionId);
        if (_resuming.TryGetValue(request.SessionId, out var resuming) && !resuming.Replaying)
            foreach (var childId in priorChildren)
                resuming.SuppressedChildren.TryAdd(childId, 0);
        var wantReplay = request.ReplayFrom is not null;
        var parameters = _quirk.NormalizeResumeSessionRequest(SessionNormalizer.NormalizeResumeSessionRequest(request));
        var useLoadFirst = (wantReplay && _v1Caps.CanLoad) || (!_v1Caps.CanResume && _v1Caps.CanLoad);
        var primaryMethod = useLoadFirst ? AcpMethods.SessionLoad : AcpMethods.SessionResume;

        JsonElement result;
        try
        {
            result = await _rpc.RequestAsync(primaryMethod, parameters, cancellationToken,
                _ => FinishResumeV1(request.SessionId, wantReplay));
        }
        catch (JsonRpcException error) when (!useLoadFirst && error.Code == JsonRpcException.MethodNotFound && _v1Caps.CanLoad)
        {
            result = await _rpc.RequestAsync(AcpMethods.SessionLoad, parameters, cancellationToken,
                _ => FinishResumeV1(request.SessionId, wantReplay));
        }

        var normalized = _sessionsV1.NormalizeResumeSessionResponse(request.SessionId, result);
        return normalized.Deserialize(AcpJsonContext.Default.ResumeSessionResponse)
            ?? throw new JsonRpcException(JsonRpcException.InternalError, $"{primaryMethod} returned no result.");
    }

    private void FinishResumeV1(string sessionId, bool replaying)
    {
        if (replaying)
            PublishAccepted(new SessionNotification(sessionId, UpdateNormalizer.Element(
                new JsonObject { ["sessionUpdate"] = "replay_complete" })));
        _resuming.TryRemove(sessionId, out _);
        SessionResumed?.Invoke(sessionId);
    }

    private async Task<SetConfigOptionResponse> SetConfigOptionV1Async(string sessionId, string configId, string value,
        CancellationToken cancellationToken)
    {
        var (method, parameters, usesLegacySetMode) = _sessionsV1.NormalizeSetConfigOptionRequest(sessionId, configId, value);
        if (usesLegacySetMode)
        {
            await _rpc.RequestAsync(method, parameters, cancellationToken);
            return _sessionsV1.ApplyLegacySetModeResult(sessionId, value);
        }

        try
        {
            var result = await _rpc.RequestAsync(method, parameters, cancellationToken);
            var normalized = _sessionsV1.NormalizeSetConfigOptionResponse(sessionId, result);
            return normalized.Deserialize(AcpJsonContext.Default.SetConfigOptionResponse)
                ?? throw new JsonRpcException(JsonRpcException.InternalError, $"{method} returned no result.");
        }
        catch (JsonRpcException error) when (configId == "mode"
            && error.Code is JsonRpcException.MethodNotFound or JsonRpcException.InvalidParams)
        {
            await _rpc.RequestAsync(AcpMethods.SessionSetMode,
                SessionNormalizer.BuildSetModeRequest(sessionId, value), cancellationToken);
            return _sessionsV1.ApplyLegacySetModeResult(sessionId, value);
        }
    }

    private PromptRun PromptV1(string sessionId, IReadOnlyList<ContentBlock> prompt, CancellationToken cancellationToken)
    {
        var foreground = For(sessionId);
        var pending = foreground.Begin();
        var messageId = Version1MessageIdPrefix + Guid.NewGuid().ToString("N");
        var untaken = new UntakenPrompt(foreground, pending, messageId);
        _untaken[sessionId] = untaken;
        _updatesV1.BeginTurn(sessionId, messageId);
        _prompts.Start("ACP prompt " + sessionId, SendPromptAsync);
        return new PromptRun(pending.Inserted.Task, pending.Ended.Task);

        async Task SendPromptAsync(CancellationToken closing)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closing);
            try
            {
                // The reply hook runs in pipe order, after the turn's last update.
                await _rpc.RequestAsync(AcpMethods.SessionPrompt,
                    JsonSerializer.SerializeToElement(new PromptRequest(sessionId, prompt), AcpJsonContext.Default.PromptRequest),
                    lifetime.Token, result =>
                    {
                        Taken(sessionId);
                        var reply = result.Deserialize(AcpJsonContext.Default.PromptReply);
                        var stopReason = reply?.StopReason ?? "end_turn";
                        CloseOpenTools(foreground, sessionId, stopReason);
                        _updatesV1.EndTurn(sessionId);
                        _quirk.OnTurnEnded(sessionId);
                        PublishAccepted(IdleStateUpdate(sessionId, stopReason) with { EndsPrompt = true });
                        var usage = _quirk.NormalizeTurnUsage(Uncached(reply?.Usage));
                        foreground.EndFromReply(pending, new PromptResult(untaken.MessageId, stopReason, null, usage));
                    },
                    // Fenced against the reader like the reply; after a reply the tools are already closed.
                    onSettled: () =>
                    {
                        CloseOpenTools(foreground, sessionId, "error");
                        _updatesV1.EndTurn(sessionId);
                        _quirk.OnTurnEnded(sessionId);
                    });
            }
            catch (Exception error)
            {
                // Not taken before the error: the prompt stays "not inserted", so a sign-in can retry it.
                _untaken.TryRemove(new KeyValuePair<string, UntakenPrompt>(sessionId, untaken));
                foreground.Failed(pending, error);
            }
        }
    }

    private void CloseOpenTools(Foreground foreground, string sessionId, string stopReason)
    {
        foreach (var closing in _openTools.Close(sessionId, stopReason))
            foreground.Read(closing, () => PublishAccepted(closing));
    }

    /// <summary>Version 1 counts cached reads and writes inside its input; version 2's input is only the uncached part.</summary>
    private static UsageReport? Uncached(UsageReport? usage) => usage is { InputTokens: { } input }
        ? usage with { InputTokens = Math.Max(0, input - (usage.CachedReadTokens ?? 0) - (usage.CachedWriteTokens ?? 0)) }
        : usage;

    private void Taken(string sessionId)
    {
        if (_untaken.TryRemove(sessionId, out var untaken))
            untaken.Foreground.Inserted(untaken.Pending, untaken.MessageId);
    }

    private void OnUpdateV1(SessionNotification received)
    {
        if (ShouldSuppressDuringV1Resume(received)) return;
        if (_quirk.NormalizeUpdate(received) is not { } quirked) return;
        if (SignOfLife.Counts(received.Kind)) Taken(received.SessionId);

        foreach (var update in _updatesV1.Normalize(quirked))
        {
            if (update.Kind == "tool_call_update") _openTools.Observe(update);

            if (update.Kind == "state_update" && _subagentsV1.IsChild(update.SessionId))
            {
                var childForeground = For(update.SessionId);
                childForeground.Read(update, () => PublishAccepted(update));
                if (update.Update.TryGetProperty("state", out var stateVal) && stateVal.ValueKind == JsonValueKind.String
                    && stateVal.GetString() == "idle")
                    childForeground.CompleteCancels();
            }
            else if (_foreground.TryGetValue(update.SessionId, out var foreground))
            {
                foreground.Read(update, () => PublishAccepted(update));
            }
            else
            {
                PublishAccepted(update);
            }
        }
    }

    private bool ShouldSuppressDuringV1Resume(SessionNotification received)
    {
        if (_resuming.TryGetValue(received.SessionId, out var own))
        {
            if (!own.Replaying)
            {
                if (SubagentNormalizer.AnnouncedChildId(received) is { } childId)
                    own.SuppressedChildren.TryAdd(childId, 0);
                return true;
            }
            return false;
        }
        if (_subagentsV1.ParentOf(received.SessionId) is { } parent && _resuming.TryGetValue(parent, out var parentResume))
            return !parentResume.Replaying;
        foreach (var state in _resuming.Values)
            if (!state.Replaying && state.SuppressedChildren.ContainsKey(received.SessionId))
                return true;
        // Outside an explicit replay request, drop replay-flagged V1 notifications.
        return IsReplayTagged(received.Update);
    }

    private static bool IsReplayTagged(JsonElement update) =>
        update.ValueKind == JsonValueKind.Object
        && update.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object
        && meta.TryGetProperty("replay", out var replay) && replay.ValueKind == JsonValueKind.True;

    /// <summary>
    /// Cancels a V1 session (or V1 child session) and any active V1 children. The reply to the cancelled prompt ends
    /// the parent wait; a cancel when nothing is running returns at once.
    /// </summary>
    private async Task CancelV1Async(string sessionId, CancellationToken cancellationToken)
    {
        if (_subagentsV1.ParentOf(sessionId) is { } parentId)
        {
            var childForeground = For(sessionId);
            if (childForeground.TryCancelling() is not { } childWaiting) return;
            try
            {
                if (_sessionPolicies.TryGetValue(parentId, out var parentPolicy))
                    parentPolicy.Cancelling(sessionId);
                _quirk.OnCancel(sessionId);
                await _rpc.NotifyAsync(AcpMethods.SessionCancel,
                    JsonSerializer.SerializeToElement(new CancelNotification(sessionId), AcpJsonContext.Default.CancelNotification),
                    cancellationToken);
                await childWaiting.Task.WaitAsync(cancellationToken);
            }
            finally { childForeground.RemoveCancel(childWaiting); }
            return;
        }

        var foreground = For(sessionId);
        var parentWaiting = foreground.TryCancelling();
        var activeChildren = _subagentsV1.ActiveChildrenOf(sessionId);
        List<(Foreground Foreground, TaskCompletionSource Waiting, string ChildId)> childWaits = [];

        foreach (var child in activeChildren)
        {
            if (!child.CanCancel) continue;
            var childFg = For(child.ChildId);
            if (childFg.TryCancelling() is { } wait)
                childWaits.Add((childFg, wait, child.ChildId));
        }

        if (parentWaiting is null && childWaits.Count == 0) return;

        try
        {
            if (_sessionPolicies.TryGetValue(sessionId, out var policy))
                foreach (var child in childWaits)
                    policy.Cancelling(child.ChildId);
            if (parentWaiting is not null)
            {
                _quirk.OnCancel(sessionId);
                await _rpc.NotifyAsync(AcpMethods.SessionCancel,
                    JsonSerializer.SerializeToElement(new CancelNotification(sessionId), AcpJsonContext.Default.CancelNotification),
                    cancellationToken);
            }
            foreach (var child in childWaits)
            {
                _quirk.OnCancel(child.ChildId);
                await _rpc.NotifyAsync(AcpMethods.SessionCancel,
                    JsonSerializer.SerializeToElement(new CancelNotification(child.ChildId), AcpJsonContext.Default.CancelNotification),
                    cancellationToken);
            }
            if (parentWaiting is not null)
                await parentWaiting.Task.WaitAsync(cancellationToken);
            foreach (var child in childWaits)
                await child.Waiting.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            if (parentWaiting is not null) foreground.RemoveCancel(parentWaiting);
            foreach (var child in childWaits) child.Foreground.RemoveCancel(child.Waiting);
        }
    }

    private void ClearSessionV1(string sessionId)
    {
        _openTools.Forget(sessionId);
        _updatesV1.Forget(sessionId);
        ForgetV1Children(sessionId);
    }

    private IReadOnlyList<string> ForgetV1Children(string parentSessionId)
    {
        var children = _subagentsV1.ForgetChildrenOf(parentSessionId);
        foreach (var childId in children)
        {
            _nativeParents.TryRemove(childId, out _);
            if (_foreground.TryRemove(childId, out var childFg)) childFg.Dispose();
        }
        return children;
    }

    private void ClearAllV1()
    {
        _openTools.Clear();
        _updatesV1.Clear();
    }

    private static SessionNotification IdleStateUpdate(string sessionId, string stopReason) =>
        new(sessionId, UpdateNormalizer.Element(new JsonObject
        {
            ["sessionUpdate"] = "state_update",
            ["state"] = "idle",
            ["stopReason"] = stopReason,
        }));
}
