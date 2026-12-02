using System.ComponentModel;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Acp.JsonRpc;
using Assembly.Application.Common.Acp.Messages;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Features.Agents;
using Assembly.Infrastructure.Socket;

namespace Assembly.Infrastructure.Agents;

/// <summary>
/// Ephemeral 15-second ACP probe for custom executables before saving. Auto-detects ACP V1 vs V2 via
/// <see cref="AcpClient.DetectedProtocolVersion"/>, discovers models and auth methods, and guarantees
/// PID-group termination on completion, timeout, or cancellation.
/// </summary>
internal static class ProviderProbeRunner
{
    private const int ProbeTimeoutSeconds = 15;

    internal static async Task<ProviderProbeReply> ProbeAsync(
        string command,
        IReadOnlyList<string>? args,
        IReadOnlyDictionary<string, string>? env,
        string probeFolder,
        TimeProvider time,
        CancellationToken ct)
    {
        var argList = args ?? [];
        if (!AccountContext.IsSafeCustomExecutable(command, argList))
            throw new CallFailed("The custom ACP command or arguments are not allowed.", "provider_command_unsafe");

        Directory.CreateDirectory(probeFolder);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(ProbeTimeoutSeconds), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);

        AgentConnection? link = null;
        string? openSession = null;
        var timedOutOrCancelled = false;
        try
        {
            var agentCommand = new AgentCommand(command.Trim(), argList.ToArray(), probeFolder, env);
            link = AgentConnection.Start(agentCommand, new ProbePermissions(), TranscriptLog.Discard());
            var version = string.IsNullOrWhiteSpace(BackendBuild.Version) ? "1.0.0" : BackendBuild.Version;
            var init = await link.Client.InitializeAsync(new Implementation("Assembly probe", version), linked.Token);
            var detectedVersion = link.Client.DetectedProtocolVersion;
            var authMethods = init.AuthMethods
                .Select(m => string.IsNullOrWhiteSpace(m.Name) ? m.MethodId : m.Name)
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            string[] models = [];
            var authRequired = false;
            try
            {
                var session = await link.Client.NewSessionAsync(new(probeFolder, []), linked.Token);
                openSession = session.SessionId;
                models = ConfigOptions.Models(session.ConfigOptions).Select(m => m.Id).ToArray();
            }
            catch (JsonRpcException error) when (error.Error.IsAuthRequired)
            {
                authRequired = true;
            }

            return new ProviderProbeReply(
                Ok: true,
                ProtocolVersion: detectedVersion,
                AdapterName: init.Info?.Name,
                AdapterVersion: init.Info?.Version,
                Models: models,
                AuthMethods: authMethods,
                AuthRequired: authRequired);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            timedOutOrCancelled = true;
            throw;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            timedOutOrCancelled = true;
            return new ProviderProbeReply(Ok: false, Error: "Timed out waiting for the ACP adapter to initialize (15 s).");
        }
        catch (Win32Exception error)
        {
            return new ProviderProbeReply(Ok: false, Error: $"Could not start executable '{command.Trim()}': {error.Message}");
        }
        catch (JsonRpcException error)
        {
            return new ProviderProbeReply(Ok: false, Error: $"ACP handshake failed: {error.Message}");
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            return new ProviderProbeReply(Ok: false, Error: $"ACP adapter exited or failed during probe: {error.Message}");
        }
        finally
        {
            if (link is not null)
            {
                if (openSession is not null && !timedOutOrCancelled)
                {
                    using var closeLimit = new CancellationTokenSource(TimeSpan.FromSeconds(2), time);
                    try { await link.Client.CloseSessionAsync(openSession, closeLimit.Token); }
                    catch (Exception) { }
                }
                if (timedOutOrCancelled) link.Kill();
                await link.DisposeAsync();
            }
        }
    }

    private sealed class ProbePermissions : IPermissionPolicy
    {
        public bool AllowAutomaticBoardUpdates => false;
        public Task<PermissionOutcome> DecideAsync(RequestPermissionRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(PermissionOutcome.Cancelled);
        public Task<ElicitationResponse> ElicitAsync(ElicitationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(ElicitationResponse.Cancel);
        public ValueTask<bool> ElicitUrlAsync(string? sessionId, Uri url, string host, CancellationToken ct) =>
            ValueTask.FromResult(false);
    }
}
