using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.GitHub;
using Assembly.Application.Common.Security;
using Assembly.Application.Features.GitHub;
using Assembly.Infrastructure.GitHub;
using Assembly.Infrastructure.Helper;
using Assembly.Infrastructure.Security;

namespace Assembly.Desktop.Serve;

/// <summary>Composes and disposes Desktop's GitHub OAuth sign-in, secret storage, and HTTP API client.</summary>
internal sealed class DesktopGitHub : IAsyncDisposable
{
    private readonly IDisposable? _ownedSecrets;
    private readonly GitHubCalls _calls;

    public IFeature Feature => _calls;
    public IGitHubApi Api { get; }
    public IGitHubGitTokenProvider GitTokenProvider { get; }

    public DesktopGitHub(string home, IAppDatabase db, HttpClient http)
    {
        var useKeyring = HelperSecretStore.ShouldUseOsKeyring(home);
        ISecretStore secrets;
        if (OperatingSystem.IsMacOS() && useKeyring)
        {
            secrets = new MacKeychain();
        }
        else
        {
            var store = new HelperSecretStore(Path.Combine(home, "secrets", "github-tokens.json"), TimeProvider.System, useKeyring);
            _ownedSecrets = store;
            secrets = store;
        }
        var client = new GitHubHttpClient(http);
        var settings = new GitHubSettings(db, secrets, client);
        client.Bind(settings);
        var oauth = new GitHubOAuth(http, settings, TimeProvider.System);
        _calls = new GitHubCalls(settings, oauth);
        Api = client;
        GitTokenProvider = new GitHubSettingsGitTokenProvider(settings);
    }

    public async ValueTask DisposeAsync()
    {
        await _calls.DisposeAsync();
        _ownedSecrets?.Dispose();
    }
}
