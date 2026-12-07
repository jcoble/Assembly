using System.Globalization;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Engine.Workflows.Definitions;
using Assembly.Infrastructure.Engine.Workflows;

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

internal sealed record DiscoveredExternalSession(
    string NativeSessionId,
    string Provider,
    string? Icon,
    string TranscriptPath,
    string Cwd,
    string Title,
    string? Model,
    string? BranchHint,
    long UpdatedAtMs,
    int? MessageCount,
    string? LatestTurnPreview,
    string? ResumeCommand,
    string Machine = "local",
    string? OwnedSessionId = null);

/// <summary>Provider-specific transcript parsing boundary. Callers select by <see cref="VendorFamily"/> without branching on provider names.</summary>
internal interface IProviderTranscriptAdapter
{
    string VendorFamily { get; }
    string? DiscoverChildTranscript(string providerHome, string parentNativeSessionId, string childSessionId, CancellationToken ct);
    TranscriptReadResult ReadEntries(string transcriptPath, string? expectedSessionId, int maxEntries, long maxBytes, int maxTextChars, CancellationToken ct);
    IReadOnlyList<DiscoveredExternalSession> DiscoverExternalSessions(
        string providerHome,
        string providerId,
        string? icon,
        int maxSessions,
        CancellationToken ct);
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

    internal const int DiscoveryMaxWalkDepth = 6;
    internal const int DiscoveryHeadBytes = 64 * 1024;
    internal const int DiscoveryMaxFirstLineBytes = 2 * 1024 * 1024;
    internal const int DiscoveryTailBytes = 32 * 1024;
    internal const int DiscoveryMaxTitleChars = 120;
    internal const int DiscoveryMaxPreviewChars = 200;

    internal static bool IsSafeSessionId(string? sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId) && sessionId.Length <= 128 &&
        !sessionId.Contains('/') && !sessionId.Contains('\\') && !sessionId.Contains('\0') &&
        !sessionId.Contains("..", StringComparison.Ordinal) && !sessionId.Any(char.IsControl);

    internal static void ValidateSafeSessionId(string sessionId, string label)
    {
        if (!IsSafeSessionId(sessionId))
            throw new CallBadArguments($"Invalid {label}.");
    }

    internal static bool IsSymlink(FileSystemInfo info) =>
        info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0;

    internal static List<(string Path, DateTime LastWriteUtc)> CollectRecentJsonlCandidates(
        string rootDir,
        int maxDepth,
        Func<string, bool>? skipDirectoryName,
        Func<string, bool>? skipFileName,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var results = new List<(string Path, DateTime LastWriteUtc)>();
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
            return results;

        var rootInfo = new DirectoryInfo(rootDir);
        if (IsSymlink(rootInfo))
            return results;

        var pending = new Stack<(string Dir, int Depth)>();
        pending.Push((rootDir, 0));

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, depth) = pending.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(dir); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                FileSystemInfo info;
                try
                {
                    info = Directory.Exists(entry) ? new DirectoryInfo(entry) : new FileInfo(entry);
                    if (IsSymlink(info)) continue;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }

                if (info is DirectoryInfo)
                {
                    if (depth >= maxDepth) continue;
                    var dirName = Path.GetFileName(entry);
                    if (skipDirectoryName is not null && skipDirectoryName(dirName)) continue;
                    pending.Push((entry, depth + 1));
                    continue;
                }

                var fileName = Path.GetFileName(entry);
                if (!fileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) continue;
                if (skipFileName is not null && skipFileName(fileName)) continue;

                try
                {
                    results.Add((entry, info.LastWriteTimeUtc));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }

