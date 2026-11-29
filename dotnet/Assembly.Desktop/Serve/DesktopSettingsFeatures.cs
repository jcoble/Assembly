using System.Text.Json;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Fonts;
using Assembly.Infrastructure.Helper;
using Assembly.Infrastructure.SourceIntelligence;

namespace Assembly.Desktop.Serve;

/// <summary>Composes and disposes the desktop settings auxiliary features (fonts, helper, source intelligence).</summary>
internal sealed class DesktopSettingsFeatures : IDisposable
{
    private readonly InstalledFontsFeature _fonts;
    private readonly HelperSecretStore _helperSecrets;

    public IFeature[] All { get; }
    public IUtilityModel UtilityModel { get; }

    public DesktopSettingsFeatures(
        string home,
        IAppDatabase db,
        IAgentLauncher launcher,
        AgentsFile? agentsFile,
        HttpClient http,
        CancellationToken hostStop,
        TextWriter log)
    {
        _fonts = new InstalledFontsFeature(TimeProvider.System);
        var secretsPath = Path.Combine(home, "secrets", "helper-keys.json");
        _helperSecrets = new HelperSecretStore(secretsPath, TimeProvider.System, HelperSecretStore.ShouldUseOsKeyring(home));
        Func<IReadOnlyList<AgentDescriptor>> readAgents = () => agentsFile is { } configured ? configured : launcher.Agents;
        var helper = new HelperFeature(
            db,
            readAgents,
            _helperSecrets,
            http,
            TimeProvider.System,
            hostStop,
            (agentId, prompt, ct) =>
            {
                var prefJson = JsonSerializer.Serialize(agentId, HelperJson.Default.String);
                return new AcpUtilityModel(readAgents(), () => prefJson, TimeProvider.System, log).CompleteAsync(prompt, ct);
            });
        UtilityModel = helper;
        var sourceIntelligence = new SourceIntelligenceFeature(db);
        All = [_fonts, helper, sourceIntelligence];
    }

    public void Dispose()
    {
        _fonts.Dispose();
        _helperSecrets.Dispose();
    }
}
