using System.Globalization;
using System.Text;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Git;

namespace Assembly.Infrastructure.Chat.Worktrees;

/// <summary>
/// Real git worktree remove (careful, forced, and single-row prunable clear) and archive snapshot operations,
/// matching mac-command-bar's safety guarantees on local and remote hosts.
/// </summary>
internal sealed class WorktreeOperations(IGit git, TimeProvider time)
{
    public async Task<WorktreesFeature.WorktreeActionResult> RemoveAsync(
        string root, string targetPath, bool force, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var canonicalRoot = RequireDirectory(root, "Worktree root is not a directory.");
        var reader = new WorktreeReader(git);
        var worktrees = await reader.ReadAsync(canonicalRoot, ct);
        var worktree = FindRegistered(worktrees, targetPath)
            ?? throw new CallFailed("Worktree path is not registered for this repository.");

        if (worktree.IsMain)
            throw new CallFailed("Refusing to remove the primary checkout.");

        if (!force && worktree.Locked)
            throw new CallFailed("Refusing to remove locked worktree.");

        var primaryRoot = ResolvePrimaryRoot(worktrees, canonicalRoot);
        var branchLabel = BranchLabel(worktree);

        if (worktree.Prunable)
        {
            // Clearing a missing folder's `.git/worktrees/<entry>` never deletes the branch or its commits.
            var cleared = await ClearSingleWorktreeRecordAsync(primaryRoot, worktree.Path, ct);
            var message = cleared
                ? $"Cleared git's records for {branchLabel}. Its folder was already gone, and nothing on disk was touched."
                : $"Git had no records left for {branchLabel}, so there was nothing to clear.";
            var afterClear = (await reader.ReadAsync(primaryRoot, ct)).ToArray();
            return new(message, afterClear);
        }

        if (!force)
        {
            if (worktree.IsDirty)
                throw new CallFailed("Refusing to remove dirty worktree.");
            if (worktree.Unpushed > 0)
                throw new CallFailed("Refusing to remove worktree with unmerged commits.");
        }

        if (!Directory.Exists(worktree.Path))
            throw new CallFailed("Worktree path is not a directory.");

        if (force)
        {
            var dirtyCount = await CountDirtyFilesAsync(worktree.Path, ct);
            if (worktree.Locked)
                await RunCheckedAsync(primaryRoot, ["worktree", "unlock", worktree.Path], ct);
            await RunCheckedAsync(primaryRoot, ["worktree", "remove", "--force", worktree.Path], ct);
            var message = DescribeForcedRemoval(branchLabel, dirtyCount, worktree.IsDirty, worktree.Unpushed > 0, worktree.Locked);
            var afterForce = (await reader.ReadAsync(primaryRoot, ct)).ToArray();
            return new(message, afterForce);
        }

        await RunCheckedAsync(primaryRoot, ["worktree", "remove", worktree.Path], ct);
        var updated = (await reader.ReadAsync(primaryRoot, ct)).ToArray();
        return new($"Removed worktree {branchLabel}", updated);
    }

