using Assembly.Application.Common.Calls;

namespace Assembly.Infrastructure.Resources;

internal sealed partial class ResourceDiskService
{
    internal void CancelAllScans()
    {
        Interlocked.Increment(ref _diskScanGeneration);
        List<CancellationTokenSource> toCancel;
        lock (_scanGate)
        {
            toCancel = [.. _activeScans.Values];
            _activeScans.Clear();
        }
        foreach (var cts in toCancel)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    internal void CancelForConnection(string connection)
    {
        CancellationTokenSource? active;
        lock (_scanGate)
        {
            _activeScans.Remove(connection, out active);
        }
        if (active is null) return;
        try { active.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal async Task<DiskScanReportDto> ReadDiskScanAsync(
        ReadDiskScanArgs args,
        string connection,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var roots = args.Roots ?? [];
        var maxDepth = Math.Clamp(args.MaxDepth ?? 3, 1, 8);
        var maxEntries = Math.Clamp(args.MaxEntries ?? 2_000, 1, 10_000);

        var validatedRoots = new List<(ResourceDiskRootDto Root, string Canonical)>(roots.Count);
        foreach (var root in roots)
        {
            ct.ThrowIfCancellationRequested();
            validatedRoots.Add((root, ValidateScanRootPath(root.Path)));
        }

        var generation = Interlocked.Increment(ref _diskScanGeneration);
        using var localCancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        RegisterActiveScan(connection, localCancel);
        try
        {
            var token = localCancel.Token;
            var entries = new List<WorkspaceDiskEntryDto>(validatedRoots.Count);
            long scannedBytes = 0;
            long reclaimableTotal = 0;
            var totalVisited = 0;
            var truncated = false;

            foreach (var (root, canonical) in validatedRoots)
            {
                token.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _diskScanGeneration) != generation)
                    throw new OperationCanceledException("Disk scan cancelled.");

                var (bytes, rootTruncated, topItems) = ScanSingleRoot(canonical, maxDepth, maxEntries, ref totalVisited, token);
                if (rootTruncated) truncated = true;

                var isSafe = string.Equals(root.Protection, "safe-candidate", StringComparison.Ordinal);
                var reclaimable = isSafe ? bytes : 0;
                scannedBytes += bytes;
                reclaimableTotal += reclaimable;

                entries.Add(new WorkspaceDiskEntryDto(
                    Id: StableEntryId(root.RepositoryId, root.WorkspaceId, canonical),
                    RepositoryId: root.RepositoryId,
                    WorkspaceId: root.WorkspaceId,
                    Path: canonical,
                    Kind: root.Kind,
                    Bytes: bytes,
                    ReclaimableBytes: reclaimable,
                    Protection: root.Protection,
                    TopLevelItems: topItems));
            }

            if (Volatile.Read(ref _diskScanGeneration) != generation)
                throw new OperationCanceledException("Disk scan cancelled.");

            await Task.CompletedTask;
            return new DiskScanReportDto(
                CapturedAtMs: _time.GetUtcNow().ToUnixTimeMilliseconds(),
                Entries: entries,
                ScannedBytes: scannedBytes,
                ReclaimableBytes: reclaimableTotal,
                Truncated: truncated);
        }
        finally
        {
            ClearActiveScan(connection, localCancel);
        }
    }

    internal async Task<ResourceCleanupReceiptDto> CleanupWorkspaceDiskAsync(
        CleanupWorkspaceDiskArgs args,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!string.Equals(args.Protection, "safe-candidate", StringComparison.Ordinal))
            throw new CallFailed($"Entry protection '{args.Protection}' is not safe to clean up.", "protected_entry");
        if (!AllowedCleanupKinds.Contains(args.Kind ?? ""))
            throw new CallFailed($"Entry kind '{args.Kind}' cannot be cleaned up.", "unsupported_kind");

        var canonical = ValidateDirectoryForDeletion(args.Path);
        if (string.Equals(Path.GetFileName(canonical), ".git", StringComparison.Ordinal))
            throw new CallFailed("Repository .git directories cannot be removed.", "protected_entry");

        var authorizedRoots = await CollectAuthorizedContainmentRootsAsync(ct);
        if (!IsContainedOrExactWorktree(canonical, args.Kind!, authorizedRoots))
            throw new CallFailed("Cleanup path is outside authorized workspace roots.", "path_outside_workspace");

        var expectedId = StableEntryId(args.RepositoryId, args.WorkspaceId, canonical);
        if (!string.Equals(expectedId, args.ExpectedId, StringComparison.Ordinal))
            throw new CallFailed("Cleanup target identity does not match expectedId.", "id_mismatch");

        var maxDepth = Math.Clamp(args.MaxDepth ?? 3, 1, 8);
        var maxEntries = Math.Clamp(args.MaxEntries ?? 2_000, 1, 10_000);
        var visited = 0;
        var (beforeBytes, _, _) = ScanSingleRoot(canonical, maxDepth, maxEntries, ref visited, ct);
        if (beforeBytes != args.ExpectedBytes)
            throw new CallFailed(
                $"Folder size changed before cleanup (expected {args.ExpectedBytes} bytes, found {beforeBytes} bytes). Rescan and retry.",
                "size_changed");

        if (string.Equals(args.Kind, "worktree", StringComparison.Ordinal))
        {
            var repoRoot = await ResolveWorktreeRepoRootAsync(canonical, args.RepositoryRoot, ct)
                ?? throw new CallFailed("Could not verify owning Git repository for worktree removal.", "worktree_repo_unknown");
            if (string.Equals(NormalizeDirPath(repoRoot), canonical, StringComparison.Ordinal))
                throw new CallFailed("Refusing to remove the primary repository checkout.", "protected_entry");

            var removed = await _system.RunGitAsync(repoRoot, ["worktree", "remove", canonical], ct);
            if (removed is null)
                throw new CallFailed("Git refused to remove the worktree (it may be dirty, locked, or unmerged).", "worktree_remove_failed");
        }
        else
        {
            EnsureNotSymlinkDirectory(canonical);
            Directory.Delete(canonical, recursive: true);
        }

        _sectionCache.Clear();
        long afterBytes = 0;
        if (Directory.Exists(canonical))
        {
            var afterVisited = 0;
            (afterBytes, _, _) = ScanSingleRoot(canonical, maxDepth, maxEntries, ref afterVisited, ct);
        }

        var reclaimed = Math.Max(0, beforeBytes - afterBytes);
        return new ResourceCleanupReceiptDto(
            Action: "cleanup-workspace-disk-entry",
            EntryId: expectedId,
            Path: canonical,
            Protection: args.Protection,
            BeforeBytes: beforeBytes,
            AfterBytes: afterBytes,
            ReclaimedBytes: reclaimed,
            Message: $"Cleaned up {canonical} ({reclaimed} bytes reclaimed).");
    }

