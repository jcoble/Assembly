using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Assembly.Application.Common.Calls;

namespace Assembly.Application.Features.Chat.Rows.History;

/// <summary>Summary metadata for one session's persisted history on its owning host.</summary>
public sealed record HistoryFacts(
    long? LowSeq,
    long? HighSeq,
    long RowCount,
    long TotalBytes,
    string? ActiveRunId = null);

/// <summary>Arguments for <c>rows/history_chunk</c>: pull up to <c>MaxBytes</c> of older rows + tool details gzipped.</summary>
internal sealed record HistoryChunkArgs(
    [property: JsonRequired] string Session,
    long BeforeSeq = long.MaxValue,
    int MaxBytes = RemoteHistoryStore.DefaultDownloadChunkBytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExpectedSource? ExpectedSource = null);

/// <summary>Arguments for <c>rows/history_after</c>: pull up to <c>MaxBytes</c> of newer rows + tool details gzipped.</summary>
internal sealed record HistoryAfterArgs(
    [property: JsonRequired] string Session,
    long AfterSeq = 0,
    int MaxBytes = RemoteHistoryStore.DefaultDownloadChunkBytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExpectedSource? ExpectedSource = null);

/// <summary>Arguments for <c>rows/history_download</c>: inspect or kick off background caching for a session.</summary>
internal sealed record HistoryDownloadReadArgs(
    [property: JsonRequired] string Session,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Machine = null);

/// <summary>Wire row carried inside a gzipped history chunk.</summary>
public sealed record HistoryChunkRow(
    long Seq,
    string? RunId,
    string? ItemId,
    string Kind,
    JsonElement Payload,
    long CreatedAt);

/// <summary>Tool detail carried alongside its tool row inside a gzipped history chunk.</summary>
public sealed record HistoryChunkToolDetail(
    string ItemId,
    string? Summary,
    string? Input,
    string? Output,
    string? Diff,
    string? Path,
    long OutputBytes,
    long DiffBytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool OutputTruncated = false,
    IReadOnlyList<ToolTerminalState>? Terminals = null);

/// <summary>Uncompressed JSON body inside a gzipped history chunk.</summary>
public sealed record HistoryChunkPayload(
    IReadOnlyList<HistoryChunkRow> Rows,
    IReadOnlyList<HistoryChunkToolDetail> ToolDetails);

/// <summary>Reply for <c>rows/history_chunk</c> and <c>rows/history_after</c>.</summary>
public sealed record HistoryChunkReply(
    string GzipBase64,
    long? LowSeq,
    long? HighSeq,
    long ChunkBytes,
    bool HasMore,
    string? ActiveRunId = null);

/// <summary>Live progress for one remote session's local SQLite history download (published on <c>historyDownload</c>).</summary>
public sealed record HistoryDownloadProgress(
    string Machine,
    string RouteMachine,
    string SessionId,
    long TotalBytes,
    long CoveredBytes,
    string Phase,
    bool Ready,
    string? Error = null)
{
    /// <summary>Exact 20% threshold (<c>ceil(totalBytes / 5)</c>): once reached, Chat opens while the rest finishes in the background.</summary>
    public static bool IsReady(long coveredBytes, long totalBytes) =>
        totalBytes <= 0 || coveredBytes >= (totalBytes / 5) + (totalBytes % 5 != 0 ? 1 : 0);
}

/// <summary>Persisted local SQLite coverage facts for one remote session.</summary>
public sealed record RemoteHistoryCoverage(
    string Machine,
    string RouteMachine,
    string SessionId,
    long? LowSeq,
    long? HighSeq,
    long RemoteHighSeq,
    long RowCount,
    long TotalBytes,
    long CoveredBytes,
    bool StartComplete,
    bool DownloadComplete);

/// <summary>GZip compression helpers for history chunks.</summary>
public static class HistoryGzip
{
    public const int MaxDecompressedBytes = 16 * 1024 * 1024;

    public static string Compress(HistoryChunkPayload payload)
    {
        var raw = JsonSerializer.SerializeToUtf8Bytes(payload, RowJsonContext.Rows.HistoryChunkPayload);
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(raw, 0, raw.Length);
        return Convert.ToBase64String(output.GetBuffer(), 0, (int)output.Length);
    }

    public static HistoryChunkPayload Decompress(string gzipBase64)
    {
        var compressed = Convert.FromBase64String(gzipBase64);
        using var input = new MemoryStream(compressed);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;
        int read;
        while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > MaxDecompressedBytes)
                throw new InvalidDataException("History chunk exceeds decompressed safety limit.");
            raw.Write(buffer, 0, read);
        }
        return JsonSerializer.Deserialize(raw.GetBuffer().AsSpan(0, (int)raw.Length), RowJsonContext.Rows.HistoryChunkPayload)
            ?? new HistoryChunkPayload([], []);
    }
}
