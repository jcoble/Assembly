using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Calls;

namespace Assembly.Infrastructure.Transcript;

/// <summary>Codex rollout transcript discovery and JSONL projection (including <c>custom_tool_call</c> and injected-context stripping).</summary>
internal sealed class CodexTranscriptAdapter : IProviderTranscriptAdapter
{
    private const int HeaderScanBytes = 64 * 1024;

    private static readonly string[] InjectedUserPrefixes =
    [
        "# AGENTS.md instructions",
        "# Files mentioned by the user",
        "<recommended_plugins>",
        "<codex_internal_context",
        "<permissions instructions>"
    ];

    public string VendorFamily => "codex";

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

        var candidates = new List<(string Path, DateTime LastWriteUtc)>();
        foreach (var relative in new[] { "sessions", "archived_sessions" })
        {
            var folder = Path.Combine(providerHome, relative);
            candidates.AddRange(ProviderTranscriptRegistry.CollectRecentJsonlCandidates(
                folder,
                ProviderTranscriptRegistry.DiscoveryMaxWalkDepth,
                skipDirectoryName: null,
                skipFileName: null,
                ct));
        }

        candidates.Sort(static (left, right) =>
        {
            var cmp = right.LastWriteUtc.CompareTo(left.LastWriteUtc);
            return cmp != 0 ? cmp : string.CompareOrdinal(left.Path, right.Path);
        });

        var nonSubagentCap = Math.Max(maxSessions * 2, 32);
        var totalCap = Math.Min(candidates.Count, Math.Max(maxSessions * 4, 64));
        var results = new List<DiscoveredExternalSession>(Math.Min(maxSessions, nonSubagentCap));
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var nonSubagentInspected = 0;

        for (var i = 0; i < totalCap && nonSubagentInspected < nonSubagentCap && results.Count < maxSessions; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (filePath, lastWriteUtc) = candidates[i];
            var (item, isSubagent) = TryInspectCandidate(filePath, lastWriteUtc, providerId, icon, ct);
            if (!isSubagent)
                nonSubagentInspected++;
            if (item is not null && seenIds.Add(item.NativeSessionId))
                results.Add(item);
        }

