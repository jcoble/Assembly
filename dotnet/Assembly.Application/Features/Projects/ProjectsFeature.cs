using Assembly.Application.Common.Projects;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;

namespace Assembly.Application.Features.Projects;

/// <summary>The desktop registry; filesystem reads precede its single atomic write.</summary>
internal sealed class ProjectsFeature(ProjectStore store, Func<string, IProjectFolders?> foldersOn, IAppDatabase db,
    IProjectSessionCleanup? sessionCleanup = null, ILocalFolderPicker? folderPicker = null) : IFeature
{
    public void Register(ICallRegistry calls)
    {
        calls.Topic("projects", ProjectsJson.Default.ProjectsRevision, _ => "revision",
            (_, c) => [new ProjectsRevision(db.QueryFirst("SELECT revision FROM projects_meta", r => r.Long(0), c.Cancellation))]);
        calls.Read("projects", "list", ProjectsJson.Default.ProjectListArgs, ProjectsJson.Default.ProjectPage,
            (a, c) => Task.FromResult(store.List(a.Filter, a.Machine, a.After, a.Limit, c.Cancellation)));
        calls.Read("projects", "recentParent", ProjectsJson.Default.ProjectMachineArgs, ProjectsJson.Default.ProjectRecentParent,
            (a, c) => Task.FromResult(new ProjectRecentParent(store.RecentParent(a.Machine, c.Cancellation))));
        calls.Read("projects", "folders", ProjectsJson.Default.ProjectFoldersArgs, ProjectsJson.Default.FolderListing,
            async (a, c) =>
            {
                var limit = Math.Clamp(a.Limit ?? 500, 1, 500);
                var listing = await Folders(a.Machine).ListAsync(a.Path, a.Filter, a.IncludeHidden, limit, c.Cancellation);
                if (listing.Entries is not { Count: > 0 } entries) return listing;
                var addedByRoot = store.ActiveIdsByRoot(a.Machine, c.Cancellation);
                if (addedByRoot.Count == 0) return listing;
                var hydrated = entries.Select(entry =>
                    addedByRoot.TryGetValue(entry.Path, out var id) ? entry with { AlreadyAddedProjectId = id } : entry).ToArray();
                return listing with { Entries = hydrated };
            });
        calls.Read("projects", "inspectPath", ProjectsJson.Default.ProjectInspectPathArgs, ProjectsJson.Default.ProjectInspectPathResult,
            async (a, c) =>
            {
                var folders = Folders(a.Machine);
                var inspected = await folders.InspectAsync(a.Path, allowSubfolder: true, c.Cancellation);
                string? mainCheckoutPath = null;
                var isLinkedWorktree = false;
                IReadOnlyList<string> siblingPaths = [];
                if (inspected.IsGit)
                {
                    var wtRoots = await folders.WorktreeRootsAsync(inspected.RootPath, c.Cancellation);
                    mainCheckoutPath = wtRoots.MainCheckoutPath;
                    siblingPaths = wtRoots.CheckoutPaths;
                    isLinkedWorktree = mainCheckoutPath is not null
                        ? !string.Equals(inspected.RootPath, mainCheckoutPath, StringComparison.Ordinal)
                        : inspected.CommonDir is { } common && !string.Equals(common, Path.Combine(inspected.RootPath, ".git"), StringComparison.Ordinal);
                }
                var existing = FindActiveProject(path => store.AtRoot(a.Machine, path), inspected, mainCheckoutPath, siblingPaths, includeSelf: true);
                return new ProjectInspectPathResult(inspected, existing, isLinkedWorktree, mainCheckoutPath);
            });
        calls.Read("projects", "inspect", ProjectsJson.Default.ProjectIdArgs, ProjectsJson.Default.FolderInspection,
            (a, c) => { var p = Live(a.ProjectId); return Folders(p.Machine).InspectAsync(p.RootPath, c.Cancellation); });
        calls.Read("projects", "refs", ProjectsJson.Default.ProjectRefsArgs, ProjectsJson.Default.RefPage,
            (a, c) => { var p = Live(a.ProjectId); return Folders(p.Machine).RefsAsync(p.RootPath, a.CheckoutPath, a.Filter, a.After, a.Limit, c.Cancellation); });
        calls.Read("projects", "worktrees", ProjectsJson.Default.ProjectIdArgs, ProjectsJson.Default.FolderWorktrees,
            async (a, c) => { var p = Live(a.ProjectId); return new FolderWorktrees(await Folders(p.Machine).WorktreesAsync(p.RootPath, c.Cancellation)); });
        calls.Read("projects", "pickNativeFolder", ProjectsJson.Default.ProjectPickFolderArgs, ProjectsJson.Default.ProjectPickFolderResult,
            async (a, c) =>
            {
                if (c.Peer is not OwnerPeer) throw new CallFailed("Forbidden.", "forbidden");
                if (folderPicker is null) return new ProjectPickFolderResult(null);
                var selected = await folderPicker.PickFolderAsync(a.InitialPath, c.Cancellation);
                return new ProjectPickFolderResult(string.IsNullOrWhiteSpace(selected) ? null : selected.Trim());
            });
        calls.Write("projects", "add", ProjectsJson.Default.ProjectAddArgs, ProjectsJson.Default.ProjectAddResult, async (a, c) =>
        {
            var folders = Folders(a.Machine);
            var inspected = await folders.InspectAsync(a.Path, c.Cancellation);
            var wtRoots = inspected.IsGit ? await folders.WorktreeRootsAsync(inspected.RootPath, c.Cancellation) : null;
            var explicitTitle = !string.IsNullOrWhiteSpace(a.Title);
            var chosenTitle = explicitTitle ? a.Title!.Trim() : inspected.Title;
            return s =>
            {
                var direct = store.AtRoot(s, a.Machine, inspected.RootPath);
                if (direct is not { RemovedAt: null })
                {
                    var related = FindActiveProject(path => store.AtRoot(s, a.Machine, path), inspected,
                        wtRoots?.MainCheckoutPath, wtRoots?.CheckoutPaths ?? [], includeSelf: false);
                    if (related is not null) return new(related, inspected, true);
                }
                var result = store.AddOrRestore(s, a.Machine, inspected.RootPath, chosenTitle, inspected.RepoKey, explicitTitle);
                return new(result.Project, inspected, result.AlreadyExisted);
            };
        }, a => $"machine {a.Machine}");
        calls.Write("projects", "rename", ProjectsJson.Default.ProjectRenameArgs, ProjectsJson.Default.ProjectResult,
            (a, _) => Task.FromResult<Func<IWriteScope, ProjectResult>>(s => new(store.Rename(s, a.Id, a.Title))));
        calls.Write("projects", "pin", ProjectsJson.Default.ProjectPinArgs, ProjectsJson.Default.ProjectResult,
            (a, _) => Task.FromResult<Func<IWriteScope, ProjectResult>>(s => new(store.Pin(s, a.Id, a.Pinned))));
        calls.Write("projects", "setRoot", ProjectsJson.Default.ProjectSetRootArgs, ProjectsJson.Default.ProjectSetRootResult, async (a, c) =>
        {
            var p = Live(a.Id);
            var inspected = await Folders(p.Machine).InspectAsync(a.Path, c.Cancellation);
            return s => { var r = store.SetRoot(s, a.Id, inspected); return new(r.Project, r.Inspection); };
        });
        calls.Write("projects", "remove", ProjectsJson.Default.ProjectRemoveArgs, ProjectsJson.Default.ProjectResult,
            (a, _) => Task.FromResult<Func<IWriteScope, ProjectResult>>(s => new(store.Remove(s, a.Id, a.OnlyIfEmpty))));
        calls.Write("projects", "removeWithSessions", ProjectsJson.Default.ProjectRemoveWithSessionsArgs, ProjectsJson.Default.ProjectRemoveWithSessionsResult,
            async (a, c) =>
            {
                if (c.Peer is not OwnerPeer) throw new CallFailed("Forbidden.", "forbidden");
                var project = Live(a.Id);
                var prepared = sessionCleanup is null ? [] : await sessionCleanup.PrepareDeleteAsync(project.Id, project.Machine, c.Cancellation);
                return s =>
                {
                    var current = store.Get(s, a.Id);
                    if (current is null || current.RemovedAt is not null)
                        throw new KeyNotFoundException("That project is gone.");
                    var deleted = sessionCleanup is null ? [] : sessionCleanup.DeleteInScope(s, current.Id, prepared);
                    var removed = store.Remove(s, current.Id, onlyIfEmpty: false);
                    return new ProjectRemoveWithSessionsResult(removed, deleted);
                };
            }, a => $"project-remove:{a.Id}");
    }
    private ProjectRecord Live(string id) => store.Get(id) is { RemovedAt: null } p ? p : throw new KeyNotFoundException("That project is gone.");
    private IProjectFolders Folders(string machine) => foldersOn(machine) ?? throw new KeyNotFoundException("That machine is unavailable.");

    private static ProjectRecord? FindActiveProject(Func<string, ProjectRecord?> lookup, FolderInspection inspected,
        string? mainCheckoutPath, IReadOnlyList<string> siblingPaths, bool includeSelf)
    {
        if (includeSelf && lookup(inspected.RootPath) is { RemovedAt: null } direct) return direct;
        if (!string.IsNullOrWhiteSpace(mainCheckoutPath)
            && !string.Equals(mainCheckoutPath, inspected.RootPath, StringComparison.Ordinal)
            && lookup(mainCheckoutPath) is { RemovedAt: null } main)
            return main;
        if (inspected.CommonDir is { } common
            && !string.Equals(common, Path.Combine(inspected.RootPath, ".git"), StringComparison.Ordinal)
            && Path.GetDirectoryName(common) is { Length: > 0 } commonParent
            && !string.Equals(commonParent, inspected.RootPath, StringComparison.Ordinal)
            && lookup(commonParent) is { RemovedAt: null } fromCommon)
            return fromCommon;
        foreach (var sibling in siblingPaths)
        {
            if (string.IsNullOrWhiteSpace(sibling) || string.Equals(sibling, inspected.RootPath, StringComparison.Ordinal))
                continue;
            if (lookup(sibling) is { RemovedAt: null } matched)
                return matched;
        }
        return null;
    }
}
