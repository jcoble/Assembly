using Assembly.Application.Common.Projects;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Git;
using Assembly.Application.Features.Projects;
using Assembly.Infrastructure.Engine.Handoff;

namespace Assembly.Infrastructure.Projects;

/// <summary>Read-only filesystem and Git facts on this owning host.</summary>
internal sealed partial class LocalProjectFolders(IGit git) : IProjectFolders
{
    private const int FilteredScanCeiling = 5_000;

    public Task<FolderListing> ListAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var root = Canonical(path);
        try
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
            var dirs = new List<string>();
            foreach (var entry in Directory.EnumerateDirectories(root, "*", options))
            {
                ct.ThrowIfCancellationRequested();
                dirs.Add(entry);
                if (dirs.Count == 501) break;
            }
            var truncated = dirs.Count > 500;
            if (truncated) dirs.RemoveAt(500);
            dirs.Sort(StringComparer.Ordinal);
            return Task.FromResult(new FolderListing(root, dirs, truncated));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new CallFailed(e.Message); }
    }

    public Task<FolderListing> ListAsync(string path, string? filter, bool includeHidden, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var boundedLimit = Math.Clamp(limit, 1, 500);
        var root = Canonical(path);
        var trimmedFilter = string.IsNullOrWhiteSpace(filter) ? null : filter.Trim();
        var showHidden = includeHidden || (trimmedFilter is not null && trimmedFilter.StartsWith('.'));
        try
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
            var matched = new List<(string Name, string FullPath)>();
            var visited = 0;
            var truncated = false;
            foreach (var entry in Directory.EnumerateDirectories(root, "*", options))
            {
                ct.ThrowIfCancellationRequested();
                visited++;
                if (visited > FilteredScanCeiling)
                {
                    truncated = true;
                    break;
                }
                var name = Path.GetFileName(entry);
                if (string.IsNullOrEmpty(name)) continue;
                if (!showHidden && name.StartsWith('.')) continue;
                if (trimmedFilter is not null && !name.Contains(trimmedFilter, StringComparison.OrdinalIgnoreCase)) continue;
                matched.Add((name, entry));
            }
            var totalMatched = matched.Count;
            if (trimmedFilter is null)
            {
                matched.Sort((a, b) => StringComparer.Ordinal.Compare(a.FullPath, b.FullPath));
            }
            else
            {
                matched.Sort((a, b) =>
                {
                    var aPrefix = a.Name.StartsWith(trimmedFilter, StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                    var bPrefix = b.Name.StartsWith(trimmedFilter, StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                    var cmp = aPrefix.CompareTo(bPrefix);
                    if (cmp != 0) return cmp;
                    cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
                    return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Name, b.Name);
                });
            }
            if (matched.Count > boundedLimit)
            {
                truncated = true;
                matched.RemoveRange(boundedLimit, matched.Count - boundedLimit);
            }
            var entries = new FolderEntry[matched.Count];
            var directories = new string[matched.Count];
            for (var i = 0; i < matched.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (name, fullPath) = matched[i];
                directories[i] = fullPath;
                entries[i] = new FolderEntry(name, fullPath, HasGitMarker(fullPath));
            }
            return Task.FromResult(new FolderListing(root, directories, truncated, entries, totalMatched));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new CallFailed(e.Message); }
    }

    public async Task<WorktreeRootsInfo> WorktreeRootsAsync(string root, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var canonical = Canonical(root);
        var records = new List<string>();
        await foreach (var record in git.ReadAsync(canonical, ["worktree", "list", "--porcelain", "-z"], null, ct))
            records.Add(record);
        var nonBare = WorktreePorcelain.Parse(string.Join('\0', records))
            .Where(row => !row.IsBare && !string.IsNullOrWhiteSpace(row.Path))
            .ToArray();
        string NormalizeRow(string raw)
        {
            try { return Canonical(raw); }
            catch (CallFailed) { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw)); }
        }
        var main = nonBare.FirstOrDefault(row => row.IsMain) ?? nonBare.FirstOrDefault();
        var mainCheckoutPath = main is null ? null : NormalizeRow(main.Path);
        var checkoutPaths = nonBare.Select(row => NormalizeRow(row.Path)).Distinct(StringComparer.Ordinal).ToArray();
        return new WorktreeRootsInfo(mainCheckoutPath, checkoutPaths);
    }

    public async Task<string> ResolveProjectCheckoutAsync(string projectRoot, string checkoutPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(checkoutPath) || checkoutPath.Contains('\0')
            || !Path.IsPathFullyQualified(checkoutPath)
            || checkoutPath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]).Any(part => part is "." or ".."))
            throw new CallFailed("Checkout path is invalid.", "invalid_folder");
        try { HandoffGit.NoLinks(checkoutPath); }
        catch (HandoffRefused) { throw new CallFailed("Checkout path cannot traverse a symbolic link.", "invalid_folder"); }
        FolderInspection inspected;
        string canonicalProject;
        try
        {
            canonicalProject = Canonical(projectRoot);
            inspected = await InspectAsync(checkoutPath, ct);
        }
        catch (CallFailed error)
        {
            throw new CallFailed(error.Message, "invalid_folder");
        }
        if (string.Equals(inspected.RootPath, canonicalProject, StringComparison.Ordinal))
            return inspected.RootPath;
        if (inspected.IsGit)
        {
            var roots = await WorktreeRootsAsync(canonicalProject, ct);
            if (roots.CheckoutPaths.Contains(inspected.RootPath, StringComparer.Ordinal))
                return inspected.RootPath;
        }
        throw new CallFailed("Checkout path is not a registered worktree of the selected project.", "invalid_folder");
    }

    private static bool HasGitMarker(string dir)
    {
        try
        {
            var marker = Path.Combine(dir, ".git");
            return Directory.Exists(marker) || File.Exists(marker);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public Task<FolderInspection> InspectAsync(string path, CancellationToken ct) =>
        InspectAsync(path, allowSubfolder: false, ct);

    public async Task<FolderInspection> InspectAsync(string path, bool allowSubfolder, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var root = Canonical(path);
        if (await TextAsync(root, ["rev-parse", "--is-bare-repository"], ct, optional: true) == "true")
            throw new CallFailed("This is a bare repository, so it has no working files. Choose one of its checkouts instead.");
        if (await TextAsync(root, ["rev-parse", "--is-inside-git-dir"], ct, optional: true) == "true")
            throw new CallFailed("This is git's internal folder. Choose the repository folder instead.");
        var top = await TextAsync(root, ["rev-parse", "--show-toplevel"], ct, optional: true);
        var title = Path.GetFileName(root);
        if (title.Length == 0) title = root;
        if (top is null) return new(root, title, null, false, null, false);
        var canonicalTop = Canonical(top);
        if (canonicalTop != root)
        {
            if (!allowSubfolder)
                throw new CallFailed($"This folder is inside the repository at {top}. Choose that folder instead.");
            root = canonicalTop;
            title = Path.GetFileName(root);
            if (title.Length == 0) title = root;
        }
        var common = await TextAsync(root, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ct);
        var url = await TextAsync(root, ["config", "--get", "remote.upstream.url"], ct, optional: true)
            ?? await TextAsync(root, ["config", "--get", "remote.origin.url"], ct, optional: true);
        var key = RepoKey.Normalize(url);
        var branch = await TextAsync(root, ["symbolic-ref", "-q", "HEAD"], ct, optional: true);
        var head = await TextAsync(root, ["rev-parse", "--verify", "-q", "HEAD"], ct, optional: true);
        return new(root, key is null ? title : key[(key.LastIndexOf('/') + 1)..], key, true,
            common is null ? null : Canonical(common), branch is not null && head is null);
    }

    public Task<IReadOnlyList<Worktree>> WorktreesAsync(string root, CancellationToken ct) => new WorktreeReader(git).ReadAsync(root, ct);

    private async Task<string?> TextAsync(string root, IReadOnlyList<string> args, CancellationToken ct, bool optional = false)
    {
        try
        {
            var records = new List<string>();
            await foreach (var record in git.ReadAsync(root, args, null, ct)) records.Add(record);
            var text = string.Join('\0', records);
            if (text.EndsWith('\n')) text = text[..^1]; // Remove Git's delimiter, never a pathname's own newline.
            return text.Length == 0 ? null : text;
        }
        catch (CallFailed e) when (optional && (e.Message.Contains("not a git repository", StringComparison.Ordinal)
            || e.Message.Contains("not a symbolic ref", StringComparison.Ordinal)))
        { return null; }
    }

    private static string Canonical(string path)
    {
        if (path is null) throw new CallBadArguments("Folder path is required.");
        if (path is "" or "~" || path.StartsWith("~/", StringComparison.Ordinal))
        {
            var home = Environment.GetEnvironmentVariable("HOME");
            if (string.IsNullOrEmpty(home)) throw new CallFailed("The home folder is unavailable.");
            path = path.Length <= 1 ? home : Path.Combine(home, path[2..]);
        }
        if (!Path.IsPathFullyQualified(path)) throw new CallFailed("Folder path must be absolute");
        try
        {
            var current = Path.GetPathRoot(path)!;
            foreach (var component in path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                if (component == ".") continue;
                if (component == "..") { current = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(current)) ?? current; continue; }
                var next = new DirectoryInfo(Path.Combine(current, component));
                current = next.ResolveLinkTarget(true)?.FullName ?? next.FullName;
                if (File.Exists(current)) throw new CallFailed("That path is a file. Choose a folder.");
                if (!Directory.Exists(current)) throw new CallFailed("That folder does not exist.");
            }
            if (File.Exists(current)) throw new CallFailed("That path is a file. Choose a folder.");
            if (!Directory.Exists(current)) throw new CallFailed("That folder does not exist.");
            return Path.TrimEndingDirectorySeparator(current);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new CallFailed("That folder does not exist."); }
    }
}