    private (long Bytes, bool Truncated, IReadOnlyList<WorkspaceDiskItemDto> TopLevelItems) ScanSingleRoot(
        string rootPath,
        int maxDepth,
        int maxEntries,
        ref int totalVisited,
        CancellationToken ct)
    {
        var topItems = new List<WorkspaceDiskItemDto>();
        var truncated = false;
        long totalBytes = 0;

        IEnumerable<string> children;
        try { children = Directory.EnumerateFileSystemEntries(rootPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (0, false, []);
        }

        foreach (var child in children)
        {
            ct.ThrowIfCancellationRequested();
            _onScanStep?.Invoke(child);
            if (totalVisited >= maxEntries)
            {
                truncated = true;
                break;
            }
            var (itemBytes, itemTruncated) = MeasureSubtree(child, depth: 1, maxDepth, maxEntries, ref totalVisited, ct);
            if (itemTruncated) truncated = true;
            totalBytes += itemBytes;
            topItems.Add(new WorkspaceDiskItemDto(Path.GetFileName(child), itemBytes));
        }

        topItems.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        if (topItems.Count > 12) topItems = topItems[..12];
        return (totalBytes, truncated, topItems);
    }

    private (long Bytes, bool Truncated) MeasureDirectory(string path, int maxDepth, int maxEntries, CancellationToken ct)
    {
        var visited = 0;
        return MeasureSubtree(path, depth: 0, maxDepth, maxEntries, ref visited, ct);
    }

    private (long Bytes, bool Truncated) MeasureSubtree(
        string path,
        int depth,
        int maxDepth,
        int maxEntries,
        ref int visited,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _onScanStep?.Invoke(path);
        if (visited >= maxEntries) return (0, true);
        visited++;

        FileAttributes attrs;
        try { attrs = File.GetAttributes(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return (0, false); }

        if ((attrs & FileAttributes.ReparsePoint) != 0) return (0, false);
        if ((attrs & FileAttributes.Directory) == 0)
        {
            try { return (new FileInfo(path).Length, false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return (0, false); }
        }

        if (depth >= maxDepth) return (0, true);

        long total = 0;
        var truncated = false;
        IEnumerable<string> entries;
        try { entries = Directory.EnumerateFileSystemEntries(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return (0, false); }

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (visited >= maxEntries) { truncated = true; break; }
            var (childBytes, childTrunc) = MeasureSubtree(entry, depth + 1, maxDepth, maxEntries, ref visited, ct);
            total += childBytes;
            if (childTrunc) truncated = true;
        }
        return (total, truncated);
    }

    private string ValidateScanRootPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Contains('\0') || HasParentTraversal(rawPath))
            throw new CallBadArguments("A valid absolute directory path without '..' segments is required.");
        if (!Path.IsPathFullyQualified(rawPath))
            throw new CallBadArguments("Disk scan root must be an absolute path.");
        if (!Directory.Exists(rawPath))
            throw new CallFailed($"Disk scan root does not exist: {rawPath}", "not_found");
        if (IsSymlink(rawPath))
            throw new CallFailed("Symlink scan roots are refused.", "symlink_refused");

        var canonical = NormalizeDirPath(rawPath);
        if (IsForbiddenRoot(canonical))
            throw new CallFailed($"Refusing to scan protected root path: {canonical}", "protected_root");
        return canonical;
    }

    private string ValidateDirectoryForDeletion(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Contains('\0') || HasParentTraversal(rawPath))
            throw new CallBadArguments("A valid absolute directory path without '..' segments is required.");
        if (!Path.IsPathFullyQualified(rawPath))
            throw new CallBadArguments("Target path must be absolute.");
        if (!Directory.Exists(rawPath))
            throw new CallFailed($"Directory does not exist: {rawPath}", "not_found");

        EnsureNotSymlinkDirectory(rawPath);
        var canonical = NormalizeDirPath(rawPath);
        if (IsForbiddenRoot(canonical))
            throw new CallFailed($"Refusing to delete protected directory: {canonical}", "protected_root");
        if (IsPathWithin(canonical, _appHome))
            throw new CallFailed("Refusing to delete inside Assembly application data.", "protected_root");
        return canonical;
    }

