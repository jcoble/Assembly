using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Topics;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Remote;

namespace Assembly.Infrastructure.SourceIntelligence;

/// <summary>Stops running language-server child processes immediately when disabled in Settings.</summary>
internal interface ILanguageServerRuntime
{
    Task<int> StopAllAsync(CancellationToken ct);
    Task<int> StopLanguageAsync(string canonicalLanguage, CancellationToken ct);
}

internal sealed class NullLanguageServerRuntime : ILanguageServerRuntime
{
    public Task<int> StopAllAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(0);
    }

    public Task<int> StopLanguageAsync(string canonicalLanguage, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(0);
    }
}

/// <summary>
/// Owns language-server settings toggles (Backend 1B), live LSP lifecycle, code intelligence RPCs,
/// workspace/file diagnostics, and push topics across local and connected remote machines.
/// </summary>
internal sealed partial class SourceIntelligenceFeature : IFeature, IAsyncDisposable
{
    internal const string SettingsKey = "sourceIntelligence.languageServers";
    private const string EnsurePreferencesTable =
        "CREATE TABLE IF NOT EXISTS preferences(key TEXT PRIMARY KEY, value TEXT NOT NULL);";
    private const string UpsertPreference =
        "INSERT INTO preferences(key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value;";

    private readonly IAppDatabase _db;
    private readonly ILanguageServerRuntime _runtime;
    private readonly LspRuntime? _lsp;
    private readonly ITopics? _topics;
    private readonly SessionStore? _sessions;
    private readonly MachineForward? _forward;
    private readonly RemoteConnections? _connections;
    private readonly SourceIntelligenceRemoteBridge? _remoteBridge;
    private readonly Lock _gate = new();
    private bool _enabled = true;
    private readonly Dictionary<string, bool> _servers = new(StringComparer.Ordinal)
    {
        ["csharp"] = true,
        ["typescript"] = true,
        ["rust"] = true
    };

    public SourceIntelligenceFeature(
        IAppDatabase db,
        ILanguageServerRuntime? runtime = null,
        ITopics? topics = null,
        SessionStore? sessions = null,
        MachineForward? forward = null,
        RemoteConnections? connections = null,
        Func<string, string?, ResolvedLspServer?>? serverResolver = null,
        TextWriter? log = null,
        Func<CancellationToken, IReadOnlyList<string>>? listLiveMachines = null,
        Func<string, string, CancellationToken, IAsyncEnumerable<JsonElement>>? openRemoteTopic = null,
        TimeProvider? timeProvider = null,
        TimeSpan? idleTimeout = null)
    {
        _db = db;
        _topics = topics;
        _sessions = sessions;
        _forward = forward;
        _connections = connections;
        _db.Writer.Write("sourceIntelligence.schema", scope => scope.Execute(EnsurePreferencesTable));
        LoadPersisted();

        if (runtime is not null)
        {
            _runtime = runtime;
            _lsp = runtime as LspRuntime;
        }
        else
        {
            _lsp = new LspRuntime(IsEnabled, topics, serverResolver, log, timeProvider, idleTimeout);
            _runtime = _lsp;
        }

        if (topics is not null && (connections is not null || openRemoteTopic is not null))
        {
            _remoteBridge = new SourceIntelligenceRemoteBridge(
                topics,
                listLiveMachines ?? QueryLiveRemoteMachines,
                openRemoteTopic ?? OpenRemoteTopicAsync,
                log);
        }
    }

    internal LspRuntime? Lsp => _lsp;

    internal LanguageServerSettingsSnapshot Snapshot
    {
        get
        {
            lock (_gate) return new(_enabled, new(_servers, StringComparer.Ordinal));
        }
    }

    internal bool IsEnabled(string language)
    {
        var canonical = CanonicalLanguage(language);
        if (canonical is null) return false;
        lock (_gate) return _enabled && _servers.GetValueOrDefault(canonical, true);
    }

