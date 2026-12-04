namespace Assembly.Application.Common.Projects;

public sealed record FolderInspection(string RootPath, string Title, string? RepoKey, bool IsGit, string? CommonDir, bool Unborn);
public sealed record FolderEntry(string Name, string Path, bool IsGit, string? AlreadyAddedProjectId = null);
public sealed record FolderListing(string Path, IReadOnlyList<string> Directories, bool Truncated, IReadOnlyList<FolderEntry>? Entries = null, int? TotalMatched = null);
public sealed record WorktreeRootsInfo(string? MainCheckoutPath, IReadOnlyList<string> CheckoutPaths);
public sealed record GitRef(string Name, string Kind, string? CheckedOutPath);
public sealed record RefPage(IReadOnlyList<GitRef> Refs, CurrentHead Current, string? Next);
public sealed record CurrentHead(string? Branch, string? Head);
