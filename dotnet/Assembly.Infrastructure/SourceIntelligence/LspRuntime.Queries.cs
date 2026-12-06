using System.Text.Json;

namespace Assembly.Infrastructure.SourceIntelligence;

/// <summary>Code navigation, hover, completion, semantic tokens, and diagnostics queries for <see cref="LspRuntime"/>.</summary>
internal sealed partial class LspRuntime
{
    internal async Task<IReadOnlyList<SourceDefinitionTargetDto>> FindDefinitionsAsync(SourceLspLookupArgs args, CancellationToken ct)
    {
        var result = await RequestAtPositionAsync(args, "textDocument/definition", ct);
        return result is { } el ? LspResponseParsers.ParseDefinitions(el, args.Preview, args.Root, args.Line, args.Column, args.Limit ?? 20) : [];
    }

    internal Task<IReadOnlyList<SourceReferenceTargetDto>> FindReferencesAsync(SourceLspLookupArgs args, CancellationToken ct) =>
        WithPreviewConnectionAsync<IReadOnlyList<SourceReferenceTargetDto>>(args.Root, args.Preview, [], async (conn, safePreview) =>
        {
            var uri = await conn.EnsureDocumentOpenAsync(safePreview, ct);
            var result = await conn.SendRequestAsync("textDocument/references", w =>
            {
                w.WriteStartObject();
                WriteTextDocumentPosition(w, uri, args.Line, args.Column);
                w.WritePropertyName("context");
                w.WriteStartObject();
                w.WriteBoolean("includeDeclaration", true);
                w.WriteEndObject();
                w.WriteEndObject();
            }, ct);
            return result is { } el ? LspResponseParsers.ParseReferences(el, safePreview, conn.Root, args.Line, args.Column, args.Limit ?? 50) : [];
        }, ct);

    internal async Task<SourceLspHoverDto?> FindHoverAsync(SourceLspLookupArgs args, CancellationToken ct)
    {
        var result = await RequestAtPositionAsync(args, "textDocument/hover", ct);
        return result is { } el ? LspResponseParsers.ParseHover(el) : null;
    }

    internal async Task<IReadOnlyList<SourceCompletionItemDto>> FindCompletionsAsync(SourceLspLookupArgs args, CancellationToken ct)
    {
        var result = await RequestAtPositionAsync(args, "textDocument/completion", ct);
        return result is { } el ? LspResponseParsers.ParseCompletions(el, args.Limit ?? 50) : [];
    }

    internal Task<IReadOnlyList<SourceCodeActionDto>> FindCodeActionsAsync(SourceLspCodeActionsArgs args, CancellationToken ct) =>
        WithPreviewConnectionAsync<IReadOnlyList<SourceCodeActionDto>>(args.Root, args.Preview, [], async (conn, safePreview) =>
        {
            var uri = await conn.EnsureDocumentOpenAsync(safePreview, ct);
            var result = await conn.SendRequestAsync("textDocument/codeAction", w =>
            {
                w.WriteStartObject();
                w.WritePropertyName("textDocument");
                w.WriteStartObject();
                w.WriteString("uri", uri);
                w.WriteEndObject();
                WriteRange(w, args.StartLine, args.StartColumn, args.EndLine, args.EndColumn);
                w.WritePropertyName("context");
                w.WriteStartObject();
                w.WritePropertyName("diagnostics");
                w.WriteStartArray();
                if (args.Diagnostics is not null)
                {
                    foreach (var d in args.Diagnostics)
                    {
                        w.WriteStartObject();
                        WriteRange(w, d.StartLine, d.StartColumn, d.EndLine, d.EndColumn);
                        w.WriteNumber("severity", d.Severity switch { "error" => 1, "warning" => 2, "hint" => 4, _ => 3 });
                        w.WriteString("message", d.Message);
                        if (d.Source is not null) w.WriteString("source", d.Source);
                        w.WriteEndObject();
                    }
                }
                w.WriteEndArray();
                w.WriteEndObject();
                w.WriteEndObject();
            }, ct);
            return result is { } el ? LspResponseParsers.ParseCodeActions(el, conn.Root, args.Limit ?? 50) : [];
        }, ct);

