using System.Text;
using System.Text.Json;

namespace Assembly.Infrastructure.Transcript;

/// <summary>Claude Code transcript discovery and JSONL projection (including sub-agent <c>SubagentHandback</c> replies).</summary>
internal sealed class ClaudeTranscriptAdapter : IProviderTranscriptAdapter
{
    private const string HandbackToolName = "SubagentHandback";

    private static readonly string[] DiscoveryIgnoredUserPrefixes =
    [
        "<",
        "Caveat:",
        "[Request interrupted"
    ];

    public string VendorFamily => "claude";

    public IReadOnlyList<DiscoveredExternalSession> DiscoverExternalSessions(
        string providerHome,
        string providerId,
        string? icon,
        int maxSessions,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (maxSessions <= 0 || string.IsNullOrWhiteSpace(providerHome))
            return [];

        var projectsDir = Path.Combine(providerHome, "projects");
        var candidates = ProviderTranscriptRegistry.CollectRecentJsonlCandidates(
            projectsDir,
            ProviderTranscriptRegistry.DiscoveryMaxWalkDepth,
            skipDirectoryName: static name => string.Equals(name, "subagents", StringComparison.OrdinalIgnoreCase),
            skipFileName: static name => name.StartsWith("agent-", StringComparison.OrdinalIgnoreCase),
            ct);

        var inspectCap = Math.Min(candidates.Count, Math.Max(maxSessions * 2, 32));
        var results = new List<DiscoveredExternalSession>(Math.Min(maxSessions, inspectCap));
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < inspectCap && results.Count < maxSessions; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (filePath, lastWriteUtc) = candidates[i];
            if (TryInspectCandidate(filePath, lastWriteUtc, providerId, icon, ct) is not { } item)
                continue;
            if (seenIds.Add(item.NativeSessionId))
                results.Add(item);
        }

