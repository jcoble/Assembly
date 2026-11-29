namespace Assembly.Application.Common.Projects;

/// <summary>Opens the local operating system's native folder picker, returning null when cancelled or unavailable.</summary>
public interface ILocalFolderPicker
{
    Task<string?> PickFolderAsync(string? initialPath, CancellationToken ct);
}
