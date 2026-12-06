using Assembly.Application.Common.Calls;

namespace Assembly.Infrastructure.Chat.Files;

internal sealed class FileObservations
{
    private sealed class Observation(string connection, DirectoryGeneration.Lease lease)
    {
        public string Connection { get; } = connection;
        public DirectoryGeneration.Lease Lease { get; } = lease;
        public CancellationTokenRegistration Registration;
    }

    private readonly object gate = new();
    private readonly Dictionary<string, Observation> observations = [];

    internal int ActiveCount { get { lock (gate) return observations.Count; } }

    public ObservedRoot Observe(string root, string connection, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var lease = DirectoryGeneration.Shared.Observe(root);
        var id = Guid.NewGuid().ToString("N");
        var observation = new Observation(connection, lease);
        lock (gate) observations.Add(id, observation);
        var registration = ct.Register(() => Release(id, connection));
        var stillActive = false;
        lock (gate)
        {
            if (observations.ContainsKey(id))
            {
                observation.Registration = registration;
                stillActive = true;
            }
        }
        if (!stillActive) registration.Unregister();
        return new ObservedRoot(id, lease.Generation);
    }

    public bool Release(string id, string connection)
    {
        Observation? observation;
        CancellationTokenRegistration registration;
        lock (gate)
        {
            if (!observations.TryGetValue(id, out observation) || observation.Connection != connection) return false;
            observations.Remove(id);
            registration = observation.Registration;
            observation.Registration = default;
        }
        registration.Unregister();
        observation.Lease.Dispose();
        return true;
    }

    public void Close(string connection)
    {
        string[] ids;
        lock (gate) ids = observations.Where(item => item.Value.Connection == connection).Select(item => item.Key).ToArray();
        foreach (var id in ids) Release(id, connection);
    }
}

internal sealed record ObserveRoot(string? Session, string? RelayScope = null, ExpectedSource? ExpectedSource = null, FileOwnership? ExpectedOwner = null, PathTarget? Target = null);
internal sealed record UnobserveRoot(string Lease, string? RelayScope = null, ExpectedSource? ExpectedSource = null, FileOwnership? ExpectedOwner = null);
internal sealed record ObservedRoot(string Lease, string Generation);
internal sealed record UnobservedRoot(bool Released);