        results.Sort(static (left, right) =>
        {
            var cmp = right.UpdatedAtMs.CompareTo(left.UpdatedAtMs);
            return cmp != 0 ? cmp : string.CompareOrdinal(left.NativeSessionId, right.NativeSessionId);
        });
        return results;
    }

    private DiscoveredExternalSession? TryInspectCandidate(
        string filePath,
        DateTime lastWriteUtc,
        string providerId,
        string? icon,
        CancellationToken ct)
    {
        IReadOnlyList<string> headLines;
        IReadOnlyList<string> tailLines;
        try
        {
            (headLines, tailLines) = ProviderTranscriptRegistry.ReadBoundedHeadAndTailLines(
                filePath,
                ProviderTranscriptRegistry.DiscoveryHeadBytes,
                ProviderTranscriptRegistry.DiscoveryTailBytes,
                ct);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var fileMtimeMs = new DateTimeOffset(lastWriteUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var state = new DiscoveryScanState();

        if (!ScanDiscoveryLines(headLines, state, ct) || !ScanDiscoveryLines(tailLines, state, ct))
            return null;

        var sessionId = state.SessionId;
        if (string.IsNullOrWhiteSpace(sessionId))
            sessionId = Path.GetFileNameWithoutExtension(filePath);
        if (!ProviderTranscriptRegistry.IsSafeSessionId(sessionId))
            return null;

        var canonicalCwd = ProviderTranscriptRegistry.TryCanonicalExistingDirectory(state.Cwd);
        if (canonicalCwd is null)
            return null;

        var canonicalPath = ProviderTranscriptRegistry.TryCanonicalExistingFile(filePath);
        if (canonicalPath is null)
            return null;

        var title = ProviderTranscriptRegistry.ResolveTitle(
            state.AiTitle ?? state.Summary,
            state.FirstUserPrompt ?? state.LastPrompt,
            canonicalCwd,
            sessionId);
        var preview = state.LatestTurnPreview ??
            (string.IsNullOrWhiteSpace(state.LastPrompt)
                ? null
                : ProviderTranscriptRegistry.FormatTurnPreview("user", state.LastPrompt));
        var resumeCommand = ProviderTranscriptRegistry.FormatResumeCommand(VendorFamily, null, sessionId, canonicalCwd);
        var updatedAtMs = state.LatestTimestampMs > 0 ? state.LatestTimestampMs : fileMtimeMs;

        return new DiscoveredExternalSession(
            NativeSessionId: sessionId,
            Provider: providerId,
            Icon: icon,
            TranscriptPath: canonicalPath,
            Cwd: canonicalCwd,
            Title: title,
            Model: state.Model,
            BranchHint: state.GitBranch,
            UpdatedAtMs: updatedAtMs,
            MessageCount: state.MessageCount > 0 ? state.MessageCount : null,
            LatestTurnPreview: preview,
            ResumeCommand: resumeCommand);
    }

    private static bool ScanDiscoveryLines(IReadOnlyList<string> lines, DiscoveryScanState state, CancellationToken ct)
    {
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

                if (root.TryGetProperty("isSidechain", out var sidechain) && sidechain.ValueKind == JsonValueKind.True)
                    return false;

                state.SessionId ??= ProviderTranscriptRegistry.ReadNonEmptyString(root, "sessionId")
                    ?? ProviderTranscriptRegistry.ReadNonEmptyString(root, "session_id");
                if (ProviderTranscriptRegistry.ReadNonEmptyString(root, "cwd") is { } cwd)
                    state.Cwd = cwd;
                if (ProviderTranscriptRegistry.ReadNonEmptyString(root, "gitBranch") is { } branch &&
                    !string.Equals(branch, "HEAD", StringComparison.Ordinal))
                    state.GitBranch = branch;

                var ts = ProviderTranscriptRegistry.ParseTimestampMs(root, 0);
                if (ts > state.LatestTimestampMs)
                    state.LatestTimestampMs = ts;

                var type = ProviderTranscriptRegistry.ReadNonEmptyString(root, "type");
                if (type == "ai-title" && ProviderTranscriptRegistry.ReadNonEmptyString(root, "aiTitle") is { } aiTitle)
                {
                    state.AiTitle = aiTitle;
                    continue;
                }
                if (type == "summary" && ProviderTranscriptRegistry.ReadNonEmptyString(root, "summary") is { } summary)
                {
                    state.Summary = summary;
                    continue;
                }
                if (type == "last-prompt" && ProviderTranscriptRegistry.ReadNonEmptyString(root, "lastPrompt") is { } lastPrompt)
                {
                    var cleanedLast = CleanDiscoveryUserText(lastPrompt);
                    if (!string.IsNullOrEmpty(cleanedLast))
                        state.LastPrompt = cleanedLast;
                    continue;
                }

                if (type is not ("user" or "assistant")) continue;
                if (root.TryGetProperty("isMeta", out var isMeta) && isMeta.ValueKind == JsonValueKind.True)
                    continue;
                if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
                    continue;

                if (type == "assistant" && ProviderTranscriptRegistry.ReadNonEmptyString(message, "model") is { } model)
                    state.Model = model;

                var text = ExtractSpokenText(message);
                if (type == "user")
                    text = CleanDiscoveryUserText(text);
                if (string.IsNullOrWhiteSpace(text)) continue;

                state.MessageCount++;
                if (type == "user" && state.FirstUserPrompt is null)
                    state.FirstUserPrompt = text;
                state.LatestTurnPreview = ProviderTranscriptRegistry.FormatTurnPreview(type, text);
            }
        }
        return true;
    }

    private static string ExtractSpokenText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content))
            return string.Empty;
        if (content.ValueKind == JsonValueKind.String)
            return content.GetString() ?? string.Empty;
        if (content.ValueKind != JsonValueKind.Array)
            return string.Empty;

        var parts = new List<string>();
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            var blockType = ProviderTranscriptRegistry.ReadNonEmptyString(block, "type");
            if (blockType == "text" &&
                block.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
            {
                var value = txt.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                    parts.Add(value);
            }
        }
        return parts.Count == 0 ? string.Empty : string.Join("\n\n", parts);
    }

    private static string CleanDiscoveryUserText(string text)
    {
        var cleaned = StripInjected(text).Trim();
        if (string.IsNullOrEmpty(cleaned)) return string.Empty;
        foreach (var prefix in DiscoveryIgnoredUserPrefixes)
        {
            if (cleaned.StartsWith(prefix, StringComparison.Ordinal))
                return string.Empty;
        }
        return cleaned;
    }

    private sealed class DiscoveryScanState
    {
        public string? SessionId;
        public string? Cwd;
        public string? GitBranch;
        public string? Model;
        public string? AiTitle;
        public string? Summary;
        public string? LastPrompt;
        public string? FirstUserPrompt;
        public string? LatestTurnPreview;
        public long LatestTimestampMs;
        public int MessageCount;
    }

    public string? DiscoverChildTranscript(string providerHome, string parentNativeSessionId, string childSessionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var normalizedChildId = ProviderTranscriptRegistry.NormalizeChildSessionId(childSessionId);
        if (string.IsNullOrWhiteSpace(normalizedChildId)) return null;

        var projectsDir = Path.Combine(providerHome, "projects");
        if (!Directory.Exists(projectsDir)) return null;

        var directNames = new HashSet<string>(StringComparer.Ordinal)
        {
            $"agent-{normalizedChildId}.jsonl",
            $"{normalizedChildId}.jsonl"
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
                            else if (blockType == "tool_use" && block.TryGetProperty("name", out var toolNameEl) && toolNameEl.ValueKind == JsonValueKind.String)
                            {
                                var toolName = toolNameEl.GetString() ?? "tool";
                                var hasInput = block.TryGetProperty("input", out var inputEl);
                                if (string.Equals(toolName, HandbackToolName, StringComparison.Ordinal))
                                {
                                    // Claude sub-agents deliver their final assistant answer via SubagentHandback.input.message.
                                    if (hasInput && inputEl.ValueKind == JsonValueKind.Object &&
                                        inputEl.TryGetProperty("message", out var handbackMsg) &&
                                        handbackMsg.ValueKind == JsonValueKind.String &&
                                        !string.IsNullOrWhiteSpace(handbackMsg.GetString()))
                                    {
                                        textParts.Add(handbackMsg.GetString()!);
                                    }
                                    continue;
                                }

                                var (summary, command) = hasInput
                                    ? ProviderTranscriptRegistry.ExtractToolDetails(inputEl, maxTextChars)
                                    : (null, null);
                                var displayText = ProviderTranscriptRegistry.Clip(summary ?? toolName, maxTextChars);
                                entries.Add(new ImportedTranscriptEntry("tool", displayText, toolName, "completed", ts, command));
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

        ReadOnlySpan<(string Open, string Close)> tags =
        [
            ("<task-notification>", "</task-notification>"),
            ("<system-reminder>", "</system-reminder>"),
            ("<local-command-stdout>", "</local-command-stdout>")
        ];
        return ProviderTranscriptRegistry.StripTaggedBlocks(text, tags);
    }
}
