using Assembly.Infrastructure.Resources;

namespace Assembly.Tests.Memory;

/// <summary>
/// Serializes Tier 3B memory soak tests so concurrent xUnit classes never pollute process-wide
/// managed heap (<see cref="GC.GetTotalMemory"/>) or Linux <c>/proc/self/smaps_rollup</c> readings.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MemorySoakCollection
{
    public const string Name = "MemorySoak";
}

internal readonly record struct MemorySample(
    long ManagedBytes,
    long HeapSizeBytes,
    long TotalCommittedBytes,
    long? LinuxFootprintBytes);

internal static class MemoryProbe
{
    internal static MemorySample CaptureAfterFullGc()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

        var managed = GC.GetTotalMemory(forceFullCollection: true);
        var info = GC.GetGCMemoryInfo();
        var linuxFootprint = UnixResourceProcessSystem.TryReadLinuxFootprintBytes(Environment.ProcessId);
        return new MemorySample(managed, info.HeapSizeBytes, info.TotalCommittedBytes, linuxFootprint);
    }

    /// <summary>
    /// Ordinary least-squares slope in bytes per round across steady-state samples,
    /// resistant to single-round GC jitter while catching monotonic leaks.
    /// </summary>
    internal static double SlopeBytesPerRound(IReadOnlyList<long> values)
    {
        if (values.Count < 2) return 0;
        var n = values.Count;
        var meanX = (n - 1) / 2.0;
        var meanY = values.Average();
        double num = 0;
        double den = 0;
        for (var i = 0; i < n; i++)
        {
            var dx = i - meanX;
            num += dx * (values[i] - meanY);
            den += dx * dx;
        }
        return den == 0 ? 0 : num / den;
    }
}
