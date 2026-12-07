using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Remote;

namespace Assembly.Infrastructure.Updates.Providers;

/// <summary>
/// Drives long-running remote provider install/uninstall operations over short-lived RPCs
/// (<c>startProvisionOp</c>/<c>startUninstallOp</c> + event-driven <c>waitRemoteOp</c> + <c>cancelRemoteOp</c>)
/// so operations exceeding the 30-second socket call deadline complete cleanly and cancel cleanly when requested.
/// </summary>
internal static class RemoteProviderOpClient
{
    private const int DefaultWaitMs = 20_000;

    internal static Task<RemoteLocalOpReply> RunInstallAsync(
        RemoteMachine remote,
        RemoteLocalInstallArgs args,
        Action<RemoteOpStatusReply>? onProgress,
        CancellationToken ct) =>
        RunAsync(
            remote.CallFeatureAsync,
            "startProvisionOp",
            JsonSerializer.SerializeToElement(args, ProviderOpsJson.Default.RemoteLocalInstallArgs),
            onProgress,
            ct);

    internal static Task<RemoteLocalOpReply> RunUninstallAsync(
        RemoteMachine remote,
        RemoteLocalUninstallArgs args,
        CancellationToken ct) =>
        RunAsync(
            remote.CallFeatureAsync,
            "startUninstallOp",
            JsonSerializer.SerializeToElement(args, ProviderOpsJson.Default.RemoteLocalUninstallArgs),
            onProgress: null,
            ct);

    internal static Task StopRemoteSessionsAsync(
        RemoteMachine remote,
        IReadOnlyList<string> sessionIds,
        CancellationToken ct) =>
        StopRemoteSessionsAsync(remote.CallFeatureAsync, sessionIds, ct);

    internal static async Task StopRemoteSessionsAsync(
        Func<string, string, JsonElement, CancellationToken, Task<JsonElement>> callFeatureAsync,
        IReadOnlyList<string> sessionIds,
        CancellationToken ct)
    {
        if (sessionIds.Count == 0) return;
        var payload = JsonSerializer.SerializeToElement(
            new RemoteStopSessionsArgs([.. sessionIds]),
            ProviderOpsJson.Default.RemoteStopSessionsArgs);
        await callFeatureAsync("providers", "stopLocalSessions", payload, ct);
    }

    internal static async Task<RemoteLocalOpReply> RunAsync(
        Func<string, string, JsonElement, CancellationToken, Task<JsonElement>> callFeatureAsync,
        string startMethod,
        JsonElement startPayload,
        Action<RemoteOpStatusReply>? onProgress,
        CancellationToken ct,
        int waitMs = DefaultWaitMs)
    {
        var startedRaw = await callFeatureAsync("providers", startMethod, startPayload, ct);
        var started = startedRaw.Deserialize(ProviderOpsJson.Default.RemoteOpStartedReply)
            ?? throw new CallFailed("Empty start reply from remote host.", "install_failed");

        var lastSeq = 0;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var waitPayload = JsonSerializer.SerializeToElement(
                    new RemoteOpWaitArgs(started.OpId, lastSeq, waitMs),
                    ProviderOpsJson.Default.RemoteOpWaitArgs);
                var statusRaw = await callFeatureAsync("providers", "waitRemoteOp", waitPayload, ct);
                var status = statusRaw.Deserialize(ProviderOpsJson.Default.RemoteOpStatusReply)
                    ?? throw new CallFailed("Empty status reply from remote host.", "install_failed");
                lastSeq = Math.Max(lastSeq, status.Seq);
                if (status.Result is { } result)
                    return result;
                onProgress?.Invoke(status);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            using var cancelLimit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                var cancelPayload = JsonSerializer.SerializeToElement(
                    new RemoteOpCancelArgs(started.OpId),
                    ProviderOpsJson.Default.RemoteOpCancelArgs);
                await callFeatureAsync("providers", "cancelRemoteOp", cancelPayload, cancelLimit.Token);
            }
            catch
            {
                // Best-effort cancellation propagation to remote host.
            }
            throw;
        }
    }
}
