using System.Globalization;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Agents;

namespace Assembly.Infrastructure.Usage;

/// <summary>
/// Reads live provider quota windows through a data-driven per-vendor-family reader registry.
/// Provider differences stay strictly behind this boundary; missing credentials or unsupported providers
/// degrade cleanly to <c>state: "unavailable"</c> without ever inferring quota from token counts.
/// </summary>
internal sealed partial class ProviderQuotaService : IDisposable
{
    private const int LocalTailBytes = 256 * 1024;
    private const int LocalMaxDepth = 8;

    private delegate Task<ProviderUsageSnapshotDto> QuotaReader(
        ProviderQuotaService service,
        string provider,
        string instanceId,
        AgentDescriptor? agent,
        CancellationToken ct);

    private static readonly IReadOnlyDictionary<string, QuotaReader> ReadersByFamily =
        new Dictionary<string, QuotaReader>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude"] = ReadAnthropicOAuthQuotaAsync,
            ["codex"] = ReadCodexLocalQuotaAsync
        };

    private readonly HttpClient _http;
    private readonly Func<IReadOnlyList<AgentDescriptor>> _agents;
    private readonly TimeProvider _time;
    private readonly string _userHome;
    private readonly Func<string, string?> _env;
    private readonly SemaphoreSlim _oauthGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;
    private int _activeRefs = 1;
    private ProviderUsageSnapshotDto? _cachedOAuth;
    private DateTimeOffset _cachedOAuthUntil;
    private DateTimeOffset _retryAfterUntil;

    public ProviderQuotaService(
        HttpClient http,
        Func<IReadOnlyList<AgentDescriptor>> agents,
        TimeProvider time,
        string? userHome = null,
        Func<string, string?>? env = null)
    {
        _http = http;
        _agents = agents;
        _time = time;
        _userHome = userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _env = env ?? Environment.GetEnvironmentVariable;
    }

    internal async Task<ProviderUsageSnapshotDto> ReadCurrentAsync(
        string? rawProvider,
        string? rawInstanceId,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var provider = string.IsNullOrWhiteSpace(rawProvider) ? "unknown" : rawProvider.Trim();
        var instanceId = string.IsNullOrWhiteSpace(rawInstanceId) ? "local" : rawInstanceId.Trim();
        var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();

        if (provider == "unknown" || instanceId.Length == 0)
            return Unavailable(provider, instanceId, nowMs, "Provider identity is incomplete.");

        var agent = ResolveAgent(provider);
        var family = agent?.VendorFamily ?? provider;
        if (!ReadersByFamily.TryGetValue(family, out var reader))
            return Unavailable(provider, instanceId, nowMs, "The provider has not advertised quota data.");

        var snapshot = await reader(this, provider, instanceId, agent, ct);
        return Normalize(snapshot);
    }

    private AgentDescriptor? ResolveAgent(string provider)
    {
        var list = _agents();
        return list.FirstOrDefault(a => string.Equals(a.Id, provider, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(a => a.VendorFamily is not null && string.Equals(a.VendorFamily, provider, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<ProviderUsageSnapshotDto> ReadCodexLocalQuotaAsync(
        ProviderQuotaService service,
        string provider,
        string instanceId,
        AgentDescriptor? agent,
        CancellationToken ct)
    {
        var nowMs = service._time.GetUtcNow().ToUnixTimeMilliseconds();
        var codexHome = agent?.Env?.TryGetValue("CODEX_HOME", out var envVal) == true && !string.IsNullOrWhiteSpace(envVal)
            ? envVal.Trim()
            : service._env("CODEX_HOME")?.Trim();
        if (string.IsNullOrWhiteSpace(codexHome))
            codexHome = string.IsNullOrWhiteSpace(service._userHome) ? null : Path.Combine(service._userHome, ".codex");
        if (string.IsNullOrWhiteSpace(codexHome))
            return Unavailable(provider, instanceId, nowMs, "The provider has not advertised quota data.");

        var files = new List<(string Path, DateTime LastWriteUtc)>();
        foreach (var sub in new[] { "sessions", "archived_sessions" })
        {
            var dir = Path.Combine(codexHome, sub);
            if (Directory.Exists(dir))
                CollectRecentJsonlFiles(dir, depth: 0, files, ct);
        }
        if (files.Count == 0)
            return Unavailable(provider, instanceId, nowMs, "The provider has not advertised quota data.");

        files.Sort((a, b) => b.LastWriteUtc.CompareTo(a.LastWriteUtc));

        long latestMicros = -1;
        string? planType = null;
        var windowsBySlot = new Dictionary<string, (long CapturedMicros, ProviderUsageWindowDto Window)>(StringComparer.Ordinal);

        foreach (var (filePath, _) in files.Take(24))
        {
            ct.ThrowIfCancellationRequested();
            var tail = await ReadTailTextAsync(filePath, LocalTailBytes, ct);
            if (string.IsNullOrWhiteSpace(tail)) continue;

            foreach (var rawLine in tail.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] != '{') continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) continue;
                    if (!string.Equals(ReadNonEmptyString(payload, "type"), "token_count", StringComparison.Ordinal)) continue;
                    if (!payload.TryGetProperty("rate_limits", out var limits) || limits.ValueKind != JsonValueKind.Object) continue;

                    var captured = ReadTimestampMicros(root, "timestamp", nowMs * 1_000L);
                    if (captured > latestMicros)
                    {
                        latestMicros = captured;
                        if (ReadNonEmptyString(limits, "plan_type") is { } foundPlan)
                            planType = DerivePlanLabel(foundPlan);
                    }

                    foreach (var slot in new[] { "primary", "secondary" })
                    {
                        if (!limits.TryGetProperty(slot, out var winEl) || winEl.ValueKind != JsonValueKind.Object) continue;
                        if (!winEl.TryGetProperty("used_percent", out var usedEl) || usedEl.ValueKind != JsonValueKind.Number || !usedEl.TryGetDouble(out var used))
                            continue;
                        long? windowMinutes = winEl.TryGetProperty("window_minutes", out var wm) && wm.ValueKind == JsonValueKind.Number && wm.TryGetInt64(out var m) && m > 0
                            ? m : null;
                        string? resetsAt = null;
                        if (winEl.TryGetProperty("resets_at", out var ra))
                        {
                            if (ra.ValueKind == JsonValueKind.Number && ra.TryGetInt64(out var unixSec))
                                resetsAt = unixSec.ToString(CultureInfo.InvariantCulture);
                            else if (ra.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ra.GetString()))
                                resetsAt = ra.GetString()!.Trim();
                        }

                        var window = new ProviderUsageWindowDto(
                            Label: QuotaWindowLabel(windowMinutes),
                            UsedPercent: Math.Clamp(used, 0, 100),
                            ResetsAt: resetsAt,
                            WindowMinutes: windowMinutes);

                        if (!windowsBySlot.TryGetValue(slot, out var existing) || captured > existing.CapturedMicros)
                            windowsBySlot[slot] = (captured, window);
                    }
                }
                catch (JsonException) { }
            }
        }

        var ordered = new List<ProviderUsageWindowDto>(2);
        foreach (var slot in new[] { "primary", "secondary" })
            if (windowsBySlot.TryGetValue(slot, out var entry))
                ordered.Add(entry.Window);

        if (ordered.Count == 0)
            return Unavailable(provider, instanceId, nowMs, "The provider has not advertised quota data.");

        return new ProviderUsageSnapshotDto(
            Provider: provider,
            Account: planType,
            InstanceId: instanceId,
            State: "available",
            Windows: ordered,
            CapturedAt: latestMicros > 0 ? latestMicros / 1_000L : nowMs,
            Source: "local provider rate-limit records",
            SourceVersion: "local-v1",
            UnavailableReason: null);
    }

    private static async Task<string?> ReadTailTextAsync(string filePath, int maxBytes, CancellationToken ct)
    {
        try
        {
            await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var len = stream.Length;
            if (len == 0) return null;
            var start = Math.Max(0, len - maxBytes);
            stream.Seek(start, SeekOrigin.Begin);
            var toRead = (int)(len - start);
            var buffer = new byte[toRead];
            var total = 0;
            while (total < toRead)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(total, toRead - total), ct);
                if (n == 0) break;
                total += n;
            }
            var text = Encoding.UTF8.GetString(buffer, 0, total);
            if (start > 0)
            {
                var firstNewline = text.IndexOf('\n');
                text = firstNewline >= 0 ? text[(firstNewline + 1)..] : "";
            }
            return text;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void CollectRecentJsonlFiles(string dir, int depth, List<(string Path, DateTime LastWriteUtc)> output, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (depth > LocalMaxDepth) return;
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
                if (Directory.Exists(entry))
                    CollectRecentJsonlFiles(entry, depth + 1, output, ct);
                else if (entry.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                    output.Add((entry, File.GetLastWriteTimeUtc(entry)));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal static string QuotaWindowLabel(long? windowMinutes)
    {
        if (windowMinutes is null or <= 0) return "Provider window";
        var m = windowMinutes.Value;
        if (m is >= 8_640 and <= 11_520) return "Weekly";
        if (m < 60) return $"{m}-minute";
        if (m % 60 == 0) return $"{m / 60}-hour";
        return $"{m / 60.0:0.0}-hour";
    }

    internal static string? DerivePlanLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        var tokens = trimmed.ToLowerInvariant()
            .Split(['_', '-', ' ', '/', '.'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].StartsWith("max", StringComparison.Ordinal) && tokens[i].Length > 3 && tokens[i].EndsWith('x'))
                return $"Max {tokens[i][3..]}";
            if (tokens[i] == "max")
            {
                var mult = tokens.FirstOrDefault(t => t.Length >= 2 && t.EndsWith('x') && t[..^1].All(char.IsDigit));
                return mult is not null ? $"Max {mult}" : "Max";
            }
            if (tokens[i] is "pro" or "team" or "enterprise" or "ultra" or "plus")
                return char.ToUpperInvariant(tokens[i][0]) + tokens[i][1..];
        }
        return trimmed;
    }

    private static ProviderUsageSnapshotDto Normalize(ProviderUsageSnapshotDto snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot.Provider) || string.IsNullOrWhiteSpace(snapshot.InstanceId))
            return Unavailable(snapshot.Provider, snapshot.InstanceId, snapshot.CapturedAt, "Provider identity is incomplete.");
        if (snapshot.State == "available" && snapshot.Windows.Count == 0)
            return Unavailable(snapshot.Provider, snapshot.InstanceId, snapshot.CapturedAt, "The provider returned no quota windows.");
        var cleanWindows = snapshot.Windows
            .Select(w => w with
            {
                Label = string.IsNullOrWhiteSpace(w.Label) ? "Provider window" : w.Label.Trim(),
                UsedPercent = Math.Clamp(double.IsFinite(w.UsedPercent) ? w.UsedPercent : 0, 0, 100)
            })
            .ToArray();
        return snapshot with { Windows = cleanWindows };
    }

    private static ProviderUsageSnapshotDto Unavailable(string provider, string instanceId, long nowMs, string reason) =>
        new(provider, null, instanceId, "unavailable", [], nowMs, null, null, reason);

    private static string? ReadNonEmptyString(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var el) || el.ValueKind != JsonValueKind.String) return null;
        var s = el.GetString()?.Trim();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    private static long ReadTimestampMicros(JsonElement obj, string property, long fallbackMicros)
    {
        if (!obj.TryGetProperty(property, out var prop)) return fallbackMicros;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var numeric))
        {
            if (numeric < 10_000_000_000L) return numeric * 1_000_000L;
            if (numeric < 10_000_000_000_000L) return numeric * 1_000L;
            return numeric;
        }
        if (prop.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(prop.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            return dto.ToUnixTimeMilliseconds() * 1_000L;
        return fallbackMicros;
    }

    private bool TryEnterOAuthScope()
    {
        while (true)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            var current = Volatile.Read(ref _activeRefs);
            if (current <= 0) return false;
            if (Interlocked.CompareExchange(ref _activeRefs, current + 1, current) == current)
                return true;
        }
    }

    private void ExitOAuthScope()
    {
        if (Interlocked.Decrement(ref _activeRefs) == 0)
        {
            _oauthGate.Dispose();
            _disposeCts.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _disposeCts.Cancel(); }
        catch (ObjectDisposedException) { }
        ExitOAuthScope();
    }
}
