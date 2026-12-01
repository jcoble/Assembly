using Assembly.Application.Common;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Resources;
using Microsoft.Extensions.Time.Testing;

namespace Assembly.Tests.Infrastructure.Resources;

/// <summary>
/// Kind 1 tests for shared Linux footprint sampling (<c>Pss + SwapPss</c> across all attributed processes),
/// <c>Xvfb</c> attribution/protection, and <see cref="GC.GetGCMemoryInfo"/> diagnostics exposure.
/// </summary>
public sealed class ResourceFootprintInstrumentationTests
{
    [Fact]
    public void ParseLinuxSmapsRollupBytes_sums_Pss_and_SwapPss_and_handles_missing_SwapPss()
    {
        var withSwap = new[]
        {
            "564dc5e48000-7ffdac033000 ---p 00000000 00:00 0 [rollup]",
            "Rss:                4096 kB",
            "Pss:                1500 kB",
            "Swap:                512 kB",
            "SwapPss:             250 kB",
        };
        Assert.Equal((1500L + 250L) * 1024L, UnixResourceProcessSystem.ParseLinuxSmapsRollupBytes(withSwap));

        var withoutSwap = new[]
        {
            "Rss:                2048 kB",
            "Pss:                 700 kB",
        };
        Assert.Equal(700L * 1024L, UnixResourceProcessSystem.ParseLinuxSmapsRollupBytes(withoutSwap));

        Assert.Null(UnixResourceProcessSystem.ParseLinuxSmapsRollupBytes(["Rss: 1024 kB"]));
    }

    [Fact]
    public void Linux_footprint_reads_smaps_rollup_for_non_webkit_current_process()
    {
        if (!OperatingSystem.IsLinux()) return;
        var pss = UnixResourceProcessSystem.TryReadLinuxFootprintBytes(Environment.ProcessId);
        Assert.NotNull(pss);
        Assert.True(pss!.Value > 0);
        var measured = UnixResourceProcessSystem.MeasurePhysicalFootprintBytes(Environment.ProcessId, rssBytes: 1);
        Assert.True(measured > 1024 * 1024, $"Expected real /proc/self/smaps_rollup footprint (>1 MiB), got {measured}");
    }

    [Fact]
    public void ResolveXvfbPid_matches_lock_file_and_command_line_fallback_and_ignores_remote_display()
    {
        var processes = new Dictionary<int, LiveProcessInfo>
        {
            [500] = new(500, 1, 500, 0.5, 4096, 4096, 20, "00:20", "dev", "Assembly.Desktop", "/app/Assembly.Desktop"),
            [900] = new(900, 1, 900, 0.2, 8192, 6144, 20, "00:20", "dev", "Xvfb", "Xvfb -displayfd 3 -screen 0 1710x990x24"),
            [901] = new(901, 1, 901, 0.1, 8192, 6144, 20, "00:20", "dev", "Xvfb", "Xvfb :77 -screen 0 1710x990x24"),
            [902] = new(902, 1, 902, 0.1, 8192, 6144, 20, "00:20", "other", "Xvfb", "Xvfb :88 -screen 0 1710x990x24"),
        };

        Assert.Equal(900, UnixResourceProcessSystem.ResolveXvfbPid(
            ":99", 500, processes, path => path == "/tmp/.X99-lock" ? "   900\n" : null));

        Assert.Equal(900, UnixResourceProcessSystem.ResolveXvfbPid(
            ":99.0", 500, processes, path => path == "/tmp/.X99-lock" ? "900" : null));

        Assert.Equal(901, UnixResourceProcessSystem.ResolveXvfbPid(
            ":77", 500, processes, _ => null));

        // Different user's Xvfb and remote DISPLAY values are never attributed.
        Assert.Null(UnixResourceProcessSystem.ResolveXvfbPid(":88", 500, processes, _ => null));
        Assert.Null(UnixResourceProcessSystem.ResolveXvfbPid("remote-host:99", 500, processes, _ => "900"));
        Assert.Null(UnixResourceProcessSystem.ParseLocalDisplayNumber(":99.bad"));
    }

