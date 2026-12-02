using System.Text.Json;
using Assembly.Application.Common.Topics;

namespace Assembly.Infrastructure.Updates.Providers;

/// <summary>
/// Thread-safe in-memory store for transient per-(machine, provider) provisioning operations, pushed reactively over the
/// <c>provider_ops</c> WebSocket topic, plus per-operation cancellation and per-machine package manager serialization.
/// </summary>
internal sealed class ProviderOpsStore(ITopics topics, TimeProvider time) : IDisposable
{
    internal const string TopicName = "provider_ops";

    private sealed class Entry(ProviderProvisionOpDto dto, CancellationTokenSource cancel)
    {
        internal ProviderProvisionOpDto Dto = dto;
        internal readonly CancellationTokenSource Cancel = cancel;
        internal Action? BeforeCancelPublish;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _ops = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SemaphoreSlim> _packageLocks = new(StringComparer.Ordinal);
    private bool _disposed;

    internal IReadOnlyList<ProviderProvisionOpDto> Snapshot(string? machineKey)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var cutoff = now - (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        lock (_gate)
        {
            return
            [
                .. _ops.Values
                    .Where(e => (string.IsNullOrEmpty(machineKey) || e.Dto.Machine == machineKey)
                                && (!IsTerminal(e.Dto.State) || e.Dto.UpdatedMs >= cutoff))
                    .Select(e => e.Dto)
                    .OrderBy(o => o.UpdatedMs)
            ];
        }
    }

    internal IReadOnlyList<ActiveSessionBlockRef> ActiveOpsFor(string? machineKey, string? providerId)
    {
        lock (_gate)
        {
            return
            [
                .. _ops.Values
                    .Where(e => !IsTerminal(e.Dto.State)
                                && (machineKey is null || e.Dto.Machine == machineKey)
                                && (providerId is null || e.Dto.Provider == providerId))
                    .Select(e => new ActiveSessionBlockRef(e.Dto.OpId, e.Dto.StepText, e.Dto.Machine, e.Dto.Provider, "provider_op", e.Dto.Phase))
            ];
        }
    }

    internal SemaphoreSlim MachinePackageLock(string machine)
    {
        lock (_gate)
        {
            if (!_packageLocks.TryGetValue(machine, out var sem))
                _packageLocks[machine] = sem = new SemaphoreSlim(1, 1);
            return sem;
        }
    }

    internal (ProviderProvisionOpDto Op, CancellationToken Token) Start(
        string machine,
        string provider,
        string component,
        string kind,
        string phase,
        int stepIndex,
        int stepCount,
        string stepText,
        int? percent = 5,
        bool cancellable = true)
    {
        var opId = $"op_{Guid.NewGuid():N}"[..16];
        var cts = new CancellationTokenSource();
        var dto = new ProviderProvisionOpDto(
            opId,
            machine,
            provider,
            component,
            kind,
            "queued",
            phase,
            stepIndex,
            stepCount,
            stepText,
            percent,
            null,
            null,
            cancellable,
            null,
            null,
            null,
            null,
            time.GetUtcNow().ToUnixTimeMilliseconds());
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _ops[opId] = new Entry(dto, cts);
        }
        Publish(dto);
        return (dto, cts.Token);
    }

    internal void Update(string opId, Func<ProviderProvisionOpDto, ProviderProvisionOpDto> mutate)
    {
        ProviderProvisionOpDto? updated = null;
        lock (_gate)
        {
            if (!_ops.TryGetValue(opId, out var entry)) return;
            var next = mutate(entry.Dto) with { UpdatedMs = time.GetUtcNow().ToUnixTimeMilliseconds() };
            entry.Dto = next;
            updated = next;
        }
        if (updated is not null) Publish(updated);
    }

    internal ProviderProvisionOpDto? Get(string opId)
    {
        lock (_gate) return _ops.TryGetValue(opId, out var entry) ? entry.Dto : null;
    }

    internal void SetBeforeCancelPublish(string opId, Action handler)
    {
        lock (_gate)
        {
            if (_ops.TryGetValue(opId, out var entry) && !IsTerminal(entry.Dto.State))
                entry.BeforeCancelPublish = handler;
        }
    }

    internal bool Cancel(string opId)
    {
        CancellationTokenSource? cts = null;
        ProviderProvisionOpDto? next = null;
        Action? beforeCancel = null;
        lock (_gate)
        {
            if (!_ops.TryGetValue(opId, out var entry)) return false;
            if (!entry.Dto.Cancellable || IsTerminal(entry.Dto.State)) return false;
            cts = entry.Cancel;
            beforeCancel = entry.BeforeCancelPublish;
            next = entry.Dto with
            {
                State = "cancelled",
                Cancellable = false,
                StepText = "Cancelled",
                ErrorCode = "cancelled",
                UpdatedMs = time.GetUtcNow().ToUnixTimeMilliseconds()
            };
            entry.Dto = next;
        }
        beforeCancel?.Invoke();
        cts.Cancel();
        Publish(next);
        return true;
    }

    private void Publish(ProviderProvisionOpDto dto) =>
        topics.Publish(TopicName, dto.Machine, JsonSerializer.Serialize(dto, ProviderOpsJson.Default.ProviderProvisionOpDto));

    internal static bool IsTerminal(string state) =>
        state is "completed" or "failed" or "cancelled" or "blocked";

    public void Dispose()
    {
        List<Entry> entries;
        List<SemaphoreSlim> locks;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            entries = [.. _ops.Values];
            locks = [.. _packageLocks.Values];
            _ops.Clear();
            _packageLocks.Clear();
        }
        foreach (var entry in entries)
        {
            entry.Cancel.Cancel();
            entry.Cancel.Dispose();
        }
        foreach (var sem in locks) sem.Dispose();
    }
}
