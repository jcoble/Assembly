using System.Runtime.CompilerServices;
using System.Text.Json;
using Assembly.Application.Features.Chat.AgentCwd;
using Assembly.Application.Features.Preferences;
using Assembly.Application.Features.Terminal;
using Assembly.Infrastructure.Chat;
using Assembly.Infrastructure.Chat.AgentCwd;
using Assembly.Infrastructure.Remote;
using Microsoft.Extensions.Hosting;

namespace Assembly.Desktop.Serve;

public sealed partial class DesktopBackend
{
    private AgentCwdTracker? _agentCwd;
    private AgentCwdRemoteBridge? _agentCwdBridge;

    public Task WaitForShutdownAsync() => _app.WaitForShutdownAsync();

    internal static ValueTask CloseViewTerminalsInFolderAsync(TerminalHost terminals, string folder, CancellationToken ct)
    {
        var resolvedFolder = FolderViews.Resolved(folder);
        return terminals.CloseMatchingOwnersAsync(info =>
        {
            if (info.Command is not null || !FolderView.IsView(info.Owner)) return false;
            var resolvedCwd = FolderViews.Resolved(info.Cwd);
            if (FolderViews.Overlap(resolvedCwd, resolvedFolder, FolderViews.DefaultPathComparison)) return true;
            var viewFolder = FolderViews.Resolved(FolderView.Parse(info.Owner!).Folder);
            return FolderViews.Overlap(viewFolder, resolvedFolder, FolderViews.DefaultPathComparison);
        }, ct);
    }

    private static async IAsyncEnumerable<JsonElement> OpenRemoteAgentCwdAsync(
        RemoteConnections connections, string machineName, [EnumeratorCancellation] CancellationToken ct)
    {
        var owner = await connections.CaptureProjectOwnerAsync(machineName, ct);
        await foreach (var frame in owner.Machine.TopicFramesAsync(AgentCwdFeature.Topic, owner.Binding, ct))
            yield return frame;
    }

    private static string? ReadPreferenceString(PreferenceStore preferences, string key)
    {
        if (preferences.Read(key) is not { } raw) return null;
        try { using var doc = JsonDocument.Parse(raw); return doc.RootElement.ValueKind == JsonValueKind.String ? doc.RootElement.GetString() : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Stops it, as SIGTERM does, once <paramref name="input"/> ends: the window's launcher holds this process's stdin
    /// open for its whole life, so its quit or crash ends this backend too. The dispose cancels the read.
    /// </summary>
    public void StopAtEndOf(Stream input) => _work.Start("stdin", async stop =>
    {
        var buffer = new byte[256];
        // WaitAsync, as a console stream's read doesn't see the token.
        while (await input.ReadAsync(buffer, stop).AsTask().WaitAsync(stop) > 0)
        {
        }
        _windowGone.Value = true;
        _app.Lifetime.StopApplication();
    });

    public async ValueTask DisposeAsync()
    {
        var stopping = _beginStop();
        await _phone.DisposeAsync();
        await _app.StopAsync();
        await _app.DisposeAsync();
        await _notion.DisposeAsync();
        _handoffGit?.Dispose();
        await _github.DisposeAsync();
        await _settingsFeatures.DisposeAsync();
        await _remoteReleases.DisposeAsync();
        _releaseHttp.Dispose();
        await _answers.DisposeAsync();
        await _relay.DisposeAsync();
        await _ownerMachineCalls.DisposeAsync();
        await stopping;
        if (_boardMachines is not null) _topics.Unsubscribe(_boardMachines);
        if (_boardMirror is not null) await _boardMirror.DisposeAsync();
        await _board.DisposeAsync();
        await _gitOperations.DisposeAsync();
        _hostStop.Dispose();
        // Before the remote, so no probe is still out on it.
        if (_agentCwdBridge is not null) await _agentCwdBridge.DisposeAsync();
        await _providerRuntimeSubscriptions.DisposeAsync();
        await _routedTerminals.DisposeAsync();
        await _signInRelay.DisposeAsync();
        await _connections.DisposeAsync();
        await _machinesFeature.DisposeAsync();
        await _terminals.DisposeAsync();
        await _helperCards.DisposeAsync();
        await _sessions.DisposeAsync();
        if (_agentCwd is not null) await _agentCwd.DisposeAsync();
        if (_branches is not null) await _branches.DisposeAsync();
        // After the sessions, so a stop's cancel fails fast; before the database, which a write still finishing needs.
        await _work.DisposeAsync();
        _cliHttp.Dispose();
        _agentsTranscript?.Dispose();
        _hub.Dispose();
        _activity.Hold(false);
        _db.Dispose();
        _homeLock.Dispose();
    }
}
