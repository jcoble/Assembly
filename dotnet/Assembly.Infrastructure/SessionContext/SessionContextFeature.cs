using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Images;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Rows.Context;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Infrastructure.Chat.Attachments;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Remote;

namespace Assembly.Infrastructure.SessionContext;

/// <summary>
/// Non-chat summary RPCs for the Session Context panel (<c>sessionContext/touchedFiles</c> and
/// <c>sessionContext/attachments</c>). Computes summaries inside SQLite/stores without exposing Chat <c>rows/*</c>
/// or <c>attachments/*</c> directly to <c>web/</c>.
/// </summary>
internal sealed class SessionContextFeature(
    IAppDatabase db,
    EngineRuntime engine,
    RowStore rows,
    SessionStore sessions,
    AttachmentStore attachments,
    IPathProbe pathProbe,
    string? owningHome,
    string attachmentsRoot,
    RemoteConnections? connections = null) : IFeature
{
    internal const int MaxAttachments = 50;
    internal const int MaxPreviewBytes = 256 * 1024;
    internal const int MaxTotalPreviewBytes = 1536 * 1024;

    public void Register(ICallRegistry calls)
    {
        calls.Read(
            "sessionContext",
            "touchedFiles",
            SessionContextJson.Default.SessionTouchedFilesArgs,
            SessionContextJson.Default.SessionTouchedFilesResult,
            TouchedFilesAsync);
        calls.Read(
            "sessionContext",
            "attachments",
            SessionContextJson.Default.SessionContextAttachmentsArgs,
            SessionContextJson.Default.SessionContextAttachmentsResult,
            AttachmentsAsync);
    }

    internal async Task<SessionTouchedFilesResult> TouchedFilesAsync(
        SessionTouchedFilesArgs args, CallContext call)
    {
        if (call.Peer is not OwnerPeer)
            throw new CallFailed("Owner access is required.", "forbidden");

        call.Cancellation.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(args.SessionId))
            throw new CallBadArguments("sessionId is required.");

        var sessionId = args.SessionId.Trim();
        var session = sessions.Get(sessionId);
        var remoteTarget = ResolveRemoteTarget(args.Machine, session?.Machine);
        if (remoteTarget is not null)
        {
            var remote = connections?.ByName(remoteTarget) ?? TryByEngineMachine(remoteTarget);
            if (remote is not null)
            {
                var forwarded = JsonSerializer.SerializeToElement(
                    new SessionTouchedFilesArgs(sessionId, args.Root, null),
                    SessionContextJson.Default.SessionTouchedFilesArgs);
                var raw = await remote.CallAsync("sessionContext", "touchedFiles", forwarded, false, call.Cancellation)
                    .ConfigureAwait(false);
                return raw.Deserialize(SessionContextJson.Default.SessionTouchedFilesResult)
                    ?? throw new CallFailed("Remote machine returned an invalid touched-files summary.");
            }
            if (session is null)
                throw new MachineUnreachable(remoteTarget, "Remote machine is disconnected.");
        }

        if (session is null)
            throw new CallFailed("Unknown session.", "not_found");

        var isLocal = string.IsNullOrEmpty(session.Machine);
        var folder = isLocal
            ? (!string.IsNullOrWhiteSpace(args.Root) && Path.IsPathFullyQualified(args.Root) ? args.Root : sessions.Root(session))
            : null;

        var touched = rows.FilesTouched(
            sessionId,
            call.Cancellation,
            folder,
            isLocal ? owningHome : null,
            isLocal ? pathProbe : null);

        call.Cancellation.ThrowIfCancellationRequested();

        var codeFiles = touched.Where(item => item.Name is null).ToList();
        var seqTimes = ReadRowTimestamps(sessionId, codeFiles.Select(item => item.LastSeq).Distinct().ToArray(), call.Cancellation);

        var items = new List<SessionTouchedFileItem>(codeFiles.Count);
        foreach (var file in codeFiles)
        {
            call.Cancellation.ThrowIfCancellationRequested();
            var lastMs = seqTimes.TryGetValue(file.LastSeq, out var ts) ? ts : session.UpdatedAt;
            items.Add(new SessionTouchedFileItem(file.Path, file.Count, lastMs, file.Added, file.Removed));
        }

        return new SessionTouchedFilesResult(items);
    }

    internal async Task<SessionContextAttachmentsResult> AttachmentsAsync(
        SessionContextAttachmentsArgs args, CallContext call)
    {
        if (call.Peer is not OwnerPeer)
            throw new CallFailed("Owner access is required.", "forbidden");

        call.Cancellation.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(args.SessionId))
            throw new CallBadArguments("sessionId is required.");

        var sessionId = args.SessionId.Trim();
        var session = sessions.Get(sessionId);
        var remoteTarget = ResolveRemoteTarget(args.Machine, session?.Machine);
        if (remoteTarget is not null)
        {
            var remote = connections?.ByName(remoteTarget) ?? TryByEngineMachine(remoteTarget);
            if (remote is not null)
            {
                var forwarded = JsonSerializer.SerializeToElement(
                    new SessionContextAttachmentsArgs(sessionId, null),
                    SessionContextJson.Default.SessionContextAttachmentsArgs);
                var raw = await remote.CallAsync("sessionContext", "attachments", forwarded, false, call.Cancellation)
                    .ConfigureAwait(false);
                return raw.Deserialize(SessionContextJson.Default.SessionContextAttachmentsResult)
                    ?? throw new CallFailed("Remote machine returned an invalid attachments summary.");
            }
            if (session is null)
                throw new MachineUnreachable(remoteTarget, "Remote machine is disconnected.");
        }

        if (session is null)
            throw new CallFailed("Unknown session.", "not_found");

        var candidates = CollectAttachmentCandidates(sessionId, isLocal: string.IsNullOrEmpty(session.Machine), call.Cancellation);
        var truncated = candidates.Count > MaxAttachments;
        if (truncated) candidates = candidates.GetRange(0, MaxAttachments);

        var items = new List<SessionContextAttachmentItem>(candidates.Count);
        var previewBudget = MaxTotalPreviewBytes;
        foreach (var candidate in candidates)
        {
            call.Cancellation.ThrowIfCancellationRequested();
            var (mimeType, byteLength, previewDataUrl) = await ReadBoundedMetadataAndPreviewAsync(
                sessionId, candidate, previewBudget, call.Cancellation).ConfigureAwait(false);
            if (previewDataUrl is not null)
                previewBudget = Math.Max(0, previewBudget - previewDataUrl.Length);

            items.Add(new SessionContextAttachmentItem(
                candidate.Id,
                candidate.Name,
                mimeType,
                candidate.Path,
                previewDataUrl,
                byteLength));
        }

        return new SessionContextAttachmentsResult(items, truncated);
    }

    private string? ResolveRemoteTarget(string? requestedMachine, string? sessionMachine)
    {
        if (!string.IsNullOrWhiteSpace(requestedMachine))
        {
            var trimmed = requestedMachine.Trim();
            if (!string.Equals(trimmed, "local", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(trimmed, engine.Machine, StringComparison.Ordinal))
                return trimmed;
        }
        return string.IsNullOrWhiteSpace(sessionMachine) ? null : sessionMachine;
    }

    private RemoteMachine? TryByEngineMachine(string machine)
    {
        try { return connections?.ByEngineMachine(db, machine); }
        catch (KeyNotFoundException) { return null; }
    }

    private Dictionary<long, long> ReadRowTimestamps(string sessionId, long[] seqs, CancellationToken ct)
    {
        var map = new Dictionary<long, long>();
        if (seqs.Length == 0) return map;
        var json = JsonSerializer.Serialize(seqs, SessionContextJson.Default.Int64Array);
        var found = db.Query("""
            SELECT seq, created_at FROM rows
            WHERE session_id=$session AND seq IN (SELECT value FROM json_each($seqs))
            """, r => (Seq: r.Long(0), At: r.Long(1)), ct,
            new SqlArg("$session", sessionId), new("$seqs", json));
        foreach (var (seq, at) in found) map[seq] = at;
        return map;
    }

    private List<AttachmentCandidate> CollectAttachmentCandidates(string sessionId, bool isLocal, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<AttachmentCandidate>();

        void Add(string? path, string? name)
        {
            var cleanPath = string.IsNullOrWhiteSpace(path) ? null : path.Trim();
            var cleanName = string.IsNullOrWhiteSpace(name)
                ? (cleanPath is not null ? Path.GetFileName(cleanPath) : null)
                : name.Trim();
            if (string.IsNullOrWhiteSpace(cleanName)) return;
            var key = cleanPath ?? cleanName;
            if (!seen.Add(key)) return;
            list.Add(new AttachmentCandidate(key, cleanName, cleanPath));
        }

        // 1. Structured $.attached rows saved on user prompts.
        var structured = db.Query("""
            SELECT json_extract(a.value, '$.path'), json_extract(a.value, '$.name')
            FROM rows u, json_each(u.payload, '$.attached') a
            WHERE u.session_id=$session AND u.kind='user'
            ORDER BY u.seq DESC
            LIMIT $limit
            """, r => (Path: r.IsNull(0) ? null : r.Text(0), Name: r.IsNull(1) ? null : r.Text(1)), ct,
            new SqlArg("$session", sessionId), new("$limit", MaxAttachments + 1));
        foreach (var (path, name) in structured)
        {
            ct.ThrowIfCancellationRequested();
            Add(path, name);
        }

        // 2. Trailing "Attached image: <path>" lines in user prompts (reusing RowStore.Attachments).
        var prompts = rows.Attachments(sessionId, RowsFeature.AttachmentPrompts, RowsFeature.AttachmentTail, ct);
        foreach (var prompt in prompts)
        {
            ct.ThrowIfCancellationRequested();
            var lines = prompt.Split('\n');
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i].Trim();
                if (string.IsNullOrEmpty(line)) continue;
                if (!line.StartsWith("Attached image: ", StringComparison.Ordinal)) break;
                var (refPath, label) = ParseAttachedImageLine(line["Attached image: ".Length..]);
                if (!string.IsNullOrEmpty(refPath))
                    Add(refPath, label ?? Path.GetFileName(refPath));
            }
        }

        // 3. Saved files in AttachmentStore's per-session directory (local sessions only).
        if (isLocal && IsSafeSessionFolderName(sessionId))
        {
            var folder = Path.Combine(attachmentsRoot, sessionId);
            if (Directory.Exists(folder))
            {
                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(folder); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { files = []; }

                foreach (var file in files.OrderByDescending(File.GetLastWriteTimeUtc))
                {
                    ct.ThrowIfCancellationRequested();
                    var fileName = Path.GetFileName(file);
                    if (AttachmentStore.TypeOfName(fileName) is null) continue;
                    Add(file, fileName);
                    if (list.Count > MaxAttachments) break;
                }
            }
        }

        return list;
    }

    private async Task<(string MimeType, long? ByteLength, string? PreviewDataUrl)> ReadBoundedMetadataAndPreviewAsync(
        string sessionId, AttachmentCandidate candidate, int remainingBudget, CancellationToken ct)
    {
        var ext = Path.GetExtension(candidate.Name).TrimStart('.');
        var inferredMime = ImageType.ForExtension(ext)?.ContentType ?? GuessMimeType(ext);
        if (candidate.Path is null || !attachments.Owns(sessionId, candidate.Path) || !File.Exists(candidate.Path))
            return (inferredMime, null, null);

        FileInfo info;
        try { info = new FileInfo(candidate.Path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return (inferredMime, null, null); }

        var size = info.Length;
        var type = AttachmentStore.TypeOfName(Path.GetFileName(candidate.Path));
        var mime = type?.ContentType ?? inferredMime;

        // Only inline thumbnails for small verified images within remaining frame budget.
        if (type is null || size <= 0 || size > MaxPreviewBytes || size * 4 / 3 + 64 > remainingBudget)
            return (mime, size, null);

        try
        {
            var bytes = await File.ReadAllBytesAsync(candidate.Path, ct).ConfigureAwait(false);
            if (bytes.Length > MaxPreviewBytes || !type.Matches(bytes))
                return (mime, size, null);
            var dataUrl = $"data:{type.ContentType};base64,{Convert.ToBase64String(bytes)}";
            return (type.ContentType, bytes.Length, dataUrl);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (mime, size, null);
        }
    }

    private static (string Path, string? Label) ParseAttachedImageLine(string raw)
    {
        var trimmed = raw.Trim();
        if (string.IsNullOrEmpty(trimmed)) return ("", null);

        var (_, parsed) = PromptPaths.Split("Attached image: " + trimmed);
        if (parsed.Count == 1)
            return (parsed[0].Image.Path, parsed[0].Image.Name);

        // Fallback for bare paths (no label) or paths containing spaces, with optional ") thumbnail: <path>".
        const string thumbnailMarker = ") thumbnail: ";
        var thumbIdx = trimmed.LastIndexOf(thumbnailMarker, StringComparison.Ordinal);
        if (thumbIdx > 0)
            trimmed = trimmed[..(thumbIdx + 1)].TrimEnd();

        if (trimmed.EndsWith(')'))
        {
            var open = trimmed.LastIndexOf(" (", StringComparison.Ordinal);
            if (open > 0)
            {
                var path = trimmed[..open].TrimEnd();
                var label = trimmed[(open + 2)..^1].Trim();
                if (!string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(label))
                    return (path, label);
            }
        }
        return (trimmed, null);
    }

    private static bool IsSafeSessionFolderName(string sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId) &&
        Path.GetFileName(sessionId) == sessionId &&
        sessionId is not ("." or "..") &&
        !sessionId.Contains('/') && !sessionId.Contains('\\');

    private static string GuessMimeType(string extension) => extension.ToLowerInvariant() switch
    {
        "png" => "image/png",
        "jpg" or "jpeg" => "image/jpeg",
        "gif" => "image/gif",
        "webp" => "image/webp",
        "svg" => "image/svg+xml",
        "pdf" => "application/pdf",
        "txt" or "log" => "text/plain",
        "md" => "text/markdown",
        "json" => "application/json",
        _ => "application/octet-stream"
    };

    private sealed record AttachmentCandidate(string Id, string Name, string? Path);
}