    public void Register(ICallRegistry calls)
    {
        var json = SourceIntelligenceJson.Default;
        calls.Write("sourceIntelligence", "setLanguageServersEnabled",
            json.SetLanguageServersEnabledArgs, json.LanguageServersToggleResult, SetLanguageServersEnabledAsync);
        calls.Write("sourceIntelligence", "setLanguageServerEnabled",
            json.SetLanguageServerEnabledArgs, json.LanguageServerToggleResult, SetLanguageServerEnabledAsync);

        calls.Read("sourceIntelligence", "lspStatus",
            json.SourceLspStatusArgs, json.SourceLspStatusDto, ReadLspStatusAsync);
        calls.Read("sourceIntelligence", "warmLsp",
            json.WarmLspArgs, json.WarmLspResultDto, WarmLspAsync);
        calls.Write("sourceIntelligence", "setWorkspaceLanguageIntelligence",
            json.SetWorkspaceLanguageIntelligenceArgs, json.WorkspaceLanguageIntelligenceDto, SetWorkspaceLanguageIntelligenceAsync);
        calls.Read("sourceIntelligence", "csharpLanguageServer",
            json.CsharpLanguageServerArgs, json.CsharpLanguageServerDto, EnsureCsharpLanguageServerAsync);

        calls.Read("sourceIntelligence", "definitions",
            json.SourceLspLookupArgs, json.IReadOnlyListSourceDefinitionTargetDto, FindDefinitionsAsync);
        calls.Read("sourceIntelligence", "references",
            json.SourceLspLookupArgs, json.IReadOnlyListSourceReferenceTargetDto, FindReferencesAsync);
        calls.Read("sourceIntelligence", "hover",
            json.SourceLspLookupArgs, json.SourceLspHoverDto, FindHoverAsync);
        calls.Read("sourceIntelligence", "completions",
            json.SourceLspLookupArgs, json.IReadOnlyListSourceCompletionItemDto, FindCompletionsAsync);
        calls.Read("sourceIntelligence", "codeActions",
            json.SourceLspCodeActionsArgs, json.IReadOnlyListSourceCodeActionDto, FindCodeActionsAsync);
        calls.Read("sourceIntelligence", "inlayHints",
            json.SourceLspInlayHintsArgs, json.IReadOnlyListSourceInlayHintDto, FindInlayHintsAsync);
        calls.Read("sourceIntelligence", "semanticTokens",
            json.SourceLspLookupArgs, json.IReadOnlyListSourceSemanticTokenDto, FindSemanticTokensAsync);
        calls.Read("sourceIntelligence", "documentSymbols",
            json.SourceLspDocumentSymbolsArgs, json.IReadOnlyListSourceSymbolDto, FindDocumentSymbolsAsync);
        calls.Read("sourceIntelligence", "documentHighlights",
            json.SourceLspLookupArgs, json.IReadOnlyListSourceDocumentHighlightDto, FindDocumentHighlightsAsync);
        calls.Read("sourceIntelligence", "signatureHelp",
            json.SourceLspLookupArgs, json.SourceSignatureHelpDto, FindSignatureHelpAsync);
        calls.Read("sourceIntelligence", "referenceCounts",
            json.SourceLspReferenceCountsArgs, json.SourceReferenceCountResultDto, CountReferencesAsync);
        calls.Read("sourceIntelligence", "diagnostics",
            json.SourceDiagnosticsArgs, json.WorkspaceDiagnosticsResultDto, ListDiagnosticsAsync);
        calls.Read("sourceIntelligence", "fileDiagnostics",
            json.SourceFileDiagnosticsArgs, json.IReadOnlyListSourceDiagnosticDto, ReadFileDiagnosticsAsync);
        calls.Read("sourceIntelligence", "closeDocument",
            json.SourceCloseDocumentArgs, json.SourceCloseDocumentResultDto, CloseDocumentAsync);

        calls.Topic(LspRuntime.LspStatusTopic, json.SourceLspStatusChangeDto,
            item => LspRuntime.LspStatusKey(item.Machine, item.Language, item.Root),
            (_, call) =>
            {
                RequireOwner(call);
                _remoteBridge?.EnsureSubscribed(LspRuntime.LspStatusTopic);
                var local = _lsp?.SnapshotStatuses() ?? [];
                var remote = _remoteBridge?.SnapshotStatuses() ?? [];
                return remote.Count == 0 ? local : [.. local, .. remote];
            });
        calls.Topic(LspRuntime.DiagnosticsTopic, json.SourceDiagnosticsUpdateDto,
            item => LspRuntime.DiagnosticsKey(item.Machine, item.Root),
            (_, call) =>
            {
                RequireOwner(call);
                _remoteBridge?.EnsureSubscribed(LspRuntime.DiagnosticsTopic);
                var local = _lsp?.SnapshotDiagnosticsUpdates() ?? [];
                var remote = _remoteBridge?.SnapshotDiagnosticsUpdates() ?? [];
                return remote.Count == 0 ? local : [.. local, .. remote];
            });
    }

