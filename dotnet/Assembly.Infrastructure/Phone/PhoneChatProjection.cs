using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Domain.Rows;
using Assembly.Domain.Sessions;
using Assembly.Infrastructure.Http;

namespace Assembly.Infrastructure.Phone;

/// <summary>Projected mobile chat row (<c>ChatItem</c> on <c>/phone/v1/sessions/{id}/chat</c> and <c>/phone/v1/live</c>).</summary>
internal sealed record PhoneChatItem(
    string Id,
    long Seq,
    string Kind,
    string Text,
    long At,
    bool Done,
    bool HasDetail = false,
    int? Images = null);

/// <summary>
/// Projects Assembly's canonical <see cref="RowStore"/> rows into mobile <see cref="PhoneChatItem"/>s and
/// <c>/phone/v1/live</c> frames.
/// </summary>
internal static class PhoneChatProjection
{
    public const int LatestItemsLimit = 100;

    /// <summary>
    /// Reads rows after <paramref name="after"/> and backfills earlier <see cref="RowKind.Delta"/> rows
    /// (<c>seq &lt;= after</c>) for any still-open streaming item touched by the batch inside a single database
    /// snapshot, so catch-up merges always carry full accumulated text even if a final message commits concurrently.
    /// </summary>
    public static (IReadOnlyList<StoredRow> Rows, long Cursor) ReadCatchUp(
        IAppDatabase db, string sessionId, long after, int limit, CancellationToken ct)
    {
        using var snapshot = db.OpenSnapshot(ct);
        var batch = snapshot.Query("""
            SELECT seq, run_id, item_id, kind, payload, created_at
            FROM rows
            WHERE session_id = $session AND seq > $after
            ORDER BY seq ASC
            LIMIT $limit
            """, row =>
        {
            using var doc = JsonDocument.Parse(row.Text(4));
            return new StoredRow(sessionId, row.Long(0), row.IsNull(1) ? null : row.Text(1),
                row.IsNull(2) ? null : row.Text(2), row.Text(3), doc.RootElement.Clone(), row.Long(5));
        }, new SqlArg("$session", sessionId), new("$after", after), new("$limit", limit));

        var cursor = batch.Count > 0 ? batch[^1].Seq : after;
        if (batch.Count == 0 || after <= 0) return (batch, cursor);

        var finished = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in batch)
            if (row.Kind == RowKind.Message && row.ItemId is not null) finished.Add(row.ItemId);

        List<string>? openDeltas = null;
        HashSet<string>? seenOpen = null;
        foreach (var row in batch)
        {
            if (row.Kind != RowKind.Delta || row.ItemId is null || finished.Contains(row.ItemId)) continue;
            seenOpen ??= new HashSet<string>(StringComparer.Ordinal);
            if (!seenOpen.Add(row.ItemId)) continue;
            openDeltas ??= [];
            openDeltas.Add(row.ItemId);
        }
        if (openDeltas is null) return (batch, cursor);

