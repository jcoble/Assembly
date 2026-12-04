using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Projects;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Infrastructure.Engine.Handoff;

namespace Assembly.Infrastructure.Chat;

public static class SessionTerminalFolders
{
    /// <summary>
    /// Only an owning session's ready, recorded directory or an authorized <see cref="FolderView"/> folder may host a
    /// terminal; never creates a checkout.
    /// </summary>
    public static Func<string, string?> ExistingFolder(string checkouts, SessionStore sessions, IProjectRoots? projects = null) => id =>
    {
        if (FolderView.IsView(id))
            return ResolveViewFolder(FolderView.Parse(id), projects);
        var session = sessions.Get(id) ?? throw new CallFailed($"Unknown terminal owner: {id}");
        if (session.Machine is { Length: > 0 } machine)
            throw new CallFailed($"The terminal for a session on {machine} cannot be opened here.");
        var location = sessions.Location(session);
        if (location is null || !location.Ready)
            throw new CallFailed($"The terminal folder for session {id} is not ready: {location?.Folder ?? "not materialized"}.");
        if (!Path.IsPathFullyQualified(location.Folder) || !Directory.Exists(location.Folder))
            throw new CallFailed($"The terminal folder for session {id} is unavailable: {location.Folder}.");
        return location.Folder;
    };

    private static string ResolveViewFolder(FolderView view, IProjectRoots? projects)
    {
        var folder = view.LocalFolder();
        RequireNoLinks(folder);
        if (projects is null)
        {
            // ServeRun has an empty ProjectStore: OwnerPeer is enforced at TerminalFeature, and we require a real non-root directory without symlinks.
            var root = Path.GetPathRoot(folder);
            if (root is not null && string.Equals(
                Path.TrimEndingDirectorySeparator(folder),
                Path.TrimEndingDirectorySeparator(root),
                FolderViews.DefaultPathComparison))
                throw new CallFailed("Terminal cannot open at the filesystem root.", "invalid_folder");
            return folder;
        }
        var project = projects.Find(view.ProjectId);
        if (project is null || project.Removed)
            throw new CallFailed("That project is gone.", "source_changed");
        if (project.Machine != "local")
            throw new CallFailed($"The terminal for a folder on {project.Machine} cannot be opened here.");
        var resolvedFolder = FolderViews.Resolved(folder);
        var resolvedProject = FolderViews.Resolved(project.RootPath);
        if (string.Equals(resolvedFolder, resolvedProject, FolderViews.DefaultPathComparison))
            return folder;
        var folderCommon = ResolveGitCommonDir(resolvedFolder);
        var projectCommon = ResolveGitCommonDir(resolvedProject);
        if (folderCommon is not null && projectCommon is not null
            && string.Equals(FolderViews.Resolved(folderCommon), FolderViews.Resolved(projectCommon), FolderViews.DefaultPathComparison))
            return folder;
        throw new CallFailed("That folder does not belong to the selected project.", "invalid_folder");
    }

    private static void RequireNoLinks(string path)
    {
        try { HandoffGit.NoLinks(path); }
        catch (HandoffRefused) { throw new CallFailed("Terminal folder cannot traverse a symbolic link.", "invalid_path"); }
    }

    internal static string? ResolveGitCommonDir(string dir)
    {
        var dotGit = Path.Combine(dir, ".git");
        if (Directory.Exists(dotGit))
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(dotGit));
        if (!File.Exists(dotGit))
            return null;
        string? line;
        try { line = File.ReadLines(dotGit).FirstOrDefault()?.Trim(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        if (line is null || !line.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
            return null;
        var gitDirRaw = line["gitdir:".Length..].Trim();
        if (string.IsNullOrEmpty(gitDirRaw)) return null;
        var gitDir = Path.IsPathFullyQualified(gitDirRaw)
            ? Path.GetFullPath(gitDirRaw)
            : Path.GetFullPath(Path.Combine(dir, gitDirRaw));
        var commonFile = Path.Combine(gitDir, "commondir");
        if (!File.Exists(commonFile))
            return Path.TrimEndingDirectorySeparator(gitDir);
        string? commonRaw;
        try { commonRaw = File.ReadAllText(commonFile).Trim(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        if (string.IsNullOrEmpty(commonRaw)) return null;
        var common = Path.IsPathFullyQualified(commonRaw)
            ? Path.GetFullPath(commonRaw)
            : Path.GetFullPath(Path.Combine(gitDir, commonRaw));
        return Path.TrimEndingDirectorySeparator(common);
    }
}
