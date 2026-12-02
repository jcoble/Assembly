using System.Text.Json;
using System.Text.Json.Nodes;

namespace Assembly.Application.Common.Acp.V1;

/// <summary>
/// A version 1 <c>session/request_permission</c> in the version 2 shape. Version 1 puts the tool call at the top level
/// (<c>toolCall</c>) with no required <c>title</c>; version 2 carries it as <c>subject.toolCall</c> beside a required
/// non-null string <c>title</c> and optional <c>description</c>. Honors <c>_meta.permission_prompt</c> when present
/// and applies full V1 tool normalization to <c>subject.toolCall</c>.
/// </summary>
internal static class PermissionNormalizer
{
    public static JsonElement Normalize(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
            return parameters;

        var request = JsonNode.Parse(parameters.GetRawText())!.AsObject();
        var (promptTitle, promptDescription) = ExtractPermissionPrompt(request);

        JsonObject? tool = null;
        if (!request.ContainsKey("subject") && request["toolCall"] is JsonObject rawTool)
        {
            request.Remove("toolCall");
            tool = rawTool;
            var (toolPromptTitle, toolPromptDescription) = ExtractPermissionPrompt(tool);
            promptTitle ??= toolPromptTitle;
            promptDescription ??= toolPromptDescription;
            UpdateNormalizer.NormalizeToolObject(tool, isCreation: true, isRestart: false);
            request["subject"] = new JsonObject { ["type"] = "tool_call", ["toolCall"] = tool };
        }

        var existingTitle = NonNullString(request, "title");
        var toolTitle = tool is not null ? NonNullString(tool, "title") : null;
        request["title"] = promptTitle ?? existingTitle ?? toolTitle ?? "";

        if (promptDescription is not null && NonNullString(request, "description") is null)
            request["description"] = promptDescription;

        return UpdateNormalizer.Element(request);
    }

    private static (string? Title, string? Description) ExtractPermissionPrompt(JsonObject container)
    {
        if (container["_meta"] is not JsonObject meta || meta["permission_prompt"] is not JsonObject prompt)
            return (null, null);
        var title = NonNullString(prompt, "title");
        var description = NonNullString(prompt, "description");
        meta.Remove("permission_prompt");
        if (meta.Count == 0) container.Remove("_meta");
        return (title, description);
    }

    private static string? NonNullString(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var node) && node?.GetValueKind() == JsonValueKind.String
            ? node.GetValue<string>() : null;
}
