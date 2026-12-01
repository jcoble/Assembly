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
    long TimestampMs,
    string? Command = null);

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

    private static readonly string[] CommandInputKeys = ["command", "cmd", "CommandLine"];
    private static readonly string[] DetailInputKeys =
    [
        "file_path",
        "path",
        "pattern",
        "query",
        "url",
        "Url",
        "description",
        "TargetFile",
        "AbsolutePath",
        "DirectoryPath",
        "SearchPath",
        "code"
    ];

    internal static IProviderTranscriptAdapter ForVendorFamily(string? vendorFamily)
    {
        if (string.IsNullOrWhiteSpace(vendorFamily)) return Fallback;
        var trimmed = vendorFamily.Trim();
        return Adapters.FirstOrDefault(adapter => string.Equals(adapter.VendorFamily, trimmed, StringComparison.OrdinalIgnoreCase))
            ?? Fallback;
    }

    /// <summary>
    /// Normalizes a native sub-agent identifier from persisted <c>subagent:&lt;child&gt;</c> or compound
    /// <c>subagent:&lt;parent&gt;:subagent:&lt;child&gt;</c> row IDs down to the bare child transcript ID.
    /// </summary>
    internal static string NormalizeChildSessionId(string rawChildId)
    {
        var trimmed = rawChildId.Trim();
        const string compoundMarker = ":subagent:";
        var compoundIndex = trimmed.LastIndexOf(compoundMarker, StringComparison.Ordinal);
        if (compoundIndex >= 0)
        {
            var suffix = trimmed[(compoundIndex + compoundMarker.Length)..];
            if (suffix.Length > 0) return suffix;
        }
        const string prefix = "subagent:";
        if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
        {
            var suffix = trimmed[prefix.Length..];
            if (suffix.Length > 0) return suffix;
        }
        return trimmed;
    }

    /// <summary>Extracts a concise summary and optional shell command from a tool input object or JSON/text payload.</summary>
    internal static (string? Summary, string? Command) ExtractToolDetails(JsonElement input, int maxChars)
    {
        if (input.ValueKind == JsonValueKind.String)
        {
            var raw = input.GetString()?.Trim();
            if (string.IsNullOrEmpty(raw)) return (null, null);
            if (raw.Length >= 2 && raw[0] == '{' && raw[^1] == '}')
            {
                try
                {
                    using var parsed = JsonDocument.Parse(raw);
                    if (parsed.RootElement.ValueKind == JsonValueKind.Object)
                        return ExtractToolDetails(parsed.RootElement, maxChars);
                }
                catch (JsonException)
                {
                    // Fall through to plain-text tool input preview.
                }
            }
            var firstLine = CollapseSingleLine(raw);
            return string.IsNullOrEmpty(firstLine) ? (null, null) : (Clip(firstLine, maxChars), null);
        }

        if (input.ValueKind != JsonValueKind.Object)
            return (null, null);

        foreach (var key in CommandInputKeys)
        {
            if (input.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String)
            {
                var line = CollapseSingleLine(val.GetString());
                if (!string.IsNullOrEmpty(line))
                {
                    var clipped = Clip(line, maxChars);
                    return (clipped, clipped);
                }
            }
        }

        foreach (var key in DetailInputKeys)
        {
            if (input.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String)
            {
                var line = CollapseSingleLine(val.GetString());
                if (!string.IsNullOrEmpty(line))
                    return (Clip(line, maxChars), null);
            }
        }

        return (null, null);
    }

    internal static string StripTaggedBlocks(string text, ReadOnlySpan<(string Open, string Close)> tags)
    {
        var cleaned = text;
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

    private static string CollapseSingleLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var sb = new StringBuilder(Math.Min(text.Length, 256));
        var inSpace = false;
        foreach (var ch in text.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!inSpace)
                {
                    sb.Append(' ');
                    inSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                inSpace = false;
            }
            if (sb.Length >= 1024) break;
        }
        return sb.ToString().Trim();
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
