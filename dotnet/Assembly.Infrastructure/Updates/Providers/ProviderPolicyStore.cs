using System.Text.Json;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.Preferences;

namespace Assembly.Infrastructure.Updates.Providers;

/// <summary>
/// Persists provider onboarding, visibility, manual uninstall holds, CLI ownership, and Track 1/2 policy flags inside
/// existing <see cref="PreferenceStore"/> without modifying <c>EngineSchema</c>.
/// </summary>
internal sealed class ProviderPolicyStore(PreferenceStore preferences, IAtomicWriter writer)
{
    internal const string ProvisionedKey = "providers.provisioned";
    internal const string DisabledKey = "providers.disabled";
    internal const string MachineHoldsKey = "providers.machineHolds";
    internal const string CliOwnershipKey = "providers.cliOwnership";
    internal const string AutoUpdateToolsKey = "updates.autoUpdateTools";
    internal const string AutoDownloadUpdatesKey = "updates.autoDownloadUpdates";

    private const string UpsertSql =
        "INSERT INTO preferences(key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value;";

    private readonly Lock _gate = new();

    internal void MigrateFromAgentsIfNeeded(IReadOnlyList<AgentDescriptor> existingAgents)
    {
        lock (_gate)
        {
            if (preferences.Read(ProvisionedKey) is not null) return;
            var seeded = existingAgents
                .Where(a => !a.IsCustom && BuiltinProviderCatalog.Contains(a.Id) && HasResolvableFiles(a))
                .Select(a => a.Id)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (seeded.Count == 0) return;
            WriteJson(ProvisionedKey, JsonSerializer.SerializeToElement(seeded, ProviderOpsJson.Default.ListString));
        }
    }

    internal IReadOnlyList<string> ReadProvisioned()
    {
        lock (_gate) return ReadStringList(ProvisionedKey);
    }

    /// <summary>Returns globally provisioned built-ins minus any explicit per-machine holds for <paramref name="machine"/>.</summary>
    internal IReadOnlyList<string> ReadEffectiveProvisionedForMachine(string? machine)
    {
        var key = string.IsNullOrEmpty(machine) ? "local" : machine;
        lock (_gate)
        {
            var provisioned = ReadStringList(ProvisionedKey);
            var holds = ReadDictionaryList(MachineHoldsKey);
            if (!holds.TryGetValue(key, out var held) || held.Count == 0)
                return provisioned;
            return [.. provisioned.Where(id => !held.Contains(id, StringComparer.Ordinal))];
        }
    }

    internal string ReadEffectiveProvisionedCsvForMachine(string? machine) =>
        string.Join(',', ReadEffectiveProvisionedForMachine(machine));

    internal IReadOnlyList<string> ReadDisabled()
    {
        lock (_gate) return ReadStringList(DisabledKey);
    }

