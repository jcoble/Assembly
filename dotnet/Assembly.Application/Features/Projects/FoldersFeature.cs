using Assembly.Application.Common.Projects;
using Assembly.Application.Common.Calls;

namespace Assembly.Application.Features.Projects;

/// <summary>Machine-local reads, registered on each owning host.</summary>
internal sealed class FoldersFeature(IProjectFolders folders) : IFeature
{
    public void Register(ICallRegistry calls)
    {
        calls.Read("folders", "list", ProjectsJson.Default.FolderListArgs, ProjectsJson.Default.FolderListing,
            (a, c) => a.Filter is null && !a.IncludeHidden && a.Limit is null
                ? folders.ListAsync(a.Path, c.Cancellation)
                : folders.ListAsync(a.Path, a.Filter, a.IncludeHidden, Math.Clamp(a.Limit ?? 500, 1, 500), c.Cancellation));
        calls.Read("folders", "inspect", ProjectsJson.Default.FolderPathArgs, ProjectsJson.Default.FolderInspection,
            (a, c) => a.AllowSubfolder
                ? folders.InspectAsync(a.Path, allowSubfolder: true, c.Cancellation)
                : folders.InspectAsync(a.Path, c.Cancellation));
        calls.Read("folders", "worktreeRoots", ProjectsJson.Default.FolderRootArgs, ProjectsJson.Default.WorktreeRootsInfo,
            (a, c) => folders.WorktreeRootsAsync(a.Root, c.Cancellation));
        calls.Read("folders", "refs", ProjectsJson.Default.FolderRefsArgs, ProjectsJson.Default.RefPage,
            (a, c) => folders.RefsAsync(a.Root, a.CheckoutPath, a.Filter, a.After, a.Limit, c.Cancellation));
        calls.Read("folders", "worktrees", ProjectsJson.Default.FolderRootArgs, ProjectsJson.Default.FolderWorktrees,
            async (a, c) => new FolderWorktrees(await folders.WorktreesAsync(a.Root, c.Cancellation)));
    }
}
