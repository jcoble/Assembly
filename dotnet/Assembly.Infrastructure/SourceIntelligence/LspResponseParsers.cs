using System.Text.Json;

namespace Assembly.Infrastructure.SourceIntelligence;

/// <summary>Converts raw LSP JSON-RPC result elements into Assembly source intelligence DTOs.</summary>
internal static class LspResponseParsers
{
    internal static IReadOnlyList<SourceDefinitionTargetDto> ParseDefinitions(
        JsonElement result, SourceLspPreviewDto preview, string root, int line, int column, int limit)
    {
        var symbolName = LspProtocol.SymbolAtPosition(preview.Content, line, column, preview.FileName);
        var list = new List<SourceDefinitionTargetDto>();
        foreach (var loc in ParseLocations(result))
        {
            var rel = LspProtocol.RelativePath(loc.Path, root);
            var fileName = Path.GetFileName(loc.Path);
            var lang = LspServerDiscovery.LanguageForPath(loc.Path) ?? preview.Language;
            var excerpt = loc.Path == preview.Path
                ? LineFromContent(preview.Content, loc.Line)
                : LspProtocol.ReadLineExcerpt(loc.Path, loc.Line);
            list.Add(new SourceDefinitionTargetDto(
                loc.Path, rel, fileName, lang, LspProtocol.FileByteCount(loc.Path),
                symbolName, "definition", loc.Line, loc.Column,
                string.IsNullOrEmpty(excerpt) ? $"{rel}:{loc.Line}:{loc.Column}" : excerpt));
            if (list.Count >= limit) break;
        }
        return list;
    }

    internal static IReadOnlyList<SourceReferenceTargetDto> ParseReferences(
        JsonElement result, SourceLspPreviewDto preview, string root, int line, int column, int limit)
    {
        var symbolName = LspProtocol.SymbolAtPosition(preview.Content, line, column, preview.FileName);
        var list = new List<SourceReferenceTargetDto>();
        foreach (var loc in ParseLocations(result))
        {
            var rel = LspProtocol.RelativePath(loc.Path, root);
            var fileName = Path.GetFileName(loc.Path);
            var lang = LspServerDiscovery.LanguageForPath(loc.Path) ?? preview.Language;
            var excerpt = loc.Path == preview.Path
                ? LineFromContent(preview.Content, loc.Line)
                : LspProtocol.ReadLineExcerpt(loc.Path, loc.Line);
            list.Add(new SourceReferenceTargetDto(
                loc.Path, rel, fileName, lang, LspProtocol.FileByteCount(loc.Path),
                symbolName, loc.Line, loc.Column, excerpt));
            if (list.Count >= limit) break;
        }
        return list;
    }