    private static void EnsureNotSymlinkDirectory(string path)
    {
        if (IsSymlink(path))
            throw new CallFailed("Symlink directories are never removed.", "symlink_refused");
        if (Directory.ResolveLinkTarget(path, returnFinalTarget: true) is not null)
            throw new CallFailed("Symlink directories are never removed.", "symlink_refused");
    }

    private bool IsForbiddenRoot(string normalizedPath) =>
        string.IsNullOrWhiteSpace(normalizedPath) ||
        normalizedPath == "/" ||
        string.Equals(normalizedPath, _userHome, StringComparison.Ordinal) ||
        string.Equals(normalizedPath, _appHome, StringComparison.Ordinal);

    private static bool IsStrictlyContainedInAnyRoot(string canonicalPath, IReadOnlyList<string> roots)
    {
        foreach (var root in roots)
        {
            if (string.Equals(canonicalPath, root, StringComparison.Ordinal)) continue;
            if (IsPathWithin(canonicalPath, root)) return true;
        }
        return false;
    }

    private static bool IsContainedOrExactWorktree(string canonicalPath, string kind, IReadOnlyList<string> roots)
    {
        foreach (var root in roots)
        {
            if (string.Equals(canonicalPath, root, StringComparison.Ordinal))
                return string.Equals(kind, "worktree", StringComparison.Ordinal);
            if (IsPathWithin(canonicalPath, root)) return true;
        }
        return false;
    }

    private static bool IsPathWithin(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(root) || root == "/") return false;
        if (string.Equals(path, root, StringComparison.Ordinal)) return true;
        var prefix = root.EndsWith('/') ? root : root + "/";
        return path.StartsWith(prefix, StringComparison.Ordinal);
    }

    private async Task<string?> ResolveWorktreeRepoRootAsync(string canonicalWorktree, string? suppliedRepoRoot, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(suppliedRepoRoot) && Directory.Exists(suppliedRepoRoot))
            return NormalizeDirPath(suppliedRepoRoot);
        var common = (await _system.RunGitAsync(canonicalWorktree, ["rev-parse", "--git-common-dir"], ct))?.Trim();
        if (string.IsNullOrWhiteSpace(common)) return null;
        var fullCommon = Path.IsPathFullyQualified(common)
            ? Path.GetFullPath(common)
            : Path.GetFullPath(Path.Combine(canonicalWorktree, common));
        var parent = Path.GetDirectoryName(fullCommon.TrimEnd('/'));
        return string.IsNullOrWhiteSpace(parent) ? null : NormalizeDirPath(parent);
    }

    private static string? CategorizeWorkspaceFolder(string folderName, bool hasCargoManifest) => folderName switch
    {
        "node_modules" => "node-modules",
        "target" when hasCargoManifest => "cargo-target",
        ".git" => "git-directory",
        _ => null
    };

    private static bool HasParentTraversal(string path) =>
        path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Any(segment => segment == "..");

    private static bool IsSymlink(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    private static string NormalizeDirPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try
        {
            var full = Path.GetFullPath(path.Trim());
            return full.Length > 1 ? full.TrimEnd('/', '\\') : full;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "";
        }
    }

    private void RegisterActiveScan(string connection, CancellationTokenSource cts)
    {
        CancellationTokenSource? previous;
        lock (_scanGate)
        {
            _activeScans.TryGetValue(connection, out previous);
            _activeScans[connection] = cts;
        }
        if (previous is not null)
        {
            try { previous.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void ClearActiveScan(string connection, CancellationTokenSource cts)
    {
        lock (_scanGate)
        {
            if (_activeScans.TryGetValue(connection, out var current) && ReferenceEquals(current, cts))
                _activeScans.Remove(connection);
        }
    }
}