    [Fact]
    public async Task ReadSample_and_ReadTotals_measure_attributed_footprints_include_Xvfb_and_expose_GC_metrics()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-res-inst-").FullName;
        try
        {
            using var dbFile = new TempDatabase();
            using var db = TestDatabase.Open(dbFile.Path);
            var time = new FakeTimeProvider();
            await using var work = new BackgroundWork(time, TextWriter.Null);
            var processes = new List<LiveProcessInfo>
            {
                new(400, 1, 400, 1.0, RssBytes: 40_000, PhysicalFootprintBytes: 40_000, 50, "00:50", "dev", "assembly-desktop", "/app/assembly-desktop"),
                new(500, 400, 500, 2.0, RssBytes: 30_000, PhysicalFootprintBytes: 30_000, 45, "00:45", "dev", "Assembly.Desktop", "/app/Assembly.Desktop"),
                new(550, 500, 550, 1.5, RssBytes: 35_000, PhysicalFootprintBytes: 35_000, 42, "00:42", "dev", "node", "node acp-adapter.js"),
                new(900, 1, 900, 0.5, RssBytes: 20_000, PhysicalFootprintBytes: 20_000, 40, "00:40", "dev", "Xvfb", "Xvfb -displayfd 3 -screen 0 1710x990x24"),
                new(999, 1, 999, 9.0, RssBytes: 99_000, PhysicalFootprintBytes: 99_000, 99, "01:39", "dev", "unrelated", "/usr/bin/unrelated")
            };
            var footprints = new Dictionary<int, long>
            {
                [400] = 22_000,
                [500] = 18_000,
                [550] = 15_000,
                [900] = 11_000,
                [999] = 99_000
            };
            var system = new InstrumentedProcessSystem(ownPid: 500, processes, footprints, xvfbPid: 900);
            using var feature = new ResourcesFeature(db, terminals: null, sessions: null, work, time, temp, system);
            var owner = new CallContext(default, "c1", Peer: new OwnerPeer());

            var sample = await feature.ReadSampleAsync(new(), owner);
            var totals = await feature.ReadTotalsAsync(new(), owner);
            var snapshot = await feature.ReadSnapshotAsync(new(), owner);

            // Only attributed PIDs (400, 500, 550, 900) are measured — never unrelated PID 999.
            Assert.Contains(400, system.MeasuredPids);
            Assert.Contains(500, system.MeasuredPids);
            Assert.Contains(550, system.MeasuredPids);
            Assert.Contains(900, system.MeasuredPids);
            Assert.DoesNotContain(999, system.MeasuredPids);

            Assert.Equal(4, sample.Totals.ProcessCount);
            Assert.Equal(22_000 + 18_000 + 15_000 + 11_000, sample.Totals.PhysicalFootprintBytes);
            Assert.Equal(40_000 + 30_000 + 35_000 + 20_000, sample.Totals.RssBytes);
            Assert.Equal(sample.Totals.PhysicalFootprintBytes, totals.PhysicalFootprintBytes);
            Assert.Equal(4, totals.ProcessCount);

            // ReadSnapshotAsync uses measured physical footprint (Pss + SwapPss on Linux) rather than discarding it for raw RSS.
            Assert.Equal(15_000, Assert.Single(snapshot.Processes, proc => proc.Pid == 550).RssBytes);
            Assert.Equal(15_000, snapshot.TotalRssBytes);

            var xvfbPart = Assert.Single(sample.App.Parts, part => part.Pid == 900);
            Assert.Equal("Display server (Xvfb)", xvfbPart.Label);
            Assert.Equal(11_000, xvfbPart.PhysicalFootprintBytes);

            var gpuCategory = Assert.Single(sample.ProcessCategories, cat => cat.Label == "Graphics and Media/GPU");
            Assert.Equal(1, gpuCategory.ProcessCount);
            Assert.Equal(11_000, gpuCategory.PhysicalFootprintBytes);

            // GC.GetGCMemoryInfo() metrics are exposed in Diagnostics.Gc.
            Assert.NotNull(sample.Diagnostics.Gc);
            Assert.True(sample.Diagnostics.Gc!.TotalMemoryBytes > 0);
            Assert.True(sample.Diagnostics.Gc.TotalAvailableMemoryBytes > 0);
            Assert.True(sample.Diagnostics.Gc.Gen0Collections >= 0);

            // Attributed Xvfb PID is protected from StopProcessTreeAsync.
            var stopErr = await Assert.ThrowsAsync<CallFailed>(() =>
                feature.StopProcessTreeAsync(new(900, null, [900]), owner));
            Assert.Equal("protected_pid", stopErr.Reason);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private sealed class InstrumentedProcessSystem(
        int ownPid,
        IReadOnlyList<LiveProcessInfo> processes,
        IReadOnlyDictionary<int, long> footprints,
        int? xvfbPid) : IResourceProcessSystem
    {
        public int OwnPid => ownPid;
        public HashSet<int> MeasuredPids { get; } = [];
        public Task<IReadOnlyList<LiveProcessInfo>> SnapshotProcessesAsync(CancellationToken ct) => Task.FromResult(processes);
        public Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> ListeningPortsByPidAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<int>>>(new Dictionary<int, IReadOnlyList<int>>());
        public bool IsAlive(int pid) => processes.Any(p => p.Pid == pid);
        public (bool Ok, int Errno, string Error) SendSignal(int pid, int signal) => (true, 0, "");
        public Task<string?> RunGitAsync(string workingDirectory, IReadOnlyList<string> args, CancellationToken ct) =>
            Task.FromResult<string?>(null);
        public long MeasurePhysicalFootprintBytes(LiveProcessInfo process)
        {
            MeasuredPids.Add(process.Pid);
            return footprints.TryGetValue(process.Pid, out var bytes) ? bytes : process.PhysicalFootprintBytes;
        }
        public int? FindAttributedXvfbPid(IReadOnlyDictionary<int, LiveProcessInfo> byPid) => xvfbPid;
    }
}
