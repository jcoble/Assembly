using Assembly.Application.Common.Calls;

namespace Assembly.Application.Features.Chat.SourceControl.PullRequests;

public sealed partial class PullRequestReader
{
    public Task<PrFileContext> FileAsync(string root, int number, string path, string baseSha, string headSha, CancellationToken ct) =>
        FileCore(root, null, number, path, baseSha, headSha, repositoryVerified: false, ct);

    public Task<PrFileContext> ProjectFileAsync(string root, string repository, int number, string path, string baseSha, string headSha, CancellationToken ct) =>
        FileCore(root, GitHubRepository.Parse(repository), number, path, baseSha, headSha, repositoryVerified: false, ct);

    public Task<PrFileContext> FileForRepositoryAsync(string localRoot, string repository, int number, string path, string baseSha, string headSha, CancellationToken ct) =>
        FileCore(localRoot, GitHubRepository.Parse(repository), number, path, baseSha, headSha, repositoryVerified: true, ct);

    private async Task<PrFileContext> FileCore(string root, string? repository, int number, string path, string baseSha, string headSha, bool repositoryVerified, CancellationToken ct)
    {
        ValidatePath(path);
        ValidateRevision(baseSha);
        ValidateRevision(headSha);
        var detail = repository is null
            ? await DetailAsync(root, number, ct)
            : repositoryVerified
                ? await DetailForRepositoryAsync(root, repository, number, ct)
                : await ProjectDetailAsync(root, repository, number, ct);
        if (detail.BaseSha != baseSha || detail.HeadSha != headSha)
            throw new CallFailed("This pull request changed. Refresh it before reading the file.");
        var file = detail.Files.FirstOrDefault(file => file.Path == path) ?? throw new CallFailed("That file is not in this pull request.");
        var oldPath = file.PreviousPath ?? file.Path;
        ValidatePath(oldPath);
        var before = file.Status == "added" ? null : await BlobAsync(detail.Repository, oldPath, baseSha, ct);
        var after = file.Status == "removed" ? null : await BlobAsync(detail.Repository, file.Path, headSha, ct);
        var patch = await patches.ReadAsync(path, oldPath, before, after, ct);
        return new(path, patch.Unstaged, patch.Binary, patch.Truncated);
    }

    private async Task<ReadOnlyMemory<byte>> BlobAsync(string repository, string path, string sha, CancellationToken ct)
    {
        var encoded = string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
        return await github.ReadRawAsync($"/repos/{repository}/contents/{encoded}?ref={sha}", ct);
    }

    private void ValidatePath(string path) => patches.ValidatePath(path);

    private static void ValidateRevision(string sha)
    {
        if (sha.Length != 40 || sha.Any(ch => ch is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new CallFailed("Invalid pull request revision.");
    }
}