    public async Task<WorktreesFeature.WorktreeArchiveResult> ArchiveAsync(
        string root, string targetPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var canonicalRoot = RequireDirectory(root, "Worktree root is not a directory.");
        var canonicalTarget = RequireDirectory(targetPath, "Worktree path is not a directory.");
        var reader = new WorktreeReader(git);
        var worktrees = await reader.ReadAsync(canonicalRoot, ct);
        var worktree = FindRegistered(worktrees, targetPath)
            ?? throw new CallFailed("Worktree path is not registered for this repository.");

        if (worktree.IsMain)
            throw new CallFailed("Refusing to archive the primary checkout as a removable worktree.");

        var primaryRoot = ResolvePrimaryRoot(worktrees, canonicalRoot);
        var branchLabel = BranchLabel(worktree);
        var repoName = Path.GetFileName(primaryRoot);
        if (string.IsNullOrWhiteSpace(repoName)) repoName = "repository";
        var archivePath = BuildArchivePath(canonicalTarget, repoName, branchLabel, time.GetUtcNow().ToUnixTimeMilliseconds());
        Directory.CreateDirectory(archivePath);

        await WriteGitOutputAsync(canonicalTarget, ["status", "--short", "--branch"], Path.Combine(archivePath, "status.txt"), allowEmptyHead: false, ct);
        await WriteGitOutputAsync(canonicalTarget, ["log", "--oneline", "--decorate", "--max-count=40"], Path.Combine(archivePath, "commits.txt"), allowEmptyHead: true, ct);
        await RunCheckedAsync(canonicalTarget, ["diff", "--binary", "--output=" + Path.Combine(archivePath, "unstaged.patch")], ct);
        await RunCheckedAsync(canonicalTarget, ["diff", "--cached", "--binary", "--output=" + Path.Combine(archivePath, "staged.patch")], ct);

        var untracked = await ListUntrackedPathsAsync(canonicalTarget, ct);
        await File.WriteAllTextAsync(Path.Combine(archivePath, "untracked.txt"),
            untracked.Count == 0 ? "" : string.Join('\n', untracked) + "\n", Encoding.UTF8, ct);
        await CopyUntrackedFilesAsync(canonicalTarget, Path.Combine(archivePath, "untracked"), untracked, ct);

        if (worktree.Head is not null)
            await RunCheckedAsync(canonicalTarget, ["bundle", "create", Path.Combine(archivePath, "head.bundle"), "HEAD"], ct);

        var updated = (await reader.ReadAsync(primaryRoot, ct)).ToArray();
        return new($"Archived worktree {branchLabel}", archivePath, updated);
    }

    private async Task<bool> ClearSingleWorktreeRecordAsync(string root, string worktreePath, CancellationToken ct)
    {
        var common = (await ReadSingleLineAsync(root, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ct))?.Trim();
        if (string.IsNullOrEmpty(common))
            throw new CallFailed("Could not find where this repository keeps its worktree records.");
        var recordsDir = Path.Combine(Path.IsPathFullyQualified(common) ? common : Path.GetFullPath(Path.Combine(root, common)), "worktrees");
        if (!Directory.Exists(recordsDir)) return false;

        var wantedNormalized = NormalizePath(worktreePath);
        foreach (var entryDir in Directory.EnumerateDirectories(recordsDir))
        {
            ct.ThrowIfCancellationRequested();
            var gitdirFile = Path.Combine(entryDir, "gitdir");
            if (!File.Exists(gitdirFile)) continue;
            string gitdir;
            try { gitdir = (await File.ReadAllTextAsync(gitdirFile, ct)).Trim(); }
            catch (IOException) { continue; }
            if (string.IsNullOrEmpty(gitdir)) continue;
            var parent = Path.GetDirectoryName(gitdir);
            if (parent is null) continue;
            if (!PathsEqual(NormalizePath(parent), wantedNormalized)) continue;

            Directory.Delete(entryDir, recursive: true);
            return true;
        }
        return false;
    }

    private async Task<int?> CountDirtyFilesAsync(string worktreePath, CancellationToken ct)
    {
        try
        {
            var count = 0;
            var skipNext = false;
            await foreach (var record in git.ReadAsync(worktreePath, ["status", "--porcelain=v1", "-z", "--untracked-files=all"], null, ct))
            {
                if (skipNext)
                {
                    skipNext = false;
                    continue;
                }
                if (string.IsNullOrEmpty(record)) continue;
                count++;
                if (record.Length >= 2 && (record[0] is 'R' or 'C' || record[1] is 'R' or 'C'))
                    skipNext = true;
            }
            return count;
        }
        catch (OperationCanceledException) { throw; }
        catch (CallFailed) { return null; }
    }

