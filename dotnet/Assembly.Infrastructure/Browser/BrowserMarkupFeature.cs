using System.Text;
using System.Text.Json.Serialization;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Engine;
using Assembly.Application.Common.Images;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Domain.Sessions;
using Assembly.Infrastructure.Chat.Attachments;

namespace Assembly.Infrastructure.Browser;

/// <summary>
/// Desktop-only embedded browser markup bridge over the socket:
/// <c>browser/markupBegin</c>, <c>browser/markupChunk</c>, <c>browser/markupCommit</c>, and
/// <c>browser/markupDrop</c> stream an annotated browser capture over <c>/socket/bulk</c> and save
/// it into the owning machine's <see cref="AttachmentStore"/>, and <c>browser/sendMarkup</c>
/// submits the formatted markup prompt + saved screenshot through <see cref="IEngineDoor"/> so the
/// native GPUIKit chat session receives the turn directly without the SvelteKit shell calling
/// Chat <c>rows/*</c>, <c>send/*</c>, <c>drafts/*</c>, or <c>attachments/*</c> RPCs.
/// </summary>
internal sealed class BrowserMarkupFeature : IFeature
{
    public const string Feature = "browser";

    /// <summary>Maximum bytes carried by one <c>browser/markupChunk</c> frame.</summary>
    public const int ChunkBytes = AttachmentsFeature.ChunkBytes;

    /// <summary>Maximum concurrent staged markup uploads per WebSocket connection.</summary>
    public const int MaxOpen = AttachmentsFeature.MaxOpen;

    /// <summary>Upper bound on UTF-8 prompt bytes accepted by <c>browser/sendMarkup</c>.</summary>
    public const int MaxPromptBytes = 64 * 1024;

    private const int MaxAttachmentNameChars = 256;
    private const string AttachmentPrefix = "Attached image: ";

    private readonly SessionStore _sessions;
    private readonly MachineSet _machines;
    private readonly IEngineDoor _door;
    private readonly string _staging;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Upload> _uploads = [];

    public BrowserMarkupFeature(SessionStore sessions, MachineSet machines, IEngineDoor door, string staging)
    {
        _sessions = sessions;
        _machines = machines;
        _door = door;
        _staging = staging;
        if (Directory.Exists(staging))
        {
            foreach (var file in Directory.GetFiles(staging)
                .Where(file => Guid.TryParse(Path.GetFileName(file), out _)))
            {
                File.Delete(file);
            }
        }
    }

