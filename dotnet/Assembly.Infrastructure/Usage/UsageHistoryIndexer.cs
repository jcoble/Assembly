using System.Globalization;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Database;

namespace Assembly.Infrastructure.Usage;

/// <summary>
/// Incrementally indexes local provider JSONL transcripts into <c>usage_history_events</c> on demand
/// (triggered by <c>usage/refreshHistory</c>). Data-driven source table, symlink-safe, bounded, cancellable.
/// </summary>
internal sealed class UsageHistoryIndexer
{
    private const int MaxWalkDepth = 8;
    private const int HeaderBytes = 64 * 1024;
    private const int IdentityHeaderBytes = 4 * 1024;

    private delegate string? SourceParser(
        string provider,
        string sourceKind,
        string sourceKey,
        string filePath,
        byte[] chunkBytes,
        int chunkLength,
        long chunkStartOffset,
        string? initialModel,
        long nowMicros,
        List<UsageIndexedEvent> output);

    private sealed record LocalSourceSpec(
        string Provider,
        string SourceKind,
        string RelativeDir,
        SourceParser Parse);

    private static readonly LocalSourceSpec[] SourceSpecs =
    [
        new("claude", "claude-jsonl", ".claude/projects", ParseClaudeJsonl),
        new("codex", "codex-jsonl", ".codex/sessions", ParseCodexJsonl),
        new("codex", "codex-jsonl", ".codex/archived_sessions", ParseCodexJsonl)
    ];

    private readonly UsageHistoryStore _store;
    private readonly TimeProvider _time;
    private readonly string _userHome;

    public UsageHistoryIndexer(UsageHistoryStore store, TimeProvider time, string? userHome = null)
    {
        _store = store;
        _time = time;
        _userHome = userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    internal async Task<List<(UsageSourceCursor Cursor, IReadOnlyList<UsageIndexedEvent> Events)>> CollectUpdatesAsync(
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var existingCursors = _store.LoadCursors(ct);
        var nowMicros = _time.GetUtcNow().ToUnixTimeMilliseconds() * 1_000L;
        var updates = new List<(UsageSourceCursor Cursor, IReadOnlyList<UsageIndexedEvent> Events)>();

        if (string.IsNullOrWhiteSpace(_userHome)) return updates;

        foreach (var spec in SourceSpecs)
        {
            ct.ThrowIfCancellationRequested();
            var rootDir = Path.Combine(_userHome, spec.RelativeDir);
            if (!Directory.Exists(rootDir) || IsSymlink(rootDir)) continue;

            var files = new List<string>();
            CollectJsonlFiles(rootDir, depth: 0, files, ct);
            files.Sort(StringComparer.Ordinal);

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                var sourceKey = $"source-{Fnv1a64(file):x16}";
                var cursorKey = UsageHistoryStore.CursorKey(spec.Provider, "local", spec.SourceKind, sourceKey);
                existingCursors.TryGetValue(cursorKey, out var previous);

                var read = await ReadIncrementalAsync(file, previous, ct);
                if (read is null) continue;

                var initialModel = previous is not null &&
                    previous.FileIdentity == read.Value.FileIdentity &&
                    read.Value.ChunkStartOffset > 0
                    ? previous.LastModel
                    : null;

                var events = new List<UsageIndexedEvent>();
                var lastModel = initialModel;
                if (read.Value.ChunkLength > 0)
                {
                    lastModel = spec.Parse(
                        spec.Provider,
                        spec.SourceKind,
                        sourceKey,
                        file,
                        read.Value.ChunkBytes,
                        read.Value.ChunkLength,
                        read.Value.ChunkStartOffset,
                        initialModel,
                        nowMicros,
                        events);
                }

                var nextCursor = new UsageSourceCursor(
                    spec.Provider,
                    "local",
                    spec.SourceKind,
                    sourceKey,
                    read.Value.FileIdentity,
                    read.Value.NextOffset,
                    nowMicros,
                    lastModel);

                if (previous is not null &&
                    previous.FileIdentity == nextCursor.FileIdentity &&
                    previous.ByteOffset == nextCursor.ByteOffset &&
                    previous.LastModel == nextCursor.LastModel &&
                    events.Count == 0)
                    continue;

                updates.Add((nextCursor, events));
            }
        }

        return updates;
    }