    private static string ResolvePrimaryRoot(IReadOnlyList<Worktree> worktrees, string fallbackRoot)
    {
        var mainPath = worktrees.FirstOrDefault(item => item.IsMain)?.Path;
        if (!string.IsNullOrWhiteSpace(mainPath))
        {
            var resolved = TryResolvePath(mainPath);
            if (Directory.Exists(resolved)) return resolved;
        }
        return fallbackRoot;
    }

    private async Task<List<string>> ListUntrackedPathsAsync(string worktreePath, CancellationToken ct)
    {
        var paths = new List<string>();
        await foreach (var record in git.ReadAsync(worktreePath, ["ls-files", "--others", "--exclude-standard", "-z"], null, ct))
        {
            if (string.IsNullOrEmpty(record) || !IsSafeRelativePath(record)) continue;
            paths.Add(record);
        }
        return paths;
    }

    private static async Task CopyUntrackedFilesAsync(string root, string destinationRoot, IReadOnlyList<string> relativePaths, CancellationToken ct)
    {
        var fullRoot = EnsureTrailingSeparator(Path.GetFullPath(root));
        var fullDestinationRoot = EnsureTrailingSeparator(Path.GetFullPath(destinationRoot));
        foreach (var relative in relativePaths)
        {
            ct.ThrowIfCancellationRequested();
            var source = Path.GetFullPath(Path.Combine(root, relative));
            if (!source.StartsWith(fullRoot, PathComparison)) continue;
            var destination = Path.GetFullPath(Path.Combine(destinationRoot, relative));
            if (!destination.StartsWith(fullDestinationRoot, PathComparison)) continue;
            var info = new FileInfo(source);
            if (info.LinkTarget is { } linkTarget)
            {
                if (Path.GetDirectoryName(destination) is { } linkDir)
                    Directory.CreateDirectory(linkDir);
                if (OperatingSystem.IsWindows() && Directory.Exists(source))
                    Directory.CreateSymbolicLink(destination, linkTarget);
                else
                    File.CreateSymbolicLink(destination, linkTarget);
                continue;
            }
            if (!info.Exists) continue;
            if (Path.GetDirectoryName(destination) is { } dir)
                Directory.CreateDirectory(dir);
            await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
            await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
            await input.CopyToAsync(output, ct);
        }
    }

    private async Task WriteGitOutputAsync(string folder, IReadOnlyList<string> args, string destination, bool allowEmptyHead, CancellationToken ct)
    {
        var run = await git.RunAsync(folder, args, null, TimeSpan.FromSeconds(60), ct);
        if (run.ExitCode != 0)
        {
            if (allowEmptyHead && run.Error.Contains("does not have any commits yet", StringComparison.OrdinalIgnoreCase))
            {
                await File.WriteAllTextAsync(destination, "", Encoding.UTF8, ct);
                return;
            }
            throw new CallFailed(string.IsNullOrWhiteSpace(run.Error) ? $"git {args[0]} failed (exit {run.ExitCode})." : run.Error.Trim());
        }
        await File.WriteAllTextAsync(destination, run.Output, Encoding.UTF8, ct);
    }

    private async Task RunCheckedAsync(string folder, IReadOnlyList<string> args, CancellationToken ct)
    {
        var run = await git.RunAsync(folder, args, null, TimeSpan.FromSeconds(60), ct);
        if (run.ExitCode != 0)
            throw new CallFailed(string.IsNullOrWhiteSpace(run.Error) ? $"git {string.Join(' ', args)} failed (exit {run.ExitCode})." : run.Error.Trim());
    }

    private async Task<string?> ReadSingleLineAsync(string folder, IReadOnlyList<string> args, CancellationToken ct)
    {
        var parts = new List<string>();
        await foreach (var piece in git.ReadAsync(folder, args, null, ct))
            parts.Add(piece);
        var text = string.Join('\0', parts).TrimEnd('\r', '\n');
        return text.Length == 0 ? null : text;
    }