    public void Register(ICallRegistry calls)
    {
        calls.Write(Feature, "markupBegin", BrowserMarkupJson.Default.MarkupBeginArgs,
            BrowserMarkupJson.Default.MarkupBegun, (args, call) =>
            {
                RequireOwner(call);
                call.Cancellation.ThrowIfCancellationRequested();
                call.Closed.ThrowIfCancellationRequested();
                var session = RequirePromptSession(args.Session);
                var type = ImageType.ForContentType(args.MimeType)
                    ?? throw new CallFailed("expected a png, jpeg, gif or webp image");
                if (args.Size is < 1 or > AttachmentStore.MaxBytes)
                    throw new CallFailed("images must be 1 byte to 20 MB");
                var name = SanitizeName(args.Name, type);

                return Task.FromResult<Func<IWriteScope, MarkupBegun>>(_ =>
                {
                    call.Cancellation.ThrowIfCancellationRequested();
                    call.Closed.ThrowIfCancellationRequested();
                    var id = Guid.NewGuid().ToString("D");
                    var path = Path.Combine(_staging, id);
                    Upload upload;
                    lock (_gate)
                    {
                        if (_uploads.Values.Count(existing => existing.Connection == call.Connection) >= MaxOpen)
                            throw new CallFailed($"at most {MaxOpen} uploads are open at once; commit or drop one");
                        upload = new Upload(call, session, type, name, args.Size, path);
                        _uploads[id] = upload;
                    }
                    Directory.CreateDirectory(_staging);
                    File.Create(path).Dispose();
                    upload.Start(() => Drop(upload));
                    return new MarkupBegun(id, ChunkBytes);
                });
            }, args => SendFeature.OrderOf(args.Session), (_, call) =>
            {
                Upload? opened;
                lock (_gate) opened = _uploads.Values.FirstOrDefault(upload => ReferenceEquals(upload.Opener, call));
                if (opened is not null) Drop(opened);
            }, bulk: true);

        calls.Write(Feature, "markupChunk", BrowserMarkupJson.Default.MarkupChunkArgs,
            BrowserMarkupJson.Default.MarkupReceived, async (args, call) =>
            {
                RequireOwner(call);
                var upload = Find(args.UploadId, call);
                using var operation = upload.Enter();
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(call.Cancellation, upload.Stopped);
                try
                {
                    stop.Token.ThrowIfCancellationRequested();
                    if (args.Data.Length > ChunkBytes)
                        throw new CallFailed($"a chunk carries at most {ChunkBytes} bytes");
                    if (args.Offset != upload.Written)
                        throw new CallFailed($"expected the chunk at {upload.Written}");
                    if (upload.Written + args.Data.Length > upload.Size)
                        throw new CallFailed("the chunk passes the size begin declared");
                    await using (var file = new FileStream(upload.Path, FileMode.Append, FileAccess.Write,
                        FileShare.None, 4096, FileOptions.Asynchronous))
                    {
                        await file.WriteAsync(args.Data, stop.Token);
                    }
                    upload.Written += args.Data.Length;
                    var written = upload.Written;
                    return _ => new MarkupReceived(written);
                }
                catch
                {
                    Drop(upload);
                    throw;
                }
            }, args => OrderOf(args.UploadId), (args, call) => DropIfOpen(args.UploadId, call.Connection), bulk: true);

        calls.Write(Feature, "markupCommit", BrowserMarkupJson.Default.MarkupCommitArgs,
            BrowserMarkupJson.Default.MarkupSaved, async (args, call) =>
            {
                RequireOwner(call);
                var upload = Find(args.UploadId, call);
                using var operation = upload.Enter();
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(call.Cancellation, upload.Stopped);
                try
                {
                    stop.Token.ThrowIfCancellationRequested();
                    if (upload.Written != upload.Size)
                        throw new CallFailed($"the upload has {upload.Written} of its {upload.Size} bytes");
                    var bytes = await File.ReadAllBytesAsync(upload.Path, stop.Token);
                    if (!upload.Type.Matches(bytes))
                        throw new CallFailed("the bytes are not the image type sent");
                    var path = await _machines.For(upload.Session)
                        .SaveAttachmentAsync(upload.Session, upload.Type, bytes, stop.Token);
                    return _ => new MarkupSaved(upload.Id, upload.Name, upload.Type.ContentType, path);
                }
                finally
                {
                    Drop(upload);
                }
            }, args => OrderOf(args.UploadId), (args, call) => DropIfOpen(args.UploadId, call.Connection), bulk: true);

        calls.Write(Feature, "markupDrop", BrowserMarkupJson.Default.MarkupDropArgs,
            BrowserMarkupJson.Default.MarkupDropped, (args, call) =>
            {
                RequireOwner(call);
                DropIfOpen(args.UploadId, call.Connection);
                return Task.FromResult<Func<IWriteScope, MarkupDropped>>(_ => new MarkupDropped(true));
            }, args => OrderOf(args.UploadId), bulk: true);

        calls.Write(Feature, "sendMarkup", BrowserMarkupJson.Default.SendMarkupArgs,
            BrowserMarkupJson.Default.OwnerPromptAccepted, async (args, call) =>
            {
                RequireOwner(call);
                call.Cancellation.ThrowIfCancellationRequested();
                _ = RequirePromptSession(args.Session);
                if (args.Epoch < 0)
                    throw new CallFailed("epoch must be nonnegative");
                if (args.ClientId is not null && SendFeature.ClientIdError(args.ClientId) is { } clientIdError)
                    throw new CallFailed(clientIdError);

                var trimmedText = (args.Text ?? string.Empty).Trim();
                if (Encoding.UTF8.GetByteCount(trimmedText) > MaxPromptBytes)
                    throw new CallFailed($"markup prompt must be at most {MaxPromptBytes} bytes");

                string? attachmentPath = null;
                string[] attachmentIds = [];
                if (!string.IsNullOrWhiteSpace(args.AttachmentPath))
                {
                    var candidate = args.AttachmentPath.Trim();
                    if (!candidate.StartsWith('/') || candidate.Any(c => char.IsControl(c) || c is '\r' or '\n' or '\t' or '\0'))
                        throw new CallFailed("attachment path must be an absolute path without control characters");
                    attachmentPath = candidate;
                    attachmentIds = [candidate];
                }

                if (trimmedText.Length == 0 && attachmentPath is null)
                    throw new CallFailed("markup prompt or attachment is required");

                var fullText = FormatPromptText(trimmedText, attachmentPath, args.AttachmentName);
                var request = new OwnerPromptRequest(
                    args.Session,
                    fullText,
                    args.ClientId ?? Guid.NewGuid().ToString("N"),
                    attachmentIds,
                    args.Epoch);
                return await _door.PrepareOwnerPromptAsync(request, call.Cancellation);
            }, args => SendFeature.OrderOf(args.Session));

        calls.Closed(connection =>
        {
            List<Upload> remaining;
            lock (_gate)
                remaining = [.. _uploads.Values.Where(upload => upload.Connection == connection)];
            foreach (var upload in remaining)
                Drop(upload);
        });
    }

    private static void RequireOwner(CallContext call)
    {
        if (call.Peer is not OwnerPeer)
            throw new CallFailed("Forbidden.", "forbidden");
    }

    private SessionInfo RequirePromptSession(string sessionId)
    {
        var session = _sessions.Get(sessionId) ?? throw new CallFailed("unknown session");
        if (!session.Helper && session.ParentSessionId is { } parent && _sessions.Get(parent) is not null)
            throw new CallFailed("a subagent's session takes prompts from its parent only");
        return session;
    }

