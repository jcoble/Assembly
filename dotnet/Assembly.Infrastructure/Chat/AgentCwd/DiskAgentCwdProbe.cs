using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Git;
using Assembly.Application.Features.Chat.AgentCwd;

namespace Assembly.Infrastructure.Chat.AgentCwd;

/// <summary>
/// Owning-host filesystem and Git probe for <see cref="AgentCwdTracker"/>. Performs zero git subprocesses on ignored
/// temp/system/noise paths, paths overlapping the session folder (including submodules), missing directories, and
/// non-git directories.
/// </summary>
internal sealed class DiskAgentCwdProbe : IAgentCwdProbe
{
    private static readonly HashSet<string> IgnoredSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".claude",
        ".codex",
        "node_modules",
    };

    private readonly IGit _git;
    private readonly StringComparison _paths;
    private readonly string[] _ignoredPrefixes;
    private readonly string? _homeDir;

    internal DiskAgentCwdProbe(IGit git, StringComparison? paths = null, string? homeDir = null)
    {
        _git = git;
        _paths = paths ?? FolderViews.DefaultPathComparison;
        var rawHome = homeDir ?? Environment.GetEnvironmentVariable("HOME");
        _homeDir = string.IsNullOrWhiteSpace(rawHome) ? null : FolderViews.Resolved(rawHome);
        var tempRaw = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var tempResolved = FolderViews.Resolved(tempRaw);
        _ignoredPrefixes = new[]
            {
                "/tmp",
                "/private/tmp",
                "/var",
                "/private/var",
                "/proc",
                "/sys",
                "/dev",
                tempRaw,
                tempResolved,
            }
            .Where(prefix => !string.IsNullOrWhiteSpace(prefix))
            .Select(Path.TrimEndingDirectorySeparator)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public bool Overlaps(string pathA, string pathB)
    {
        if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB)) return false;
        try
        {
            return FolderViews.Overlap(FolderViews.Resolved(pathA), FolderViews.Resolved(pathB), _paths);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public async Task<AgentCwdProbeResult> ProbeAsync(string sessionFolder, string candidatePath, bool isFilePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(sessionFolder) || string.IsNullOrWhiteSpace(candidatePath))
            return AgentCwdProbeResult.Ignored;

        var expanded = Expand(candidatePath.Trim(), sessionFolder);
        if (expanded is null || expanded.Contains('\0'))
            return AgentCwdProbeResult.Ignored;

        string normalizedRaw;
        string resolvedCandidate;
        string resolvedSession;
        try
        {
            normalizedRaw = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
            resolvedCandidate = FolderViews.Resolved(normalizedRaw);
            resolvedSession = FolderViews.Resolved(sessionFolder);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return AgentCwdProbeResult.Ignored;
        }

        if (isFilePath && !Directory.Exists(resolvedCandidate))
        {
            var parentRaw = Path.GetDirectoryName(normalizedRaw);
            var parentResolved = Path.GetDirectoryName(resolvedCandidate);
            if (string.IsNullOrWhiteSpace(parentRaw) || string.IsNullOrWhiteSpace(parentResolved))
                return AgentCwdProbeResult.Ignored;
            normalizedRaw = Path.TrimEndingDirectorySeparator(parentRaw);
            resolvedCandidate = Path.TrimEndingDirectorySeparator(parentResolved);
        }

        if (IsNoisePath(normalizedRaw) || IsNoisePath(resolvedCandidate))
            return AgentCwdProbeResult.Ignored;

        if (FolderViews.Overlap(resolvedCandidate, resolvedSession, _paths))
            return AgentCwdProbeResult.ReturnedToSession;

        if (IsRootOrHome(resolvedCandidate))
            return AgentCwdProbeResult.Ignored;

        if (!Directory.Exists(resolvedCandidate))
            return AgentCwdProbeResult.Ignored;

        // Zero-subprocess fast path: walk up on disk for a `.git` marker before ever invoking git.
        var diskGitRoot = FindGitRootOnDisk(resolvedCandidate);
        if (diskGitRoot is null)
            return new AgentCwdProbeResult(AgentCwdProbeKind.Observed, resolvedCandidate, null, null, SameRepo: false, IsWorktree: false);

        var sessionDiskGitRoot = FindGitRootOnDisk(resolvedSession);
        if (IsSameOrNestedCheckout(diskGitRoot, resolvedSession, sessionDiskGitRoot))
            return AgentCwdProbeResult.ReturnedToSession;

        var topText = await RunGitLineAsync(resolvedCandidate, ["rev-parse", "--show-toplevel"], ct);
        if (string.IsNullOrWhiteSpace(topText))
            return new AgentCwdProbeResult(AgentCwdProbeKind.Observed, resolvedCandidate, null, null, SameRepo: false, IsWorktree: false);

        var topLevel = FolderViews.Resolved(topText);
        if (IsNoisePath(topLevel) || IsRootOrHome(topLevel))
            return AgentCwdProbeResult.Ignored;
        if (IsSameOrNestedCheckout(topLevel, resolvedSession, sessionDiskGitRoot))
            return AgentCwdProbeResult.ReturnedToSession;

        var branch = await RunGitLineAsync(topLevel, ["symbolic-ref", "--quiet", "--short", "HEAD"], ct);
        var commonText = await RunGitLineAsync(topLevel, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ct);
        var observedCommon = string.IsNullOrWhiteSpace(commonText) ? null : FolderViews.Resolved(commonText);
        var dotGitPath = Path.Combine(topLevel, ".git");
        var isWorktree = File.Exists(dotGitPath)
            || (observedCommon is not null && !string.Equals(observedCommon, FolderViews.Resolved(dotGitPath), _paths));
        var sessionCommon = SessionTerminalFolders.ResolveGitCommonDir(resolvedSession) is { } rawSessionCommon
            ? FolderViews.Resolved(rawSessionCommon) : null;
        var sameRepo = observedCommon is not null && sessionCommon is not null
            && string.Equals(observedCommon, sessionCommon, _paths);

        return new AgentCwdProbeResult(AgentCwdProbeKind.Observed, topLevel, branch, topLevel, sameRepo, isWorktree);
    }

    private string? Expand(string path, string sessionFolder)
    {
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal))
        {
            if (_homeDir is null) return null;
            return path.Length <= 2 ? _homeDir : Path.Combine(_homeDir, path[2..]);
        }
        return Path.IsPathFullyQualified(path) ? path : Path.Combine(sessionFolder, path);
    }

    private bool IsNoisePath(string path)
    {
        foreach (var prefix in _ignoredPrefixes)
        {
            if (string.Equals(path, prefix, _paths)
                || path.StartsWith(prefix + Path.DirectorySeparatorChar, _paths)
                || path.StartsWith(prefix + "/", _paths))
                return true;
        }
        foreach (var segment in path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (IgnoredSegments.Contains(segment))
                return true;
        }
        return false;
    }

    private bool IsRootOrHome(string path)
    {
        var root = Path.GetPathRoot(path);
        if (root is not null && string.Equals(
            Path.TrimEndingDirectorySeparator(path),
            Path.TrimEndingDirectorySeparator(root),
            _paths))
            return true;
        return _homeDir is not null && string.Equals(path, _homeDir, _paths);
    }

    private bool IsSameOrNestedCheckout(string gitRoot, string resolvedSession, string? sessionDiskGitRoot) =>
        (sessionDiskGitRoot is not null && string.Equals(gitRoot, sessionDiskGitRoot, _paths))
        || string.Equals(gitRoot, resolvedSession, _paths)
        || gitRoot.StartsWith(resolvedSession + Path.DirectorySeparatorChar, _paths)
        || gitRoot.StartsWith(resolvedSession + "/", _paths);

    private string? FindGitRootOnDisk(string startDir)
    {
        try
        {
            for (string? current = startDir; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                if (IsRootOrHome(current))
                    return null;
                var marker = Path.Combine(current, ".git");
                if (Directory.Exists(marker) || File.Exists(marker))
                    return FolderViews.Resolved(current);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private async Task<string?> RunGitLineAsync(string folder, IReadOnlyList<string> args, CancellationToken ct)
    {
        try
        {
            var run = await _git.RunAsync(folder, args, null, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            if (run.ExitCode != 0) return null;
            var text = run.Output.TrimEnd('\r', '\n');
            return text.Length == 0 ? null : text;
        }
        catch (Exception e) when (e is CallFailed or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
