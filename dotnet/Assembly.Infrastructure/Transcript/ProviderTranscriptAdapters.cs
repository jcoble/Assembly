using System.Globalization;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Calls;

namespace Assembly.Infrastructure.Transcript;

internal sealed record ImportedTranscriptEntry(
    string Role,
    string Text,
    string? ToolName,
    string? ToolState,
    long TimestampMs);

internal sealed record TranscriptReadResult(
    IReadOnlyList<ImportedTranscriptEntry> Entries,
    int TotalSeen,
    bool Truncated,
    string? DerivedTitle,
    string? DerivedModel);

/// <summary>Provider-specific transcript parsing boundary. Callers select by <see cref="VendorFamily"/> without branching on provider names.</summary>
internal interface IProviderTranscriptAdapter
{
    string VendorFamily { get; }
    string? DiscoverChildTranscript(string providerHome, string parentNativeSessionId, string childSessionId, CancellationToken ct);
    TranscriptReadResult ReadEntries(string transcriptPath, string? expectedSessionId, int maxEntries, long maxBytes, int maxTextChars, CancellationToken ct);
}

internal static class ProviderTranscriptRegistry
{
    private static readonly IProviderTranscriptAdapter Fallback = new GenericJsonlTranscriptAdapter();
    private static readonly IProviderTranscriptAdapter[] Adapters = [new ClaudeTranscriptAdapter(), new CodexTranscriptAdapter()];

    internal static IProviderTranscriptAdapter ForVendorFamily(string? vendorFamily)
    {
        if (string.IsNullOrWhiteSpace(vendorFamily)) return Fallback;
        var trimmed = vendorFamily.Trim();
        return Adapters.FirstOrDefault(adapter => string.Equals(adapter.VendorFamily, trimmed, StringComparison.OrdinalIgnoreCase))
            ?? Fallback;
    }

    internal static IReadOnlyList<string> ReadTailLines(string path, long maxBytes, CancellationToken ct, out bool fileTruncated)
    {
        ct.ThrowIfCancellationRequested();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var length = stream.Length;
        fileTruncated = length > maxBytes;
        var start = fileTruncated ? length - maxBytes : 0L;
        stream.Position = start;

        var lines = new List<string>();
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: !fileTruncated, bufferSize: 16 * 1024);
        if (fileTruncated)
            _ = reader.ReadLine(); // Drop partial first line when seeking mid-file.

        while (reader.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(line))
                lines.Add(line);
        }
        return lines;
    }

    internal static long ParseTimestampMs(JsonElement element, long fallbackMs)
    {
        if (element.TryGetProperty("timestamp", out var ts))
        {
            if (ts.ValueKind == JsonValueKind.Number && ts.TryGetInt64(out var numeric))
                return numeric < 1_000_000_000_000L ? numeric * 1000L : numeric;
            if (ts.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(ts.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                return parsed.ToUnixTimeMilliseconds();
        }
        return fallbackMs;
    }

    internal static string Clip(string text, int maxChars)
    {
        var trimmed = text.Trim();
        if (trimmed.Length <= maxChars) return trimmed;
        return string.Concat(trimmed.AsSpan(0, Math.Max(0, maxChars - 1)).TrimEnd(), "…");
    }

    internal static TranscriptReadResult Finish(List<ImportedTranscriptEntry> all, int maxEntries, bool fileTruncated,
        string? derivedTitle, string? derivedModel)
    {
        var total = all.Count;
        var truncated = fileTruncated || total > maxEntries;
        var kept = total > maxEntries ? all.GetRange(total - maxEntries, maxEntries) : all;
        return new TranscriptReadResult(kept, total, truncated, derivedTitle, derivedModel);
    }

    internal static string? FirstSafeTitle(string? existing, string role, string text)
    {
        if (!string.IsNullOrWhiteSpace(existing) || role != "user" || string.IsNullOrWhiteSpace(text))
            return existing;
        var line = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return line.Length <= 120 ? line : line[..120].TrimEnd();
    }

    internal static void ValidateSafeSessionId(string sessionId, string label)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 128 ||
            sessionId.Contains('/') || sessionId.Contains('\\') || sessionId.Contains('\0') ||
            sessionId.Contains("..", StringComparison.Ordinal) || sessionId.Any(char.IsControl))
            throw new CallBadArguments($"Invalid {label}.");
    }
}

