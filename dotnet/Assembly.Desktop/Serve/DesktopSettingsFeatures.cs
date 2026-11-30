using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Topics;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Fonts;
using Assembly.Infrastructure.Helper;
using Assembly.Infrastructure.Remote;
using Assembly.Infrastructure.SourceIntelligence;

namespace Assembly.Desktop.Serve;

/// <summary>Composes and disposes the desktop settings auxiliary features (fonts, helper, source intelligence).</summary>
internal sealed class DesktopSettingsFeatures : IAsyncDisposable
{
    private readonly IAppDatabase _db;
    private readonly TextWriter _log;
    private readonly InstalledFontsFeature _fonts;
    private readonly HelperSecretStore _helperSecrets;
    private readonly HelperFeature _helper;
    private SourceIntelligenceFeature? _sourceIntelligence;

    public IUtilityModel UtilityModel => _helper;

    public IFeature[] All => _sourceIntelligence is { } si
        ? [_fonts, _helper, si]
        : [_fonts, _helper];

    public DesktopSettingsFeatures(
        string home,
        IAppDatabase db,
        IAgentLauncher launcher,
        AgentsFile? agentsFile,
        HttpClient http,
        CancellationToken hostStop,
        TextWriter log)
    {
        _db = db;
        _log = log;
        _fonts = new InstalledFontsFeature(TimeProvider.System);
        var secretsPath = Path.Combine(home, "secrets", "helper-keys.json");
        _helperSecrets = new HelperSecretStore(secretsPath, TimeProvider.System, HelperSecretStore.ShouldUseOsKeyring(home));
        Func<IReadOnlyList<AgentDescriptor>> readAgents = () => agentsFile is { } configured ? configured : launcher.Agents;
        _helper = new HelperFeature(
            db,
            readAgents,
            _helperSecrets,
            http,
            TimeProvider.System,
            hostStop,
            (agentId, model, prompt, ct) =>
                new HelperCliRunner(readAgents(), TimeProvider.System, log).RunAsync(agentId, model, prompt, ct));
    }

    public void BindSourceIntelligence(
        ITopics topics,
        SessionStore sessions,
        MachineForward forward,
        RemoteConnections connections)
    {
        _sourceIntelligence = new SourceIntelligenceFeature(
            _db,
            topics: topics,
            sessions: sessions,
            forward: forward,
            connections: connections,
            log: _log);
    }

    public async ValueTask DisposeAsync()
    {
        if (_sourceIntelligence is not null)
            await _sourceIntelligence.DisposeAsync();
        _fonts.Dispose();
        _helperSecrets.Dispose();
    }
}