        results.Sort(static (left, right) =>
        {
            var cmp = right.UpdatedAtMs.CompareTo(left.UpdatedAtMs);
            return cmp != 0 ? cmp : string.CompareOrdinal(left.NativeSessionId, right.NativeSessionId);
        });
        return results;
    }

    private (DiscoveredExternalSession? Session, bool IsSubagent) TryInspectCandidate(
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
            return (null, false);
        }

        var fileMtimeMs = new DateTimeOffset(lastWriteUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var state = new CodexDiscoveryState();

        if (!ScanDiscoveryLines(headLines, state, ct))
            return (null, true);
        if (!ScanDiscoveryLines(tailLines, state, ct))
            return (null, true);

        if (!ProviderTranscriptRegistry.IsSafeSessionId(state.SessionId))
            return (null, false);

        var canonicalCwd = ProviderTranscriptRegistry.TryCanonicalExistingDirectory(state.Cwd);
        if (canonicalCwd is null)
            return (null, false);

        var canonicalPath = ProviderTranscriptRegistry.TryCanonicalExistingFile(filePath);
        if (canonicalPath is null)
            return (null, false);

        var sessionId = state.SessionId!;
        var title = ProviderTranscriptRegistry.ResolveTitle(null, state.FirstUserPrompt, canonicalCwd, sessionId);
        var resumeCommand = ProviderTranscriptRegistry.FormatResumeCommand(VendorFamily, null, sessionId, canonicalCwd);
        var updatedAtMs = state.LatestTimestampMs > 0 ? state.LatestTimestampMs : fileMtimeMs;

        return (new DiscoveredExternalSession(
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
            LatestTurnPreview: state.LatestTurnPreview,
            ResumeCommand: resumeCommand), false);
    }

    private static bool ScanDiscoveryLines(IReadOnlyList<string> lines, CodexDiscoveryState state, CancellationToken ct)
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

                var ts = ProviderTranscriptRegistry.ParseTimestampMs(root, 0);
                if (ts > state.LatestTimestampMs)
                    state.LatestTimestampMs = ts;

                var type = ProviderTranscriptRegistry.ReadNonEmptyString(root, "type");
                if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
                    continue;

                if (type == "session_meta")
                {
                    if (IsSubagentSessionMeta(payload))
                        return false;

                    state.SessionId ??= ProviderTranscriptRegistry.ReadNonEmptyString(payload, "id");
                    state.Cwd ??= ProviderTranscriptRegistry.ReadNonEmptyString(payload, "cwd");
                    state.Model ??= ProviderTranscriptRegistry.ReadNonEmptyString(payload, "model");
                    var metaTs = ProviderTranscriptRegistry.ParseTimestampMs(payload, 0);
                    if (metaTs > state.LatestTimestampMs)
                        state.LatestTimestampMs = metaTs;

                    if (payload.TryGetProperty("git", out var git) && git.ValueKind == JsonValueKind.Object &&
                        ProviderTranscriptRegistry.ReadNonEmptyString(git, "branch") is { } branch &&
                        !string.Equals(branch, "HEAD", StringComparison.Ordinal))
                        state.GitBranch = branch;
                    continue;
                }

                if (type == "turn_context")
                {
                    if (ProviderTranscriptRegistry.ReadNonEmptyString(payload, "model") is { } model)
                        state.Model = model;
                    state.Cwd ??= ProviderTranscriptRegistry.ReadNonEmptyString(payload, "cwd");
                    continue;
                }

                if (type == "event_msg")
                {
                    var payloadType = ProviderTranscriptRegistry.ReadNonEmptyString(payload, "type");
                    if (payloadType is "user_message" or "agent_message" &&
                        payload.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
                    {
                        var role = payloadType == "user_message" ? "user" : "assistant";
                        RecordSpokenTurn(state, role, msg.GetString() ?? string.Empty);
                    }
                    continue;
                }

                if (type == "response_item" &&
                    ProviderTranscriptRegistry.ReadNonEmptyString(payload, "type") == "message" &&
                    ProviderTranscriptRegistry.ReadNonEmptyString(payload, "role") is ("user" or "assistant") and var roleName &&
                    payload.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                {
                    var textParts = new List<string>();
                    foreach (var block in content.EnumerateArray())
                    {
                        if (block.ValueKind != JsonValueKind.Object) continue;
                        var bt = ProviderTranscriptRegistry.ReadNonEmptyString(block, "type");
                        if (bt is "input_text" or "output_text" or "text" &&
                            block.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                        {
                            var part = txt.GetString() ?? string.Empty;
                            if (roleName == "user") part = CleanDiscoveryUserText(part);
                            if (!string.IsNullOrWhiteSpace(part))
                                textParts.Add(part);
                        }
                    }
                    if (textParts.Count > 0)
                        RecordSpokenTurn(state, roleName, string.Join("\n\n", textParts));
                }
            }
        }
        return true;
    }

    private static void RecordSpokenTurn(CodexDiscoveryState state, string role, string rawText)
    {
        var text = role == "user" ? CleanDiscoveryUserText(rawText) : rawText.Trim();
        if (string.IsNullOrWhiteSpace(text)) return;

        var compact = ProviderTranscriptRegistry.CollapseSingleLine(text);
        if (string.IsNullOrEmpty(compact)) return;

        // Avoid double-counting consecutive duplicate event_msg + response_item lines.
        if (state.LastTurnRole == role && string.Equals(state.LastTurnCompact, compact, StringComparison.Ordinal))
            return;

        if (!(role == "assistant" && state.LastTurnRole == "assistant"))
            state.MessageCount++;

        state.LastTurnRole = role;
        state.LastTurnCompact = compact;
        if (role == "user" && state.FirstUserPrompt is null)
            state.FirstUserPrompt = text;
        state.LatestTurnPreview = ProviderTranscriptRegistry.FormatTurnPreview(role, compact);
    }

    private static string CleanDiscoveryUserText(string text)
    {
        var cleaned = StripInjected(text).Trim();
        if (string.IsNullOrEmpty(cleaned) || cleaned[0] == '<')
            return string.Empty;
        return cleaned;
    }

    private static bool IsSubagentSessionMeta(JsonElement payload)
    {
        if (ProviderTranscriptRegistry.ReadNonEmptyString(payload, "parent_thread_id") is not null)
            return true;
        if (string.Equals(ProviderTranscriptRegistry.ReadNonEmptyString(payload, "thread_source"), "subagent", StringComparison.OrdinalIgnoreCase))
            return true;
        if (payload.TryGetProperty("source", out var source))
        {
            if (source.ValueKind == JsonValueKind.String &&
                string.Equals(source.GetString(), "subagent", StringComparison.OrdinalIgnoreCase))
                return true;
            if (source.ValueKind == JsonValueKind.Object && source.TryGetProperty("subagent", out _))
                return true;
        }
        return false;
    }

    private sealed class CodexDiscoveryState
    {
        public string? SessionId;
        public string? Cwd;
        public string? GitBranch;
        public string? Model;
        public string? FirstUserPrompt;
        public string? LatestTurnPreview;
        public string? LastTurnRole;
        public string? LastTurnCompact;
        public long LatestTimestampMs;
        public int MessageCount;
    }

    public string? DiscoverChildTranscript(string providerHome, string parentNativeSessionId, string childSessionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var normalizedChildId = ProviderTranscriptRegistry.NormalizeChildSessionId(childSessionId);
        if (string.IsNullOrWhiteSpace(normalizedChildId)) return null;

        foreach (var folder in new[] { Path.Combine(providerHome, "sessions"), Path.Combine(providerHome, "archived_sessions") })
        {
            if (!Directory.Exists(folder)) continue;
            var suffix = $"{normalizedChildId}.jsonl";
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
                        var rawText = msg.GetString() ?? "";
                        if (role == "user") rawText = StripInjected(rawText);
                        var clipped = ProviderTranscriptRegistry.Clip(rawText, maxTextChars);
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
                    if (payloadType is "function_call" or "custom_tool_call" &&
                        payload.TryGetProperty("name", out var toolNameEl) && toolNameEl.ValueKind == JsonValueKind.String)
                    {
                        var toolName = toolNameEl.GetString() ?? "tool";
                        var hasArgs = payload.TryGetProperty("arguments", out var argsEl) ||
                            payload.TryGetProperty("input", out argsEl);
                        var (summary, command) = hasArgs
                            ? ProviderTranscriptRegistry.ExtractToolDetails(argsEl, maxTextChars)
                            : (null, null);
                        var displayText = ProviderTranscriptRegistry.Clip(summary ?? toolName, maxTextChars);
                        entries.Add(new ImportedTranscriptEntry("tool", displayText, toolName, "completed", ts, command));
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
                            {
                                var part = txt.GetString() ?? "";
                                if (role == "user") part = StripInjected(part);
                                if (!string.IsNullOrWhiteSpace(part))
                                    textParts.Add(part);
                            }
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

    private static string StripInjected(string text)
    {
        var trimmed = text.Trim();
        foreach (var prefix in InjectedUserPrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
                return string.Empty;
        }

        ReadOnlySpan<(string Open, string Close)> tags =
        [
            ("<environment_context>", "</environment_context>"),
            ("<system-reminder>", "</system-reminder>")
        ];
        return ProviderTranscriptRegistry.StripTaggedBlocks(trimmed, tags);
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
            if (payload.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.Object &&
                source.TryGetProperty("subagent", out var subagent) && subagent.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in subagent.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Object &&
                        prop.Value.TryGetProperty("parent_thread_id", out var nestedParent) &&
                        nestedParent.ValueKind == JsonValueKind.String)
                        return string.Equals(nestedParent.GetString(), parentId, StringComparison.Ordinal);
                }
            }
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }
}