    internal async Task<Func<IWriteScope, LanguageServersToggleResult>> SetLanguageServersEnabledAsync(
        SetLanguageServersEnabledArgs args, CallContext call)
    {
        RequireOwner(call);
        call.Cancellation.ThrowIfCancellationRequested();
        bool previous;
        lock (_gate)
        {
            previous = _enabled;
            if (!args.Enabled) _enabled = false;
        }
        int stopped;
        try
        {
            stopped = args.Enabled ? 0 : await _runtime.StopAllAsync(call.Cancellation);
            stopped += await SyncRemoteServersEnabledAsync(language: null, args.Enabled, call.Cancellation);
        }
        catch
        {
            lock (_gate) _enabled = previous;
            throw;
        }
        call.Cancellation.ThrowIfCancellationRequested();
        return scope =>
        {
            bool changed;
            string json;
            lock (_gate)
            {
                changed = previous != args.Enabled;
                var next = new LanguageServerSettingsSnapshot(args.Enabled, new(_servers, StringComparer.Ordinal));
                json = JsonSerializer.Serialize(next, SourceIntelligenceJson.Default.LanguageServerSettingsSnapshot);
                scope.Execute(UpsertPreference, new SqlArg("$key", SettingsKey), new SqlArg("$value", json));
                _enabled = args.Enabled;
            }
            var message = DescribeLanguageServersToggle(args.Enabled, changed, stopped);
            return new(args.Enabled, stopped, message);
        };
    }

    internal async Task<Func<IWriteScope, LanguageServerToggleResult>> SetLanguageServerEnabledAsync(
        SetLanguageServerEnabledArgs args, CallContext call)
    {
        RequireOwner(call);
        var canonical = CanonicalLanguage(args.Language)
            ?? throw new CallBadArguments($"Unsupported language server: {args.Language}");
        call.Cancellation.ThrowIfCancellationRequested();
        bool previous;
        lock (_gate)
        {
            previous = _servers.GetValueOrDefault(canonical, true);
            if (!args.Enabled) _servers[canonical] = false;
        }
        int stopped;
        try
        {
            stopped = args.Enabled ? 0 : await _runtime.StopLanguageAsync(canonical, call.Cancellation);
            stopped += await SyncRemoteServersEnabledAsync(canonical, args.Enabled, call.Cancellation);
        }
        catch
        {
            lock (_gate) _servers[canonical] = previous;
            throw;
        }
        call.Cancellation.ThrowIfCancellationRequested();
        return scope =>
        {
            bool changed;
            string json;
            lock (_gate)
            {
                changed = previous != args.Enabled;
                var nextServers = new Dictionary<string, bool>(_servers, StringComparer.Ordinal)
                {
                    [canonical] = args.Enabled
                };
                var next = new LanguageServerSettingsSnapshot(_enabled, nextServers);
                json = JsonSerializer.Serialize(next, SourceIntelligenceJson.Default.LanguageServerSettingsSnapshot);
                scope.Execute(UpsertPreference, new SqlArg("$key", SettingsKey), new SqlArg("$value", json));
                _servers[canonical] = args.Enabled;
            }
            var message = DescribeLanguageServerToggle(canonical, args.Enabled, changed, stopped);
            return new(canonical, args.Enabled, stopped, message);
        };
    }

