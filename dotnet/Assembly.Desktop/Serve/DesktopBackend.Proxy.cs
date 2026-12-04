using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.Preferences;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Remote;
using Assembly.Infrastructure.Remote.Forwarding;

namespace Assembly.Desktop.Serve;

public sealed partial class DesktopBackend
{
    private UsProxyCoordinator? _usProxy;

    private static (UsProxyCoordinator Coordinator, IFeature Feature) CreateUsProxy(
        string localMachine,
        PreferenceStore preferences,
        RemoteConnections connections,
        IAppDatabase db,
        MachineForward machineForward,
        TextWriter log)
    {
        var coordinator = new UsProxyCoordinator(localMachine, preferences, connections, db, machineForward, log);
        var feature = new ProviderProxyCalls(registry: null, coordinator: coordinator);
        return (coordinator, feature);
    }

    private async ValueTask DisposeUsProxyAsync()
    {
        if (_usProxy is { } proxy)
        {
            _usProxy = null;
            await proxy.DisposeAsync();
        }
    }
}
