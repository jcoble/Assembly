namespace Assembly.Infrastructure.Chat.Files;

/// <summary>One bounded directory page, with a generation-bound continuation when more entries remain.</summary>
public sealed record FileListing(IReadOnlyList<FileEntry> Entries, bool Truncated, PageCursor? NextCursor = null);

/// <summary>
/// A bounded multi-directory listing returned in one round-trip for instant workspace tree restore.
/// Missing or deleted folders are reported in <see cref="MissingDirs"/> without failing the batch, and folders past
/// <see cref="DirectoryListing.MaxBatchDirs"/> or <see cref="DirectoryListing.MaxBatchBytes"/> are returned in
/// <see cref="RemainingDirs"/> for follow-up chunks.
/// </summary>
public sealed record FileBatchListing(
    IReadOnlyDictionary<string, FileListing> Directories,
    IReadOnlyList<string> MissingDirs,
    IReadOnlyList<string> RemainingDirs);
