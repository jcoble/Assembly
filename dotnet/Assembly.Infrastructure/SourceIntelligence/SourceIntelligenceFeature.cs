using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;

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
/// Persists and applies global and per-language (<c>csharp</c>, <c>typescript</c>, <c>rust</c>)
/// language-server enablement state via <c>sourceIntelligence/setLanguageServersEnabled</c> and
/// <c>sourceIntelligence/setLanguageServerEnabled</c>.
/// </summary>
internal sealed class SourceIntelligenceFeature : IFeature
{
    internal const string SettingsKey = "sourceIntelligence.languageServers";
    private const string EnsurePreferencesTable =
        "CREATE TABLE IF NOT EXISTS preferences(key TEXT PRIMARY KEY, value TEXT NOT NULL);";
    private const string UpsertPreference =
        "INSERT INTO preferences(key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value;";

    private readonly IAppDatabase _db;
    private readonly ILanguageServerRuntime _runtime;
    private readonly Lock _gate = new();
    private bool _enabled = true;
    private readonly Dictionary<string, bool> _servers = new(StringComparer.Ordinal)
    {
        ["csharp"] = true,
        ["typescript"] = true,
        ["rust"] = true
    };

    public SourceIntelligenceFeature(IAppDatabase db, ILanguageServerRuntime? runtime = null)
    {
        _db = db;
        _runtime = runtime ?? new NullLanguageServerRuntime();
        _db.Writer.Write("sourceIntelligence.schema", scope => scope.Execute(EnsurePreferencesTable));
        LoadPersisted();
    }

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
        calls.Write("sourceIntelligence", "setLanguageServersEnabled",
            SourceIntelligenceJson.Default.SetLanguageServersEnabledArgs,
            SourceIntelligenceJson.Default.LanguageServersToggleResult,
            SetLanguageServersEnabledAsync);
        calls.Write("sourceIntelligence", "setLanguageServerEnabled",
            SourceIntelligenceJson.Default.SetLanguageServerEnabledArgs,
            SourceIntelligenceJson.Default.LanguageServerToggleResult,
            SetLanguageServerEnabledAsync);
    }

    internal async Task<Func<IWriteScope, LanguageServersToggleResult>> SetLanguageServersEnabledAsync(
        SetLanguageServersEnabledArgs args, CallContext call)
    {
        RequireOwner(call);
        call.Cancellation.ThrowIfCancellationRequested();
        var stopped = args.Enabled ? 0 : await _runtime.StopAllAsync(call.Cancellation);
        call.Cancellation.ThrowIfCancellationRequested();
        return scope =>
        {
            bool changed;
            string json;
            lock (_gate)
            {
                changed = _enabled != args.Enabled;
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
        var stopped = args.Enabled ? 0 : await _runtime.StopLanguageAsync(canonical, call.Cancellation);
        call.Cancellation.ThrowIfCancellationRequested();
        return scope =>
        {
            bool changed;
            string json;
            lock (_gate)
            {
                changed = _servers.GetValueOrDefault(canonical, true) != args.Enabled;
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
        "csharp" or "c#" => "csharp",
        "typescript" or "tsx" or "javascript" or "jsx" => "typescript",
        "rust" => "rust",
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