    private async Task<SourceLspStatusDto> ReadLspStatusAsync(SourceLspStatusArgs args, CallContext call)
    {
        RequireOwner(call);
        if (await TryForwardAsync(args.Machine, args.Session, args.ExpectedSource, "lspStatus",
                args with { Machine = null, Session = null, ExpectedSource = null },
                SourceIntelligenceJson.Default.SourceLspStatusArgs,
                SourceIntelligenceJson.Default.SourceLspStatusDto, call) is { Forwarded: true } remote)
            return remote.Result!;
        return RequireLsp().ReadStatus(args.Root, args.Language);
    }

    private async Task<WarmLspResultDto> WarmLspAsync(WarmLspArgs args, CallContext call)
    {
        RequireOwner(call);
        if (await TryForwardAsync(args.Machine, args.Session, args.ExpectedSource, "warmLsp",
                args with { Machine = null, Session = null, ExpectedSource = null },
                SourceIntelligenceJson.Default.WarmLspArgs,
                SourceIntelligenceJson.Default.WarmLspResultDto, call) is { Forwarded: true } remote)
            return remote.Result!;
        return await RequireLsp().WarmAsync(args.Root, args.Language, call.Cancellation);
    }

    private async Task<Func<IWriteScope, WorkspaceLanguageIntelligenceDto>> SetWorkspaceLanguageIntelligenceAsync(
        SetWorkspaceLanguageIntelligenceArgs args, CallContext call)
    {
        RequireOwner(call);
        if (await TryForwardAsync(args.Machine, args.Session, args.ExpectedSource, "setWorkspaceLanguageIntelligence",
                args with { Machine = null, Session = null, ExpectedSource = null },
                SourceIntelligenceJson.Default.SetWorkspaceLanguageIntelligenceArgs,
                SourceIntelligenceJson.Default.WorkspaceLanguageIntelligenceDto, call) is { Forwarded: true } remote)
            return _ => remote.Result!;
        var result = await RequireLsp().SetWorkspaceIntelligenceAsync(args.Root, args.Enabled, args.Language, call.Cancellation);
        return _ => result;
    }

    private async Task<CsharpLanguageServerDto> EnsureCsharpLanguageServerAsync(CsharpLanguageServerArgs args, CallContext call)
    {
        RequireOwner(call);
        if (await TryForwardAsync(args.Machine, args.Session, args.ExpectedSource, "csharpLanguageServer",
                args with { Machine = null, Session = null, ExpectedSource = null },
                SourceIntelligenceJson.Default.CsharpLanguageServerArgs,
                SourceIntelligenceJson.Default.CsharpLanguageServerDto, call) is { Forwarded: true } remote)
            return remote.Result!;
        return await RequireLsp().EnsureCsharpLanguageServerAsync(args.Root, call.Cancellation);
    }

    private async Task<IReadOnlyList<SourceDefinitionTargetDto>> FindDefinitionsAsync(SourceLspLookupArgs args, CallContext call)
    {
        RequireOwner(call);
        if (await TryForwardAsync(args.Machine, args.Session, args.ExpectedSource, "definitions",
                args with { Machine = null, Session = null, ExpectedSource = null },
                SourceIntelligenceJson.Default.SourceLspLookupArgs,
                SourceIntelligenceJson.Default.IReadOnlyListSourceDefinitionTargetDto, call) is { Forwarded: true } remote)
            return remote.Result!;
        return await RequireLsp().FindDefinitionsAsync(args, call.Cancellation);
    }

