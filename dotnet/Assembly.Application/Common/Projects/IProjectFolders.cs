using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Git;

namespace Assembly.Application.Common.Projects;

public interface IProjectFolders
{
    Task<FolderListing> ListAsync(string path, CancellationToken ct);
    Task<FolderListing> ListAsync(string path, string? filter, bool includeHidden, int limit, CancellationToken ct) =>
        ListAsync(path, ct);
    Task<FolderInspection> InspectAsync(string path, CancellationToken ct);
    Task<FolderInspection> InspectAsync(string path, bool allowSubfolder, CancellationToken ct) =>
        InspectAsync(path, ct);
    Task<WorktreeRootsInfo> WorktreeRootsAsync(string root, CancellationToken ct) =>
        Task.FromResult(new WorktreeRootsInfo(null, []));
    Task<string> ResolveProjectCheckoutAsync(string projectRoot, string checkoutPath, CancellationToken ct) =>
        throw new CallFailed("Checkout path validation is unavailable.", "invalid_folder");
    Task<RefPage> RefsAsync(string root, string? checkoutPath, string? filter, string? after, int limit, CancellationToken ct);
    Task<IReadOnlyList<Worktree>> WorktreesAsync(string root, CancellationToken ct);
}