internal sealed class ClaudeTranscriptAdapter : IProviderTranscriptAdapter
{
    public string VendorFamily => "claude";

    public string? DiscoverChildTranscript(string providerHome, string parentNativeSessionId, string childSessionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var projectsDir = Path.Combine(providerHome, "projects");
        if (!Directory.Exists(projectsDir)) return null;

        var directNames = new HashSet<string>(StringComparer.Ordinal)
        {
            $"agent-{childSessionId}.jsonl",
            $"{childSessionId}.jsonl"
        };

        var pending = new Stack<string>();
        pending.Push(projectsDir);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(dir); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                FileSystemInfo info = Directory.Exists(entry) ? new DirectoryInfo(entry) : new FileInfo(entry);
                if (info.LinkTarget is not null) continue;
                if (info is DirectoryInfo)
                {
                    pending.Push(entry);
                    continue;
                }
                var name = Path.GetFileName(entry);
                if (!directNames.Contains(name)) continue;
                if (string.IsNullOrWhiteSpace(parentNativeSessionId) ||
                    entry.Contains(parentNativeSessionId, StringComparison.Ordinal) ||
                    MatchesParent(entry, parentNativeSessionId, ct))
                    return entry;
            }
        }
        return null;
    }

    public TranscriptReadResult ReadEntries(string transcriptPath, string? expectedSessionId, int maxEntries, long maxBytes, int maxTextChars, CancellationToken ct)
    {
        var fallbackMs = File.GetLastWriteTimeUtc(transcriptPath) is var dt
            ? new DateTimeOffset(dt, TimeSpan.Zero).ToUnixTimeMilliseconds()
            : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var lines = ProviderTranscriptRegistry.ReadTailLines(transcriptPath, maxBytes, ct, out var fileTruncated);
        var entries = new List<ImportedTranscriptEntry>();
        string? title = null;
        string? model = null;

        foreach (var line in lines)
        {
            ct.ThrowIfCancellationRequested();
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (expectedSessionId is not null &&
                    root.TryGetProperty("sessionId", out var sid) &&
                    sid.ValueKind == JsonValueKind.String &&
                    !string.Equals(sid.GetString(), expectedSessionId, StringComparison.Ordinal))
                    continue;

                if (root.TryGetProperty("isMeta", out var isMeta) && isMeta.ValueKind == JsonValueKind.True)
                    continue;
                if (expectedSessionId is not null &&
                    root.TryGetProperty("isSidechain", out var sidechain) && sidechain.ValueKind == JsonValueKind.True)
                    continue;

                var type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                if (type is not ("user" or "assistant")) continue;

                var ts = ProviderTranscriptRegistry.ParseTimestampMs(root, fallbackMs);
                if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) continue;

                if (type == "assistant" && model is null &&
                    message.TryGetProperty("model", out var modelEl) && modelEl.ValueKind == JsonValueKind.String)
                    model = modelEl.GetString();

                var textParts = new List<string>();
                if (message.TryGetProperty("content", out var content))
                {
                    if (content.ValueKind == JsonValueKind.String)
                    {
                        textParts.Add(content.GetString() ?? "");
                    }
                    else if (content.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var block in content.EnumerateArray())
                        {
                            if (block.ValueKind != JsonValueKind.Object) continue;
                            var blockType = block.TryGetProperty("type", out var bt) && bt.ValueKind == JsonValueKind.String ? bt.GetString() : null;
                            if (blockType == "text" && block.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                            {
                                textParts.Add(txt.GetString() ?? "");
                            }
                            else if (blockType == "tool_use" && block.TryGetProperty("name", out var toolName) && toolName.ValueKind == JsonValueKind.String)
                            {
                                entries.Add(new ImportedTranscriptEntry("tool", ProviderTranscriptRegistry.Clip(toolName.GetString() ?? "tool", maxTextChars), toolName.GetString(), "completed", ts));
                            }
                        }
                    }
                }

                var joined = string.Join("\n\n", textParts.Where(p => !string.IsNullOrWhiteSpace(p)));
                if (type == "user") joined = StripInjected(joined);
                joined = ProviderTranscriptRegistry.Clip(joined, maxTextChars);
                if (string.IsNullOrEmpty(joined)) continue;

                title = ProviderTranscriptRegistry.FirstSafeTitle(title, type, joined);
                entries.Add(new ImportedTranscriptEntry(type, joined, null, null, ts));
            }
        }

        return ProviderTranscriptRegistry.Finish(entries, maxEntries, fileTruncated, title, model);
    }

    private static bool MatchesParent(string file, string parentId, CancellationToken ct)
    {
        try
        {
            using var reader = new StreamReader(file, Encoding.UTF8);
            var first = reader.ReadLine();
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(first)) return false;
            using var doc = JsonDocument.Parse(first);
            return doc.RootElement.TryGetProperty("sessionId", out var sid) &&
                sid.ValueKind == JsonValueKind.String &&
                string.Equals(sid.GetString(), parentId, StringComparison.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static string StripInjected(string text)
    {
        if (text.StartsWith("This session is being continued from a previous conversation", StringComparison.Ordinal))
            return string.Empty;

        var cleaned = text;
        ReadOnlySpan<(string Open, string Close)> tags =
        [
            ("<task-notification>", "</task-notification>"),
            ("<system-reminder>", "</system-reminder>"),
            ("<local-command-stdout>", "</local-command-stdout>")
        ];
        foreach (var (open, close) in tags)
        {
            while (cleaned.IndexOf(open, StringComparison.Ordinal) is var start and >= 0)
            {
                var end = cleaned.IndexOf(close, start, StringComparison.Ordinal);
                if (end < 0) break;
                cleaned = cleaned.Remove(start, end + close.Length - start);
            }
        }
        return cleaned.Trim();
    }
}

internal sealed class CodexTranscriptAdapter : IProviderTranscriptAdapter
{
    public string VendorFamily => "codex";

    public string? DiscoverChildTranscript(string providerHome, string parentNativeSessionId, string childSessionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var folder in new[] { Path.Combine(providerHome, "sessions"), Path.Combine(providerHome, "archived_sessions") })
        {
            if (!Directory.Exists(folder)) continue;
            var suffix = $"{childSessionId}.jsonl";
            var pending = new Stack<string>();
            pending.Push(folder);
            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var dir = pending.Pop();
                IEnumerable<string> entries;
                try { entries = Directory.EnumerateFileSystemEntries(dir); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
                foreach (var entry in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    FileSystemInfo info = Directory.Exists(entry) ? new DirectoryInfo(entry) : new FileInfo(entry);
                    if (info.LinkTarget is not null) continue;
                    if (info is DirectoryInfo) { pending.Push(entry); continue; }
                    if (Path.GetFileName(entry).EndsWith(suffix, StringComparison.Ordinal) &&
                        MatchesParent(entry, parentNativeSessionId, ct))
                        return entry;
                }
            }
        }
        return null;
    }

    private const int HeaderScanBytes = 64 * 1024;

    public TranscriptReadResult ReadEntries(string transcriptPath, string? expectedSessionId, int maxEntries, long maxBytes, int maxTextChars, CancellationToken ct)
    {
        var fallbackMs = File.GetLastWriteTimeUtc(transcriptPath) is var dt
            ? new DateTimeOffset(dt, TimeSpan.Zero).ToUnixTimeMilliseconds()
            : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var lines = ProviderTranscriptRegistry.ReadTailLines(transcriptPath, maxBytes, ct, out var fileTruncated);
        var entries = new List<ImportedTranscriptEntry>();
        string? title = null;
        string? model = null;

        if (fileTruncated)
            model = InspectHeader(transcriptPath, expectedSessionId, ct);

        foreach (var line in lines)
        {
            ct.ThrowIfCancellationRequested();
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                var type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                var ts = ProviderTranscriptRegistry.ParseTimestampMs(root, fallbackMs);

                if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) continue;

                if (type == "session_meta")
                {
                    if (expectedSessionId is not null &&
                        payload.TryGetProperty("id", out var metaId) && metaId.ValueKind == JsonValueKind.String &&
                        !string.Equals(metaId.GetString(), expectedSessionId, StringComparison.Ordinal))
                        throw new CallFailed("Transcript file belongs to a different session.", "transcript_mismatch");
                    continue;
                }
                if (type == "turn_context" && model is null &&
                    payload.TryGetProperty("model", out var turnModel) && turnModel.ValueKind == JsonValueKind.String)
                {
                    model = turnModel.GetString();
                    continue;
                }

                if (type == "event_msg")
                {
                    var payloadType = payload.TryGetProperty("type", out var pt) && pt.ValueKind == JsonValueKind.String ? pt.GetString() : null;
                    if (payloadType is "user_message" or "agent_message" &&
                        payload.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
                    {
                        var role = payloadType == "user_message" ? "user" : "assistant";
                        var clipped = ProviderTranscriptRegistry.Clip(msg.GetString() ?? "", maxTextChars);
                        if (!string.IsNullOrEmpty(clipped))
                        {
                            title = ProviderTranscriptRegistry.FirstSafeTitle(title, role, clipped);
                            entries.Add(new ImportedTranscriptEntry(role, clipped, null, null, ts));
                        }
                    }
                    continue;
                }

                if (type == "response_item")
                {
                    var payloadType = payload.TryGetProperty("type", out var pt) && pt.ValueKind == JsonValueKind.String ? pt.GetString() : null;
                    if (payloadType == "function_call" &&
                        payload.TryGetProperty("name", out var toolName) && toolName.ValueKind == JsonValueKind.String)
                    {
                        entries.Add(new ImportedTranscriptEntry("tool", ProviderTranscriptRegistry.Clip(toolName.GetString() ?? "tool", maxTextChars), toolName.GetString(), "completed", ts));
                    }
                    else if (payloadType == "message" &&
                             payload.TryGetProperty("role", out var roleEl) && roleEl.ValueKind == JsonValueKind.String &&
                             roleEl.GetString() is "user" or "assistant" &&
                             payload.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                    {
                        var role = roleEl.GetString()!;
                        var textParts = new List<string>();
                        foreach (var block in content.EnumerateArray())
                        {
                            if (block.ValueKind != JsonValueKind.Object) continue;
                            var bt = block.TryGetProperty("type", out var bte) && bte.ValueKind == JsonValueKind.String ? bte.GetString() : null;
                            if (bt is "input_text" or "output_text" or "text" &&
                                block.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                                textParts.Add(txt.GetString() ?? "");
                        }
                        var clipped = ProviderTranscriptRegistry.Clip(string.Join("\n\n", textParts), maxTextChars);
                        if (!string.IsNullOrEmpty(clipped))
                        {
                            // Avoid duplicating identical consecutive event_msg + response_item lines.
                            if (entries.Count == 0 || entries[^1].Role != role || entries[^1].Text != clipped)
                            {
                                title = ProviderTranscriptRegistry.FirstSafeTitle(title, role, clipped);
                                entries.Add(new ImportedTranscriptEntry(role, clipped, null, null, ts));
                            }
                        }
                    }
                }
            }
        }

        return ProviderTranscriptRegistry.Finish(entries, maxEntries, fileTruncated, title, model);
    }

    private static string? InspectHeader(string transcriptPath, string? expectedSessionId, CancellationToken ct)
    {
        using var stream = new FileStream(transcriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var readLen = (int)Math.Min(stream.Length, HeaderScanBytes);
        if (readLen <= 0) return null;

        var buffer = new byte[readLen];
        var filled = 0;
        while (filled < readLen)
        {
            ct.ThrowIfCancellationRequested();
            var n = stream.Read(buffer, filled, readLen - filled);
            if (n == 0) break;
            filled += n;
        }

        string? model = null;
        var seenMeta = false;
        using var reader = new StreamReader(new MemoryStream(buffer, 0, filled, writable: false), Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                var type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) continue;

                if (type == "session_meta")
                {
                    seenMeta = true;
                    if (expectedSessionId is not null &&
                        payload.TryGetProperty("id", out var metaId) && metaId.ValueKind == JsonValueKind.String &&
                        !string.Equals(metaId.GetString(), expectedSessionId, StringComparison.Ordinal))
                        throw new CallFailed("Transcript file belongs to a different session.", "transcript_mismatch");
                }
                else if (type == "turn_context" && model is null &&
                         payload.TryGetProperty("model", out var turnModel) && turnModel.ValueKind == JsonValueKind.String)
                {
                    model = turnModel.GetString();
                }

                if (seenMeta && model is not null) break;
            }
        }
        return model;
    }

    private static bool MatchesParent(string file, string parentId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(parentId)) return true;
        try
        {
            using var reader = new StreamReader(file, Encoding.UTF8);
            var first = reader.ReadLine();
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(first)) return false;
            using var doc = JsonDocument.Parse(first);
            if (!doc.RootElement.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
                return false;
            if (payload.TryGetProperty("parent_thread_id", out var parent) && parent.ValueKind == JsonValueKind.String)
                return string.Equals(parent.GetString(), parentId, StringComparison.Ordinal);
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }
}

