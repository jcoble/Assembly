using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Assembly.Infrastructure.SourceIntelligence;

/// <summary>
/// AOT-safe JSON-RPC 2.0 Content-Length framing and LSP payload encoders/decoders.
/// </summary>
internal static class LspProtocol
{
    internal const int MaxHeaderBytes = 8 * 1024;
    internal const int MaxMessageBytes = 32 * 1024 * 1024;
    internal const int MaxDocumentSymbols = 500;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    internal static byte[] Frame(ReadOnlyMemory<byte> jsonBody)
    {
        var header = Encoding.ASCII.GetBytes($"Content-Length: {jsonBody.Length}\r\n\r\n");
        var framed = new byte[header.Length + jsonBody.Length];
        header.CopyTo(framed, 0);
        jsonBody.Span.CopyTo(framed.AsSpan(header.Length));
        return framed;
    }

    internal static byte[] BuildJsonFrame(Action<Utf8JsonWriter> writeBody)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
            writeBody(writer);
        return Frame(buffer.WrittenMemory);
    }

    internal static async Task<JsonDocument?> ReadMessageAsync(Stream stream, CancellationToken ct)
    {
        var headerBytes = new List<byte>(128);
        var one = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(one.AsMemory(0, 1), ct);
            if (read == 0)
                return headerBytes.Count == 0 ? null : throw new EndOfStreamException("EOF while reading LSP headers.");
            headerBytes.Add(one[0]);
            if (headerBytes.Count > MaxHeaderBytes)
                throw new InvalidDataException("LSP header exceeded size limit.");
            var n = headerBytes.Count;
            if (n >= 4 && headerBytes[n - 4] == '\r' && headerBytes[n - 3] == '\n' &&
                headerBytes[n - 2] == '\r' && headerBytes[n - 1] == '\n')
                break;
        }

        var headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
        int? contentLength = null;
        foreach (var line in headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            if (line.AsSpan(0, colon).Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(line.AsSpan(colon + 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
                parsed >= 0)
            {
                contentLength = parsed;
            }
        }

        if (contentLength is not { } length)
            throw new InvalidDataException("Missing Content-Length header.");
        if (length > MaxMessageBytes)
            throw new InvalidDataException("LSP message exceeded size limit.");

        var body = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            var read = await stream.ReadAsync(body.AsMemory(offset, length - offset), ct);
            if (read == 0) throw new EndOfStreamException("EOF while reading LSP body.");
            offset += read;
        }
        return JsonDocument.Parse(body);
    }

    internal static string PathToFileUri(string path)
    {
        var full = Path.GetFullPath(path);
        var normalized = full.Replace('\\', '/');
        if (!normalized.StartsWith('/')) normalized = "/" + normalized;
        var sb = new StringBuilder("file://", normalized.Length + 16);
        foreach (var b in Utf8NoBom.GetBytes(normalized))
        {
            if ((b >= 'a' && b <= 'z') || (b >= 'A' && b <= 'Z') || (b >= '0' && b <= '9') ||
                b is (byte)'/' or (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~' or (byte)':')
                sb.Append((char)b);
            else
                sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    internal static string? FileUriToPath(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return null;
        if (!uri.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var parsed = new Uri(uri);
            return parsed.IsFile ? parsed.LocalPath : null;
        }
        catch (UriFormatException)
        {
            return Uri.UnescapeDataString(uri["file://".Length..]);
        }
    }

    internal static (int Line, int Character) DocumentEndPosition(string content)
    {
        var line = 0;
        var lastLineStart = 0;
        for (var i = 0; i < content.Length; i++)
        {
            if (content[i] == '\n')
            {
                line++;
                lastLineStart = i + 1;
            }
        }
        return (line, content.Length - lastLineStart);
    }

    internal static void WriteInitializeRequest(Utf8JsonWriter w, long id, string root)
    {
        var rootUri = PathToFileUri(root);
        var name = Path.GetFileName(root.TrimEnd('/', '\\'));
        if (string.IsNullOrEmpty(name)) name = "workspace";
        w.WriteStartObject();
        w.WriteString("jsonrpc", "2.0");
        w.WriteNumber("id", id);
        w.WriteString("method", "initialize");
        w.WritePropertyName("params");
        w.WriteStartObject();
        w.WriteNumber("processId", Environment.ProcessId);
        w.WritePropertyName("clientInfo");
        w.WriteStartObject();
        w.WriteString("name", "Assembly");
        w.WriteString("version", "1.0.0");
        w.WriteEndObject();
        w.WriteString("rootPath", root);
        w.WriteString("rootUri", rootUri);
        w.WritePropertyName("workspaceFolders");
        w.WriteStartArray();
        w.WriteStartObject();
        w.WriteString("uri", rootUri);
        w.WriteString("name", name);
        w.WriteEndObject();
        w.WriteEndArray();
        w.WritePropertyName("capabilities");
        WriteClientCapabilities(w);
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private static void WriteClientCapabilities(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        w.WritePropertyName("workspace");
        w.WriteStartObject();
        w.WriteBoolean("configuration", true);
        w.WriteBoolean("workspaceFolders", true);
        w.WriteEndObject();
        w.WritePropertyName("window");
        w.WriteStartObject();
        w.WriteBoolean("workDoneProgress", true);
        w.WriteEndObject();
        w.WritePropertyName("textDocument");
        w.WriteStartObject();
        w.WritePropertyName("completion");
        w.WriteStartObject();
        w.WritePropertyName("completionItem");
        w.WriteStartObject();
        w.WriteBoolean("snippetSupport", false);
        w.WriteEndObject();
        w.WriteEndObject();
        w.WritePropertyName("hover");
        w.WriteStartObject();
        w.WritePropertyName("contentFormat");
        w.WriteStartArray();
        w.WriteStringValue("markdown");
        w.WriteStringValue("plaintext");
        w.WriteEndArray();
        w.WriteEndObject();
        w.WritePropertyName("definition");
        w.WriteStartObject();
        w.WriteBoolean("linkSupport", true);
        w.WriteEndObject();
        w.WritePropertyName("diagnostic");
        w.WriteStartObject();
        w.WriteBoolean("dynamicRegistration", true);
        w.WriteBoolean("relatedDocumentSupport", false);
        w.WriteEndObject();
        w.WritePropertyName("publishDiagnostics");
        w.WriteStartObject();
        w.WriteBoolean("relatedInformation", true);
        w.WriteEndObject();
        w.WritePropertyName("signatureHelp");
        w.WriteStartObject();
        w.WritePropertyName("signatureInformation");
        w.WriteStartObject();
        w.WritePropertyName("documentationFormat");
        w.WriteStartArray();
        w.WriteStringValue("markdown");
        w.WriteStringValue("plaintext");
        w.WriteEndArray();
        w.WritePropertyName("parameterInformation");
        w.WriteStartObject();
        w.WriteBoolean("labelOffsetSupport", true);
        w.WriteEndObject();
        w.WriteEndObject();
        w.WriteEndObject();
        w.WritePropertyName("inlayHint");
        w.WriteStartObject();
        w.WriteBoolean("dynamicRegistration", false);
        w.WriteEndObject();
        w.WritePropertyName("codeAction");
        w.WriteStartObject();
        w.WriteBoolean("isPreferredSupport", true);
        w.WritePropertyName("codeActionLiteralSupport");
        w.WriteStartObject();
        w.WritePropertyName("codeActionKind");
        w.WriteStartObject();
        w.WritePropertyName("valueSet");
        w.WriteStartArray();
        foreach (var kind in new[] { "", "quickfix", "refactor", "refactor.extract", "refactor.inline", "refactor.rewrite", "source", "source.organizeImports", "source.fixAll" })
            w.WriteStringValue(kind);
        w.WriteEndArray();
        w.WriteEndObject();
        w.WriteEndObject();
        w.WriteEndObject();
        w.WritePropertyName("semanticTokens");
        w.WriteStartObject();
        w.WriteBoolean("dynamicRegistration", false);
        w.WritePropertyName("requests");
        w.WriteStartObject();
        w.WriteBoolean("range", false);
        w.WriteBoolean("full", true);
        w.WriteEndObject();
        w.WritePropertyName("tokenTypes");
        w.WriteStartArray();
        foreach (var t in new[] { "namespace", "type", "class", "enum", "interface", "struct", "typeParameter", "parameter", "variable", "property", "enumMember", "event", "function", "method", "macro", "keyword", "modifier", "comment", "string", "number", "regexp", "operator" })
            w.WriteStringValue(t);
        w.WriteEndArray();
        w.WritePropertyName("tokenModifiers");
        w.WriteStartArray();
        w.WriteEndArray();
        w.WritePropertyName("formats");
        w.WriteStartArray();
        w.WriteStringValue("relative");
        w.WriteEndArray();
        w.WriteEndObject();
        w.WriteEndObject();
        w.WriteEndObject();
    }

    internal static void WriteWorkspaceConfigurationReply(Utf8JsonWriter w, JsonElement id, JsonElement? paramsEl)
    {
        w.WriteStartObject();
        w.WriteString("jsonrpc", "2.0");
        w.WritePropertyName("id");
        id.WriteTo(w);
        w.WritePropertyName("result");
        w.WriteStartArray();
        if (paramsEl is { ValueKind: JsonValueKind.Object } p &&
            p.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                var section = item.TryGetProperty("section", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : "";
                switch (section)
                {
                    case "csharp|background_analysis.dotnet_analyzer_diagnostics_scope":
                    case "csharp|background_analysis.dotnet_compiler_diagnostics_scope":
                        w.WriteStringValue("fullSolution");
                        break;
                    case "csharp|code_lens.dotnet_enable_references_code_lens":
                        w.WriteBooleanValue(true);
                        break;
                    case "csharp|code_lens.dotnet_enable_tests_code_lens":
                        w.WriteBooleanValue(false);
                        break;
                    default:
                        w.WriteNullValue();
                        break;
                }
            }
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }

    internal static (bool IncrementalSync, IReadOnlyList<string> SemanticTokenTypes, bool HasDiagnosticProvider, string? DiagnosticIdentifier) ParseInitializeCapabilities(JsonElement response)
    {
        if (!response.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("capabilities", out var caps) || caps.ValueKind != JsonValueKind.Object)
            return (false, [], false, null);

        var syncKind = 0;
        if (caps.TryGetProperty("textDocumentSync", out var sync))
        {
            if (sync.ValueKind == JsonValueKind.Number && sync.TryGetInt32(out var k)) syncKind = k;
            else if (sync.ValueKind == JsonValueKind.Object && sync.TryGetProperty("change", out var ch) && ch.TryGetInt32(out var c)) syncKind = c;
        }

        var tokenTypes = new List<string>();
        if (caps.TryGetProperty("semanticTokensProvider", out var stp) && stp.ValueKind == JsonValueKind.Object &&
            stp.TryGetProperty("legend", out var legend) && legend.ValueKind == JsonValueKind.Object &&
            legend.TryGetProperty("tokenTypes", out var tt) && tt.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in tt.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s) tokenTypes.Add(s);
        }

        var hasDiagnosticProvider = false;
        string? diagId = null;
        if (caps.TryGetProperty("diagnosticProvider", out var dp) &&
            dp.ValueKind is JsonValueKind.Object or JsonValueKind.True)
        {
            hasDiagnosticProvider = true;
            if (dp.ValueKind == JsonValueKind.Object &&
                dp.TryGetProperty("identifier", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                diagId = idEl.GetString();
        }

        return (syncKind == 2, tokenTypes, hasDiagnosticProvider, diagId);
    }

    internal static string RelativePath(string path, string root)
    {
        try
        {
            var rel = Path.GetRelativePath(root, path).Replace('\\', '/');
            return rel.StartsWith("../", StringComparison.Ordinal) ? path : rel;
        }
        catch (ArgumentException)
        {
            return path;
        }
    }

    internal static string SymbolAtPosition(string content, int line, int column, string fallback)
    {
        var lines = content.Split('\n');
        var idx = Math.Clamp(line - 1, 0, Math.Max(0, lines.Length - 1));
        if (idx >= lines.Length) return fallback;
        var text = lines[idx].TrimEnd('\r');
        if (text.Length == 0) return fallback;
        var pos = Math.Clamp(column - 1, 0, Math.Max(0, text.Length - 1));
        var start = pos;
        var end = pos;
        while (start > 0 && IsIdentChar(text[start - 1])) start--;
        while (end < text.Length && IsIdentChar(text[end])) end++;
        return end > start ? text[start..end] : fallback;
    }

    private static bool IsIdentChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';

    internal static string ReadLineExcerpt(string path, int line)
    {
        try
        {
            if (!File.Exists(path)) return "";
            var current = 0;
            foreach (var text in File.ReadLines(path))
            {
                current++;
                if (current == line)
                {
                    var compact = text.Trim();
                    return compact.Length > 180 ? compact[..180] + "…" : compact;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return "";
    }

    internal static long FileByteCount(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return 0; }
    }
}
