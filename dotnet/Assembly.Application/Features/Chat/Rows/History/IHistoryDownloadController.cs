namespace Assembly.Application.Features.Chat.Rows.History;

/// <summary>Application-layer seam for inspecting active remote history download progress without coupling to Infrastructure.</summary>
public interface IHistoryDownloadController
{
    HistoryDownloadProgress? GetProgress(string sessionId, string? machine = null);
    IReadOnlyList<HistoryDownloadProgress> AllProgress();
}