internal sealed class GenericJsonlTranscriptAdapter : IProviderTranscriptAdapter
{
    public string VendorFamily => "*";

    public string? DiscoverChildTranscript(string providerHome, string parentNativeSessionId, string childSessionId, CancellationToken ct) => null;

    public TranscriptReadResult ReadEntries(string transcriptPath, string? expectedSessionId, int maxEntries, long maxBytes, int maxTextChars, CancellationToken ct)
    {
        var fallbackMs = File.GetLastWriteTimeUtc(transcriptPath) is var dt
            ? new DateTimeOffset(dt, TimeSpan.Zero).ToUnixTimeMilliseconds()
            : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var lines = ProviderTranscriptRegistry.ReadTailLines(transcriptPath, maxBytes, ct, out var fileTruncated);
        var entries = new List<ImportedTranscriptEntry>();
        string? title = null;

        foreach (var line in lines)
        {
            ct.ThrowIfCancellationRequested();
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                var role = root.TryGetProperty("role", out var r) && r.ValueKind == JsonValueKind.String
                    ? r.GetString()
                    : root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                        ? t.GetString()
                        : null;
                if (role is not ("user" or "assistant")) continue;

                var text = root.TryGetProperty("text", out var te) && te.ValueKind == JsonValueKind.String
                    ? te.GetString()
                    : root.TryGetProperty("content", out var ce) && ce.ValueKind == JsonValueKind.String
                        ? ce.GetString()
                        : null;
                if (string.IsNullOrWhiteSpace(text)) continue;

                var clipped = ProviderTranscriptRegistry.Clip(text, maxTextChars);
                if (string.IsNullOrEmpty(clipped)) continue;

                var ts = ProviderTranscriptRegistry.ParseTimestampMs(root, fallbackMs);
                title = ProviderTranscriptRegistry.FirstSafeTitle(title, role, clipped);
                entries.Add(new ImportedTranscriptEntry(role, clipped, null, null, ts));
            }
        }

        return ProviderTranscriptRegistry.Finish(entries, maxEntries, fileTruncated, title, null);
    }
}