        var combined = new List<StoredRow>(batch.Count + 8);
        foreach (var itemId in openDeltas)
        {
            var prior = snapshot.Query("""
                SELECT seq, run_id, item_id, payload, created_at
                FROM rows
                WHERE session_id = $session AND kind = 'delta' AND item_id = $item AND seq <= $after
                ORDER BY seq ASC
                """, row =>
            {
                using var doc = JsonDocument.Parse(row.Text(3));
                return new StoredRow(sessionId, row.Long(0), row.IsNull(1) ? null : row.Text(1),
                    row.IsNull(2) ? null : row.Text(2), RowKind.Delta, doc.RootElement.Clone(), row.Long(4));
            }, new SqlArg("$session", sessionId), new("$item", itemId), new("$after", after));
            combined.AddRange(prior);
        }
        if (combined.Count == 0) return (batch, cursor);
        combined.AddRange(batch);
        combined.Sort(static (a, b) => a.Seq.CompareTo(b.Seq));
        return (combined, cursor);
    }

    /// <summary>
    /// Folds <paramref name="rows"/> in seq order into mobile chat items: one per item id in first-seen order,
    /// latest row winning; streaming deltas fold into an open agent item until its final <c>message</c> row arrives.
    /// </summary>
    public static List<PhoneChatItem> Reduce(IReadOnlyList<StoredRow> rows)
    {
        var items = new List<PhoneChatItem>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var finishedMessages = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in rows)
        {
            if (row.Kind == RowKind.Delta)
            {
                var id = row.ItemId ?? $"delta-{row.Seq}";
                if (finishedMessages.Contains(id)) continue;
                var deltaText = JsonReply.String(row.Payload, "text") ?? "";
                if (index.TryGetValue(id, out var existing))
                {
                    var current = items[existing];
                    items[existing] = current with { Text = current.Text + deltaText, Seq = row.Seq, At = row.CreatedAt };
                    continue;
                }
                index[id] = items.Count;
                items.Add(new PhoneChatItem(id, row.Seq, "agent", deltaText, row.CreatedAt, Done: false));
                continue;
            }

            var projected = ProjectRow(row);
            if (projected is null) continue;
            if (row.Kind == RowKind.Message && row.ItemId is not null) finishedMessages.Add(row.ItemId);

            if (index.TryGetValue(projected.Id, out var slot)) items[slot] = projected;
            else
            {
                index[projected.Id] = items.Count;
                items.Add(projected);
            }
        }
        return items;
    }

    public static PhoneChatItem? ProjectRow(StoredRow row) => row.Kind switch
    {
        RowKind.User => ProjectUser(row),
        RowKind.Message => ProjectMessage(row),
        RowKind.Tool => ProjectTool(row),
        RowKind.Error => new PhoneChatItem($"error-{row.Seq}", row.Seq, "error",
            JsonReply.String(row.Payload, "message") ?? "Error", row.CreatedAt, Done: true),
        _ => null,
    };

    /// <summary>
    /// Converts one newly committed <see cref="StoredRow"/> into <c>/phone/v1/live</c> JSON frame strings.
    /// Open/closed asks notify <c>inbox</c> for any session; chat/delta/turn frames emit only for <paramref name="watchedSession"/>.
    /// </summary>
    public static IReadOnlyList<string> LiveFrames(StoredRow row, string? watchedSession)
    {
        if (row.Kind == RowKind.Ask)
            return ["""{"type":"changed","entity":"inbox"}"""];
        if (watchedSession is null || !string.Equals(row.SessionId, watchedSession, StringComparison.Ordinal))
            return [];

        if (row.Kind == RowKind.Delta)
        {
            var itemId = row.ItemId ?? $"delta-{row.Seq}";
            var delta = JsonReply.String(row.Payload, "text") ?? "";
            return [Encoding.UTF8.GetString(JsonReply.Encode(json =>
            {
                json.WriteStartObject();
                json.WriteString("type", "chatDelta");
                json.WriteString("ownedId", row.SessionId);
                json.WriteNumber("seq", row.Seq);
                json.WriteString("itemId", itemId);
                json.WriteString("delta", delta);
                json.WriteEndObject();
            }).Span)];
        }

        if (row.Kind == RowKind.Turn)
        {
            var state = JsonReply.String(row.Payload, "state") == "started" ? "running" : "idle";
            return [Encoding.UTF8.GetString(JsonReply.Encode(json =>
            {
                json.WriteStartObject();
                json.WriteString("type", "turn");
                json.WriteString("ownedId", row.SessionId);
                json.WriteNumber("seq", row.Seq);
                json.WriteString("state", state);
                json.WriteEndObject();
            }).Span)];
        }

        if (ProjectRow(row) is not { } item) return [];
        return [Encoding.UTF8.GetString(JsonReply.Encode(json =>
        {
            json.WriteStartObject();
            json.WriteString("type", "chat");
            json.WriteString("ownedId", row.SessionId);
            json.WriteNumber("seq", row.Seq);
            json.WritePropertyName("item");
            WriteItem(json, item);
            json.WriteEndObject();
        }).Span)];
    }

    public static void WriteItem(Utf8JsonWriter json, PhoneChatItem item)
    {
        json.WriteStartObject();
        json.WriteString("id", item.Id);
        json.WriteNumber("seq", item.Seq);
        json.WriteString("kind", item.Kind);
        json.WriteString("text", item.Text);
        json.WriteNumber("at", item.At);
        json.WriteBoolean("done", item.Done);
        if (item.HasDetail) json.WriteBoolean("hasDetail", true);
        if (item.Images is > 0) json.WriteNumber("images", item.Images.Value);
        json.WriteEndObject();
    }

    private static PhoneChatItem ProjectUser(StoredRow row)
    {
        var payload = row.Payload;
        var text = JsonReply.String(payload, "text") ?? "";
        var from = JsonReply.String(payload, "from");
        var clientId = JsonReply.String(payload, "clientId");
        var payloadItemId = JsonReply.String(payload, "itemId");
        // Matches OwnerPromptIdentity.MessageId(session, clientId) so Flutter's optimistic bubble deduplicates in place.
        var id = !string.IsNullOrEmpty(clientId)
            ? $"prompt/{row.SessionId}/{clientId}"
            : payloadItemId ?? row.ItemId ?? $"user-{row.Seq}";
        var kind = !string.IsNullOrEmpty(from) || text.StartsWith("[message from ", StringComparison.Ordinal)
            ? "relayed"
            : "owner";
        int? images = null;
        if (payload.TryGetProperty("attachmentIds", out var ids) && ids.ValueKind == JsonValueKind.Array && ids.GetArrayLength() > 0)
            images = ids.GetArrayLength();
        else if (payload.TryGetProperty("attached", out var attached) && attached.ValueKind == JsonValueKind.Array && attached.GetArrayLength() > 0)
            images = attached.GetArrayLength();
        return new PhoneChatItem(id, row.Seq, kind, text, row.CreatedAt, Done: true, Images: images);
    }

    private static PhoneChatItem ProjectMessage(StoredRow row)
    {
        var text = JsonReply.String(row.Payload, "text") ?? ExtractBlocksText(row.Payload);
        return new PhoneChatItem(row.ItemId ?? $"msg-{row.Seq}", row.Seq, "agent", text, row.CreatedAt, Done: true);
    }

    private static PhoneChatItem ProjectTool(StoredRow row)
    {
        var payload = row.Payload;
        var name = JsonReply.String(payload, "name") ?? "Tool";
        var summary = JsonReply.String(payload, "summary");
        var state = JsonReply.String(payload, "state") ?? "started";
        var hasDetail = payload.TryGetProperty("hasDetail", out var detail) && detail.ValueKind == JsonValueKind.True;
        var done = state is "completed" or "failed" or "cancelled";
        var text = !string.IsNullOrWhiteSpace(summary) ? summary : name;
        return new PhoneChatItem(row.ItemId ?? $"tool-{row.Seq}", row.Seq, "tool", text, row.CreatedAt, done, hasDetail);
    }

    private static string ExtractBlocksText(JsonElement payload)
    {
        if (!payload.TryGetProperty("blocks", out var blocks) || blocks.ValueKind != JsonValueKind.Array) return "";
        var sb = new StringBuilder();
        AppendBlocks(blocks, sb);
        return sb.ToString().TrimEnd();
    }

    private static void AppendBlocks(JsonElement blocks, StringBuilder sb)
    {
        foreach (var block in blocks.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            var kind = JsonReply.String(block, "kind");
            switch (kind)
            {
                case "paragraph" or "heading" when block.TryGetProperty("parts", out var parts):
                    AppendInlines(parts, sb);
                    sb.Append('\n');
                    break;
                case "code":
                    sb.AppendLine(JsonReply.String(block, "value") ?? "");
                    break;
                case "quote" when block.TryGetProperty("blocks", out var inner):
                    AppendBlocks(inner, sb);
                    break;
                case "list" when block.TryGetProperty("items", out var listItems) && listItems.ValueKind == JsonValueKind.Array:
                    foreach (var item in listItems.EnumerateArray())
                    {
                        if (item.TryGetProperty("parts", out var parts)) { AppendInlines(parts, sb); sb.Append('\n'); }
                        if (item.TryGetProperty("blocks", out var sub)) AppendBlocks(sub, sb);
                    }
                    break;
            }
        }
    }

    private static void AppendInlines(JsonElement parts, StringBuilder sb)
    {
        if (parts.ValueKind != JsonValueKind.Array) return;
        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object) continue;
            if (JsonReply.String(part, "value") is { } value) sb.Append(value);
            else if (part.TryGetProperty("parts", out var nested)) AppendInlines(nested, sb);
        }
    }

    internal static List<(string Path, int Added, int Removed)> ParseChangedFiles(string diff)
    {
        var files = new List<(string Path, int Added, int Removed)>();
        var inHunk = false;
        foreach (var rawLine in diff.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                var header = line["diff --git ".Length..];
                var bIndex = header.LastIndexOf(" b/", StringComparison.Ordinal);
                var path = bIndex >= 0 ? header[(bIndex + 3)..] : header;
                files.Add((path, 0, 0));
                inHunk = false;
            }
            else if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                inHunk = true;
            }
            else if (inHunk && files.Count > 0)
            {
                var last = files[^1];
                if (line.StartsWith('+')) files[^1] = (last.Path, last.Added + 1, last.Removed);
                else if (line.StartsWith('-')) files[^1] = (last.Path, last.Added, last.Removed + 1);
            }
        }
        return files;
    }

    internal static (string? Text, bool Truncated) CapUtf8(string? text, int maxBytes, bool alreadyTruncated = false)
    {
        if (text is null) return (null, alreadyTruncated);
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes) return (text, alreadyTruncated);
        var bytes = 0;
        var chars = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > maxBytes) break;
            bytes += rune.Utf8SequenceLength;
            chars += rune.Utf16SequenceLength;
        }
        return (text[..chars], true);
    }

    internal static PhoneSessionConfig ExtractPhoneConfig(SessionConfig config)
    {
        var models = new List<(string Id, string? Label)>();
        var efforts = new List<string>();
        string? modelConfigId = null;
        string? effortConfigId = null;
        string? currentModel = null;
        string? currentEffort = null;

        if (!string.IsNullOrWhiteSpace(config.Options))
        {
            try
            {
                using var doc = JsonDocument.Parse(config.Options);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var option in doc.RootElement.EnumerateArray())
                    {
                        if (option.ValueKind != JsonValueKind.Object) continue;
                        var id = JsonReply.String(option, "configId") ?? JsonReply.String(option, "id");
                        var category = JsonReply.String(option, "category");
                        var current = JsonReply.String(option, "currentValue");
                        if (string.IsNullOrEmpty(id)) continue;

                        if (category == "model" || string.Equals(id, "model", StringComparison.OrdinalIgnoreCase))
                        {
                            modelConfigId ??= id;
                            currentModel ??= current;
                            if (option.TryGetProperty("options", out var list) && list.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var item in list.EnumerateArray())
                                {
                                    var value = JsonReply.String(item, "value");
                                    if (value is null) continue;
                                    models.Add((value, JsonReply.String(item, "name")));
                                }
                            }
                        }
                        else if (category is "thought_level" or "reasoning_effort" or "effort" ||
                                 id.Contains("effort", StringComparison.OrdinalIgnoreCase) ||
                                 id.Contains("reasoning", StringComparison.OrdinalIgnoreCase))
                        {
                            effortConfigId ??= id;
                            currentEffort ??= current;
                            if (option.TryGetProperty("options", out var list) && list.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var item in list.EnumerateArray())
                                    if (JsonReply.String(item, "value") is { } value) efforts.Add(value);
                            }
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore malformed cached option JSON; stored choices still apply.
            }
        }

        if (modelConfigId is not null && config.Choices.TryGetValue(modelConfigId, out var chosenModel)) currentModel = chosenModel;
        else if (config.Choices.TryGetValue("model", out var fallbackModel)) currentModel = fallbackModel;

        if (effortConfigId is not null && config.Choices.TryGetValue(effortConfigId, out var chosenEffort)) currentEffort = chosenEffort;
        else if (config.Choices.TryGetValue("reasoning_effort", out var fallbackEffort)) currentEffort = fallbackEffort;
        else if (config.Choices.TryGetValue("effort", out var shortEffort)) currentEffort = shortEffort;

        return new PhoneSessionConfig(modelConfigId, effortConfigId, models, currentModel, efforts, currentEffort);
    }

    internal sealed record PhoneSessionConfig(
        string? ModelConfigId,
        string? EffortConfigId,
        IReadOnlyList<(string Id, string? Label)> Models,
        string? Model,
        IReadOnlyList<string> Efforts,
        string? Effort);
}