    private async Task<IReadOnlyList<SourceReferenceTargetDto>> FindReferencesAsync(SourceLspLookupArgs args, CallContext call)
    {
        RequireOwner(call);
        if (await TryForwardAsync(args.Machine, args.Session, args.ExpectedSource, "references",
                args with { Machine = null, Session = null, ExpectedSource = null },
                SourceIntelligenceJson.Default.SourceLspLookupArgs,
                SourceIntelligenceJson.Default.IReadOnlyListSourceReferenceTargetDto, call) is { Forwarded: true } remote)
            return remote.Result!;
        return await RequireLsp().FindReferencesAsync(args, call.Cancellation);
    }

    private async Task<SourceLspHoverDto?> FindHoverAsync(SourceLspLookupArgs args, CallContext call)
    {
        RequireOwner(call);
        if (await TryForwardAsync(args.Machine, args.Session, args.ExpectedSource, "hover",
                args with { Machine = null, Session = null, ExpectedSource = null },
                SourceIntelligenceJson.Default.SourceLspLookupArgs,
                SourceIntelligenceJson.Default.SourceLspHoverDto, call) is { Forwarded: true } remote)
            return remote.Result;
        return await RequireLsp().FindHoverAsync(args, call.Cancellation);
    }

    private async Task<IReadOnlyList<SourceCompletionItemDto>> FindCompletionsAsync(SourceLspLookupArgs args, CallContext call)
    {
        RequireOwner(call);
        if (await TryForwardAsync(args.Machine, args.Session, args.ExpectedSource, "completions",
                args with { Machine = null, Session = null, ExpectedSource = null },
                SourceIntelligenceJson.Default.SourceLspLookupArgs,
                SourceIntelligenceJson.Default.IReadOnlyListSourceCompletionItemDto, call) is { Forwarded: true } remote)
            return remote.Result!;
        return await RequireLsp().FindCompletionsAsync(args, call.Cancellation);
    }

    private async Task<IReadOnlyList<SourceCodeActionDto>> FindCodeActionsAsync(SourceLspCodeActionsArgs args, CallContext call)
    {
        RequireOwner(call);
        if (await TryForwardAsync(args.Machine, args.Session, args.ExpectedSource, "codeActions",
                args with { Machine = null, Session = null, ExpectedSource = null },
                SourceIntelligenceJson.Default.SourceLspCodeActionsArgs,
                SourceIntelligenceJson.Default.IReadOnlyListSourceCodeActionDto, call) is { Forwarded: true } remote)
            return remote.Result!;
        return await RequireLsp().FindCodeActionsAsync(args, call.Cancellation);
    }

    private async Task<IReadOnlyList<SourceInlayHintDto>> FindInlayHintsAsync(SourceLspInlayHintsArgs args, CallContext call)
    {
        RequireOwner(call);
        if (await TryForwardAsync(args.Machine, args.Session, args.ExpectedSource, "inlayHints",
                args with { Machine = null, Session = null, ExpectedSource = null },
                SourceIntelligenceJson.Default.SourceLspInlayHintsArgs,
                SourceIntelligenceJson.Default.IReadOnlyListSourceInlayHintDto, call) is { Forwarded: true } remote)
            return remote.Result!;
        return await RequireLsp().FindInlayHintsAsync(args, call.Cancellation);
    }

    private async Task<IReadOnlyList<SourceSemanticTokenDto>> FindSemanticTokensAsync(SourceLspLookupArgs args, CallContext call)
    {
        RequireOwner(call);
        if (await TryForwardAsync(args.Machine, args.Session, args.ExpectedSource, "semanticTokens",
                args with { Machine = null, Session = null, ExpectedSource = null },
                SourceIntelligenceJson.Default.SourceLspLookupArgs,
                SourceIntelligenceJson.Default.IReadOnlyListSourceSemanticTokenDto, call) is { Forwarded: true } remote)
            return remote.Result!;
        return await RequireLsp().FindSemanticTokensAsync(args, call.Cancellation);
    }