    internal static int ApplyUpdates(
        IWriteScope scope,
        IReadOnlyList<(UsageSourceCursor Cursor, IReadOnlyList<UsageIndexedEvent> Events)> updates)
    {
        var total = 0;
        foreach (var (cursor, events) in updates)
        {
            UsageHistoryStore.WriteIndexedSource(scope, cursor, events);
            total += events.Count;
        }
        return total;
    }

    private static async Task<(string FileIdentity, long ChunkStartOffset, long NextOffset, byte[] ChunkBytes, int ChunkLength)?> ReadIncrementalAsync(
        string filePath,
        UsageSourceCursor? previous,
        CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;

            await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var fileLen = stream.Length;
            var headerLen = (int)Math.Min(fileLen, IdentityHeaderBytes);
            var headerBuf = new byte[headerLen];
            var headerRead = 0;
            while (headerRead < headerLen)
            {
                var n = await stream.ReadAsync(headerBuf.AsMemory(headerRead, headerLen - headerRead), ct);
                if (n == 0) break;
                headerRead += n;
            }
            var firstNewline = headerRead > 0 ? Array.IndexOf(headerBuf, (byte)'\n', 0, headerRead) : -1;
            var identityBytesLen = firstNewline >= 0 ? firstNewline + 1 : headerRead;
            var identity = $"file-{Fnv1a64WithPrefix(filePath, headerBuf.AsSpan(0, identityBytesLen)):x16}";

            var offset = previous is not null && previous.FileIdentity == identity && previous.ByteOffset <= fileLen
                ? previous.ByteOffset
                : 0L;

            if (offset == fileLen)
                return (identity, offset, offset, [], 0);

            stream.Seek(offset, SeekOrigin.Begin);
            var remaining = fileLen - offset;
            if (remaining <= 0) return (identity, offset, offset, [], 0);

            var maxRead = (int)Math.Min(remaining, 16 * 1024 * 1024);
            var buffer = new byte[maxRead];
            var totalRead = 0;
            while (totalRead < maxRead)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(totalRead, maxRead - totalRead), ct);
                if (n == 0) break;
                totalRead += n;
            }
            if (totalRead == 0) return (identity, offset, offset, [], 0);

            var lastNewline = Array.LastIndexOf(buffer, (byte)'\n', totalRead - 1);
            if (lastNewline < 0) return (identity, offset, offset, [], 0);

            var completeLen = lastNewline + 1;
            return (identity, offset, offset + completeLen, buffer, completeLen);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ParseClaudeJsonl(
        string provider,
        string sourceKind,
        string sourceKey,
        string filePath,
        byte[] chunkBytes,
        int chunkLength,
        long chunkStartOffset,
        string? initialModel,
        long nowMicros,
        List<UsageIndexedEvent> output)
    {
        var byEventId = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (lineByteOffset, rawLine) in EnumerateUtf8Lines(chunkBytes, chunkLength, chunkStartOffset))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] != '{') continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
                    continue;
                if (!message.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
                    continue;

                var inputTokens = ReadLong(usage, "input_tokens");
                var outputTokens = ReadLong(usage, "output_tokens");
                var cacheRead = ReadLong(usage, "cache_read_input_tokens");
                var cacheWrite = ReadLong(usage, "cache_creation_input_tokens");
                if (inputTokens == 0 && outputTokens == 0 && cacheRead == 0 && cacheWrite == 0) continue;

                var ownedId = ReadString(root, "sessionId") ?? "local-session";
                var turnId = ReadString(root, "parentUuid");
                var cwd = ReadString(root, "cwd");
                var projectId = string.IsNullOrWhiteSpace(cwd) ? null : Path.GetFileName(cwd.TrimEnd('/'));
                var model = ReadString(message, "model") ?? "unknown";
                var eventId = ReadString(message, "id")
                    ?? ReadString(root, "uuid")
                    ?? $"line-{Fnv1a64($"{sourceKind}:{sourceKey}:{lineByteOffset}:{line}"):x16}";
                var occurred = ReadTimestampMicros(root, "timestamp", nowMicros);

                var item = new UsageIndexedEvent(
                    provider, "local", sourceKind, sourceKey, eventId, occurred,
                    model, projectId, cwd, ownedId, turnId, null,
                    inputTokens, outputTokens, cacheRead, cacheWrite, 0);

                if (byEventId.TryGetValue(eventId, out var existingIndex))
                    output[existingIndex] = item;
                else
                {
                    byEventId[eventId] = output.Count;
                    output.Add(item);
                }
            }
            catch (JsonException) { }
        }
        return initialModel;
    }

    private static string? ParseCodexJsonl(
        string provider,
        string sourceKind,
        string sourceKey,
        string filePath,
        byte[] chunkBytes,
        int chunkLength,
        long chunkStartOffset,
        string? initialModel,
        long nowMicros,
        List<UsageIndexedEvent> output)
    {
        var (ownedId, cwd, headerModel) = ReadCodexHeaderContext(filePath, chunkStartOffset, readTailModel: string.IsNullOrWhiteSpace(initialModel));
        var model = !string.IsNullOrWhiteSpace(initialModel) ? initialModel : headerModel;
        foreach (var (lineByteOffset, rawLine) in EnumerateUtf8Lines(chunkBytes, chunkLength, chunkStartOffset))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] != '{') continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var type = ReadString(root, "type");
                if (type == "session_meta" && root.TryGetProperty("payload", out var meta) && meta.ValueKind == JsonValueKind.Object)
                {
                    ownedId = ReadString(meta, "id") ?? ownedId;
                    cwd = ReadString(meta, "cwd") ?? cwd;
                    continue;
                }
                if (type == "turn_context" && root.TryGetProperty("payload", out var turnCtx) && turnCtx.ValueKind == JsonValueKind.Object)
                {
                    model = ReadString(turnCtx, "model") ?? model;
                    continue;
                }
                if (type != "event_msg" ||
                    !root.TryGetProperty("payload", out var payload) ||
                    payload.ValueKind != JsonValueKind.Object ||
                    ReadString(payload, "type") != "token_count" ||
                    !payload.TryGetProperty("info", out var info) ||
                    info.ValueKind != JsonValueKind.Object ||
                    !info.TryGetProperty("last_token_usage", out var usage) ||
                    usage.ValueKind != JsonValueKind.Object)
                    continue;

                var rawInput = ReadLong(usage, "input_tokens");
                var outputTokens = ReadLong(usage, "output_tokens");
                var cacheRead = ReadLong(usage, "cached_input_tokens");
                var cacheWrite = ReadLong(usage, "cache_write_input_tokens");
                var reasoning = ReadLong(usage, "reasoning_output_tokens");
                // Codex raw input includes cached tokens; store uncached input so totals never double-count cache.
                var uncachedInput = Math.Max(0, rawInput - cacheRead - cacheWrite);
                if (uncachedInput == 0 && outputTokens == 0 && cacheRead == 0 && reasoning == 0) continue;

                var projectId = string.IsNullOrWhiteSpace(cwd) ? null : Path.GetFileName(cwd.TrimEnd('/'));
                var eventId = $"line-{Fnv1a64($"{sourceKind}:{sourceKey}:{lineByteOffset}:{line}"):x16}";
                var occurred = ReadTimestampMicros(root, "timestamp", nowMicros);

                output.Add(new UsageIndexedEvent(
                    provider, "local", sourceKind, sourceKey, eventId, occurred,
                    model ?? "unknown", projectId, cwd, ownedId ?? "local-session",
                    $"token-count-{lineByteOffset}", null,
                    uncachedInput, outputTokens, cacheRead, cacheWrite, reasoning));
            }
            catch (JsonException) { }
        }
        return model;
    }

    private static IEnumerable<(long LineByteOffset, string Line)> EnumerateUtf8Lines(
        byte[] buffer,
        int length,
        long chunkStartOffset)
    {
        var start = 0;
        while (start < length)
        {
            var nl = Array.IndexOf(buffer, (byte)'\n', start, length - start);
            var end = nl >= 0 ? nl : length;
            var lineLen = end - start;
            if (lineLen > 0 && buffer[end - 1] == (byte)'\r')
                lineLen--;
            var line = Encoding.UTF8.GetString(buffer, start, lineLen);
            yield return (chunkStartOffset + start, line);
            start = nl >= 0 ? nl + 1 : length;
        }
    }

    private static (string? SessionId, string? Cwd, string? Model) ReadCodexHeaderContext(
        string filePath,
        long chunkStartOffset,
        bool readTailModel)
    {
        string? sessionId = null;
        string? cwd = null;
        string? model = null;
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var prefixCap = chunkStartOffset > 0 ? Math.Min(chunkStartOffset, HeaderBytes) : Math.Min(stream.Length, HeaderBytes);
            var buffer = new byte[prefixCap];
            var read = stream.Read(buffer, 0, buffer.Length);
            var text = Encoding.UTF8.GetString(buffer, 0, read);
            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] != '{') continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var type = ReadString(root, "type");
                    if (type == "session_meta" && root.TryGetProperty("payload", out var meta) && meta.ValueKind == JsonValueKind.Object)
                    {
                        sessionId ??= ReadString(meta, "id");
                        cwd ??= ReadString(meta, "cwd");
                    }
                    else if (type == "turn_context" && root.TryGetProperty("payload", out var ctx) && ctx.ValueKind == JsonValueKind.Object)
                    {
                        model = ReadString(ctx, "model") ?? model;
                    }
                    if (!readTailModel && sessionId is not null && cwd is not null) break;
                }
                catch (JsonException) { }
            }

            if (readTailModel && chunkStartOffset > HeaderBytes)
            {
                var tailStart = Math.Max(0L, chunkStartOffset - HeaderBytes);
                var tailLen = (int)(chunkStartOffset - tailStart);
                stream.Seek(tailStart, SeekOrigin.Begin);
                var tailBuf = new byte[tailLen];
                var tailRead = stream.Read(tailBuf, 0, tailLen);
                foreach (var rawLine in Encoding.UTF8.GetString(tailBuf, 0, tailRead).Split('\n'))
                {
                    var line = rawLine.Trim();
                    if (line.Length == 0 || line[0] != '{') continue;
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (ReadString(root, "type") == "turn_context" &&
                            root.TryGetProperty("payload", out var ctx) &&
                            ctx.ValueKind == JsonValueKind.Object)
                        {
                            model = ReadString(ctx, "model") ?? model;
                        }
                    }
                    catch (JsonException) { }
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return (sessionId, cwd, model);
    }

    private static void CollectJsonlFiles(string dir, int depth, List<string> output, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (depth > MaxWalkDepth) return;
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
            {
                ct.ThrowIfCancellationRequested();
                if (IsSymlink(entry)) continue;
                if (Directory.Exists(entry))
                    CollectJsonlFiles(entry, depth + 1, output, ct);
                else if (entry.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                    output.Add(entry);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static long ReadTimestampMicros(JsonElement obj, string property, long fallbackMicros)
    {
        if (!obj.TryGetProperty(property, out var prop)) return fallbackMicros;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var numeric))
        {
            if (numeric < 10_000_000_000L) return numeric * 1_000_000L;
            if (numeric < 10_000_000_000_000L) return numeric * 1_000L;
            return numeric;
        }
        if (prop.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(prop.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            return dto.ToUnixTimeMilliseconds() * 1_000L;
        return fallbackMicros;
    }

    private static long ReadLong(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var prop)) return 0;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var value))
            return Math.Max(0, value);
        return 0;
    }

    private static string? ReadString(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var prop) || prop.ValueKind != JsonValueKind.String) return null;
        var value = prop.GetString()?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static bool IsSymlink(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    private static ulong Fnv1a64(string text)
    {
        ulong hash = 14695981039346656037UL;
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            hash ^= b;
            hash *= 1099511628211UL;
        }
        return hash;
    }

    private static ulong Fnv1a64WithPrefix(string prefix, ReadOnlySpan<byte> payload)
    {
        ulong hash = 14695981039346656037UL;
        foreach (var b in Encoding.UTF8.GetBytes(prefix))
        {
            hash ^= b;
            hash *= 1099511628211UL;
        }
        hash ^= 0;
        hash *= 1099511628211UL;
        foreach (var b in payload)
        {
            hash ^= b;
            hash *= 1099511628211UL;
        }
        return hash;
    }
}
