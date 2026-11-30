using System.Collections.Concurrent;
using System.Text;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.Terminal;

namespace Assembly.Infrastructure.Resources;

/// <summary>
/// Workspace disk usage measurement, bounded explicit-root disk scanning with immediate cooperative
/// cancellation, and strictly contained build/cache reclaim &amp; workspace cleanup.
/// Never touches live user data, symlinks, filesystem root, user home, or Assembly's app data folder.
/// </summary>
internal sealed partial class ResourceDiskService
{
    private const int DiscoveryMaxDepth = 4;
    private const int MeasureMaxDepth = 24;
    private const int MeasureMaxEntries = 400_000;
    private const long CacheTtlMs = 300_000;

    private static readonly HashSet<string> SearchStopFolders = new(StringComparer.Ordinal)
    {
        "node_modules", "target", ".git", ".build", "DerivedData", ".venv"
    };

    private static readonly HashSet<string> AllowedCleanupKinds = new(StringComparer.Ordinal)
    {
        "worktree", "build-output", "dependency-cache", "agent-data"
    };

    private static readonly HashSet<string> SafeBuildOutputFolders = new(StringComparer.Ordinal)
    {
        "bin", "obj", "dist", "build", ".next", ".nuxt", ".svelte-kit",
        ".turbo", ".build", "DerivedData", "out", ".output", ".parcel-cache", "coverage"
    };

    private static readonly HashSet<string> SafeDependencyCacheFolders = new(StringComparer.Ordinal)
    {
        "node_modules", ".venv", "venv", ".cache", "__pycache__", ".pytest_cache",
        ".mypy_cache", ".ruff_cache", ".tox", ".gradle", ".pnpm-store", ".yarn"
    };

    private static readonly HashSet<string> SafeAgentDataFolders = new(StringComparer.Ordinal)
    {
        ".assembly", ".claude", ".codex", ".agent", ".cursor"
    };

    private static readonly (string RelativePath, string Label)[] TranscriptStorePaths =
    [
        (".claude/projects", ".claude/projects"),
        (".codex/sessions", ".codex/sessions"),
        (".codex/archived_sessions", ".codex/archived_sessions")
    ];

    private readonly IAppDatabase _db;
    private readonly TerminalHost? _terminals;
    private readonly IResourceProcessSystem _system;
    private readonly TimeProvider _time;
    private readonly string _appHome;
    private readonly string _userHome;
    private readonly Func<CancellationToken, IReadOnlyList<string>>? _extraAuthorizedRoots;
    private readonly Action<string>? _onScanStep;
    private readonly ConcurrentDictionary<string, DiskUsageSectionDto> _sectionCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _activeScans = new(StringComparer.Ordinal);
    private readonly Lock _scanGate = new();
    private long _diskScanGeneration;