    private static Worktree? FindRegistered(IReadOnlyList<Worktree> worktrees, string targetPath)
    {
        var normalizedTarget = NormalizePath(targetPath);
        var resolvedTarget = TryResolvePath(targetPath);
        foreach (var worktree in worktrees)
        {
            var normalizedRecord = NormalizePath(worktree.Path);
            if (PathsEqual(normalizedRecord, normalizedTarget) || PathsEqual(normalizedRecord, resolvedTarget))
                return worktree;
            if (PathsEqual(TryResolvePath(worktree.Path), resolvedTarget))
                return worktree;
        }
        return null;
    }

    private static string DescribeForcedRemoval(string branch, int? dirtyCount, bool wasDirty, bool hadUnpushed, bool wasLocked)
    {
        var sb = new StringBuilder();
        sb.Append($"Force removed worktree {branch}.");
        if (dirtyCount is > 0)
        {
            var noun = dirtyCount == 1 ? "file" : "files";
            sb.Append($" Deleted {dirtyCount} {noun} with changes that were never committed.");
        }
        else if (wasDirty)
        {
            sb.Append(" Deleted files with changes that were never committed; they could not be counted before the removal.");
        }
        else if (dirtyCount is 0)
        {
            sb.Append(" It had no uncommitted changes.");
        }
        else
        {
            sb.Append(" Could not check for uncommitted changes before the removal, so anything not committed is gone.");
        }
        if (hadUnpushed)
            sb.Append(" Deleted commits on this branch that were never pushed to a remote.");
        if (wasLocked)
            sb.Append(" Unlocked it first.");
        return sb.ToString();
    }

    private static string BuildArchivePath(string worktreePath, string repoName, string branch, long timestampMs)
    {
        var normalized = worktreePath.Replace('\\', '/');
        const string marker = "/worktrees/";
        var idx = normalized.IndexOf(marker, PathComparison);
        var archiveRoot = idx >= 0
            ? Path.Combine(normalized[..idx], "worktree-archives")
            : Path.Combine(Path.GetDirectoryName(worktreePath) ?? worktreePath, "worktree-archives");
        var repoSeg = SafeSegment(repoName);
        var branchSeg = SafeSegment(branch);
        return Path.Combine(archiveRoot, repoSeg, $"{branchSeg}-{timestampMs.ToString(CultureInfo.InvariantCulture)}");
    }

    private static string SafeSegment(string value)
    {
        var sb = new StringBuilder(value.Length);
        var prevDash = false;
        foreach (var ch in value.Trim())
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-')
            {
                if (ch == '-' && prevDash) continue;
                sb.Append(ch);
                prevDash = ch == '-';
            }
            else if (!prevDash)
            {
                sb.Append('-');
                prevDash = true;
            }
        }
        var cleaned = sb.ToString().Trim('-');
        return cleaned.Length == 0 ? "worktree" : cleaned;
    }

    private static bool IsSafeRelativePath(string relative) =>
        !Path.IsPathRooted(relative) &&
        !relative.Contains('\0') &&
        !relative.Split(['/', '\\']).Any(part => part is "." or "..");

    private static string BranchLabel(Worktree worktree) =>
        !string.IsNullOrWhiteSpace(worktree.Branch) ? worktree.Branch
        : !string.IsNullOrWhiteSpace(worktree.Head) ? worktree.Head[..Math.Min(7, worktree.Head.Length)]
        : Path.GetFileName(worktree.Path);

    private static string RequireDirectory(string path, string notDirMessage)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new CallBadArguments("Worktree path must be an absolute path.");
        var resolved = TryResolvePath(path);
        if (!Directory.Exists(resolved))
            throw new CallFailed(notDirMessage);
        return resolved;
    }

    private static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static string TryResolvePath(string path)
    {
        var full = NormalizePath(path);
        try
        {
            var current = Path.GetPathRoot(full)!;
            foreach (var part in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if (Path.Exists(current))
                    current = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? current;
            }
            return Path.TrimEndingDirectorySeparator(current);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return full;
        }
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool PathsEqual(string a, string b) => string.Equals(a, b, PathComparison);
}