    private async Task<IReadOnlyList<SourceSymbolDto>> FindDocumentSymbolsAsync(SourceLspDocumentSymbolsArgs args, CallContext call)
    {
        RequireOwner(call);
        if (await TryForwardAsync(args.Machine, args.Session, args.ExpectedSource, "documentSymbols",
                args with { Machine = null, Session = null, ExpectedSource = null },
                SourceIntelligenceJson.Default.SourceLspDocumentSymbolsArgs,
                SourceIntelligenceJson.Default.IReadOnlyListSourceSymbolDto, call) is { Forwarded: true } remote)
            return remote.Result!;
        return await RequireLsp().FindDocumentSymbolsAsync(args, call.Cancellation);
    }

    private async Task<IReadOnlyList<SourceDocumentHighlightDto>> FindDocumentHighlightsAsync(SourceLspLookupArgs args, CallContext call)
    {
        RequireOwner(call);
        if (await TryForwardAsync(args.Machine, args.Session, args.ExpectedSource, "documentHighlights",
                args with { Machine = null, Session = null, ExpectedSource = null },
                SourceIntelligenceJson.Default.SourceLspLookupArgs,
                SourceIntelligenceJson.Default.IReadOnlyListSourceDocumentHighlightDto, call) is { Forwarded: true } remote)
            return remote.Result!;
        return await RequireLsp().FindDocumentHighlightsAsync(args, call.Cancellation);
    }

    private async Task<SourceSignatureHelpDto?> FindSignatureHelpAsync(SourceLspLookupArgs args, CallContext call)
    {
        RequireOwner(call);
        if (await TryForwardAsync(args.Machine, args.Session, args.ExpectedSource, "signatureHelp",
                args with { Machine = null, Session = null, ExpectedSource = null },
                SourceIntelligenceJson.Default.SourceLspLookupArgs,
                SourceIntelligenceJson.Default.SourceSignatureHelpDto, call) is { Forwarded: true } remote)
            return remote.Result;
        return await RequireLsp().FindSignatureHelpAsync(args, call.Cancellation);
    }

    private async Task<SourceReferenceCountResultDto> CountReferencesAsync(SourceLspReferenceCountsArgs args, CallContext call)
    {
        RequireOwner(call);
        if (await TryForwardAsync(args.Machine, args.Session, args.ExpectedSource, "referenceCounts",
                args with { Machine = null, Session = null, ExpectedSource = null },
                SourceIntelligenceJson.Default.SourceLspReferenceCountsArgs,
                SourceIntelligenceJson.Default.SourceReferenceCountResultDto, call) is { Forwarded: true } remote)
            return remote.Result!;
        return await SourceReferenceCounter.CountAsync(args.Root, args.SymbolNames, args.DeadlineMs, call.Cancellation);
    }

    private async Task<WorkspaceDiagnosticsResultDto> ListDiagnosticsAsync(SourceDiagnosticsArgs args, CallContext call)
    {
        RequireOwner(call);
        if (await TryForwardAsync(args.Machine, args.Session, args.ExpectedSource, "diagnostics",
                args with { Machine = null, Session = null, ExpectedSource = null },
                SourceIntelligenceJson.Default.SourceDiagnosticsArgs,
                SourceIntelligenceJson.Default.WorkspaceDiagnosticsResultDto, call) is { Forwarded: true } remote)
            return remote.Result!;
        return await RequireLsp().ListWorkspaceDiagnosticsAsync(args.Root, call.Cancellation);
    }

    private async Task<IReadOnlyList<SourceDiagnosticDto>> ReadFileDiagnosticsAsync(SourceFileDiagnosticsArgs args, CallContext call)
    {
        RequireOwner(call);
        if (await TryForwardAsync(args.Machine, args.Session, args.ExpectedSource, "fileDiagnostics",
                args with { Machine = null, Session = null, ExpectedSource = null },
                SourceIntelligenceJson.Default.SourceFileDiagnosticsArgs,
                SourceIntelligenceJson.Default.IReadOnlyListSourceDiagnosticDto, call) is { Forwarded: true } remote)
            return remote.Result!;
        return await RequireLsp().ReadFileDiagnosticsAsync(args, call.Cancellation);
    }