    internal static string FormatPromptText(string trimmedText, string? attachmentPath, string? attachmentName)
    {
        if (attachmentPath is null)
            return trimmedText;
        var label = SanitizeLabel(attachmentName, Path.GetFileName(attachmentPath));
        var reference = $"{AttachmentPrefix}{attachmentPath} ({label})";
        return trimmedText.Length == 0 ? reference : $"{trimmedText}\n\n{reference}";
    }

    private static string SanitizeName(string? raw, ImageType type) =>
        SanitizeLabel(raw, $"browser-markup.{type.Extension}");

    private static string SanitizeLabel(string? raw, string fallback)
    {
        var collapsed = OneLine(raw ?? string.Empty).Trim();
        if (collapsed.Length == 0) collapsed = fallback;
        return collapsed.Length <= MaxAttachmentNameChars
            ? collapsed
            : collapsed[..MaxAttachmentNameChars];
    }

    private static string OneLine(string value)
    {
        var output = new StringBuilder(value.Length);
        var inBreak = false;
        foreach (var ch in value)
        {
            var isBreak = ch is '\r' or '\n';
            if (!isBreak)
            {
                output.Append(ch);
            }
            else if (!inBreak)
            {
                output.Append(' ');
            }
            inBreak = isBreak;
        }
        return output.ToString();
    }

    private Upload Find(string id, CallContext call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return _uploads.TryGetValue(id, out var found) && found.Connection == call.Connection
                ? found
                : throw new CallFailed("unknown upload");
        }
    }

    private void DropIfOpen(string id, string connection)
    {
        Upload? upload;
        lock (_gate) upload = _uploads.GetValueOrDefault(id);
        if (upload?.Connection == connection) Drop(upload);
    }

    private string? OrderOf(string id)
    {
        lock (_gate)
            return _uploads.TryGetValue(id, out var upload) ? SendFeature.OrderOf(upload.Session.SessionId) : null;
    }

    private void Drop(Upload upload)
    {
        lock (_gate) _uploads.Remove(upload.Id);
        upload.Close();
    }

    private sealed class Upload
    {
        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _stop;
        private CancellationTokenRegistration _registration;
        private int _active;
        private bool _closed;
        private bool _cleaned;

        public CallContext Opener { get; }
        public string Connection => Opener.Connection;
        public SessionInfo Session { get; }
        public ImageType Type { get; }
        public string Name { get; }
        public long Size { get; }
        public string Path { get; }
        public string Id => System.IO.Path.GetFileName(Path);
        public CancellationToken Stopped => _stop.Token;
        public long Written { get; set; }

        public Upload(CallContext opener, SessionInfo session, ImageType type, string name, long size, string path)
        {
            Opener = opener;
            Session = session;
            Type = type;
            Name = name;
            Size = size;
            Path = path;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(opener.Closed);
        }

        public void Start(Action drop)
        {
            var registration = Stopped.Register(drop);
            bool dispose;
            lock (_gate)
            {
                dispose = _closed;
                if (!dispose) _registration = registration;
            }
            if (dispose) registration.Dispose();
        }

        public IDisposable Enter()
        {
            lock (_gate)
            {
                if (_closed) throw new CallFailed("unknown upload");
                _active++;
            }
            return new Operation(this);
        }

        public void Close()
        {
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
            }
            _stop.Cancel();
            Cleanup();
        }

        private void Cleanup()
        {
            lock (_gate)
            {
                if (!_closed || _active != 0 || _cleaned) return;
                _cleaned = true;
            }
            try { File.Delete(Path); }
            finally
            {
                _registration.Dispose();
                _stop.Dispose();
            }
        }

        private sealed class Operation(Upload owner) : IDisposable
        {
            private int _disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                lock (owner._gate) owner._active--;
                owner.Cleanup();
            }
        }
    }

    internal sealed record MarkupBeginArgs(
        [property: JsonRequired] string Session,
        [property: JsonRequired] string MimeType,
        [property: JsonRequired] long Size,
        string? Name = null);

    internal sealed record MarkupBegun(string UploadId, int ChunkBytes);

    internal sealed record MarkupChunkArgs(
        [property: JsonRequired] string UploadId,
        [property: JsonRequired] long Offset,
        [property: JsonRequired] byte[] Data);

    internal sealed record MarkupReceived(long Bytes);

    internal sealed record MarkupCommitArgs([property: JsonRequired] string UploadId);

    internal sealed record MarkupSaved(string Id, string Name, string MimeType, string Path);

    internal sealed record MarkupDropArgs([property: JsonRequired] string UploadId);

    internal sealed record MarkupDropped(bool Ok);

    internal sealed record SendMarkupArgs(
        [property: JsonRequired] string Session,
        string? Text = null,
        string? AttachmentPath = null,
        string? AttachmentName = null,
        string? ClientId = null,
        long? Epoch = null);
}