    internal Task<IReadOnlyList<SourceInlayHintDto>> FindInlayHintsAsync(SourceLspInlayHintsArgs args, CancellationToken ct) =>
        WithPreviewConnectionAsync<IReadOnlyList<SourceInlayHintDto>>(args.Root, args.Preview, [], async (conn, safePreview) =>
        {
            var uri = await conn.EnsureDocumentOpenAsync(safePreview, ct);
            var endLine = args.EndLine > 0 ? args.EndLine : Math.Max(1, safePreview.LineCount);
            var endCol = args.EndColumn > 0 ? args.EndColumn : 1;
            var result = await conn.SendRequestAsync("textDocument/inlayHint", w =>
            {
                w.WriteStartObject();
                w.WritePropertyName("textDocument");
                w.WriteStartObject();
                w.WriteString("uri", uri);
                w.WriteEndObject();
                WriteRange(w, Math.Max(1, args.StartLine), Math.Max(1, args.StartColumn), endLine, endCol);
                w.WriteEndObject();
            }, ct);
            return result is { } el ? LspResponseParsers.ParseInlayHints(el, args.Limit ?? 200) : [];
        }, ct);

    internal Task<IReadOnlyList<SourceSemanticTokenDto>> FindSemanticTokensAsync(SourceLspLookupArgs args, CancellationToken ct) =>
        WithPreviewConnectionAsync<IReadOnlyList<SourceSemanticTokenDto>>(args.Root, args.Preview, [], async (conn, safePreview) =>
        {
            var uri = await conn.EnsureDocumentOpenAsync(safePreview, ct);
            var result = await conn.SendRequestAsync("textDocument/semanticTokens/full", w =>
            {
                w.WriteStartObject();
                w.WritePropertyName("textDocument");
                w.WriteStartObject();
                w.WriteString("uri", uri);
                w.WriteEndObject();
                w.WriteEndObject();
            }, ct);
            return result is { } el ? LspResponseParsers.ParseSemanticTokens(el, conn.SemanticTokenTypes, args.Limit ?? 5_000) : [];
        }, ct);

    internal async Task<IReadOnlyList<SourceSymbolDto>> FindDocumentSymbolsAsync(SourceLspDocumentSymbolsArgs args, CancellationToken ct)
    {
        var preview = await BuildPreviewFromArgsAsync(args.Root, args.Path, args.Language, args.Content, ct);
        if (preview is null) return [];
        return await WithPreviewConnectionAsync<IReadOnlyList<SourceSymbolDto>>(args.Root, preview, [], async (conn, safePreview) =>
        {
            var uri = await conn.EnsureDocumentOpenAsync(safePreview, ct);
            var result = await conn.SendRequestAsync("textDocument/documentSymbol", w =>
            {
                w.WriteStartObject();
                w.WritePropertyName("textDocument");
                w.WriteStartObject();
                w.WriteString("uri", uri);
                w.WriteEndObject();
                w.WriteEndObject();
            }, ct);
            return result is { } el ? LspResponseParsers.ParseSymbols(el, LspProtocol.MaxDocumentSymbols) : [];
        }, ct);
    }

    internal async Task<IReadOnlyList<SourceDocumentHighlightDto>> FindDocumentHighlightsAsync(SourceLspLookupArgs args, CancellationToken ct)
    {
        var result = await RequestAtPositionAsync(args, "textDocument/documentHighlight", ct);
        return result is { } el ? LspResponseParsers.ParseDocumentHighlights(el) : [];
    }

    internal async Task<SourceSignatureHelpDto?> FindSignatureHelpAsync(SourceLspLookupArgs args, CancellationToken ct)
    {
        var result = await RequestAtPositionAsync(args, "textDocument/signatureHelp", ct);
        return result is { } el ? LspResponseParsers.ParseSignatureHelp(el) : null;
    }