    internal IReadOnlyDictionary<string, IReadOnlyList<string>> ReadMachineHolds()
    {
        lock (_gate)
        {
            var dict = ReadDictionaryList(MachineHoldsKey);
            return dict.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value, StringComparer.Ordinal);
        }
    }

    internal bool AutoUpdateTools()
    {
        lock (_gate) return ReadBool(AutoUpdateToolsKey, defaultValue: true);
    }

    internal bool AutoDownloadUpdates()
    {
        lock (_gate) return ReadBool(AutoDownloadUpdatesKey, defaultValue: true);
    }

    internal bool IsProvisionedAndEnabled(string provider)
    {
        lock (_gate)
        {
            var provisioned = ReadStringList(ProvisionedKey);
            var disabled = ReadStringList(DisabledKey);
            return provisioned.Contains(provider, StringComparer.Ordinal) &&
                   !disabled.Contains(provider, StringComparer.Ordinal);
        }
    }

    internal bool IsDisabled(string provider)
    {
        lock (_gate) return ReadStringList(DisabledKey).Contains(provider, StringComparer.Ordinal);
    }

    internal bool HasHold(string machine, string provider)
    {
        lock (_gate)
        {
            var holds = ReadDictionaryList(MachineHoldsKey);
            return holds.TryGetValue(machine, out var list) && list.Contains(provider, StringComparer.Ordinal);
        }
    }

    internal IReadOnlyList<string> SetProvisioned(string provider, bool provisioned)
    {
        lock (_gate)
        {
            var list = ReadStringList(ProvisionedKey);
            if (provisioned)
            {
                if (!list.Contains(provider, StringComparer.Ordinal))
                    list.Add(provider);
                var disabled = ReadStringList(DisabledKey);
                if (disabled.Remove(provider))
                    WriteJson(DisabledKey, JsonSerializer.SerializeToElement(disabled, ProviderOpsJson.Default.ListString));
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, provider, StringComparison.Ordinal));
            }
            WriteJson(ProvisionedKey, JsonSerializer.SerializeToElement(list, ProviderOpsJson.Default.ListString));
            return list;
        }
    }

    internal void SetHold(string machine, string provider, bool held)
    {
        lock (_gate)
        {
            var holds = ReadDictionaryList(MachineHoldsKey);
            if (!holds.TryGetValue(machine, out var list))
                holds[machine] = list = [];
            if (held)
            {
                if (!list.Contains(provider, StringComparer.Ordinal)) list.Add(provider);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, provider, StringComparison.Ordinal));
                if (list.Count == 0) holds.Remove(machine);
            }
            WriteJson(MachineHoldsKey, JsonSerializer.SerializeToElement(holds, ProviderOpsJson.Default.DictionaryStringListString));
        }
    }

    internal void ClearHoldsForMachine(string machine)
    {
        lock (_gate)
        {
            var holds = ReadDictionaryList(MachineHoldsKey);
            if (holds.Remove(machine))
                WriteJson(MachineHoldsKey, JsonSerializer.SerializeToElement(holds, ProviderOpsJson.Default.DictionaryStringListString));
        }
    }

    internal void SetCliOwnership(string machine, string provider, bool installedByAssembly, string? path, string? manager)
    {
        lock (_gate)
        {
            var map = ReadOwnershipMap();
            var key = $"{machine}:{provider}";
            map[key] = new CliOwnershipRecord(installedByAssembly, path, manager);
            WriteJson(CliOwnershipKey, JsonSerializer.SerializeToElement(map, ProviderOpsJson.Default.DictionaryStringCliOwnershipRecord));
        }
    }

    internal void ClearCliOwnership(string machine, string provider)
    {
        lock (_gate)
        {
            var map = ReadOwnershipMap();
            if (map.Remove($"{machine}:{provider}"))
                WriteJson(CliOwnershipKey, JsonSerializer.SerializeToElement(map, ProviderOpsJson.Default.DictionaryStringCliOwnershipRecord));
        }
    }

    internal CliOwnershipRecord? GetCliOwnership(string machine, string provider)
    {
        lock (_gate)
        {
            return ReadOwnershipMap().GetValueOrDefault($"{machine}:{provider}");
        }
    }

    private List<string> ReadStringList(string key)
    {
        var raw = preferences.Read(key);
        if (string.IsNullOrWhiteSpace(raw)) return [];
        try
        {
            return JsonSerializer.Deserialize(raw, ProviderOpsJson.Default.ListString) ?? [];
        }
        catch (JsonException) { return []; }
    }

    private Dictionary<string, List<string>> ReadDictionaryList(string key)
    {
        var raw = preferences.Read(key);
        if (string.IsNullOrWhiteSpace(raw)) return new(StringComparer.Ordinal);
        try
        {
            var parsed = JsonSerializer.Deserialize(raw, ProviderOpsJson.Default.DictionaryStringListString);
            return parsed is null ? new(StringComparer.Ordinal) : new(parsed, StringComparer.Ordinal);
        }
        catch (JsonException) { return new(StringComparer.Ordinal); }
    }

    private Dictionary<string, CliOwnershipRecord> ReadOwnershipMap()
    {
        var raw = preferences.Read(CliOwnershipKey);
        if (string.IsNullOrWhiteSpace(raw)) return new(StringComparer.Ordinal);
        try
        {
            var parsed = JsonSerializer.Deserialize(raw, ProviderOpsJson.Default.DictionaryStringCliOwnershipRecord);
            return parsed is null ? new(StringComparer.Ordinal) : new(parsed, StringComparer.Ordinal);
        }
        catch (JsonException) { return new(StringComparer.Ordinal); }
    }

    private bool ReadBool(string key, bool defaultValue)
    {
        var raw = preferences.Read(key);
        if (string.IsNullOrWhiteSpace(raw)) return defaultValue;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => defaultValue
            };
        }
        catch (JsonException) { return defaultValue; }
    }

    private void WriteJson(string key, JsonElement value)
    {
        writer.Write($"preferences.set.{key}", scope =>
        {
            scope.Execute(UpsertSql, new SqlArg("$key", key), new SqlArg("$value", value.GetRawText()));
            scope.Publish("preferences", key, new Preference(key, value), PreferencesJson.Default.Preference);
            return 0;
        });
    }

    private static bool HasResolvableFiles(AgentDescriptor descriptor)
    {
        if (Path.IsPathFullyQualified(descriptor.Command) && !File.Exists(descriptor.Command))
            return false;
        if (descriptor.Args.Count > 0 && Path.IsPathFullyQualified(descriptor.Args[0]) && !File.Exists(descriptor.Args[0]))
            return false;
        return true;
    }
}
