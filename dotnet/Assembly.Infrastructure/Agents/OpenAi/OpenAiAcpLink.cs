using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Acp.JsonRpc;
using Assembly.Application.Common.Acp.Messages;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Security;
using Assembly.Infrastructure.Socket;

namespace Assembly.Infrastructure.Agents.OpenAi;

/// <summary>
/// In-process ACP V2 <see cref="IAgentLink"/> talking over paired <see cref="Pipe"/> streams directly to
/// <see cref="AcpClient"/> for any OpenAI-compatible HTTP endpoint. Reads API keys on demand from
/// <see cref="ISecretStore"/>, persists transcripts atomically in <see cref="OpenAiSessionStore"/>, bridges
/// HTTP MCP tools behind <c>session/request_permission</c>, and stays disposable with zero idle cost.
/// </summary>
internal sealed partial class OpenAiAcpLink : IAgentLink, IJsonRpcTarget
{
    public const string SecretService = "Assembly Providers";
    private const int MaxToolRounds = 25;

    private readonly AgentDescriptor _descriptor;
    private readonly OpenAiCompatibleConfig _api;
    private readonly ISecretStore _secrets;
    private readonly OpenAiEndpointClient _endpoint;
    private readonly OpenAiSessionStore _sessions;
    private readonly TimeProvider _time;
    private readonly Pipe _toAgent = new();
    private readonly Pipe _fromAgent = new();
    private readonly JsonRpcConnection _serverRpc;
    private readonly BackgroundWork _turns;
    private readonly ConcurrentDictionary<string, ActiveSession> _active = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    internal OpenAiAcpLink(
        AgentDescriptor descriptor,
        ISecretStore secrets,
        OpenAiSessionStore sessions,
        OpenAiEndpointClient endpoint,
        IPermissionPolicy permissions,
        TranscriptLog transcript,
        TimeProvider time)
    {
        _descriptor = descriptor;
        _api = descriptor.Api ?? throw new InvalidOperationException($"Provider '{descriptor.Id}' has no OpenAI API config.");
        _secrets = secrets;
        _sessions = sessions;
        _endpoint = endpoint;
        _time = time;
        _turns = new BackgroundWork(time, TextWriter.Null);
        Client = new AcpClient(_fromAgent.Reader.AsStream(), _toAgent.Writer.AsStream(), permissions, transcript);
        _serverRpc = new JsonRpcConnection(_toAgent.Reader.AsStream(), _fromAgent.Writer.AsStream(), this, TranscriptLog.Discard());
    }

    public AcpClient Client { get; }
    public Task Exited => _exited.Task;

    async Task<JsonElement> IJsonRpcTarget.OnRequestAsync(string method, JsonElement parameters, CancellationToken cancellationToken) =>
        method switch
        {
            AcpMethods.Initialize => HandleInitialize(),
            AcpMethods.SessionNew => await HandleNewSessionAsync(parameters, cancellationToken),
            AcpMethods.SessionResume => await HandleResumeSessionAsync(parameters, cancellationToken),
            AcpMethods.SessionClose => await HandleCloseSessionAsync(parameters, cancellationToken),
            AcpMethods.SessionSetConfigOption => HandleSetConfigOption(parameters),
            AcpMethods.SessionPrompt => await HandlePromptAsync(parameters, cancellationToken),
            _ => throw new JsonRpcException(JsonRpcException.MethodNotFound, $"Method not found: {method}")
        };

    void IJsonRpcTarget.OnNotification(string method, JsonElement parameters)
    {
        if (method != AcpMethods.SessionCancel) return;
        var cancel = parameters.Deserialize(AcpJsonContext.Default.CancelNotification);
        if (cancel is not null && _active.TryGetValue(cancel.SessionId, out var session))
            session.CancelActiveTurn();
    }

    void IJsonRpcTarget.OnClosed(Exception reason) => _exited.TrySetResult();

    private static JsonElement HandleInitialize()
    {
        var version = string.IsNullOrWhiteSpace(BackendBuild.Version) ? "1.0.0" : BackendBuild.Version;
        using var capabilities = JsonDocument.Parse("""{"session":{"mcp":{"http":{}},"prompt":{}}}""");
        var response = new InitializeResponse(
            AcpProtocol.Version,
            new Implementation("assembly-openai-compat", version),
            capabilities.RootElement.Clone(),
            [],
            null);
        return JsonSerializer.SerializeToElement(response, AcpJsonContext.Default.InitializeResponse);
    }