    internal static SourceLspHoverDto? ParseHover(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("contents", out var contentsEl))
            return null;
        var parts = new List<string>();
        CollectHoverContents(contentsEl, parts);
        return parts.Count == 0 ? null : new SourceLspHoverDto(parts);
    }

    private static void CollectHoverContents(JsonElement value, List<string> parts)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                var text = value.GetString();
                if (!string.IsNullOrWhiteSpace(text)) parts.Add(text);
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray()) CollectHoverContents(item, parts);
                break;
            case JsonValueKind.Object:
                if (value.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { } s && !string.IsNullOrWhiteSpace(s))
                {
                    if (value.TryGetProperty("language", out var lang) && lang.ValueKind == JsonValueKind.String && lang.GetString() is { Length: > 0 } l)
                        parts.Add($"```{l}\n{s}\n```");
                    else
                        parts.Add(s);
                }
                break;
        }
    }

    internal static IReadOnlyList<SourceCompletionItemDto> ParseCompletions(JsonElement result, int limit)
    {
        JsonElement itemsEl;
        if (result.ValueKind == JsonValueKind.Array) itemsEl = result;
        else if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("items", out var inner) && inner.ValueKind == JsonValueKind.Array) itemsEl = inner;
        else return [];

        var list = new List<SourceCompletionItemDto>();
        foreach (var item in itemsEl.EnumerateArray())
        {
            if (list.Count >= limit) break;
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("label", out var labelEl) || labelEl.ValueKind != JsonValueKind.String)
                continue;
            var label = labelEl.GetString()?.Trim();
            if (string.IsNullOrEmpty(label)) continue;
            var insertText = item.TryGetProperty("insertText", out var insEl) && insEl.ValueKind == JsonValueKind.String
                ? insEl.GetString()?.Trim()
                : null;
            var detail = item.TryGetProperty("detail", out var detEl) && detEl.ValueKind == JsonValueKind.String
                ? detEl.GetString()?.Trim() ?? ""
                : ReadDocumentation(item.TryGetProperty("documentation", out var docEl) ? docEl : null);
            var kindNum = item.TryGetProperty("kind", out var kEl) && kEl.TryGetInt32(out var k) ? k : (int?)null;
            list.Add(new SourceCompletionItemDto(label, CompletionKind(kindNum), detail, string.IsNullOrEmpty(insertText) ? label : insertText));
        }
        return list;
    }

    internal static IReadOnlyList<SourceCodeActionDto> ParseCodeActions(JsonElement result, string root, int limit)
    {
        if (result.ValueKind != JsonValueKind.Array) return [];
        var actions = new List<SourceCodeActionDto>();
        foreach (var item in result.EnumerateArray())
        {
            if (actions.Count >= limit) break;
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("title", out var tEl) || tEl.ValueKind != JsonValueKind.String)
                continue;
            var title = tEl.GetString()!;
            var kind = item.TryGetProperty("kind", out var kEl) && kEl.ValueKind == JsonValueKind.String ? kEl.GetString() ?? "command" : "command";
            var isPreferred = item.TryGetProperty("isPreferred", out var prefEl) && prefEl.ValueKind == JsonValueKind.True;
            var files = item.TryGetProperty("edit", out var editEl) ? ParseWorkspaceEditFiles(editEl, root) : [];
            string? disabled = null;
            if (item.TryGetProperty("disabled", out var disEl) && disEl.ValueKind == JsonValueKind.Object &&
                disEl.TryGetProperty("reason", out var reasonEl) && reasonEl.ValueKind == JsonValueKind.String)
                disabled = reasonEl.GetString();
            else if (files.Count == 0 && item.TryGetProperty("command", out _))
                disabled = "Command-only code action is not supported yet";
            actions.Add(new SourceCodeActionDto(title, kind, isPreferred, disabled, files));
        }
        return actions;
    }

    internal static IReadOnlyList<SourceInlayHintDto> ParseInlayHints(JsonElement result, int limit)
    {
        if (result.ValueKind != JsonValueKind.Array) return [];
        var hints = new List<SourceInlayHintDto>();
        foreach (var item in result.EnumerateArray())
        {
            if (hints.Count >= limit) break;
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("position", out var posEl) ||
                !item.TryGetProperty("label", out var labelEl)) continue;
            var label = ReadInlayLabel(labelEl);
            if (string.IsNullOrWhiteSpace(label)) continue;
            if (!TryReadPosition(posEl, out var line, out var col)) continue;
            var tooltip = ReadDocumentation(item.TryGetProperty("tooltip", out var tipEl) ? tipEl : null);
            var kindNum = item.TryGetProperty("kind", out var kEl) && kEl.TryGetInt32(out var k) ? k : (int?)null;
            var kind = kindNum switch { 1 => "type", 2 => "parameter", _ => "other" };
            var padLeft = item.TryGetProperty("paddingLeft", out var pl) && pl.ValueKind == JsonValueKind.True;
            var padRight = item.TryGetProperty("paddingRight", out var pr) && pr.ValueKind == JsonValueKind.True;
            hints.Add(new SourceInlayHintDto(label, tooltip, kind, line, col, padLeft, padRight));
        }
        return hints;
    }

    internal static IReadOnlyList<SourceSemanticTokenDto> ParseSemanticTokens(
        JsonElement result, IReadOnlyList<string> legend, int limit)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Array)
            return [];
        var nums = new List<int>();
        foreach (var n in dataEl.EnumerateArray())
            nums.Add(n.TryGetInt32(out var v) ? v : 0);

        var tokens = new List<SourceSemanticTokenDto>();
        var currentLine = 0;
        var currentStart = 0;
        for (var i = 0; i + 4 < nums.Count && tokens.Count < limit; i += 5)
        {
            var deltaLine = nums[i];
            var deltaStart = nums[i + 1];
            var length = nums[i + 2];
            var typeIdx = nums[i + 3];
            currentLine += deltaLine;
            currentStart = deltaLine == 0 ? currentStart + deltaStart : deltaStart;
            if (length <= 0 || typeIdx < 0 || typeIdx >= legend.Count) continue;
            var mapped = NormalizeSemanticTokenType(legend[typeIdx]);
            if (mapped is null) continue;
            tokens.Add(new SourceSemanticTokenDto(mapped, currentLine + 1, currentStart + 1, length));
        }
        return tokens;
    }

    internal static IReadOnlyList<SourceSymbolDto> ParseSymbols(JsonElement result, int limit)
    {
        if (result.ValueKind != JsonValueKind.Array) return [];
        var symbols = new List<SourceSymbolDto>();
        foreach (var item in result.EnumerateArray())
        {
            CollectSymbol(item, symbols, limit);
            if (symbols.Count >= limit) break;
        }
        return symbols;
    }

    internal static IReadOnlyList<SourceDocumentHighlightDto> ParseDocumentHighlights(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Array) return [];
        var list = new List<SourceDocumentHighlightDto>();
        foreach (var item in result.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("range", out var rangeEl) ||
                !TryReadRange(rangeEl, out var sl, out var sc, out var el, out var ec)) continue;
            var kindNum = item.TryGetProperty("kind", out var kEl) && kEl.TryGetInt32(out var k) ? k : (int?)null;
            var kind = kindNum switch { 2 => "read", 3 => "write", _ => "text" };
            list.Add(new SourceDocumentHighlightDto(sl, sc, el, ec, kind));
        }
        return list;
    }

    internal static SourceSignatureHelpDto? ParseSignatureHelp(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("signatures", out var sigsEl) || sigsEl.ValueKind != JsonValueKind.Array)
            return null;
        var sigs = new List<SourceSignatureDto>();
        foreach (var sig in sigsEl.EnumerateArray())
        {
            if (sig.ValueKind != JsonValueKind.Object || !sig.TryGetProperty("label", out var lEl) || lEl.ValueKind != JsonValueKind.String)
                continue;
            var label = lEl.GetString()?.Trim();
            if (string.IsNullOrEmpty(label)) continue;
            var doc = ReadDocumentation(sig.TryGetProperty("documentation", out var dEl) ? dEl : null);
            var parameters = new List<SourceSignatureParameterDto>();
            if (sig.TryGetProperty("parameters", out var paramsEl) && paramsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var param in paramsEl.EnumerateArray())
                {
                    var pLabel = ReadParameterLabel(param, label);
                    if (string.IsNullOrWhiteSpace(pLabel)) continue;
                    var pDoc = ReadDocumentation(param.TryGetProperty("documentation", out var pdEl) ? pdEl : null);
                    parameters.Add(new SourceSignatureParameterDto(pLabel, pDoc));
                }
            }
            sigs.Add(new SourceSignatureDto(label, doc, parameters));
        }
        if (sigs.Count == 0) return null;
        var activeSig = result.TryGetProperty("activeSignature", out var asEl) && asEl.TryGetInt32(out var asIdx) ? Math.Max(0, asIdx) : 0;
        var activeParam = result.TryGetProperty("activeParameter", out var apEl) && apEl.TryGetInt32(out var apIdx) ? Math.Max(0, apIdx) : 0;
        return new SourceSignatureHelpDto(sigs, activeSig, activeParam);
    }

    internal static IReadOnlyList<SourceDiagnosticDto> ParseDiagnosticsArray(JsonElement itemsEl, string fileUri)
    {
        if (itemsEl.ValueKind != JsonValueKind.Array) return [];
        var path = LspProtocol.FileUriToPath(fileUri);
        var list = new List<SourceDiagnosticDto>();
        foreach (var item in itemsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("range", out var rangeEl) ||
                !rangeEl.TryGetProperty("start", out var startEl) || !TryReadPosition(startEl, out var line, out var col) ||
                !item.TryGetProperty("message", out var msgEl) || msgEl.ValueKind != JsonValueKind.String)
                continue;
            var message = msgEl.GetString()?.Trim();
            if (string.IsNullOrEmpty(message)) continue;
            var sevNum = item.TryGetProperty("severity", out var sEl) && sEl.TryGetInt32(out var s) ? s : (int?)null;
            var severity = sevNum switch { 1 => "error", 2 => "warning", 4 => "hint", _ => "info" };
            var source = item.TryGetProperty("source", out var srcEl) && srcEl.ValueKind == JsonValueKind.String ? srcEl.GetString() : null;
            list.Add(new SourceDiagnosticDto(severity, message, line, col, source, path));
        }
        return list;
    }

    private readonly record struct LspLocation(string Path, int Line, int Column);

    private static IReadOnlyList<LspLocation> ParseLocations(JsonElement result)
    {
        var list = new List<LspLocation>();
        if (result.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in result.EnumerateArray())
                if (TryParseLocation(item, out var loc)) list.Add(loc);
        }
        else if (result.ValueKind == JsonValueKind.Object && TryParseLocation(result, out var single))
        {
            list.Add(single);
        }
        return list;
    }

    private static bool TryParseLocation(JsonElement item, out LspLocation location)
    {
        location = default;
        if (item.ValueKind != JsonValueKind.Object) return false;
        string? uri = null;
        if (item.TryGetProperty("uri", out var u) && u.ValueKind == JsonValueKind.String) uri = u.GetString();
        else if (item.TryGetProperty("targetUri", out var tu) && tu.ValueKind == JsonValueKind.String) uri = tu.GetString();
        var path = LspProtocol.FileUriToPath(uri);
        if (path is null) return false;

        JsonElement rangeEl;
        if (!item.TryGetProperty("range", out rangeEl) &&
            !item.TryGetProperty("targetSelectionRange", out rangeEl) &&
            !item.TryGetProperty("targetRange", out rangeEl))
            return false;
        if (rangeEl.ValueKind != JsonValueKind.Object || !rangeEl.TryGetProperty("start", out var startEl) ||
            !TryReadPosition(startEl, out var line, out var col))
            return false;

        location = new LspLocation(path, line, col);
        return true;
    }

    private static IReadOnlyList<SourceRenameFileEditDto> ParseWorkspaceEditFiles(JsonElement edit, string root)
    {
        if (edit.ValueKind != JsonValueKind.Object) return [];
        var files = new List<SourceRenameFileEditDto>();
        if (edit.TryGetProperty("documentChanges", out var docChanges) && docChanges.ValueKind == JsonValueKind.Array)
        {
            foreach (var dc in docChanges.EnumerateArray())
            {
                if (dc.ValueKind != JsonValueKind.Object ||
                    !dc.TryGetProperty("textDocument", out var td) || td.ValueKind != JsonValueKind.Object ||
                    !td.TryGetProperty("uri", out var uriEl) || uriEl.ValueKind != JsonValueKind.String ||
                    !dc.TryGetProperty("edits", out var editsEl) || editsEl.ValueKind != JsonValueKind.Array)
                    continue;
                AddFileEdits(files, uriEl.GetString()!, editsEl, root);
            }
        }
        if (edit.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in changes.EnumerateObject())
                if (prop.Value.ValueKind == JsonValueKind.Array)
                    AddFileEdits(files, prop.Name, prop.Value, root);
        }
        return files;
    }

    private static void AddFileEdits(List<SourceRenameFileEditDto> files, string uri, JsonElement editsEl, string root)
    {
        var path = LspProtocol.FileUriToPath(uri);
        if (path is null) return;
        var edits = new List<SourceTextEditDto>();
        foreach (var e in editsEl.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("range", out var rangeEl) ||
                !TryReadRange(rangeEl, out var sl, out var sc, out var el, out var ec))
                continue;
            var newText = e.TryGetProperty("newText", out var nt) && nt.ValueKind == JsonValueKind.String ? nt.GetString() ?? "" : "";
            edits.Add(new SourceTextEditDto(sl, sc, el, ec, newText));
        }
        if (edits.Count > 0)
            files.Add(new SourceRenameFileEditDto(path, LspProtocol.RelativePath(path, root), edits));
    }

    private static void CollectSymbol(JsonElement value, List<SourceSymbolDto> symbols, int limit)
    {
        if (symbols.Count >= limit || value.ValueKind != JsonValueKind.Object) return;
        if (value.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String &&
            nEl.GetString()?.Trim() is { Length: > 0 } name)
        {
            JsonElement rangeEl;
            var hasRange = value.TryGetProperty("selectionRange", out rangeEl) ||
                value.TryGetProperty("range", out rangeEl) ||
                (value.TryGetProperty("location", out var loc) && loc.ValueKind == JsonValueKind.Object && loc.TryGetProperty("range", out rangeEl));
            if (hasRange && rangeEl.ValueKind == JsonValueKind.Object && rangeEl.TryGetProperty("start", out var startEl) &&
                TryReadPosition(startEl, out var line, out var col))
            {
                var kindNum = value.TryGetProperty("kind", out var kEl) && kEl.TryGetInt32(out var k) ? k : (int?)null;
                var detail = value.TryGetProperty("detail", out var dEl) && dEl.ValueKind == JsonValueKind.String
                    ? dEl.GetString()?.Trim() ?? ""
                    : value.TryGetProperty("containerName", out var cEl) && cEl.ValueKind == JsonValueKind.String
                        ? cEl.GetString()?.Trim() ?? ""
                        : "";
                symbols.Add(new SourceSymbolDto(name, SymbolKind(kindNum), line, col, detail));
            }
        }
        if (value.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in children.EnumerateArray())
            {
                CollectSymbol(child, symbols, limit);
                if (symbols.Count >= limit) break;
            }
        }
    }

    private static bool TryReadRange(JsonElement range, out int startLine, out int startCol, out int endLine, out int endCol)
    {
        startLine = startCol = endLine = endCol = 1;
        return range.ValueKind == JsonValueKind.Object &&
            range.TryGetProperty("start", out var s) && TryReadPosition(s, out startLine, out startCol) &&
            range.TryGetProperty("end", out var e) && TryReadPosition(e, out endLine, out endCol);
    }

    private static bool TryReadPosition(JsonElement pos, out int line, out int col)
    {
        line = col = 1;
        if (pos.ValueKind != JsonValueKind.Object ||
            !pos.TryGetProperty("line", out var l) || !l.TryGetInt32(out var ln) ||
            !pos.TryGetProperty("character", out var c) || !c.TryGetInt32(out var ch))
            return false;
        line = Math.Max(1, ln + 1);
        col = Math.Max(1, ch + 1);
        return true;
    }

    private static string ReadInlayLabel(JsonElement labelEl)
    {
        if (labelEl.ValueKind == JsonValueKind.String) return labelEl.GetString() ?? "";
        if (labelEl.ValueKind != JsonValueKind.Array) return "";
        var parts = new List<string>();
        foreach (var p in labelEl.EnumerateArray())
            if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String)
                parts.Add(v.GetString() ?? "");
        return string.Concat(parts);
    }

    private static string? ReadParameterLabel(JsonElement param, string signatureLabel)
    {
        if (param.ValueKind != JsonValueKind.Object || !param.TryGetProperty("label", out var lEl)) return null;
        if (lEl.ValueKind == JsonValueKind.String) return lEl.GetString();
        if (lEl.ValueKind == JsonValueKind.Array && lEl.GetArrayLength() == 2 &&
            lEl[0].TryGetInt32(out var start) && lEl[1].TryGetInt32(out var end) &&
            start >= 0 && end > start && end <= signatureLabel.Length)
            return signatureLabel[start..end];
        return null;
    }

    private static string ReadDocumentation(JsonElement? value)
    {
        if (value is not { } el) return "";
        if (el.ValueKind == JsonValueKind.String) return el.GetString()?.Trim() ?? "";
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String)
            return v.GetString()?.Trim() ?? "";
        return "";
    }

    private static string LineFromContent(string content, int line)
    {
        var lines = content.Split('\n');
        var idx = line - 1;
        if (idx < 0 || idx >= lines.Length) return "";
        var trimmed = lines[idx].Trim();
        return trimmed.Length > 180 ? trimmed[..180] + "…" : trimmed;
    }

    private static string? NormalizeSemanticTokenType(string raw) => raw switch
    {
        "namespace" => "namespace",
        "class" or "struct" => "class",
        "interface" => "interface",
        "type" => "type",
        "enum" => "enum",
        "function" => "function",
        "method" or "constructor" => "method",
        "property" => "property",
        "variable" or "local" => "variable",
        "parameter" => "parameter",
        "enumMember" => "enumMember",
        "typeParameter" => "typeParameter",
        "keyword" or "modifier" => "keyword",
        "string" => "string",
        "number" => "number",
        "operator" => "operator",
        "comment" => "comment",
        _ => null
    };

    private static string SymbolKind(int? kind) => kind switch
    {
        1 => "file",
        2 => "module",
        3 => "namespace",
        4 => "package",
        5 => "class",
        6 => "method",
        7 => "property",
        8 => "field",
        9 => "constructor",
        10 => "enum",
        11 => "interface",
        12 => "function",
        13 => "variable",
        14 => "constant",
        15 => "string",
        16 => "number",
        17 => "boolean",
        18 => "array",
        19 => "object",
        20 => "key",
        21 => "null",
        22 => "enumMember",
        23 => "struct",
        24 => "event",
        25 => "operator",
        26 => "typeParameter",
        _ => "symbol"
    };

    private static string CompletionKind(int? kind) => kind switch
    {
        1 => "text",
        2 => "method",
        3 => "function",
        4 => "constructor",
        5 => "field",
        6 => "variable",
        7 => "class",
        8 => "interface",
        9 => "module",
        10 => "property",
        11 => "unit",
        12 => "value",
        13 => "enum",
        14 => "keyword",
        15 => "snippet",
        16 => "color",
        17 => "file",
        18 => "reference",
        19 => "folder",
        20 => "enumMember",
        21 => "constant",
        22 => "struct",
        23 => "event",
        24 => "operator",
        25 => "typeParameter",
        _ => "text"
    };
}
