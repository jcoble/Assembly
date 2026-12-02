using Assembly.Application.Common;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Security;
using Assembly.Application.Common.Topics;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Terminal;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Agents.OpenAi;
using Assembly.Infrastructure.Assistance;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Fonts;
using Assembly.Infrastructure.Helper;
using Assembly.Infrastructure.Remote;
using Assembly.Infrastructure.Resources;
using Assembly.Infrastructure.Security;
using Assembly.Infrastructure.SourceIntelligence;
using Assembly.Infrastructure.Usage;

namespace Assembly.Desktop.Serve;

/// <summary>Composes and disposes desktop auxiliary features (fonts, helper, source intelligence, usage, assistance, resources).</summary>
internal sealed class DesktopSettingsFeatures : IAsyncDisposable
{
    private readonly string _home;
    private readonly IAppDatabase _db;
    private readonly TextWriter _log;
    private readonly InstalledFontsFeature _fonts;
    private readonly HelperSecretStore _helperSecrets;
    private readonly OsSecretStore _providerSecrets;
    private readonly HelperFeature _helper;
    private readonly UsageFeature _usage;
    private readonly AssistanceFeature _assistance;
    private SourceIntelligenceFeature? _sourceIntelligence;
    private ResourcesFeature? _resources;

    public IUtilityModel UtilityModel => _helper;
    public ISecretStore ProviderSecrets => _providerSecrets;
    public OpenAiSessionStore OpenAiSessions { get; }

    public IFeature[] All
    {
        get
        {
            var list = new List<IFeature>(6) { _fonts, _helper, _usage, _assistance };
            if (_sourceIntelligence is { } si) list.Add(si);
            if (_resources is { } res) list.Add(res);
            return [.. list];
        }
    }

    public DesktopSettingsFeatures(
        string home,
        IAppDatabase db,
        IAgentLauncher launcher,
        AgentsFile? agentsFile,
        HttpClient http,
        CancellationToken hostStop,
        TextWriter log)
    {
        _home = home;
        _db = db;
        _log = log;
        _fonts = new InstalledFontsFeature(TimeProvider.System);
        var secretsPath = Path.Combine(home, "secrets", "helper-keys.json");
        _helperSecrets = new HelperSecretStore(secretsPath, TimeProvider.System, HelperSecretStore.ShouldUseOsKeyring(home));
        var providerSecretsPath = Path.Combine(home, "secrets", "provider-keys.json");
        _providerSecrets = new OsSecretStore(providerSecretsPath, TimeProvider.System, OsSecretStore.ShouldUseOsKeyring(home));
        OpenAiSessions = new OpenAiSessionStore(home);
        var adapterLauncher = launcher as AdapterLauncher;
        adapterLauncher?.BindOpenAiRuntime(_providerSecrets, home, http, TimeProvider.System);
        Func<AgentDescriptor, string, IPermissionPolicy, IAgentLink> startUtility = adapterLauncher is not null
            ? (descriptor, temp, policy) => adapterLauncher.CreateLink(descriptor, temp, policy)
            : (descriptor, temp, policy) => AgentConnection.Start(descriptor.ToCommand(temp), policy, TranscriptLog.Discard());
        Func<IReadOnlyList<AgentDescriptor>> readAgents = () => agentsFile is { } configured ? configured : launcher.Agents;
        _helper = new HelperFeature(
            db,
            readAgents,
            _helperSecrets,
            http,
            TimeProvider.System,
            hostStop,
            (agentId, model, prompt, ct) =>
                new HelperCliRunner(readAgents(), TimeProvider.System, log, startUtility).RunAsync(agentId, model, prompt, ct));
        _usage = new UsageFeature(db, http, readAgents, TimeProvider.System);
        _assistance = new AssistanceFeature(db, _helper, TimeProvider.System, hostStop);
    }

    public void AttachRuntime(TerminalHost terminals, SessionRegistry sessions, BackgroundWork work)
    {
        _resources?.Dispose();
        _resources = new ResourcesFeature(_db, terminals, sessions, work, TimeProvider.System, _home);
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
        _resources?.Dispose();
        _usage.Dispose();
        _fonts.Dispose();
        _providerSecrets.Dispose();
        _helperSecrets.Dispose();
    }
}
