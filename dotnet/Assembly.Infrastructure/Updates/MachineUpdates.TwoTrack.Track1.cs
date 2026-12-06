using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;

namespace Assembly.Infrastructure.Updates;

internal sealed partial class TwoTrackUpdateCoordinator
{
    private void StartTrack1(string? machine, IReadOnlyList<UpdateItem> items)
    {
        var key = machine ?? "local";
        var behindAdapters = items
            .Where(i => i.Kind == "adapter" && i.State == UpdateItem.Behind)
            .OrderBy(i => i.Name, StringComparer.Ordinal)
            .ToArray();
        var enabledAdapters = behindAdapters.Length > 0 && BuiltinProviderCatalog.Ordered.Any(r => r.HasExternalAdapter && _isProviderProvisionedAndEnabled(r.Id));
        if (enabledAdapters)
        {
            var adapterFingerprint = string.Join('|', behindAdapters.Select(i => $"{i.Name}={i.Wanted ?? ""}"));
            lock (_gate)
            {
                if (!_attemptedAdapterUpdates.Contains((key, adapterFingerprint)) && _activeAdapterUpdates.Add(key))
                    _work.Start($"track1 adapters {key}", stop => RunSideBySideAdaptersAsync(machine, key, adapterFingerprint, stop));
            }
        }

        foreach (var cliItem in items.Where(i => i.Kind == "cli" && i.State == UpdateItem.Behind && i.Wanted is not null))
        {
            if (!_isProviderProvisionedAndEnabled(cliItem.Name)) continue;
            lock (_gate)
            {
                if (_attemptedCliUpdates.Contains((key, cliItem.Name, cliItem.Wanted!))) continue;
            }
            var managedBy = cliItem.ManagedBy;
            _work.Start($"track1 cli {key}:{cliItem.Name}", stop => TryRunCliUpdateAsync(machine, cliItem.Name, cliItem.Wanted!, stop, managedBy));
        }
    }

    private async Task RunSideBySideAdaptersAsync(string? machine, string key, string adapterFingerprint, CancellationToken ct)
    {
        var started = false;
        try
        {
            var hasUnheldAdapter = false;
            foreach (var recipe in BuiltinProviderCatalog.Ordered.Where(r => r.HasExternalAdapter && _isProviderProvisionedAndEnabled(r.Id)))
            {
                if (!await _isProviderDisabledOrHeld(machine, recipe.Id, ct))
                {
                    hasUnheldAdapter = true;
                    break;
                }
            }
            if (!hasUnheldAdapter) return;

            lock (_gate) _attemptedAdapterUpdates.Add((key, adapterFingerprint));
            started = true;
            UpdateAutoToolsStatus(machine, running: true, label: "Updating ACP adapters…");
            await _updateAdaptersSideBySideAsync(machine, new ToolsBehind(Adapters: true, Clis: []), _ => { }, ct);
            _recheckMachine(machine);
        }
        catch (Exception error) when (error is CallFailed or IOException)
        {
            UpdateAutoToolsStatus(machine, running: false, error: error.Message);
        }
        finally
        {
            lock (_gate) _activeAdapterUpdates.Remove(key);
            if (started) UpdateAutoToolsStatus(machine, running: false);
        }
    }

    private async Task TryRunCliUpdateAsync(string? machine, string provider, string targetVersion, CancellationToken ct, string? managedBy = null)
    {
        var machineKey = machine ?? "local";
        if (await _isProviderDisabledOrHeld(machine, provider, ct)) return;
        if (managedBy is "homebrew" or "custom")
        {
            _status.PatchUpdates(machine, list => [.. list.Select(u => u.Kind == "cli" && u.Name == provider
                ? u with { StageState = "external_managed", DeferReason = $"Managed outside Assembly ({managedBy})" }
                : u)]);
            return;
        }
        lock (_gate)
        {
            if (!_activeCliUpdates.Add((machineKey, provider))) return;
        }
        try
        {
            var idle = await _safety.CheckProviderIdleAsync(machineKey, provider, ct);
            for (var attempt = 0; attempt < 3 && !idle.Idle && idle.ActiveSessionCount == 0 && idle.AdapterBusy; attempt++)
            {
                await Task.Delay(250, ct);
                idle = await _safety.CheckProviderIdleAsync(machineKey, provider, ct);
            }
            if (!idle.Idle)
            {
                var hasSessions = idle.ActiveSessionCount > 0;
                lock (_gate) _deferredClis[(machineKey, provider)] = new DeferredCli(targetVersion, hasSessions);
                if (hasSessions)
                {
                    _status.PatchUpdates(machine, list => [.. list.Select(u => u.Kind == "cli" && u.Name == provider
                        ? u with { StageState = "waiting_idle", DeferReason = $"Waiting for active {provider} session" }
                        : u)]);
                }
                UpdateAutoToolsStatus(machine, running: false);
                return;
            }
            lock (_gate)
            {
                _deferredClis.Remove((machineKey, provider));
                if (!_attemptedCliUpdates.Add((machineKey, provider, targetVersion)))
                    return;
            }
            UpdateAutoToolsStatus(machine, running: true, label: $"Updating {provider} CLI…");
            var failureReason = await _updateSingleCliAsync(machine, provider, targetVersion, ct);
            if (failureReason is "external_managed" or "homebrew")
            {
                _status.PatchUpdates(machine, list => [.. list.Select(u => u.Kind == "cli" && u.Name == provider
                    ? u with { StageState = "external_managed", ManagedBy = "homebrew", DeferReason = "Managed via Homebrew" }
                    : u)]);
            }
            else if (failureReason is not null)
            {
                _status.PatchUpdates(machine, list => [.. list.Select(u => u.Kind == "cli" && u.Name == provider
                    ? u with { StageState = "failed", DeferReason = failureReason }
                    : u)]);
            }
            else
            {
                _recheckMachine(machine);
            }
        }
        catch (Exception error) when (error is CallFailed or IOException)
        {
            UpdateAutoToolsStatus(machine, running: false, error: error.Message);
        }
        finally
        {
            lock (_gate) _activeCliUpdates.Remove((machineKey, provider));
            UpdateAutoToolsStatus(machine, running: false);
        }
    }

    private void UpdateAutoToolsStatus(string? machine, bool running, string? label = null, string? error = null)
    {
        var key = machine ?? "local";
        int deferredSessionCount;
        bool anyRunning;
        lock (_gate)
        {
            deferredSessionCount = _deferredClis.Count(kv => kv.Key.Machine == key && kv.Value.HasActiveSessionBlockers);
            anyRunning = running || _activeAdapterUpdates.Contains(key) || _activeCliUpdates.Any(k => k.Machine == key);
            _track1Running = anyRunning;
        }
        var summary = error is not null ? error
            : deferredSessionCount > 0 ? $"Waiting for {deferredSessionCount} active session(s)"
            : anyRunning ? label ?? "Updating CLIs & adapters…"
            : null;
        _status.SetAutoToolsStatus(machine, new AutoToolsStatus(_track1Running, deferredSessionCount, label, summary, error));
    }
}