        results.Sort(static (left, right) =>
        {
            var cmp = right.LastWriteUtc.CompareTo(left.LastWriteUtc);
            return cmp != 0 ? cmp : string.CompareOrdinal(left.Path, right.Path);
        });
        return results;
    }

    internal static (IReadOnlyList<string> HeadLines, IReadOnlyList<string> TailLines) ReadBoundedHeadAndTailLines(
        string path, int headBytes, int tailBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var length = stream.Length;
        if (length <= 0) return ([], []);

        if (length <= (long)headBytes + tailBytes)
            return (SplitLines(ReadExactUpTo(stream, (int)length, ct), dropFirst: false, dropLastIfPartial: false), []);

        var headBuffer = ReadExactUpTo(stream, headBytes, ct);
        var hasNewline = Array.IndexOf(headBuffer, (byte)'\n') >= 0;
        if (!hasNewline && stream.Position < length && headBytes < DiscoveryMaxFirstLineBytes)
        {
            // An opening record (e.g., session_meta with large instructions) can exceed 64 KiB; grow in bounded chunks up to 2 MiB.
            using var extended = new MemoryStream(Math.Min((int)Math.Min(length, DiscoveryMaxFirstLineBytes), headBytes * 2));
            extended.Write(headBuffer, 0, headBuffer.Length);
            while (extended.Length < DiscoveryMaxFirstLineBytes && stream.Position < length)
            {
                var chunk = ReadExactUpTo(stream, (int)Math.Min(headBytes, DiscoveryMaxFirstLineBytes - extended.Length), ct);
                if (chunk.Length == 0) break;
                extended.Write(chunk, 0, chunk.Length);
                if (Array.IndexOf(chunk, (byte)'\n') >= 0) { hasNewline = true; break; }
            }
            headBuffer = extended.ToArray();
        }

        var headEnd = stream.Position;
        var reachedEof = headEnd >= length;
        var headLines = hasNewline || reachedEof
            ? SplitLines(headBuffer, dropFirst: false, dropLastIfPartial: !reachedEof)
            : [];
        if (reachedEof) return (headLines, []);

        var tailStart = Math.Max(headEnd, length - tailBytes);
        var tailReadBytes = (int)(length - tailStart);
        if (tailReadBytes <= 0) return (headLines, []);

        stream.Seek(tailStart, SeekOrigin.Begin);
        var dropFirst = tailStart > headEnd || (headBuffer.Length > 0 && headBuffer[^1] != (byte)'\n');
        return (headLines, SplitLines(ReadExactUpTo(stream, tailReadBytes, ct), dropFirst, dropLastIfPartial: false));
    }

    internal static string? TryCanonicalExistingDirectory(string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd) || cwd.Length > 4096 || cwd.Contains('\0') || cwd.Any(char.IsControl))
            return null;
        if (!Path.IsPathFullyQualified(cwd)) return null;
        if (cwd.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]).Any(part => part is "." or ".."))
            return null;
        if (!Directory.Exists(cwd)) return null;
        try
        {
            var canonical = WorkflowPaths.Canonical(cwd, "cwd");
            return Directory.Exists(canonical) ? canonical : null;
        }
        catch (Exception error) when (error is WorkflowFieldException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string? TryCanonicalExistingFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var canonical = WorkflowPaths.Canonical(path, "transcriptPath");
            return File.Exists(canonical) ? canonical : null;
        }
        catch (Exception error) when (error is WorkflowFieldException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string? FormatResumeCommand(
        string? vendorFamily,
        string? cliExecutable,
        string nativeSessionId,
        string? cwd)
    {
        if (string.IsNullOrWhiteSpace(nativeSessionId)) return null;
        var family = (vendorFamily ?? "").Trim().ToLowerInvariant();
        var executable = !string.IsNullOrWhiteSpace(cliExecutable)
            ? cliExecutable.Trim()
            : family switch
            {
                "claude" => "claude",
                "codex" => "codex",
                "antigravity" => "agy",
                _ => null
            };
        if (string.IsNullOrWhiteSpace(executable)) return null;

        var quotedExec = ShellQuote(executable);
        var quotedId = ShellQuote(nativeSessionId.Trim());
        var command = family switch
        {
            "claude" => $"{quotedExec} --resume {quotedId}",
            "codex" => $"{quotedExec} resume {quotedId}",
            "antigravity" => $"{quotedExec} --conversation {quotedId}",
            _ => null
        };
        if (command is null) return null;
        return string.IsNullOrWhiteSpace(cwd)
            ? command
            : $"cd {ShellQuote(cwd.Trim())} && {command}";
    }

    internal static string? FormatTurnPreview(string role, string? text)
    {
        var compact = CollapseSingleLine(text);
        if (string.IsNullOrEmpty(compact)) return null;
        var prefix = role == "user" ? "You: " : "Agent: ";
        return Clip(prefix + compact, DiscoveryMaxPreviewChars);
    }

    internal static string ResolveTitle(string? explicitTitle, string? firstPrompt, string cwd, string fallbackId)
    {
        var chosen = CollapseSingleLine(explicitTitle);
        if (string.IsNullOrEmpty(chosen))
            chosen = CollapseSingleLine(firstPrompt);
        if (string.IsNullOrEmpty(chosen))
            chosen = Path.GetFileName(Path.TrimEndingDirectorySeparator(cwd));
        if (string.IsNullOrEmpty(chosen))
            chosen = fallbackId;
        return Clip(chosen, DiscoveryMaxTitleChars);
    }

    internal static string? ReadNonEmptyString(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        var text = value.GetString()?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    internal static string CollapseSingleLine(string? text)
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

    private static byte[] ReadExactUpTo(FileStream stream, int maxBytes, CancellationToken ct)
    {
        var buffer = new byte[maxBytes];
        var filled = 0;
        while (filled < maxBytes)
        {
            ct.ThrowIfCancellationRequested();
            var read = stream.Read(buffer, filled, maxBytes - filled);
            if (read == 0) break;
            filled += read;
        }
        return filled == maxBytes ? buffer : buffer[..filled];
    }

    private static List<string> SplitLines(byte[] bytes, bool dropFirst, bool dropLastIfPartial)
    {
        var lines = new List<string>();
        if (bytes.Length == 0) return lines;

        var endedWithNewline = bytes[^1] == (byte)'\n';
        var text = Encoding.UTF8.GetString(bytes);
        var parts = text.Split('\n');
        var start = dropFirst ? 1 : 0;
        var end = dropLastIfPartial && !endedWithNewline ? parts.Length - 1 : parts.Length;
        for (var i = start; i < end; i++)
        {
            var trimmed = parts[i].Trim();
            if (trimmed.Length > 0 && trimmed[0] == '{')
                lines.Add(trimmed);
        }
        return lines;
    }

    private static string ShellQuote(string value)
    {
        if (value.Length > 0 && value.All(IsShellSafe)) return value;
        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    private static bool IsShellSafe(char ch) =>
        ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '@' or '%' or '+' or '=' or ':' or ',' or '.' or '/' or '-';
}

internal sealed class GenericJsonlTranscriptAdapter : IProviderTranscriptAdapter
{
    public string VendorFamily => "*";

    public string? DiscoverChildTranscript(string providerHome, string parentNativeSessionId, string childSessionId, CancellationToken ct) => null;

    public IReadOnlyList<DiscoveredExternalSession> DiscoverExternalSessions(
        string providerHome,
        string providerId,
        string? icon,
        int maxSessions,
        CancellationToken ct) => [];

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
