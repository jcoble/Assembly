using System.Text.Json.Serialization;

namespace Assembly.Infrastructure.SessionContext;

internal sealed record SessionTouchedFilesArgs(
    [property: JsonRequired] string SessionId,
    string? Root = null,
    string? Machine = null);

internal sealed record SessionTouchedFileItem(
    string Path,
    long Count,
    long LastTouchedMs,
    long Added,
    long Removed);

internal sealed record SessionTouchedFilesResult(IReadOnlyList<SessionTouchedFileItem> Files);

internal sealed record SessionContextAttachmentsArgs(
    [property: JsonRequired] string SessionId,
    string? Machine = null);

internal sealed record SessionContextAttachmentItem(
    string Id,
    string Name,
    string MimeType,
    string? Path,
    string? PreviewDataUrl,
    long? ByteLength);

internal sealed record SessionContextAttachmentsResult(
    IReadOnlyList<SessionContextAttachmentItem> Attachments,
    bool Truncated);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SessionTouchedFilesArgs))]
[JsonSerializable(typeof(SessionTouchedFileItem))]
[JsonSerializable(typeof(SessionTouchedFilesResult))]
[JsonSerializable(typeof(SessionContextAttachmentsArgs))]
[JsonSerializable(typeof(SessionContextAttachmentItem))]
[JsonSerializable(typeof(SessionContextAttachmentsResult))]
[JsonSerializable(typeof(long[]))]
internal sealed partial class SessionContextJson : JsonSerializerContext;