    internal async Task<IReadOnlyList<SourceDiagnosticDto>> ReadFileDiagnosticsAsync(SourceFileDiagnosticsArgs args, CancellationToken ct)
    {
        var language = !string.IsNullOrWhiteSpace(args.Language) ? args.Language : (LspServerDiscovery.LanguageForPath(args.Path) ?? "");
        if (string.IsNullOrEmpty(language)) return [];
        var preview = await BuildPreviewFromArgsAsync(args.Root, args.Path, language, args.Content, ct);
        if (preview is null) return [];
        return await WithPreviewConnectionAsync<IReadOnlyList<SourceDiagnosticDto>>(args.Root, preview, [],
            (conn, safePreview) => conn.ReadFileDiagnosticsAsync(safePreview, ct), ct);
    }

    internal async Task<WorkspaceDiagnosticsResultDto> ListWorkspaceDiagnosticsAsync(string root, CancellationToken ct)
    {
        var keyRoot = LspServerDiscovery.KeyRoot(root);
        ((string ServerBucket, string Root) Key, ConnectionEntry Entry)[] active;
        lock (_gate)
        {
            active = _connections
                .Where(kv => kv.Key.Root == keyRoot && kv.Value.Connection.IsAlive)
                .Select(kv => (kv.Key, kv.Value))
                .ToArray();
            foreach (var (_, entry) in active)
            {
                entry.ActiveOperations++;
                CancelIdleLocked(entry);
            }
        }
        try
        {
            foreach (var (_, entry) in active)
                await entry.Connection.RefreshOpenPullDiagnosticsAsync(ct);
        }
        finally
        {
            lock (_gate)
            {
                foreach (var (key, entry) in active)
                {
                    if (entry.ActiveOperations > 0)
                        entry.ActiveOperations--;
                    RefreshIdleLocked(key, entry);
                }
            }
        }
        return new WorkspaceDiagnosticsResultDto(CollectDiagnosticsForRoot(keyRoot), Unavailable: false);
    }

    internal SourceCloseDocumentResultDto CloseDocument(SourceCloseDocumentArgs args)
    {
        var normalizedRoot = LspServerDiscovery.NormalizeRoot(args.Root);
        if (normalizedRoot is null) return new SourceCloseDocumentResultDto(false);
        var safePath = LspServerDiscovery.ResolvePathWithin(args.Path, normalizedRoot);
        if (safePath is null) return new SourceCloseDocumentResultDto(false);

        var language = !string.IsNullOrWhiteSpace(args.Language) ? args.Language : LspServerDiscovery.LanguageForPath(safePath);
        var spec = LspServerDiscovery.SpecForLanguage(language);
        ((string ServerBucket, string Root) Key, ConnectionEntry Entry)[] candidates;
        lock (_gate)
        {
            if (spec is not null &&
                _connections.TryGetValue((spec.ServerBucket, normalizedRoot), out var exact) &&
                exact.Connection.IsAlive)
            {
                candidates = [((spec.ServerBucket, normalizedRoot), exact)];
            }
            else
            {
                candidates = _connections
                    .Where(kv => kv.Key.Root == normalizedRoot && kv.Value.Connection.IsAlive)
                    .Select(kv => (kv.Key, kv.Value))
                    .ToArray();
            }
        }
        var closed = false;
        foreach (var (key, entry) in candidates)
        {
            if (!entry.Connection.CloseDocument(safePath)) continue;
            closed = true;
            lock (_gate)
            {
                if (_connections.TryGetValue(key, out var current) &&
                    ReferenceEquals(current, entry) &&
                    entry.Connection.IsAlive)
                {
                    RefreshIdleLocked(key, entry);
                }
            }
        }
        return new SourceCloseDocumentResultDto(closed);
    }

    private Task<JsonElement?> RequestAtPositionAsync(SourceLspLookupArgs args, string method, CancellationToken ct) =>
        WithPreviewConnectionAsync<JsonElement?>(args.Root, args.Preview, null, async (conn, safePreview) =>
        {
            var uri = await conn.EnsureDocumentOpenAsync(safePreview, ct);
            return await conn.SendRequestAsync(method, w =>
            {
                w.WriteStartObject();
                WriteTextDocumentPosition(w, uri, args.Line, args.Column);
                w.WriteEndObject();
            }, ct);
        }, ct);

