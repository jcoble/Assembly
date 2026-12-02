namespace Assembly.Infrastructure.Chat.Files;

/// <summary>One watcher per actively browsed root, released by its last view/query lease.</summary>
public sealed class DirectoryGeneration
{
    public static DirectoryGeneration Shared { get; } = new();
    private readonly object gate = new();
    private readonly Dictionary<string, Root> roots = new(StringComparer.Ordinal);
    internal int ActiveWatcherCount { get { lock (gate) return roots.Count; } }
    internal int ActiveLeaseCount { get { lock (gate) return roots.Values.Sum(root => root.Leases); } }
    internal bool IsWatching(string root)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        lock (gate) return roots.ContainsKey(normalized);
    }
    internal sealed class Root(string id, FileSystemWatcher watcher)
    {
        public readonly string Id = id;
        public readonly FileSystemWatcher Watcher = watcher;
        public long Version;
        public int Leases;
        public TaskCompletionSource Changed = NewSignal();
        public string Generation => Id + ":" + Version.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Lease Observe(string root)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        lock (gate)
        {
            if (!roots.TryGetValue(root, out var entry))
            {
                var watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                entry = new Root(Guid.NewGuid().ToString("N"), watcher);
                var captured = entry;
                watcher.Changed += (_, args) => { if (!IsGitInternalPath(args.Name, includeGitDirectory: true)) Advance(root, captured); };
                watcher.Created += (_, args) => { if (!IsGitInternalPath(args.Name, includeGitDirectory: false)) Advance(root, captured); };
                watcher.Deleted += (_, args) => { if (!IsGitInternalPath(args.Name, includeGitDirectory: false)) Advance(root, captured); };
                watcher.Renamed += (_, args) => { if (!IsGitInternalPath(args.OldName, includeGitDirectory: false) || !IsGitInternalPath(args.Name, includeGitDirectory: false)) Advance(root, captured); };
                watcher.Error += (_, _) => Advance(root, captured);
                roots.Add(root, entry);
                try { watcher.EnableRaisingEvents = true; }
                catch { roots.Remove(root); watcher.Dispose(); throw; }
            }
            entry.Leases++;
            return new Lease(this, root, entry);
        }
    }

    /// <summary>
    /// Internal files inside a <c>.git/</c> directory (for example <c>.git/objects/maintenance.lock</c> from detached
    /// <c>git maintenance run --auto</c> or <c>.git/index.lock</c>) are excluded from file listings/searches and must not
    /// invalidate active cursors. Creation/removal of the <c>.git</c> entry itself still advances generation.
    /// </summary>
    internal static bool IsGitInternalPath(string? relativePath, bool includeGitDirectory = false)
    {
        if (string.IsNullOrEmpty(relativePath)) return false;
        var span = relativePath.AsSpan();
        while (span.Length > 0)
        {
            var sep = span.IndexOfAny('/', '\\');
            if (sep < 0) return includeGitDirectory && span.Equals(".git", StringComparison.Ordinal);
            if (span[..sep].Equals(".git", StringComparison.Ordinal)) return true;
            span = span[(sep + 1)..];
        }
        return false;
    }

    private void Advance(string root, Root captured)
    {
        TaskCompletionSource signal;
        lock (gate)
        {
            if (!roots.TryGetValue(root, out var current) || current != captured) return;
            captured.Version++;
            signal = captured.Changed;
            captured.Changed = NewSignal();
        }
        signal.TrySetResult();
    }

    public sealed class Lease : IDisposable
    {
        private readonly DirectoryGeneration owner;
        private readonly string path;
        private readonly Root root;
        private int disposed;
        internal Lease(DirectoryGeneration owner, string path, Root root) => (this.owner, this.path, this.root) = (owner, path, root);
        public string Generation { get { lock (owner.gate) return root.Generation; } }
        public Task ChangedAsync(string generation, CancellationToken ct)
        {
            lock (owner.gate) return generation != root.Generation ? Task.CompletedTask : root.Changed.Task.WaitAsync(ct);
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            var last = false;
            lock (owner.gate)
            {
                if (--root.Leases == 0) { owner.roots.Remove(path); last = true; }
            }
            if (last) { root.Watcher.Dispose(); root.Changed.TrySetCanceled(); }
        }
    }
}
