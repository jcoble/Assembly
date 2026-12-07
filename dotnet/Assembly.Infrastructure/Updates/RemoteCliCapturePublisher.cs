using System.Text.Json;
using System.Text.Json.Serialization;
using Assembly.Application.Common;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Infrastructure.Agents;

namespace Assembly.Infrastructure.Updates;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ReloadAgentsArgs;

internal sealed record ReloadAgentsResult(string Revision, bool LocatorPublished, string? Error = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ReloadAgentsArgs))]
[JsonSerializable(typeof(ReloadAgentsResult))]
internal sealed partial class ReloadAgentsJson : JsonSerializerContext;

/// <summary>
/// Keeps <c>cli-capture.json</c> and the live <see cref="RemoteCliLocator"/> synchronized whenever
/// <see cref="AgentsFile"/> reloads or changes at runtime, replacing the legacy startup-only one-shot capture.
/// </summary>
internal sealed class RemoteCliCapturePublisher : IFeature, IDisposable
{
    private readonly IAgentLauncher _launcher;
    private readonly AgentsFile? _agentsFile;
    private readonly string _machineId;
    private readonly string _installationId;
    private readonly string _home;
    private readonly string _agentsFilePath;
    private readonly string _captureFilePath;
    private readonly AgentCommand _helperCommand;
    private readonly BackgroundWork? _work;
    private readonly LoginEnvironmentSnapshot? _loginEnv;
    private readonly TextWriter _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private RemoteCliLocator? _current;
    private bool _disposed;

    internal RemoteCliCapturePublisher(
        IAgentLauncher launcher,
        AgentsFile? agentsFile,
        string machineId,
        string installationId,
        string home,
        string agentsFilePath,
        string captureFilePath,
        AgentCommand helperCommand,
        BackgroundWork? work = null,
        LoginEnvironmentSnapshot? loginEnv = null,
        TextWriter? log = null)
    {
        _launcher = launcher;
        _agentsFile = agentsFile;
        _machineId = machineId;
        _installationId = installationId;
        _home = home;
        _agentsFilePath = agentsFilePath;
        _captureFilePath = captureFilePath;
        _helperCommand = helperCommand;
        _work = work;
        _loginEnv = loginEnv;
        _log = log ?? Console.Error;
        if (_agentsFile is not null)
            _agentsFile.Reloaded += OnAgentsReloaded;
    }

    internal RemoteCliLocator? Current => Volatile.Read(ref _current);

    public void Register(ICallRegistry calls) =>
        calls.Read("updates", "reloadAgents", ReloadAgentsJson.Default.ReloadAgentsArgs, ReloadAgentsJson.Default.ReloadAgentsResult,
            async (_, call) =>
            {
                if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
                return await ReloadAndPublishAsync(call.Cancellation);
            });

    internal async Task<ReloadAgentsResult> ReloadAndPublishAsync(CancellationToken ct)
    {
        _loginEnv?.Invalidate();
        if (_loginEnv is not null)
            await _loginEnv.RefreshAsync(ct);
        var revision = _agentsFile?.Reload() ?? "";
        var published = await PublishAsync(ct);
        return new(revision, published is not null);
    }

    internal async Task<RemoteCliLocator?> PublishAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_disposed || !File.Exists(_agentsFilePath)) return null;
            var capture = RemoteCliCapture.Capture(_launcher, _machineId, _installationId, _home, _agentsFilePath, _helperCommand);
            await RemoteCliCapture.SaveAsync(_captureFilePath, capture, ct);
            var locator = RemoteCliCapture.Locator(capture, _captureFilePath);
            Volatile.Write(ref _current, locator);
            return locator;
        }
        catch (CallFailed error)
        {
            _log.WriteLine($"CLI locator publication unavailable: {error.Reason ?? error.Message}");
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void OnAgentsReloaded(string _)
    {
        if (_disposed || _work is null) return;
        _work.Start("republish cli-capture", async stop =>
        {
            _loginEnv?.Invalidate();
            await PublishAsync(stop);
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_agentsFile is not null)
            _agentsFile.Reloaded -= OnAgentsReloaded;
        _gate.Dispose();
    }
}
