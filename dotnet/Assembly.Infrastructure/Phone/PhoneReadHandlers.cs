using System.Globalization;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Git;
using Assembly.Application.Common.Images;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Chat.SourceControl;
using Assembly.Domain.Sessions;
using Assembly.Engine.Hosting;
using Assembly.Infrastructure.Chat;
using Assembly.Infrastructure.Chat.Attachments;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Http;
using Microsoft.AspNetCore.Http;
using CallFailed = Assembly.Application.Common.Calls.CallFailed;

namespace Assembly.Infrastructure.Phone;

/// <summary>Device self-management, sessions, chat reads, attachments, tool details, branch changes and session config.</summary>
internal sealed class PhoneReadHandlers(
    IAppDatabase db,
    PhoneDevices devices,
    SessionStore sessions,
    SessionSummaries summaries,
    RowStore rows,
    AttachmentStore attachments,
    IMachine localMachine,
    EngineRuntime engine,
    IGit git)
{
    internal const string NoSession = "No such session on this machine";
    internal const string NoToolCall = "No such tool call in this session";
    internal const int MaxAttachmentBytes = 10 * 1024 * 1024;
    internal const int MaxToolOutputBytes = 32 * 1024;
    internal const int MaxToolDiffBytes = 64 * 1024;
    internal const int MaxChangesDiffBytes = 256 * 1024;
    private const int ChatPageBytes = 1024 * 1024;

    public Task MeAsync(HttpContext context)
    {
        var device = PhonePairRoutes.DeviceOf(context)!;
        var machine = devices.Machine();
        var orchestratorAt = FindOrchestrator(context.RequestAborted)?.MarkedAt;
        return JsonReply.WriteAsync(context, StatusCodes.Status200OK, json =>
        {
            json.WriteStartObject();
            json.WriteString("deviceId", device.Id);
            if (machine is null) json.WriteNull("machine");
            else
            {
                json.WriteStartObject("machine");
                json.WriteString("id", machine.Id);
                json.WriteString("name", machine.Name);
                json.WriteEndObject();
            }
            json.WriteBoolean("hostsOrchestrator", orchestratorAt is not null);
            if (orchestratorAt is { } marked) json.WriteNumber("orchestratorMarkedAt", marked);
            else json.WriteNull("orchestratorMarkedAt");
            json.WriteEndObject();
        });
    }

    public Task ForgetMeAsync(HttpContext context)
    {
        var device = PhonePairRoutes.DeviceOf(context)!;
        devices.Revoke(device.Id);
        context.Response.StatusCode = StatusCodes.Status204NoContent;
        return Task.CompletedTask;
    }

    public async Task PushTokenAsync(HttpContext context)
    {
        var device = PhonePairRoutes.DeviceOf(context)!;
        var (body, tooLarge) = await PhonePairRoutes.ReadBoundedJsonAsync(context, PhonePairRoutes.MaxBodyBytes);
        if (tooLarge) { await JsonReply.ErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "The request body is over 64 KiB"); return; }
        var token = body is { } obj ? JsonReply.String(obj, "fcmToken") : null;
        if (string.IsNullOrWhiteSpace(token) || token.EnumerateRunes().Count() > 4096)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "The push token must be 1 to 4096 characters");
            return;
        }
        devices.SetPushToken(device.Id, token);
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    public Task SessionsAsync(HttpContext context)
    {
        var hasHandles = HasTable("session_handle", context.RequestAborted);
        var hasProjects = HasTable("projects", context.RequestAborted);
        var handleExpr = hasHandles
            ? "COALESCE((SELECT h.handle FROM session_handle h WHERE h.session_id=s.session_id), substr(s.session_id,1,8))"
            : "substr(s.session_id,1,8)";
        var projectExpr = hasProjects
            ? "COALESCE((SELECT p.title FROM projects p WHERE p.id=s.project_id), s.checkout_root, s.working_folder, s.repo_url)"
            : "COALESCE(s.checkout_root, s.working_folder, s.repo_url)";
        var list = db.Query($"""
            SELECT s.session_id,
                   {handleExpr},
                   CAST(s.title AS TEXT),
                   s.agent,
                   {projectExpr},
                   s.updated_at,
                   s.orchestrator_at,
                   (SELECT st.run_id FROM engine_step st WHERE st.session_id=s.session_id ORDER BY st.updated_ms DESC LIMIT 1),
                   (SELECT COALESCE(st.definition_key, st.id) FROM engine_step st WHERE st.session_id=s.session_id ORDER BY st.updated_ms DESC LIMIT 1)
            FROM session_info s
            WHERE s.machine IS NULL AND (s.parent_session_id IS NULL OR s.helper = 1)
            ORDER BY s.updated_at DESC, s.session_id DESC
            """, row => new PhoneSessionRow(
                OwnedId: row.Text(0),
                Handle: row.Text(1),
                Name: row.IsNull(2) || string.IsNullOrWhiteSpace(row.Text(2)) ? row.Text(1) : row.Text(2),
                Provider: row.Text(3),
                Project: row.IsNull(4) || string.IsNullOrWhiteSpace(row.Text(4)) ? null : row.Text(4),
                LastActivityAt: row.Long(5),
                Orchestrator: !row.IsNull(6),
                RunId: row.IsNull(7) ? null : row.Text(7),
                StepId: row.IsNull(8) ? null : row.Text(8)), context.RequestAborted);

        return JsonReply.WriteAsync(context, StatusCodes.Status200OK, json =>
        {
            json.WriteStartObject();
            json.WriteStartArray("sessions");
            foreach (var item in list)
            {
                var summary = summaries.Get(item.OwnedId);
                var state = summary.State switch
                {
                    "waiting" => "waiting",
                    "running" => "running",
                    _ => "idle",
                };
                json.WriteStartObject();
                json.WriteString("ownedId", item.OwnedId);
                json.WriteString("handle", item.Handle);
                json.WriteString("name", item.Name);
                json.WriteString("provider", item.Provider);
                if (item.Project is null) json.WriteNull("project"); else json.WriteString("project", item.Project);
                json.WriteString("state", state);
                if (item.RunId is null) json.WriteNull("runId"); else json.WriteString("runId", item.RunId);
                if (item.StepId is null) json.WriteNull("stepId"); else json.WriteString("stepId", item.StepId);
                json.WriteBoolean("orchestrator", item.Orchestrator);
                json.WriteNumber("lastActivityAt", item.LastActivityAt);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        });
    }

    public async Task ChatAsync(HttpContext context)
    {
        var sessionId = RouteId(context, "id");
        if (LocalSession(sessionId) is null)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status404NotFound, NoSession);
            return;
        }
        long? after = null;
        if (context.Request.Query.TryGetValue("after", out var rawAfter) && !string.IsNullOrEmpty(rawAfter))
        {
            if (!long.TryParse(rawAfter, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
            {
                await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "after must be a sequence number");
                return;
            }
            after = parsed;
        }

        IReadOnlyList<StoredRow> storedRows;
        long cursor;
        if (after is { } seq)
        {
            storedRows = rows.RowsAfter(sessionId, seq, 1000);
            cursor = storedRows.Count > 0 ? storedRows[^1].Seq : seq;
        }
        else
        {
            var page = rows.PageBefore(sessionId, long.MaxValue, 400, ChatPageBytes, context.RequestAborted);
            storedRows = page.Rows;
            cursor = rows.LastSeq(sessionId);
        }

        var items = PhoneChatProjection.Reduce(storedRows);
        if (after is null && items.Count > PhoneChatProjection.LatestItemsLimit)
            items.RemoveRange(0, items.Count - PhoneChatProjection.LatestItemsLimit);

        var ownerItems = ((IEngineRuntime)engine).Read(
            scope => PhoneNeedsRoutes.Read(scope, engine.Machine, sessionId: sessionId), context.RequestAborted);
        var usage = LatestUsage(sessionId, context.RequestAborted);
        var turnRunning = rows.OpenRun(sessionId) is not null;

        await JsonReply.WriteAsync(context, StatusCodes.Status200OK, json =>
        {
            json.WriteStartObject();
            json.WriteStartArray("items");
            foreach (var item in items) PhoneChatProjection.WriteItem(json, item);
            json.WriteEndArray();
            json.WriteNumber("cursor", cursor);
            json.WriteString("turn", turnRunning ? "running" : "idle");
            json.WritePropertyName("ownerItems");
            PhoneNeedsRoutes.WriteItems(json, ownerItems);
            if (usage is { } u)
            {
                json.WriteStartObject("usage");
                json.WriteNumber("usedTokens", u.Used);
                json.WriteNumber("contextWindow", u.Size);
                json.WriteEndObject();
            }
            json.WriteEndObject();
        });
    }

    public async Task UploadAttachmentAsync(HttpContext context)
    {
        var sessionId = RouteId(context, "id");
        if (LocalSession(sessionId) is null)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status404NotFound, NoSession);
            return;
        }
        var type = ImageType.ForContentType(context.Request.ContentType);
        if (type is null)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status415UnsupportedMediaType,
                "Only PNG, JPEG, WebP and GIF images can be attached");
            return;
        }
        if (context.Request.ContentLength > MaxAttachmentBytes)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "An image may be at most 10 MiB");
            return;
        }
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        var total = 0;
        while (true)
        {
            var read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted);
            if (read == 0) break;
            total += read;
            if (total > MaxAttachmentBytes)
            {
                await JsonReply.ErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "An image may be at most 10 MiB");
                return;
            }
            buffer.Write(chunk, 0, read);
        }
        var bytes = buffer.ToArray();
        if (bytes.Length == 0 || !type.Matches(bytes))
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "The image bytes do not match the declared Content-Type");
            return;
        }
        var savedPath = await attachments.SaveAsync(sessionId, type, bytes, context.RequestAborted);
        await JsonReply.WriteAsync(context, StatusCodes.Status200OK, json =>
        {
            json.WriteStartObject();
            json.WriteString("attachmentId", savedPath);
            json.WriteEndObject();
        });
    }

    public async Task ToolItemAsync(HttpContext context)
    {
        var sessionId = RouteId(context, "id");
        var itemId = Uri.UnescapeDataString(RouteId(context, "item"));
        if (LocalSession(sessionId) is null)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status404NotFound, NoSession);
            return;
        }
        var toolRow = db.QueryFirst("""
            SELECT payload FROM rows
            WHERE session_id=$session AND item_id=$item AND kind='tool'
            ORDER BY seq DESC LIMIT 1
            """, r => r.Text(0), context.RequestAborted, new SqlArg("$session", sessionId), new("$item", itemId));
        if (toolRow is null)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status404NotFound, NoToolCall);
            return;
        }
        using var doc = JsonDocument.Parse(toolRow);
        var payload = doc.RootElement;
        var name = JsonReply.String(payload, "name") ?? "Tool";
        var state = JsonReply.String(payload, "state") ?? "completed";
        var summary = JsonReply.String(payload, "summary");
        var path = JsonReply.String(payload, "path");
        var detail = rows.ToolCallPrefix(sessionId, itemId, MaxToolOutputBytes, MaxToolDiffBytes, context.RequestAborted);
        var (output, outputTruncated) = PhoneChatProjection.CapUtf8(detail?.Output, MaxToolOutputBytes, detail?.OutputTruncated == true || (detail?.OutputBytes ?? 0) > MaxToolOutputBytes);
        var (diff, diffTruncated) = PhoneChatProjection.CapUtf8(detail?.Diff, MaxToolDiffBytes, (detail?.DiffBytes ?? 0) > MaxToolDiffBytes);
        var effectivePath = detail?.Path ?? path;
        var effectiveSummary = detail?.Summary ?? summary;

        await JsonReply.WriteAsync(context, StatusCodes.Status200OK, json =>
        {
            json.WriteStartObject();
            json.WriteString("name", name);
            json.WriteString("state", state);
            if (effectiveSummary is null) json.WriteNull("summary"); else json.WriteString("summary", effectiveSummary);
            if (effectivePath is null) json.WriteNull("path"); else json.WriteString("path", effectivePath);
            if (output is null) json.WriteNull("output"); else json.WriteString("output", output);
            json.WriteBoolean("outputTruncated", outputTruncated);
            if (diff is null) json.WriteNull("diff"); else json.WriteString("diff", diff);
            json.WriteBoolean("diffTruncated", diffTruncated);
            json.WriteEndObject();
        });
    }

    public async Task ChangesAsync(HttpContext context)
    {
        var sessionId = RouteId(context, "id");
        if (LocalSession(sessionId) is not { } session)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status404NotFound, NoSession);
            return;
        }
        var root = ResolveRoot(session);
        if (root is null)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status409Conflict, "This session has no folder yet");
            return;
        }
        try
        {
            GitBranchDiff branch;
            try
            {
                branch = await new GitBranchDiffReader(git).ReadAsync(root, context.RequestAborted);
            }
            catch (CallFailed)
            {
                var headDiff = await GitDiffReader.ReadText(git, root,
                    ["--literal-pathspecs", "-c", "core.quotepath=false", "diff", "--no-ext-diff", "HEAD"],
                    MaxChangesDiffBytes, context.RequestAborted);
                branch = new GitBranchDiff("HEAD", headDiff.Text, headDiff.Truncated);
            }
            var files = PhoneChatProjection.ParseChangedFiles(branch.Diff);
            var diffBuilder = new StringBuilder(branch.Diff);
            var budget = Math.Max(0, MaxChangesDiffBytes - Encoding.UTF8.GetByteCount(branch.Diff));
            var untracked = await UntrackedSectionsAsync(root, budget, context.RequestAborted);
            foreach (var (path, added, section) in untracked)
            {
                files.Add((path, added, 0));
                if (section.Length > 0) diffBuilder.Append(section);
            }
            var (cappedDiff, truncated) = PhoneChatProjection.CapUtf8(diffBuilder.ToString(), MaxChangesDiffBytes, branch.Truncated);
            await JsonReply.WriteAsync(context, StatusCodes.Status200OK, json =>
            {
                json.WriteStartObject();
                json.WriteString("base", branch.Base);
                json.WriteStartArray("files");
                foreach (var (path, added, removed) in files)
                {
                    json.WriteStartObject();
                    json.WriteString("path", path);
                    json.WriteNumber("added", added);
                    json.WriteNumber("removed", removed);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteString("diff", cappedDiff ?? "");
                json.WriteBoolean("diffTruncated", truncated);
                json.WriteEndObject();
            });
        }
        catch (CallFailed error)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status409Conflict, error.Message);
        }
    }

    public async Task GetConfigAsync(HttpContext context)
    {
        var sessionId = RouteId(context, "id");
        if (LocalSession(sessionId) is not { } session)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status404NotFound, NoSession);
            return;
        }
        var config = await localMachine.ConfigAsync(session, context.RequestAborted);
        var extracted = PhoneChatProjection.ExtractPhoneConfig(config);
        await JsonReply.WriteAsync(context, StatusCodes.Status200OK, json =>
        {
            json.WriteStartObject();
            json.WriteStartArray("models");
            foreach (var (id, label) in extracted.Models)
            {
                json.WriteStartObject();
                json.WriteString("id", id);
                if (label is null) json.WriteNull("label"); else json.WriteString("label", label);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            if (extracted.Model is null) json.WriteNull("model"); else json.WriteString("model", extracted.Model);
            json.WriteStartArray("efforts");
            foreach (var effort in extracted.Efforts) json.WriteStringValue(effort);
            json.WriteEndArray();
            if (extracted.Effort is null) json.WriteNull("effort"); else json.WriteString("effort", extracted.Effort);
            json.WriteEndObject();
        });
    }

    public async Task SetConfigAsync(HttpContext context)
    {
        var sessionId = RouteId(context, "id");
        if (LocalSession(sessionId) is not { } session)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status404NotFound, NoSession);
            return;
        }
        var (body, tooLarge) = await PhonePairRoutes.ReadBoundedJsonAsync(context, PhonePairRoutes.MaxBodyBytes);
        if (tooLarge) { await JsonReply.ErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "The request body is over 64 KiB"); return; }
        if (body is null) { await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "The request body is not valid"); return; }

        // Only model and effort may be changed from the phone; refuse provider, permission, approvalPolicy, or any other field.
        string? model = null;
        string? effort = null;
        foreach (var prop in body.Value.EnumerateObject())
        {
            if (prop.Name == "model" && prop.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null)
                model = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : null;
            else if (prop.Name == "effort" && prop.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null)
                effort = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : null;
            else
            {
                await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "Only model and effort can be changed from the phone");
                return;
            }
        }
        if (model is null && effort is null)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "Choose a model or an effort");
            return;
        }

        var current = await localMachine.ConfigAsync(session, context.RequestAborted);
        var extracted = PhoneChatProjection.ExtractPhoneConfig(current);
        try
        {
            if (model is not null)
            {
                var configId = extracted.ModelConfigId ?? "model";
                if (extracted.Models.Count > 0 && !extracted.Models.Any(m => m.Id == model))
                {
                    await JsonReply.ErrorAsync(context, StatusCodes.Status409Conflict, "The requested model is not available for this session");
                    return;
                }
                await localMachine.SetConfigAsync(session, configId, model, context.RequestAborted);
            }
            if (effort is not null)
            {
                var configId = extracted.EffortConfigId ?? "reasoning_effort";
                if (extracted.Efforts.Count > 0 && !extracted.Efforts.Contains(effort, StringComparer.Ordinal))
                {
                    await JsonReply.ErrorAsync(context, StatusCodes.Status409Conflict, "The requested effort is not available for this session");
                    return;
                }
                await localMachine.SetConfigAsync(session, configId, effort, context.RequestAborted);
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (CallFailed error)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status409Conflict, error.Message);
        }
    }

    private bool HasTable(string name, CancellationToken ct) =>
        db.QueryFirst("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name",
            row => row.Long(0), ct, new SqlArg("$name", name)) > 0;

    internal SessionInfo? LocalSession(string sessionId) =>
        string.IsNullOrWhiteSpace(sessionId) ? null : sessions.Get(sessionId) is { Machine: null } local ? local : null;

    internal string? ResolveRoot(SessionInfo session)
    {
        var root = sessions.Root(session);
        return !string.IsNullOrWhiteSpace(root) && Directory.Exists(root) ? root : null;
    }

    internal (string SessionId, long MarkedAt)? FindOrchestrator(CancellationToken ct) =>
        db.QueryFirst("""
            SELECT session_id, orchestrator_at FROM session_info
            WHERE machine IS NULL AND orchestrator_at IS NOT NULL
            ORDER BY orchestrator_at DESC LIMIT 1
            """, r => ((string SessionId, long MarkedAt)?)(r.Text(0), r.Long(1)), ct);

    private (long Used, long Size)? LatestUsage(string sessionId, CancellationToken ct) =>
        db.QueryFirst("""
            SELECT json_extract(payload,'$.used'), json_extract(payload,'$.size')
            FROM rows WHERE session_id=$session AND kind='context'
            ORDER BY seq DESC LIMIT 1
            """, r => r.IsNull(0) || r.IsNull(1) ? ((long Used, long Size)?)null : (r.Long(0), r.Long(1)),
            ct, new SqlArg("$session", sessionId));

    private async Task<List<(string Path, int Added, string Section)>> UntrackedSectionsAsync(string root, int budget, CancellationToken ct)
    {
        var result = new List<(string Path, int Added, string Section)>();
        var list = await git.RunAsync(root, ["ls-files", "--others", "--exclude-standard", "-z"], null, null, ct);
        if (list.ExitCode != 0 || string.IsNullOrEmpty(list.Output)) return result;
        foreach (var path in list.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            ct.ThrowIfCancellationRequested();
            if (budget <= 0) { result.Add((path, 0, "")); continue; }
            var full = Path.Combine(root, path);
            var info = new FileInfo(full);
            string? text = null;
            if (info.Exists && info.LinkTarget is null)
            {
                try
                {
                    await using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
                    var raw = new byte[Math.Min(budget, 1024 * 1024)];
                    var read = await stream.ReadAsync(raw, ct);
                    if (Array.IndexOf(raw, (byte)0, 0, read) < 0)
                        text = Encoding.UTF8.GetString(raw, 0, read);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { text = null; }
            }
            var sb = new StringBuilder();
            sb.Append("diff --git a/").Append(path).Append(" b/").Append(path).Append('\n');
            sb.Append("new file mode 100644\n");
            var added = 0;
            if (text is null)
            {
                sb.Append("Binary files /dev/null and b/").Append(path).Append(" differ\n");
            }
            else if (text.Length > 0)
            {
                var lines = text.Split('\n');
                var hasTrailingNewline = text.EndsWith('\n');
                added = hasTrailingNewline ? lines.Length - 1 : lines.Length;
                var range = added == 1 ? "1" : $"1,{added}";
                sb.Append("--- /dev/null\n+++ b/").Append(path).Append("\n@@ -0,0 +").Append(range).Append(" @@\n");
                for (var i = 0; i < added; i++) sb.Append('+').Append(lines[i].TrimEnd('\r')).Append('\n');
                if (!hasTrailingNewline) sb.Append("\\ No newline at end of file\n");
            }
            var section = sb.ToString();
            budget = Math.Max(0, budget - Encoding.UTF8.GetByteCount(section));
            result.Add((path, added, section));
        }
        return result;
    }

    internal static string RouteId(HttpContext context, string key) =>
        context.Request.RouteValues[key] as string ?? "";

    private sealed record PhoneSessionRow(
        string OwnedId,
        string Handle,
        string Name,
        string Provider,
        string? Project,
        long LastActivityAt,
        bool Orchestrator,
        string? RunId,
        string? StepId);
}
