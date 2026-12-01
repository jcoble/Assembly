using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;
using Assembly.Application.Common.Calls;

namespace Assembly.Infrastructure.Chat.Files;

/// <summary>
/// Reads a file in a session's folder for the read-only view, a part at a time. A part is at most <see cref="ChunkBytes"/>
/// and ends at a line end when one is in reach, else between two characters. A file holding a NUL byte or bytes that
/// aren't UTF-8 is binary. Files past <see cref="MaxBytes"/> are refused.
/// </summary>
public static class FileRead
{
    /// <summary>The view's size limit.</summary>
    public const int MaxBytes = 8 * 1024 * 1024;

    /// <summary>Maximum raw bytes for <c>files/readBinary</c> so base64 JSON fits cleanly inside the 4 MiB socket frame.</summary>
    public const int MaxBinaryBytes = 2 * 1024 * 1024;

    /// <summary>
    /// A part's most bytes: JSON writes a control character as six bytes, so even such text stays well inside the
    /// socket's 4 MiB frame.
    /// </summary>
    public const int ChunkBytes = 512 * 1024;

    public static async Task<FileChunk> ReadAsync(string root, string path, long offset, CancellationToken cancellationToken)
    {
        var bytes = await CaptureAsync(root, path, cancellationToken);
        return Chunk(bytes, offset);
    }

    public static async Task<FileBinaryPayload> ReadBinaryAsync(string root, string path, CancellationToken cancellationToken, Action? recheck = null)
    {
        var bytes = await CaptureAsync(root, path, cancellationToken, recheck, MaxBinaryBytes);
        var revision = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var mimeType = DetectMimeType(path, bytes);
        return new FileBinaryPayload(mimeType, bytes.Length, revision, Convert.ToBase64String(bytes));
    }

    internal static async Task<byte[]> CaptureAsync(string root, string path, CancellationToken cancellationToken, Action? recheck = null, int maxBytes = MaxBytes)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var full = SessionPaths.ResolveFile(root, path);
            if (Directory.Exists(full))
                throw new CallFailed("that isn't a file");
            var before = new FileInfo(full);
            if (!before.Exists)
                throw new CallFailed("that file isn't there");
            var length = before.Length;
            var modified = before.LastWriteTimeUtc;
            if (length > maxBytes)
                throw TooLarge(length, maxBytes);
            await using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            // Fixed bound even if another writer grows the file while it is read.
            var bytes = new byte[(int)length + 1];
            var count = 0;
            while (count < bytes.Length)
            {
                var read = await stream.ReadAsync(bytes.AsMemory(count), cancellationToken);
                if (read == 0)
                    break;
                count += read;
            }
            recheck?.Invoke();
            var after = new FileInfo(SessionPaths.ResolveFile(root, path));
            if (after.Exists && after.Length == length && after.LastWriteTimeUtc == modified && count == length)
            {
                Array.Resize(ref bytes, count);
                return bytes;
            }
        }
        throw new CallFailed("revision_changed: the file changed while it was read; try again");
    }

    private static CallFailed TooLarge(long length, int maxBytes) => new(string.Create(CultureInfo.InvariantCulture,
        $"that file is {length / (1024.0 * 1024):0.0#} MiB, more than the {maxBytes / (1024 * 1024)} MiB this view shows"));

    private static string DetectMimeType(string path, ReadOnlySpan<byte> bytes)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var byExt = ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".ico" => "image/x-icon",
            ".avif" => "image/avif",
            ".svg" => "image/svg+xml",
            ".pdf" => "application/pdf",
            _ => null
        };
        if (byExt is not null) return byExt;
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return "image/jpeg";
        if (bytes.Length >= 6 && bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x38) return "image/gif";
        if (bytes.Length >= 12 && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
            bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50) return "image/webp";
        if (bytes.Length >= 2 && bytes[0] == 0x42 && bytes[1] == 0x4D) return "image/bmp";
        return "application/octet-stream";
    }

    internal static FileChunk Chunk(byte[] bytes, long offset, FileChunk? metadata = null)
    {
        if (offset < 0 || offset > bytes.Length)
            throw new CallFailed("the offset is outside the file");
        if (offset < bytes.Length && (bytes[(int)offset] & 0xC0) == 0x80)
            throw new CallFailed("the offset splits a UTF-8 character");
        var revision = metadata?.Revision ?? Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (metadata?.Binary ?? (bytes.AsSpan().Contains((byte)0) || !Utf8.IsValid(bytes)))
            return new FileChunk("", bytes.Length, revision, 0, true, null);
        var start = (int)offset;
        var end = Math.Min(start + ChunkBytes, bytes.Length);
        if (end < bytes.Length)
        {
            var lineEnd = bytes.AsSpan(start, end - start).LastIndexOf((byte)'\n');
            if (lineEnd >= 0)
                end = start + lineEnd + 1;
            else
                // Back off a UTF-8 character's continuation bytes, so the part ends between characters.
                while (end > start && (bytes[end] & 0xC0) == 0x80)
                    end--;
        }
        var lines = metadata?.LineCount ?? (bytes.AsSpan().Count((byte)'\n') + (bytes.Length > 0 && bytes[^1] != '\n' ? 1 : 0));
        return new FileChunk(Encoding.UTF8.GetString(bytes, start, end - start), bytes.Length, revision, lines, false,
            end < bytes.Length ? end : null);
    }
}