    private static readonly JsonElement EmptyJsonArray = ParseEmptyArray();

    private static JsonElement ParseEmptyArray()
    {
        using var doc = JsonDocument.Parse("[]");
        return doc.RootElement.Clone();
    }

    private async Task<JsonElement> HandleNewSessionAsync(JsonElement parameters, CancellationToken ct)
    {
        var req = parameters.Deserialize(AcpJsonContext.Default.NewSessionRequest)
            ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "Invalid session/new request.");
        var apiKey = await ReadRequiredApiKeyAsync(ct);
        var models = await ResolveModelsAsync(apiKey, ct);
        var selectedModel = PickInitialModel(models);
        var sessionId = "oai_" + Guid.NewGuid().ToString("N")[..24];
        var mcp = await OpenAiMcpBridge.ConnectAsync(req.McpServers, ct);
        var record = new OpenAiSessionRecord(sessionId, _descriptor.Id, selectedModel, []);
        var session = new ActiveSession(record, models, mcp);
        _active[sessionId] = session;
        _sessions.Save(record);
        return JsonSerializer.SerializeToElement(
            new NewSessionResponse(sessionId, BuildConfigOptions(models, selectedModel), EmptyJsonArray),
            AcpJsonContext.Default.NewSessionResponse);
    }

    private async Task<JsonElement> HandleResumeSessionAsync(JsonElement parameters, CancellationToken ct)
    {
        var req = parameters.Deserialize(AcpJsonContext.Default.ResumeSessionRequest)
            ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "Invalid session/resume request.");
        var apiKey = await ReadRequiredApiKeyAsync(ct);
        var record = _sessions.Load(req.SessionId, _descriptor.Id)
            ?? throw new JsonRpcException(-32002, "Session not found.");
        var models = await ResolveModelsAsync(apiKey, ct, record.Model);
        var mcp = await OpenAiMcpBridge.ConnectAsync(req.McpServers, ct);
        var session = new ActiveSession(record, models, mcp);
        if (_active.TryRemove(req.SessionId, out var old))
            await old.DisposeAsync();
        _active[req.SessionId] = session;
        return JsonSerializer.SerializeToElement(
            new ResumeSessionResponse(BuildConfigOptions(models, record.Model), EmptyJsonArray),
            AcpJsonContext.Default.ResumeSessionResponse);
    }

    private async Task<JsonElement> HandleCloseSessionAsync(JsonElement parameters, CancellationToken ct)
    {
        var req = parameters.Deserialize(AcpJsonContext.Default.CloseSessionRequest)
            ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "Invalid session/close request.");
        if (_active.TryRemove(req.SessionId, out var session))
            await session.DisposeAsync();
        return JsonSerializer.SerializeToElement(new CloseSessionResponse(), AcpJsonContext.Default.CloseSessionResponse);
    }

    private JsonElement HandleSetConfigOption(JsonElement parameters)
    {
        var req = parameters.Deserialize(AcpJsonContext.Default.SetConfigOptionRequest)
            ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "Invalid session/set_config_option request.");
        if (!_active.TryGetValue(req.SessionId, out var session))
            throw new JsonRpcException(-32002, "Session not found.");
        if (req.ConfigId != "model" || string.IsNullOrWhiteSpace(req.Value))
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Unsupported config option.");
        lock (session.Gate)
        {
            session.Model = req.Value.Trim();
            if (!session.Models.Contains(session.Model, StringComparer.Ordinal))
                session.Models.Add(session.Model);
            _sessions.Save(session.SnapshotRecord());
            return JsonSerializer.SerializeToElement(
                new SetConfigOptionResponse(BuildConfigOptions(session.Models, session.Model)),
                AcpJsonContext.Default.SetConfigOptionResponse);
        }
    }

    private async Task<JsonElement> HandlePromptAsync(JsonElement parameters, CancellationToken ct)
    {
        var req = parameters.Deserialize(AcpJsonContext.Default.PromptRequest)
            ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "Invalid session/prompt request.");
        if (!_active.TryGetValue(req.SessionId, out var session))
            throw new JsonRpcException(-32002, "Session not found.");
        var apiKey = await ReadRequiredApiKeyAsync(ct);
        var userText = string.Join("\n\n", req.Prompt.Where(b => b.Type == "text").Select(b => b.Text ?? ""));
        var messageId = "msg_" + Guid.NewGuid().ToString("N")[..16];
        var turnCts = session.BeginTurn();
        _turns.Start("openai turn " + req.SessionId, stopping => RunTurnAsync(session, messageId, userText, apiKey, turnCts, stopping));
        return JsonSerializer.SerializeToElement(new PromptResponse(messageId), AcpJsonContext.Default.PromptResponse);
    }

    private async Task RunTurnAsync(
        ActiveSession session,
        string userMessageId,
        string userText,
        string? apiKey,
        CancellationTokenSource turnCts,
        CancellationToken hostStopping)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(turnCts.Token, hostStopping);
        var ct = linked.Token;
        var partialText = new StringBuilder();
        var assistantMsgId = "asst_" + Guid.NewGuid().ToString("N")[..16];
        var committedUser = false;
        long totalInput = 0, totalOutput = 0, totalCached = 0, totalAll = 0;
        var anyUsage = false;
        string selectedModel;
        lock (session.Gate)
        {
            selectedModel = session.Model;
            session.Messages.Add(new OpenAiStoredMessage("user", userText));
            committedUser = true;
        }

        try
        {
            await NotifyUpdateAsync(session.SessionId, writer =>
            {
                writer.WriteString("sessionUpdate", "user_message");
                writer.WriteString("messageId", userMessageId);
                writer.WriteStartArray("content");
                writer.WriteStartObject();
                writer.WriteString("type", "text");
                writer.WriteString("text", userText);
                writer.WriteEndObject();
                writer.WriteEndArray();
            }, ct);

            await NotifyStateAsync(session.SessionId, "running", null, null, null, ct);

            var hitRoundLimit = true;
            for (var round = 0; round < MaxToolRounds; round++)
            {
                partialText.Clear();
                assistantMsgId = "asst_" + Guid.NewGuid().ToString("N")[..16];
                IReadOnlyList<OpenAiStoredMessage> requestMessages;
                lock (session.Gate)
                {
                    selectedModel = session.Model;
                    requestMessages = [.. session.Messages];
                }
                var tools = session.Mcp.ToolSpecs.Count > 0 ? session.Mcp.ToolSpecs : null;
                var chatRequest = new OpenAiChatRequest(
                    selectedModel,
                    requestMessages,
                    Stream: true,
                    StreamOptions: new OpenAiStreamOptions(true),
                    Tools: tools);

                var streamed = await _endpoint.StreamChatAsync(
                    _api.BaseUrl,
                    apiKey,
                    chatRequest,
                    async chunk =>
                    {
                        partialText.Append(chunk);
                        await NotifyChunkAsync(session.SessionId, "agent_message_chunk", assistantMsgId, chunk, ct);
                    },
                    chunk => NotifyChunkAsync(session.SessionId, "agent_thought_chunk", assistantMsgId, chunk, ct),
                    ct);

                if (streamed.Usage is { } u)
                {
                    anyUsage = true;
                    totalInput += u.InputTokens ?? 0;
                    totalOutput += u.OutputTokens ?? 0;
                    totalCached += u.CachedReadTokens ?? 0;
                    totalAll += u.TotalTokens ?? ((u.InputTokens ?? 0) + (u.OutputTokens ?? 0));
                }

                if (streamed.ToolCalls.Count == 0)
                {
                    hitRoundLimit = false;
                    lock (session.Gate)
                    {
                        session.Messages.Add(new OpenAiStoredMessage("assistant", streamed.Content));
                        _sessions.Save(session.SnapshotRecord());
                    }
                    partialText.Clear();
                    break;
                }

                lock (session.Gate)
                {
                    session.Messages.Add(new OpenAiStoredMessage(
                        "assistant",
                        string.IsNullOrEmpty(streamed.Content) ? null : streamed.Content,
                        ToolCalls: streamed.ToolCalls));
                    _sessions.Save(session.SnapshotRecord());
                }
                partialText.Clear();

                foreach (var call in streamed.ToolCalls)
                {
                    ct.ThrowIfCancellationRequested();
                    var toolResult = await ExecuteToolCallAsync(session, call, ct);
                    lock (session.Gate)
                    {
                        session.Messages.Add(new OpenAiStoredMessage("tool", toolResult, ToolCallId: call.Id));
                        _sessions.Save(session.SnapshotRecord());
                    }
                }
            }

            UsageReport? usageReport = anyUsage
                ? new UsageReport(totalInput, totalOutput, totalCached > 0 ? totalCached : null, null, null, selectedModel, totalAll, null, totalAll)
                : null;
            if (usageReport is not null)
                await NotifyUsageAsync(session.SessionId, totalAll, ct);
            var stopReason = hitRoundLimit ? "max_turns" : "end_turn";
            await NotifyStateAsync(session.SessionId, "idle", stopReason, null, usageReport, CancellationToken.None);
        }
        catch (OperationCanceledException) when (turnCts.IsCancellationRequested && !hostStopping.IsCancellationRequested)
        {
            PersistPartial(session, committedUser, partialText);
            await NotifyStateAsync(session.SessionId, "idle", "cancelled", null, null, CancellationToken.None);
        }
        catch (OperationCanceledException) when (hostStopping.IsCancellationRequested)
        {
            PersistPartial(session, committedUser, partialText);
        }
        catch (Exception error)
        {
            PersistPartial(session, committedUser, partialText);
            var auth = error is OpenAiEndpointException { AuthRequired: true };
            var safeMessage = OpenAiEndpointClient.SanitizeError(error.Message, apiKey);
            await NotifyStateAsync(session.SessionId, "idle", "error", new AcpError(auth ? -32000 : -32003, safeMessage), null, CancellationToken.None);
        }
        finally
        {
            session.EndTurn(turnCts);
        }
    }

    private async Task<string> ExecuteToolCallAsync(ActiveSession session, OpenAiStoredToolCall call, CancellationToken ct)
    {
        var toolId = call.Id;
        var name = call.Function.Name;
        var bound = session.Mcp.FindTool(name);
        var rawInput = ParseJsonOrString(call.Function.Arguments);

        await NotifyToolCallAsync(session.SessionId, toolId, name, "pending", rawInput, null, ct);

        if (bound is null)
        {
            await NotifyToolCallAsync(session.SessionId, toolId, name, "failed", rawInput, $"Unknown tool: {name}", ct);
            return $"Tool '{name}' is not available.";
        }

        var permission = new RequestPermissionRequest(
            session.SessionId,
            name,
            $"Run MCP tool {bound.ToolName} on {bound.ServerName}",
            new PermissionSubject("tool_call", BuildToolCallSnapshot(toolId, name, "pending", rawInput, null)),
            [
                new PermissionOption("allow_once", "Allow", "allow_once"),
                new PermissionOption("reject_once", "Reject", "reject_once")
            ]);
        var permReply = await _serverRpc.RequestAsync(
            AcpMethods.SessionRequestPermission,
            JsonSerializer.SerializeToElement(permission, AcpJsonContext.Default.RequestPermissionRequest),
            ct);
        var response = permReply.Deserialize(AcpJsonContext.Default.RequestPermissionResponse);
        var approved = response?.Outcome is { Outcome: "selected", OptionId: "allow_once" };
        if (!approved)
        {
            await NotifyToolCallAsync(session.SessionId, toolId, name, "cancelled", rawInput, "Declined by user.", ct);
            return "Tool call was declined by the user.";
        }

        await NotifyToolCallAsync(session.SessionId, toolId, name, "in_progress", rawInput, null, ct);
        try
        {
            var (isError, text) = await session.Mcp.CallAsync(bound, call.Function.Arguments, ct);
            await NotifyToolCallAsync(session.SessionId, toolId, name, isError ? "failed" : "completed", rawInput, text, ct);
            return text;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            var msg = $"Tool failed: {error.Message}";
            await NotifyToolCallAsync(session.SessionId, toolId, name, "failed", rawInput, msg, ct);
            return msg;
        }
    }

    private void PersistPartial(ActiveSession session, bool committedUser, StringBuilder partialText)
    {
        if (!committedUser) return;
        try
        {
            lock (session.Gate)
            {
                if (partialText.Length > 0)
                    session.Messages.Add(new OpenAiStoredMessage("assistant", partialText.ToString()));
                _sessions.Save(session.SnapshotRecord());
            }
        }
        catch (Exception)
        {
            // Never let a persistence error mask cancel/error turn termination.
        }
    }

    private async Task<string?> ReadRequiredApiKeyAsync(CancellationToken ct)
    {
        var bytes = await _secrets.GetAsync(SecretService, _descriptor.Id, ct);
        if (bytes is null || bytes.Length == 0)
        {
            if (_api.RequiresKey)
                throw new JsonRpcException(-32000, "API key is required for this provider.");
            return null;
        }
        try
        {
            var key = Encoding.UTF8.GetString(bytes).Trim();
            if (string.IsNullOrEmpty(key) && _api.RequiresKey)
                throw new JsonRpcException(-32000, "API key is required for this provider.");
            return string.IsNullOrEmpty(key) ? null : key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private async Task<List<string>> ResolveModelsAsync(string? apiKey, CancellationToken ct, string? includeModel = null)
    {
        var models = _api.Models
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (models.Count == 0)
        {
            try
            {
                var discovered = await _endpoint.DiscoverModelsAsync(_api.BaseUrl, apiKey, _time, ct);
                models.AddRange(discovered);
            }
            catch (OpenAiEndpointException error) when (error.AuthRequired)
            {
                throw new JsonRpcException(-32000, error.Message);
            }
            catch (OpenAiEndpointException)
            {
                // Fall back to default model if /models is unsupported by a custom proxy.
            }
        }
        if (!string.IsNullOrWhiteSpace(_api.DefaultModel) && !models.Contains(_api.DefaultModel.Trim(), StringComparer.Ordinal))
            models.Insert(0, _api.DefaultModel.Trim());
        if (!string.IsNullOrWhiteSpace(includeModel) && !models.Contains(includeModel.Trim(), StringComparer.Ordinal))
            models.Add(includeModel.Trim());
        if (models.Count == 0)
            models.Add("default");
        return models;
    }

    private string PickInitialModel(IReadOnlyList<string> models) =>
        !string.IsNullOrWhiteSpace(_api.DefaultModel) ? _api.DefaultModel.Trim()
        : models.Count > 0 ? models[0] : "default";

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        foreach (var session in _active.Values) session.CancelActiveTurn();
        await _turns.DisposeAsync();
        await _fromAgent.Writer.CompleteAsync();
        await _toAgent.Writer.CompleteAsync();
        await _serverRpc.DisposeAsync();
        await Client.DisposeAsync();
        foreach (var session in _active.Values) await session.DisposeAsync();
        _active.Clear();
        _endpoint.DisposeIfOwned();
        _exited.TrySetResult();
    }

    private sealed class ActiveSession(OpenAiSessionRecord initial, List<string> models, OpenAiMcpBridge mcp) : IAsyncDisposable
    {
        public string SessionId { get; } = initial.SessionId;
        public string ProviderId { get; } = initial.ProviderId;
        public Lock Gate { get; } = new();
        public string Model { get; set; } = initial.Model;
        public List<string> Models { get; } = models;
        public List<OpenAiStoredMessage> Messages { get; } = initial.Messages;
        public OpenAiMcpBridge Mcp { get; } = mcp;
        private CancellationTokenSource? _turn;
        private TaskCompletionSource? _turnDone;

        public OpenAiSessionRecord SnapshotRecord() =>
            new(SessionId, ProviderId, Model, [.. Messages]);

        public CancellationTokenSource BeginTurn()
        {
            var next = new CancellationTokenSource();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (Gate)
            {
                var prior = _turn;
                _turn = next;
                _turnDone = done;
                prior?.Cancel();
            }
            return next;
        }

        public void CancelActiveTurn()
        {
            lock (Gate) _turn?.Cancel();
        }

        public void EndTurn(CancellationTokenSource completed)
        {
            TaskCompletionSource? done = null;
            lock (Gate)
            {
                if (ReferenceEquals(_turn, completed))
                {
                    _turn = null;
                    done = _turnDone;
                    _turnDone = null;
                }
            }
            done?.TrySetResult();
            completed.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            Task? active;
            lock (Gate)
            {
                _turn?.Cancel();
                active = _turnDone?.Task;
            }
            if (active is not null)
            {
                try { await active.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (TimeoutException) { }
            }
            await Mcp.DisposeAsync();
        }
    }
}