    private async Task<SourceCloseDocumentResultDto> CloseDocumentAsync(SourceCloseDocumentArgs args, CallContext call)
    {
        RequireOwner(call);
        if (await TryForwardAsync(args.Machine, args.Session, args.ExpectedSource, "closeDocument",
                args with { Machine = null, Session = null, ExpectedSource = null },
                SourceIntelligenceJson.Default.SourceCloseDocumentArgs,
                SourceIntelligenceJson.Default.SourceCloseDocumentResultDto, call) is { Forwarded: true } remote)
            return remote.Result!;
        return RequireLsp().CloseDocument(args);
    }

    private LspRuntime RequireLsp() => _lsp ?? throw new CallFailed("Language server runtime is unavailable.");

    public async ValueTask DisposeAsync()
    {
        if (_remoteBridge is not null)
            await _remoteBridge.DisposeAsync();
        if (_lsp is not null)
            await _lsp.DisposeAsync();
    }

    private static string DescribeLanguageServersToggle(bool enabled, bool changed, int stoppedServers)
    {
        if (enabled)
            return changed
                ? "Language servers are back on. One starts the next time you open a file in a project that has language intelligence on."
                : "Language servers were already on.";
        return stoppedServers switch
        {
            0 => "Language servers are off. None was running, so nothing had to be stopped. Files still open with colouring and the built-in index.",
            1 => "Language servers are off and the running one has been stopped. Files still open with colouring and the built-in index.",
            var count => $"Language servers are off and the {count} running ones have been stopped. Files still open with colouring and the built-in index."
        };
    }

    private static string DescribeLanguageServerToggle(string canonical, bool enabled, bool changed, int stoppedServers)
    {
        if (canonical == "csharp")
        {
            if (enabled)
                return changed
                    ? "The C# language server is back on. It starts the next time you open a C# file, and takes a minute to read the solution."
                    : "The C# language server was already on.";
            return stoppedServers > 0
                ? "The C# language server is off and the running one has been stopped, freeing its memory. Reference counts and project search still work; mistake squiggles and precise go-to-definition do not."
                : "The C# language server is off. It was not running, so nothing had to be stopped. Reference counts and project search still work; mistake squiggles and precise go-to-definition do not.";
        }
        if (!enabled && stoppedServers > 0)
            return $"The {canonical} language server is off and has been stopped.";
        if (changed)
            return $"The {canonical} language server is {(enabled ? "on" : "off")}.";
        return $"The {canonical} language server was already {(enabled ? "on" : "off")}.";
    }

    internal static string? CanonicalLanguage(string? language) => language?.Trim().ToLowerInvariant() switch
    {
        "csharp" or "c#" or "cs" => "csharp",
        "typescript" or "ts" or "tsx" or "javascript" or "js" or "jsx" or "svelte" => "typescript",
        "rust" or "rs" => "rust",
        _ => null
    };

    private void LoadPersisted()
    {
        var raw = _db.QueryFirst("SELECT value FROM preferences WHERE key = $key;", row => row.Text(0), CancellationToken.None, new SqlArg("$key", SettingsKey));
        if (raw is null) return;
        try
        {
            var parsed = JsonSerializer.Deserialize(raw, SourceIntelligenceJson.Default.LanguageServerSettingsSnapshot);
            if (parsed is null) return;
            lock (_gate)
            {
                _enabled = parsed.Enabled;
                foreach (var (language, enabled) in parsed.Servers ?? [])
                    if (CanonicalLanguage(language) is { } canonical)
                        _servers[canonical] = enabled;
            }
        }
        catch (JsonException) { /* Corrupt preference falls back to defaults. */ }
    }

    private static void RequireOwner(CallContext call)
    {
        if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
    }
}