    private async Task<T> WithPreviewConnectionAsync<T>(
        string root,
        SourceLspPreviewDto preview,
        T fallback,
        Func<LspConnection, SourceLspPreviewDto, Task<T>> action,
        CancellationToken ct)
    {
        var normalizedRoot = LspServerDiscovery.NormalizeRoot(root);
        if (normalizedRoot is null) return fallback;
        var safePath = LspServerDiscovery.ResolvePathWithin(preview.Path, normalizedRoot);
        if (safePath is null) return fallback;
        var entry = await EnsureConnectionAsync(normalizedRoot, preview.Language, pinActive: true, ct);
        if (entry is null) return fallback;

        var key = (entry.Connection.ServerBucket, entry.Connection.Root);
        var safePreview = string.Equals(safePath, preview.Path, StringComparison.Ordinal)
            ? preview
            : preview with { Path = safePath, RelativePath = LspProtocol.RelativePath(safePath, normalizedRoot) };
        try
        {
            return await action(entry.Connection, safePreview);
        }
        finally
        {
            ReleaseActiveOperation(key, entry);
        }
    }

    private IReadOnlyList<SourceDiagnosticDto> CollectDiagnosticsForRoot(string root)
    {
        LspConnection[] active;
        lock (_gate) active = _connections.Values.Select(e => e.Connection).ToArray();

        var collected = new List<SourceDiagnosticDto>();
        foreach (var conn in active)
        {
            foreach (var (uri, items) in conn.SnapshotPublishedDiagnostics())
            {
                var filePath = LspProtocol.FileUriToPath(uri);
                var belongs = filePath is not null
                    ? LspServerDiscovery.IsPathWithin(filePath, root)
                    : LspServerDiscovery.IsPathWithin(conn.Root, root);
                if (!belongs) continue;
                collected.AddRange(items);
            }
        }
        collected.Sort((a, b) =>
        {
            var cmp = string.CompareOrdinal(a.Path, b.Path);
            if (cmp != 0) return cmp;
            cmp = a.Line.CompareTo(b.Line);
            if (cmp != 0) return cmp;
            cmp = a.Column.CompareTo(b.Column);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Message, b.Message);
        });
        return collected;
    }

    private static async Task<SourceLspPreviewDto?> BuildPreviewFromArgsAsync(
        string root, string path, string language, string? content, CancellationToken ct)
    {
        var normalizedRoot = LspServerDiscovery.NormalizeRoot(root);
        if (normalizedRoot is null) return null;
        var fullPath = LspServerDiscovery.ResolvePathWithin(path, normalizedRoot);
        if (fullPath is null) return null;

        string text;
        if (content is not null)
        {
            text = content;
        }
        else
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length > 4 * 1024 * 1024) return null;
            text = await File.ReadAllTextAsync(fullPath, ct);
        }

        var lineCount = text.Length == 0 ? 0 : text.Count('\n') + 1;
        return new SourceLspPreviewDto(
            fullPath,
            LspProtocol.RelativePath(fullPath, normalizedRoot),
            Path.GetFileName(fullPath),
            language,
            System.Text.Encoding.UTF8.GetByteCount(text),
            text,
            lineCount);
    }

    private static void WriteTextDocumentPosition(Utf8JsonWriter w, string uri, int line, int column)
    {
        w.WritePropertyName("textDocument");
        w.WriteStartObject();
        w.WriteString("uri", uri);
        w.WriteEndObject();
        w.WritePropertyName("position");
        w.WriteStartObject();
        w.WriteNumber("line", Math.Max(0, line - 1));
        w.WriteNumber("character", Math.Max(0, column - 1));
        w.WriteEndObject();
    }

    private static void WriteRange(Utf8JsonWriter w, int startLine, int startCol, int endLine, int endCol)
    {
        w.WritePropertyName("range");
        w.WriteStartObject();
        w.WritePropertyName("start");
        w.WriteStartObject();
        w.WriteNumber("line", Math.Max(0, startLine - 1));
        w.WriteNumber("character", Math.Max(0, startCol - 1));
        w.WriteEndObject();
        w.WritePropertyName("end");
        w.WriteStartObject();
        w.WriteNumber("line", Math.Max(0, endLine - 1));
        w.WriteNumber("character", Math.Max(0, endCol - 1));
        w.WriteEndObject();
        w.WriteEndObject();
    }
}
