using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;

namespace Assembly.Infrastructure.Remote;

internal sealed partial class RemoteConnections
{
    internal SavedMachine? SavedProfile(string name, CancellationToken ct) => _store.Get(name, ct);

    internal event Action<string>? MachineReady;

    internal event Action<string>? MachineDisconnected;

    /// <summary>
    /// Resolves either an engine machine ID or a saved remote profile name to its canonical engine machine ID,
    /// saved profile, and currently active connection (if connected).
    /// </summary>
    internal bool TryResolveRemote(IAppDatabase db, string machineOrName, CancellationToken ct,
        out string engineMachine, out string routeName, out SavedMachine profile, out RemoteMachine? remote)
    {
        engineMachine = "";
        routeName = "";
        profile = null!;
        remote = null;
        if (string.IsNullOrWhiteSpace(machineOrName)) return false;

        var resolvedName = db.QueryFirst("SELECT name FROM engine_mirror WHERE machine=$machine AND state<>'retired'",
            row => row.Text(0), ct, new SqlArg("$machine", machineOrName));
        if (resolvedName is not null)
        {
            var saved = _store.Get(resolvedName, ct);
            if (saved is null) return false;
            engineMachine = machineOrName;
            routeName = resolvedName;
            profile = saved;
            remote = _active.TryGetValue(resolvedName, out var active) ? active.Machine : null;
            return true;
        }

        var directProfile = _store.Get(machineOrName, ct);
        if (directProfile is null) return false;
        var resolvedEngine = db.QueryFirst(
            "SELECT machine FROM engine_mirror WHERE name=$name AND state<>'retired' ORDER BY generation DESC LIMIT 1",
            row => row.Text(0), ct, new SqlArg("$name", machineOrName));
        engineMachine = resolvedEngine ?? machineOrName;
        routeName = machineOrName;
        profile = directProfile;
        remote = _active.TryGetValue(machineOrName, out var connected) ? connected.Machine : null;
        return true;
    }
}