    public ResourceDiskService(
        IAppDatabase db,
        TerminalHost? terminals,
        IResourceProcessSystem system,
        TimeProvider time,
        string appHome,
        string? userHome = null,
        Func<CancellationToken, IReadOnlyList<string>>? extraAuthorizedRoots = null,
        Action<string>? onScanStep = null)
    {
        _db = db;
        _terminals = terminals;
        _system = system;
        _time = time;
        _appHome = ResolveRealPath(appHome, rejectNonSystemSymlinks: false, "");
        _userHome = ResolveRealPath(userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), rejectNonSystemSymlinks: false, "");
        _extraAuthorizedRoots = extraAuthorizedRoots;
        _onScanStep = onScanStep;
    }

    internal async Task<DiskUsageReportDto> ReadDiskUsageAsync(bool refresh, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var roots = await DiscoverWorkspaceRootsAsync(ct);
        var sections = new List<DiskUsageSectionDto>(roots.Count + 1);

        foreach (var (rootPath, label) in roots)
        {
            ct.ThrowIfCancellationRequested();
            if (!refresh &&
                _sectionCache.TryGetValue(rootPath, out var cached) &&
                nowMs - cached.MeasuredAtMs <= CacheTtlMs)
            {
                sections.Add(cached);
                continue;
            }

            var measured = await MeasureWorkspaceSectionAsync(rootPath, label, nowMs, ct);
            _sectionCache[rootPath] = measured;
            sections.Add(measured);
        }

        var appStoreSection = MeasureAppStoresSection(nowMs, ct);
        if (appStoreSection.Entries.Count > 0)
            sections.Add(appStoreSection);

        long totalBytes = 0;
        foreach (var section in sections) totalBytes += section.Bytes;
        return new DiskUsageReportDto(nowMs, totalBytes, sections);
    }

    internal async Task<DiskReclaimReceiptDto> ReclaimDiskEntryAsync(DiskReclaimArgs args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var category = args.Category?.Trim() ?? "";
        if (category is not ("cargo-target" or "node-modules"))
            throw new CallFailed($"Category '{category}' is protected and cannot be reclaimed.", "protected_category");

        var canonical = ValidateDirectoryForDeletion(args.Path);
        var authorizedRoots = await CollectAuthorizedContainmentRootsAsync(ct);
        if (!IsStrictlyContainedInAnyRoot(canonical, authorizedRoots))
            throw new CallFailed("Path is outside authorized workspace roots and cannot be reclaimed.", "path_outside_workspace");

        var leaf = Path.GetFileName(canonical);
        var parent = Path.GetDirectoryName(canonical);
        var hasCargoManifest = !string.IsNullOrWhiteSpace(parent) && File.Exists(Path.Combine(parent, "Cargo.toml"));
        var matchedCategory = CategorizeWorkspaceFolder(leaf, hasCargoManifest);
        if (!string.Equals(matchedCategory, category, StringComparison.Ordinal))
            throw new CallFailed($"Folder '{leaf}' does not match reclaimable category '{category}'.", "category_mismatch");

        var (reclaimedBytes, _) = MeasureDirectory(canonical, MeasureMaxDepth, MeasureMaxEntries, ct);
        ct.ThrowIfCancellationRequested();

        EnsureNoSymlinkPath(canonical, "Symlink directories are never removed.");
        Directory.Delete(canonical, recursive: true);
        _sectionCache.Clear();

        return new DiskReclaimReceiptDto(
            Action: "reclaim-resource-disk-entry",
            Path: canonical,
            Category: category,
            ListedBytes: Math.Max(0, args.ExpectedBytes),
            ReclaimedBytes: reclaimedBytes,
            Message: $"Removed {canonical}. A build or install will put it back.");
    }

    internal static string StableEntryId(string repositoryId, string workspaceId, string canonicalPath)
    {
        var payload = $"{repositoryId}\0{workspaceId}\0{canonicalPath}";
        var bytes = Encoding.UTF8.GetBytes(payload);
        ulong hash = 14695981039346656037UL;
        foreach (var b in bytes)
        {
            hash ^= b;
            hash *= 1099511628211UL;
        }
        return $"disk-{hash:x16}";
    }

    private async Task<IReadOnlyList<(string RootPath, string Label)>> DiscoverWorkspaceRootsAsync(CancellationToken ct)
    {
        var candidates = await CollectRawAuthorizedRootsAsync(ct);
        var byRoot = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(raw)) continue;
            var root = raw;
            var gitTop = (await _system.RunGitAsync(raw, ["rev-parse", "--show-toplevel"], ct))?.Trim();
            if (!string.IsNullOrWhiteSpace(gitTop) && Directory.Exists(gitTop))
                root = NormalizeDirPath(gitTop);

            if (IsForbiddenRoot(root)) continue;
            var label = Path.GetFileName(root);
            if (string.IsNullOrWhiteSpace(label)) label = root;
            byRoot.TryAdd(root, label);
        }

        return byRoot
            .OrderBy(pair => pair.Value, StringComparer.OrdinalIgnoreCase)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => (pair.Key, pair.Value))
            .ToArray();
    }

    private async Task<List<string>> CollectRawAuthorizedRootsAsync(CancellationToken ct)
    {
        var roots = new HashSet<string>(StringComparer.Ordinal);
        if (TableExists("projects", ct))
        {
            foreach (var p in _db.Query(
                "SELECT root_path FROM projects WHERE machine = 'local' AND removed_at IS NULL",
                row => row.Text(0),
                ct))
            {
                var n = ResolveRealPath(p, rejectNonSystemSymlinks: false, "");
                if (n.Length > 0 && !IsForbiddenRoot(n)) roots.Add(n);
            }
        }
        if (TableExists("engine_session", ct))
        {
            foreach (var p in _db.Query(
                "SELECT folder FROM engine_session WHERE holder = 'local' AND state <> 'foreign'",
                row => row.Text(0),
                ct))
            {
                var n = ResolveRealPath(p, rejectNonSystemSymlinks: false, "");
                if (n.Length > 0 && !IsForbiddenRoot(n)) roots.Add(n);
            }
        }
        if (_terminals is not null)
        {
            foreach (var t in _terminals.List())
            {
                var n = ResolveRealPath(t.Cwd, rejectNonSystemSymlinks: false, "");
                if (n.Length > 0 && !IsForbiddenRoot(n)) roots.Add(n);
            }
        }
        if (_extraAuthorizedRoots is not null)
        {
            foreach (var extra in _extraAuthorizedRoots(ct))
            {
                var n = ResolveRealPath(extra, rejectNonSystemSymlinks: false, "");
                if (n.Length > 0 && !IsForbiddenRoot(n)) roots.Add(n);
            }
        }
        await Task.CompletedTask;
        return [.. roots];
    }

    private async Task<List<string>> CollectAuthorizedContainmentRootsAsync(CancellationToken ct)
    {
        var raw = await CollectRawAuthorizedRootsAsync(ct);
        var expanded = new HashSet<string>(raw, StringComparer.Ordinal);
        foreach (var root in raw)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(root)) continue;
            var porcelain = await _system.RunGitAsync(root, ["worktree", "list", "--porcelain"], ct);
            if (string.IsNullOrWhiteSpace(porcelain)) continue;
            foreach (var line in porcelain.Split('\n'))
            {
                if (!line.StartsWith("worktree ", StringComparison.Ordinal)) continue;
                var wt = ResolveRealPath(line["worktree ".Length..].Trim(), rejectNonSystemSymlinks: false, "");
                if (wt.Length > 0 && !IsForbiddenRoot(wt)) expanded.Add(wt);
            }
        }
        return [.. expanded];
    }

    private async Task<DiskUsageSectionDto> MeasureWorkspaceSectionAsync(
        string rootPath,
        string label,
        long nowMs,
        CancellationToken ct)
    {
        var entries = new List<DiskUsageEntryDto>();
        FindWorkspaceDiskFolders(rootPath, rootPath, depth: 0, entries, ct);

        var porcelain = await _system.RunGitAsync(rootPath, ["worktree", "list", "--porcelain"], ct);
        if (!string.IsNullOrWhiteSpace(porcelain))
        {
            foreach (var line in porcelain.Split('\n'))
            {
                ct.ThrowIfCancellationRequested();
                if (!line.StartsWith("worktree ", StringComparison.Ordinal)) continue;
                var wtPath = NormalizeDirPath(line["worktree ".Length..].Trim());
                if (wtPath.Length == 0 || string.Equals(wtPath, rootPath, StringComparison.Ordinal) || !Directory.Exists(wtPath))
                    continue;
                var (bytes, truncated) = MeasureDirectory(wtPath, MeasureMaxDepth, MeasureMaxEntries, ct);
                entries.Add(new DiskUsageEntryDto(
                    Id: StableEntryId("disk", "worktree", wtPath),
                    Label: Path.GetFileName(wtPath),
                    Path: wtPath,
                    Category: "worktree",
                    CategoryLabel: "Extra checkout",
                    Bytes: bytes,
                    Reclaimable: false,
                    Truncated: truncated));
            }
        }

        entries.Sort((a, b) =>
        {
            var cmp = b.Bytes.CompareTo(a.Bytes);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Path, b.Path);
        });

        long sectionBytes = 0;
        foreach (var entry in entries) sectionBytes += entry.Bytes;
        return new DiskUsageSectionDto(
            Id: StableEntryId("section", label, rootPath),
            Label: label,
            Root: rootPath,
            Bytes: sectionBytes,
            MeasuredAtMs: nowMs,
            Entries: entries);
    }

    private void FindWorkspaceDiskFolders(
        string workspaceRoot,
        string currentDir,
        int depth,
        List<DiskUsageEntryDto> entries,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (depth > DiscoveryMaxDepth) return;

        var hasCargoManifest = File.Exists(Path.Combine(currentDir, "Cargo.toml"));
        IEnumerable<string> subdirs;
        try { subdirs = Directory.EnumerateDirectories(currentDir); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }

        foreach (var dir in subdirs)
        {
            ct.ThrowIfCancellationRequested();
            if (IsSymlink(dir)) continue;
            var name = Path.GetFileName(dir);
            if (CategorizeWorkspaceFolder(name, hasCargoManifest) is { } category)
            {
                var (bytes, truncated) = MeasureDirectory(dir, MeasureMaxDepth, MeasureMaxEntries, ct);
                var relative = Path.GetRelativePath(workspaceRoot, dir);
                var (categoryLabel, reclaimable) = category switch
                {
                    "cargo-target" => ("Rust build output", true),
                    "node-modules" => ("Installed dependencies", true),
                    _ => ("Repository history", false)
                };
                entries.Add(new DiskUsageEntryDto(
                    Id: StableEntryId("disk", category, dir),
                    Label: relative,
                    Path: dir,
                    Category: category,
                    CategoryLabel: categoryLabel,
                    Bytes: bytes,
                    Reclaimable: reclaimable,
                    Truncated: truncated));
                continue;
            }
            if (SearchStopFolders.Contains(name)) continue;
            FindWorkspaceDiskFolders(workspaceRoot, dir, depth + 1, entries, ct);
        }
    }

    private DiskUsageSectionDto MeasureAppStoresSection(long nowMs, CancellationToken ct)
    {
        var entries = new List<DiskUsageEntryDto>();
        if (!string.IsNullOrWhiteSpace(_userHome))
        {
            foreach (var (rel, label) in TranscriptStorePaths)
            {
                ct.ThrowIfCancellationRequested();
                var full = Path.Combine(_userHome, rel);
                if (!Directory.Exists(full) || IsSymlink(full)) continue;
                var (bytes, truncated) = MeasureDirectory(full, MeasureMaxDepth, MeasureMaxEntries, ct);
                entries.Add(new DiskUsageEntryDto(
                    Id: StableEntryId("app-stores", "transcript-store", full),
                    Label: label,
                    Path: full,
                    Category: "transcript-store",
                    CategoryLabel: "Provider transcripts",
                    Bytes: bytes,
                    Reclaimable: false,
                    Truncated: truncated));
            }
        }

        var dbFile = Path.Combine(_appHome, "assembly.db");
        if (File.Exists(dbFile) && !IsSymlink(dbFile))
        {
            var size = new FileInfo(dbFile).Length;
            entries.Add(new DiskUsageEntryDto(
                Id: StableEntryId("app-stores", "usage-store", dbFile),
                Label: "assembly.db",
                Path: dbFile,
                Category: "usage-store",
                CategoryLabel: "Assembly database",
                Bytes: size,
                Reclaimable: false,
                Truncated: false));
        }

        entries.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        long total = 0;
        foreach (var entry in entries) total += entry.Bytes;
        return new DiskUsageSectionDto("app-stores", "App stores", "", total, nowMs, entries);
    }

    private bool TableExists(string name, CancellationToken ct) =>
        _db.QueryFirst(
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name",
            row => row.Long(0),
            ct,
            new SqlArg("$name", name)) > 0;
}
