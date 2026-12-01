using System.Text.Json.Serialization;
using Assembly.Application.Common.Calls;

namespace Assembly.Infrastructure.SourceIntelligence;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SetLanguageServersEnabledArgs([property: JsonRequired] bool Enabled);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SetLanguageServerEnabledArgs(
    [property: JsonRequired] string Language,
    [property: JsonRequired] bool Enabled);

internal sealed record LanguageServersToggleResult(bool Enabled, int StoppedServers, string Message);

internal sealed record LanguageServerToggleResult(string Language, bool Enabled, int StoppedServers, string Message);

internal sealed record LanguageServerSettingsSnapshot(bool Enabled, Dictionary<string, bool> Servers);

internal sealed record SourceLspPreviewDto(
    string Path,
    string RelativePath,
    string FileName,
    string Language,
    long ByteCount,
    string Content,
    int LineCount);

internal sealed record SourceLspStatusArgs(
    [property: JsonRequired] string Root,
    [property: JsonRequired] string Language,
    string? Machine = null,
    string? Session = null,
    ExpectedSource? ExpectedSource = null);

internal sealed record SourceLspStatusDto(
    string Language,
    [property: JsonPropertyName("languageID")] string LanguageId,
    bool Available,
    string ServerName,
    string Command,
    IReadOnlyList<string> Args,
    string? Reason,
    string State,
    string? Detail);

internal sealed record SourceLspStatusChangeDto(
    string Root,
    string Language,
    string State,
    string? Detail,
    string? Machine = null);

internal sealed record WarmLspArgs(
    [property: JsonRequired] string Root,
    string? Language = null,
    string? Machine = null,
    string? Session = null,
    ExpectedSource? ExpectedSource = null);

internal sealed record WarmLspResultDto(
    string Root,
    int Started,
    IReadOnlyList<string> Languages);

internal sealed record SetWorkspaceLanguageIntelligenceArgs(
    [property: JsonRequired] string Root,
    [property: JsonRequired] bool Enabled,
    string? Language = null,
    string? Machine = null,
    string? Session = null,
    ExpectedSource? ExpectedSource = null);

internal sealed record WorkspaceLanguageIntelligenceDto(
    string Root,
    bool Enabled,
    int RunningServers,
    int StoppedServers,
    IReadOnlyList<int> ServerPids,
    string Message);

internal sealed record CsharpLanguageServerArgs(
    [property: JsonRequired] string Root,
    string? Machine = null,
    string? Session = null,
    ExpectedSource? ExpectedSource = null);

internal sealed record CsharpLanguageServerDto(
    string Root,
    bool Available,
    bool Running,
    bool HasProjectMarkers,
    string ServerName,
    string State,
    string? Detail,
    int? Pid);

internal sealed record SourceLspLookupArgs(
    [property: JsonRequired] string Root,
    [property: JsonRequired] SourceLspPreviewDto Preview,
    int Line = 1,
    int Column = 1,
    int? Limit = null,
    string? Machine = null,
    string? Session = null,
    ExpectedSource? ExpectedSource = null);

internal sealed record SourceLspInlayHintsArgs(
    [property: JsonRequired] string Root,
    [property: JsonRequired] SourceLspPreviewDto Preview,
    int StartLine = 1,
    int StartColumn = 1,
    int EndLine = 1,
    int EndColumn = 1,
    int? Limit = null,
    string? Machine = null,
    string? Session = null,
    ExpectedSource? ExpectedSource = null);

internal sealed record SourceLspCodeActionDiagnosticDto(
    string Severity,
    string Message,
    int StartLine,
    int StartColumn,
    int EndLine,
    int EndColumn,
    string? Source = null);

internal sealed record SourceLspCodeActionsArgs(
    [property: JsonRequired] string Root,
    [property: JsonRequired] SourceLspPreviewDto Preview,
    int StartLine = 1,
    int StartColumn = 1,
    int EndLine = 1,
    int EndColumn = 1,
    IReadOnlyList<SourceLspCodeActionDiagnosticDto>? Diagnostics = null,
    int? Limit = null,
    string? Machine = null,
    string? Session = null,
    ExpectedSource? ExpectedSource = null);

internal sealed record SourceLspDocumentSymbolsArgs(
    [property: JsonRequired] string Root,
    [property: JsonRequired] string Language,
    [property: JsonRequired] string Path,
    string? Content = null,
    string? Machine = null,
    string? Session = null,
    ExpectedSource? ExpectedSource = null);

internal sealed record SourceLspReferenceCountsArgs(
    [property: JsonRequired] string Root,
    string? Path = null,
    IReadOnlyList<string>? SymbolNames = null,
    int? DeadlineMs = null,
    string? Machine = null,
    string? Session = null,
    ExpectedSource? ExpectedSource = null);

internal sealed record SourceDiagnosticsArgs(
    [property: JsonRequired] string Root,
    string? Machine = null,
    string? Session = null,
    ExpectedSource? ExpectedSource = null);

internal sealed record SourceFileDiagnosticsArgs(
    [property: JsonRequired] string Root,
    [property: JsonRequired] string Path,
    string? Language = null,
    string? Content = null,
    string? Machine = null,
    string? Session = null,
    ExpectedSource? ExpectedSource = null);

internal sealed record SourceCloseDocumentArgs(
    [property: JsonRequired] string Root,
    [property: JsonRequired] string Path,
    string? Language = null,
    string? Machine = null,
    string? Session = null,
    ExpectedSource? ExpectedSource = null);

internal sealed record SourceCloseDocumentResultDto(bool Closed);

internal sealed record SourceDefinitionTargetDto(
    string Path,
    string RelativePath,
    string FileName,
    string Language,
    long ByteCount,
    string SymbolName,
    string Kind,
    int Line,
    int Column,
    string Detail);

