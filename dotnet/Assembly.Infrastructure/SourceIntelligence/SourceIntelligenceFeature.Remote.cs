using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;

namespace Assembly.Infrastructure.SourceIntelligence;

/// <summary>Remote machine forwarding for <see cref="SourceIntelligenceFeature"/> over the verified owner socket.</summary>
internal sealed partial class SourceIntelligenceFeature
{
    private readonly record struct ForwardResult<T>(bool Forwarded, T? Result);

    private IReadOnlyList<string> QueryLiveRemoteMachines(CancellationToken ct) =>
        _db.Query("SELECT name FROM engine_mirror WHERE state='live'", row => row.Text(0), ct);

    private async IAsyncEnumerable<JsonElement> OpenRemoteTopicAsync(
        string machineName, string topic, [EnumeratorCancellation] CancellationToken ct)
    {
        if (_connections is null) yield break;
        var owner = await _connections.CaptureProjectOwnerAsync(machineName, ct);
        await foreach (var frame in owner.Machine.TopicFramesAsync(topic, owner.Binding, ct))
            yield return frame;
    }

    private async Task<ForwardResult<TResult>> TryForwardAsync<TArgs, TResult>(
        string? machineArg,
        string? sessionArg,
        ExpectedSource? expectedSource,
        string method,
        TArgs forwardedArgs,
        JsonTypeInfo<TArgs> inputType,
        JsonTypeInfo<TResult> outputType,
        CallContext call)
    {
        var remoteName = ResolveRemoteMachine(machineArg, sessionArg);
        if (remoteName is null)
            return new ForwardResult<TResult>(false, default);

        if (_forward is null || _connections is null)
            throw new CallFailed($"Machine '{remoteName}' is not reachable from this host.", "wrong_machine");

        if (expectedSource is not null && !string.Equals(expectedSource.RouteMachine, remoteName, StringComparison.Ordinal))
            throw new CallFailed("The selected workspace source changed.", "source_changed");

        var owner = await _connections.CaptureProjectOwnerAsync(remoteName, call.Cancellation);
        _remoteBridge?.EnsureMachine(remoteName);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(call.Cancellation, owner.Binding.Invalidated);
        var payload = JsonSerializer.SerializeToElement(forwardedArgs, inputType);
        var answer = await _forward.CallAsync(
            owner.Engine,
            "sourceIntelligence",
            method,
            payload,
            bulk: false,
            linked.Token,
            owner.Socket,
            owner.Binding);

        if (answer.ValueKind == JsonValueKind.Null)
            return new ForwardResult<TResult>(true, default);

        var deserialized = answer.Deserialize(outputType);
        if (method == "lspStatus" && deserialized is SourceLspStatusDto status &&
            forwardedArgs is SourceLspStatusArgs statusArgs)
        {
            var change = new SourceLspStatusChangeDto(statusArgs.Root, status.LanguageId, status.State, status.Detail, remoteName);
            _remoteBridge?.RecordRemoteStatus(change);
            _topics?.Publish(LspRuntime.LspStatusTopic, LspRuntime.LspStatusKey(remoteName, status.LanguageId, statusArgs.Root),
                JsonSerializer.Serialize(change, SourceIntelligenceJson.Default.SourceLspStatusChangeDto));
        }
        else if (method == "diagnostics" && deserialized is WorkspaceDiagnosticsResultDto diag &&
            forwardedArgs is SourceDiagnosticsArgs diagArgs)
        {
            var update = new SourceDiagnosticsUpdateDto(diagArgs.Root, diag.Diagnostics, remoteName);
            _remoteBridge?.RecordRemoteDiagnostics(update);
            _topics?.Publish(LspRuntime.DiagnosticsTopic, LspRuntime.DiagnosticsKey(remoteName, diagArgs.Root),
                JsonSerializer.Serialize(update, SourceIntelligenceJson.Default.SourceDiagnosticsUpdateDto));
        }
        return new ForwardResult<TResult>(true, deserialized);
    }

    private async Task<int> SyncRemoteServersEnabledAsync(string? language, bool enabled, CancellationToken ct)
    {
        if (_forward is null || _connections is null) return 0;
        var liveMachines = _db.Query(
            "SELECT name FROM engine_mirror WHERE state='live'",
            row => row.Text(0),
            ct);
        var totalStopped = 0;
        foreach (var name in liveMachines)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            try
            {
                var owner = await _connections.CaptureProjectOwnerAsync(name, ct);
                if (language is null)
                {
                    var args = JsonSerializer.SerializeToElement(new SetLanguageServersEnabledArgs(enabled),
                        SourceIntelligenceJson.Default.SetLanguageServersEnabledArgs);
                    var reply = await _forward.CallAsync(owner.Engine, "sourceIntelligence", "setLanguageServersEnabled",
                        args, bulk: false, ct, owner.Socket, owner.Binding);
                    if (reply.Deserialize(SourceIntelligenceJson.Default.LanguageServersToggleResult) is { } res)
                        totalStopped += res.StoppedServers;
                }
                else
                {
                    var args = JsonSerializer.SerializeToElement(new SetLanguageServerEnabledArgs(language, enabled),
                        SourceIntelligenceJson.Default.SetLanguageServerEnabledArgs);
                    var reply = await _forward.CallAsync(owner.Engine, "sourceIntelligence", "setLanguageServerEnabled",
                        args, bulk: false, ct, owner.Socket, owner.Binding);
                    if (reply.Deserialize(SourceIntelligenceJson.Default.LanguageServerToggleResult) is { } res)
                        totalStopped += res.StoppedServers;
                }
            }
            catch (Exception error) when (error is CallFailed or MachineUnreachable or IOException or ObjectDisposedException)
            {
                // Unreachable remote does not block local Settings toggle.
            }
        }
        return totalStopped;
    }

    private string? ResolveRemoteMachine(string? machineArg, string? sessionArg)
    {
        if (!string.IsNullOrWhiteSpace(machineArg) &&
            !string.Equals(machineArg.Trim(), "local", StringComparison.OrdinalIgnoreCase))
            return machineArg.Trim();

        if (!string.IsNullOrWhiteSpace(sessionArg) && _sessions is not null)
        {
            var session = _sessions.Get(sessionArg.Trim());
            if (!string.IsNullOrWhiteSpace(session?.Machine))
                return session.Machine;
        }
        return null;
    }
}