internal sealed record SourceReferenceTargetDto(
    string Path,
    string RelativePath,
    string FileName,
    string Language,
    long ByteCount,
    string SymbolName,
    int Line,
    int Column,
    string Excerpt);

internal sealed record SourceLspHoverDto(IReadOnlyList<string> Contents);

internal sealed record SourceCompletionItemDto(
    string Label,
    string Kind,
    string Detail,
    string InsertText);

internal sealed record SourceTextEditDto(
    int StartLine,
    int StartColumn,
    int EndLine,
    int EndColumn,
    string NewText);

internal sealed record SourceRenameFileEditDto(
    string Path,
    string RelativePath,
    IReadOnlyList<SourceTextEditDto> Edits);

internal sealed record SourceCodeActionDto(
    string Title,
    string Kind,
    bool IsPreferred,
    string? DisabledReason,
    IReadOnlyList<SourceRenameFileEditDto> Files);

internal sealed record SourceInlayHintDto(
    string Label,
    string Tooltip,
    string Kind,
    int Line,
    int Column,
    bool PaddingLeft,
    bool PaddingRight);

internal sealed record SourceSemanticTokenDto(
    string TokenType,
    int Line,
    int StartColumn,
    int Length);

internal sealed record SourceSymbolDto(
    string Name,
    string Kind,
    int Line,
    int Column,
    string Detail);

internal sealed record SourceDocumentHighlightDto(
    int StartLine,
    int StartColumn,
    int EndLine,
    int EndColumn,
    string Kind);

internal sealed record SourceSignatureParameterDto(string Label, string Documentation);

internal sealed record SourceSignatureDto(
    string Label,
    string Documentation,
    IReadOnlyList<SourceSignatureParameterDto> Parameters);

internal sealed record SourceSignatureHelpDto(
    IReadOnlyList<SourceSignatureDto> Signatures,
    int ActiveSignature,
    int ActiveParameter);

internal sealed record SourceReferenceCountResultDto(
    Dictionary<string, int> Counts,
    bool Approximate,
    int ScannedFiles,
    long ElapsedMs);

internal sealed record SourceDiagnosticDto(
    string Severity,
    string Message,
    int Line,
    int Column,
    string? Source,
    string? Path);

internal sealed record WorkspaceDiagnosticsResultDto(
    IReadOnlyList<SourceDiagnosticDto> Diagnostics,
    bool Unavailable);

internal sealed record SourceDiagnosticsUpdateDto(
    string Root,
    IReadOnlyList<SourceDiagnosticDto> Diagnostics,
    string? Machine = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SetLanguageServersEnabledArgs))]
[JsonSerializable(typeof(SetLanguageServerEnabledArgs))]
[JsonSerializable(typeof(LanguageServersToggleResult))]
[JsonSerializable(typeof(LanguageServerToggleResult))]
[JsonSerializable(typeof(LanguageServerSettingsSnapshot))]
[JsonSerializable(typeof(SourceLspPreviewDto))]
[JsonSerializable(typeof(SourceLspStatusArgs))]
[JsonSerializable(typeof(SourceLspStatusDto))]
[JsonSerializable(typeof(SourceLspStatusChangeDto))]
[JsonSerializable(typeof(WarmLspArgs))]
[JsonSerializable(typeof(WarmLspResultDto))]
[JsonSerializable(typeof(SetWorkspaceLanguageIntelligenceArgs))]
[JsonSerializable(typeof(WorkspaceLanguageIntelligenceDto))]
[JsonSerializable(typeof(CsharpLanguageServerArgs))]
[JsonSerializable(typeof(CsharpLanguageServerDto))]
[JsonSerializable(typeof(SourceLspLookupArgs))]
[JsonSerializable(typeof(SourceLspInlayHintsArgs))]
[JsonSerializable(typeof(SourceLspCodeActionsArgs))]
[JsonSerializable(typeof(SourceLspDocumentSymbolsArgs))]
[JsonSerializable(typeof(SourceLspReferenceCountsArgs))]
[JsonSerializable(typeof(SourceDiagnosticsArgs))]
[JsonSerializable(typeof(SourceFileDiagnosticsArgs))]
[JsonSerializable(typeof(SourceCloseDocumentArgs))]
[JsonSerializable(typeof(SourceCloseDocumentResultDto))]
[JsonSerializable(typeof(IReadOnlyList<SourceDefinitionTargetDto>))]
[JsonSerializable(typeof(IReadOnlyList<SourceReferenceTargetDto>))]
[JsonSerializable(typeof(SourceLspHoverDto))]
[JsonSerializable(typeof(IReadOnlyList<SourceCompletionItemDto>))]
[JsonSerializable(typeof(IReadOnlyList<SourceCodeActionDto>))]
[JsonSerializable(typeof(IReadOnlyList<SourceInlayHintDto>))]
[JsonSerializable(typeof(IReadOnlyList<SourceSemanticTokenDto>))]
[JsonSerializable(typeof(IReadOnlyList<SourceSymbolDto>))]
[JsonSerializable(typeof(IReadOnlyList<SourceDocumentHighlightDto>))]
[JsonSerializable(typeof(SourceSignatureHelpDto))]
[JsonSerializable(typeof(SourceReferenceCountResultDto))]
[JsonSerializable(typeof(IReadOnlyList<SourceDiagnosticDto>))]
[JsonSerializable(typeof(WorkspaceDiagnosticsResultDto))]
[JsonSerializable(typeof(SourceDiagnosticsUpdateDto))]
internal sealed partial class SourceIntelligenceJson : JsonSerializerContext;
