using System.Diagnostics;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.SourceIntelligence;
using Assembly.Tests.Features.Chat.Sessions;
using Assembly.Tests.Support;
using Microsoft.Extensions.Time.Testing;

namespace Assembly.Tests.Infrastructure.SourceIntelligence;

public sealed partial class SourceIntelligenceIdleEvictionTests
{
    private static async Task VerifyActiveLeaseAndBoundaryQueryRacesAsync(CancellationToken ct)
    {
        var workspace = Directory.CreateTempSubdirectory("assembly-idle-lease-");
        var scriptDir = Directory.CreateTempSubdirectory("assembly-idle-lease-script-");
        var scriptPath = WriteIdleLspScript(scriptDir.FullName);
        var mainPath = Path.Combine(workspace.FullName, "main.ts");
        await File.WriteAllTextAsync(mainPath, "export const x = 1;\n", ct);
        var preview = MakePreview(mainPath, "main.ts", "typescript", "export const x = 1;\n");

        var hoverReady = Path.Combine(scriptDir.FullName, "hover.ready");
        var hoverRelease = Path.Combine(scriptDir.FullName, "hover.release");
        var ttl = TimeSpan.FromSeconds(10);
        var time = new FakeTimeProvider();

        try
        {
            await using var runtime = new LspRuntime(
                static _ => true,
                serverResolver: MakeResolver(scriptPath, (_, _) => ["--hover-gate", hoverReady, hoverRelease]),
                timeProvider: time,
                idleTimeout: ttl);

            // Start hover; pause inside hover request, then close the document while hover is in flight.
            var hoverTask = runtime.FindHoverAsync(new SourceLspLookupArgs(workspace.FullName, preview, 1, 1), ct);
            await WaitForFileAsync(hoverReady, ct);
            Assert.True(runtime.CloseDocument(new SourceCloseDocumentArgs(workspace.FullName, mainPath, "typescript")).Closed);

            // Active query lease must prevent eviction even though OpenDocumentCount is now 0.
            time.Advance(TimeSpan.FromMinutes(10));
            Assert.Equal(1, runtime.RunningCount);
            Assert.Equal(0, runtime.ActiveIdleRunCount);

            SignalFile(hoverRelease);
            var pid = ParseHoverPid(await hoverTask);
            Assert.True(IsProcessRunning(pid));
            Assert.Equal(1, runtime.ActiveIdleRunCount);

            // Now that the query finished with 0 open docs, idle TTL evicts cleanly.
            time.Advance(ttl);
            await runtime.WaitForIdleRunsAsync(ct);
            Assert.Equal(0, runtime.RunningCount);
            Assert.False(IsProcessRunning(pid));
        }
        finally
        {
            workspace.Delete(recursive: true);
            scriptDir.Delete(recursive: true);
        }

        // Boundary race: timer expiry racing with concurrent hover never disposes the active connection.
        var raceWs = Directory.CreateTempSubdirectory("assembly-idle-race-");
        var raceScriptDir = Directory.CreateTempSubdirectory("assembly-idle-race-script-");
        var raceScript = WriteIdleLspScript(raceScriptDir.FullName);
        var raceFile = Path.Combine(raceWs.FullName, "race.ts");
        await File.WriteAllTextAsync(raceFile, "export const r = 1;\n", ct);
        var racePreview = MakePreview(raceFile, "race.ts", "typescript", "export const r = 1;\n");
        var raceTime = new FakeTimeProvider();
        try
        {
            await using var runtime = new LspRuntime(
                static _ => true,
                serverResolver: MakeResolver(raceScript),
                timeProvider: raceTime,
                idleTimeout: TimeSpan.FromSeconds(5));

            for (var i = 0; i < 5; i++)
            {
                await runtime.WarmAsync(raceWs.FullName, "typescript", ct);
                raceTime.Advance(TimeSpan.FromSeconds(5));
                var hover = await runtime.FindHoverAsync(new SourceLspLookupArgs(raceWs.FullName, racePreview, 1, 1), ct);
                var activePid = ParseHoverPid(hover);
                Assert.True(IsProcessRunning(activePid));
                Assert.Equal(1, runtime.RunningCount);
                Assert.True(runtime.CloseDocument(new SourceCloseDocumentArgs(raceWs.FullName, raceFile, "typescript")).Closed);
                raceTime.Advance(TimeSpan.FromSeconds(5));
                await runtime.WaitForIdleRunsAsync(ct);
                Assert.Equal(0, runtime.RunningCount);
                Assert.False(IsProcessRunning(activePid));
            }

            // TimeSpan.Zero uses Task.Yield() and still respects open documents until close.
            await using var zeroRuntime = new LspRuntime(
                static _ => true,
                serverResolver: MakeResolver(raceScript),
                timeProvider: raceTime,
                idleTimeout: TimeSpan.Zero);
            var zeroPid = ParseHoverPid(await zeroRuntime.FindHoverAsync(new SourceLspLookupArgs(raceWs.FullName, racePreview, 1, 1), ct));
            Assert.True(IsProcessRunning(zeroPid));
            Assert.Equal(0, zeroRuntime.ActiveIdleRunCount);
            Assert.True(zeroRuntime.CloseDocument(new SourceCloseDocumentArgs(raceWs.FullName, raceFile, "typescript")).Closed);
            await zeroRuntime.WaitForIdleRunsAsync(ct);
            Assert.Equal(0, zeroRuntime.RunningCount);
            Assert.False(IsProcessRunning(zeroPid));
        }
        finally
        {
            raceWs.Delete(recursive: true);
            raceScriptDir.Delete(recursive: true);
        }
    }

    private static async Task VerifyCrossLanguageStopDoesNotSuppressEvictionAsync(CancellationToken ct)
    {
        var workspace = Directory.CreateTempSubdirectory("assembly-idle-cross-");
        var scriptDir = Directory.CreateTempSubdirectory("assembly-idle-cross-script-");
        var scriptPath = WriteIdleLspScript(scriptDir.FullName);
        var csGateReady = Path.Combine(scriptDir.FullName, "cs-shut.ready");
        var csGateRelease = Path.Combine(scriptDir.FullName, "cs-shut.release");
        var rustFile = Path.Combine(workspace.FullName, "main.rs");
        await File.WriteAllTextAsync(rustFile, "fn main() {}\n", ct);
        await File.WriteAllTextAsync(Path.Combine(workspace.FullName, "Demo.csproj"), "<Project />\n", ct);

        var ttl = TimeSpan.FromSeconds(15);
        var time = new FakeTimeProvider();
        try
        {
            await using var runtime = new LspRuntime(
                static _ => true,
                serverResolver: MakeResolver(scriptPath, (spec, _) =>
                    spec.CanonicalLanguage == "csharp" ? ["--shutdown-gate", csGateReady, csGateRelease] : []),
                timeProvider: time,
                idleTimeout: ttl);

            Assert.True((await runtime.EnsureCsharpLanguageServerAsync(workspace.FullName, ct)).Running);
            var rustPreview = MakePreview(rustFile, "main.rs", "rust", "fn main() {}\n");
            var rustPid = ParseHoverPid(await runtime.FindHoverAsync(new SourceLspLookupArgs(workspace.FullName, rustPreview, 1, 1), ct));

            // Expire C# only (Rust has an open document) and pause C# inside DisposeAsync.
            time.Advance(ttl);
            await WaitForFileAsync(csGateReady, ct);

            // Stopping Rust must not advance C#'s stop generation or suppress C#'s "not-running" publish.
            Assert.Equal(1, await runtime.StopLanguageAsync("rust", ct));
            Assert.False(IsProcessRunning(rustPid));

            SignalFile(csGateRelease);
            await runtime.WaitForIdleRunsAsync(ct);

            var csStatus = runtime.ReadStatus(workspace.FullName, "csharp");
            Assert.Equal("not-running", csStatus.State);
            Assert.Equal("Stopped after being idle with no open documents.", csStatus.Detail);
            Assert.Equal(0, runtime.ActiveIdleRunCount);
        }
        finally
        {
            workspace.Delete(recursive: true);
            scriptDir.Delete(recursive: true);
        }
    }

    private static async Task VerifyTeardownSupersedesEvictingAndCancelsSleepingRunsAsync(CancellationToken ct)
    {
        var workspace = Directory.CreateTempSubdirectory("assembly-idle-super-");
        var scriptDir = Directory.CreateTempSubdirectory("assembly-idle-super-script-");
        var scriptPath = WriteIdleLspScript(scriptDir.FullName);
        var ttl = TimeSpan.FromSeconds(15);

        try
        {
            // 1) SetWorkspaceIntelligenceAsync(false) superseding an IsEvicting run publishes "disabled" and does not count it in stopped.
            {
                var ready = Path.Combine(scriptDir.FullName, "ws-shut.ready");
                var release = Path.Combine(scriptDir.FullName, "ws-shut.release");
                var time = new FakeTimeProvider();
                var topics = new RecordingTopics();
                await using var runtime = new LspRuntime(
                    static _ => true,
                    topics,
                    MakeResolver(scriptPath, (_, _) => ["--shutdown-gate", ready, release]),
                    timeProvider: time,
                    idleTimeout: ttl);

                Assert.Equal(1, (await runtime.WarmAsync(workspace.FullName, "typescript", ct)).Started);
                time.Advance(ttl);
                await WaitForFileAsync(ready, ct);

                var disableTask = runtime.SetWorkspaceIntelligenceAsync(workspace.FullName, enabled: false, null, ct);
                SignalFile(release);
                var result = await disableTask;

                Assert.Equal(0, result.StoppedServers);
                Assert.Equal(0, runtime.ActiveIdleRunCount);
                Assert.Equal("disabled", runtime.ReadStatus(workspace.FullName, "typescript").State);
                Assert.Contains(topics.Snapshot(), e =>
                    e.Topic == LspRuntime.LspStatusTopic &&
                    e.Json.Contains("\"state\":\"disabled\"", StringComparison.Ordinal) &&
                    e.Json.Contains("Language intelligence is off for this workspace.", StringComparison.Ordinal));
            }

            // 2) SourceIntelligenceFeature SetLanguageServerEnabledAsync(false) and SetLanguageServersEnabledAsync(false)
            //    superseding IsEvicting runs + cancelling sleeping runs must never throw TaskCanceledException or roll back settings.
            {
                var ready1 = Path.Combine(scriptDir.FullName, "lang-shut.ready");
                var release1 = Path.Combine(scriptDir.FullName, "lang-shut.release");
                var ready2 = Path.Combine(scriptDir.FullName, "all-shut.ready");
                var release2 = Path.Combine(scriptDir.FullName, "all-shut.release");
                var phase = 0;
                var time = new FakeTimeProvider();
                var topics = new RecordingTopics();
                using var dbFile = new TempDatabase();
                using var db = TestDatabase.Open(dbFile.Path);
                await using var feature = new SourceIntelligenceFeature(
                    db,
                    topics: topics,
                    serverResolver: MakeResolver(scriptPath, (_, _) => phase switch
                    {
                        1 => ["--shutdown-gate", ready1, release1],
                        2 => ["--shutdown-gate", ready2, release2],
                        _ => []
                    }),
                    timeProvider: time,
                    idleTimeout: ttl);

                var call = new CallContext(ct, "idle-test", Peer: new OwnerPeer());

                // Phase 1: StopLanguageAsync superseding IsEvicting run.
                phase = 1;
                Assert.Equal(1, (await feature.Lsp!.WarmAsync(workspace.FullName, "typescript", ct)).Started);
                time.Advance(ttl);
                await WaitForFileAsync(ready1, ct);

                var langOffTask = feature.SetLanguageServerEnabledAsync(new SetLanguageServerEnabledArgs("typescript", false), call);
                SignalFile(release1);
                var langCommit = await langOffTask;
                var langResult = db.Writer.Write("idle.lang.off", langCommit);
                Assert.False(feature.IsEnabled("typescript"));
                Assert.Equal(0, langResult.StoppedServers);
                Assert.Equal(0, feature.Lsp.ActiveIdleRunCount);
                Assert.Contains(topics.Snapshot(), e =>
                    e.Topic == LspRuntime.LspStatusTopic &&
                    e.Json.Contains("\"state\":\"disabled\"", StringComparison.Ordinal) &&
                    e.Json.Contains("The typescript-language-server language server is switched off in Settings.", StringComparison.Ordinal));

                // Re-enable typescript, then Phase 2: StopAllAsync superseding IsEvicting run AND cancelling sleeping rust run.
                var langOnCommit = await feature.SetLanguageServerEnabledAsync(new SetLanguageServerEnabledArgs("typescript", true), call);
                db.Writer.Write("idle.lang.on", langOnCommit);

                phase = 2;
                Assert.Equal(1, (await feature.Lsp.WarmAsync(workspace.FullName, "typescript", ct)).Started);
                time.Advance(ttl);
                await WaitForFileAsync(ready2, ct);

                phase = 0;
                Assert.Equal(1, (await feature.Lsp.WarmAsync(workspace.FullName, "rust", ct)).Started);
                var allOffTask = feature.SetLanguageServersEnabledAsync(new SetLanguageServersEnabledArgs(false), call);
                SignalFile(release2);
                var allCommit = await allOffTask;
                var allResult = db.Writer.Write("idle.all.off", allCommit);
                Assert.False(feature.Snapshot.Enabled);
                Assert.Equal(1, allResult.StoppedServers); // Rust was stopped; evicting TS not double-counted.
                Assert.Equal(0, feature.Lsp.ActiveIdleRunCount);
                Assert.Contains(topics.Snapshot(), e =>
                    e.Topic == LspRuntime.LspStatusTopic &&
                    e.Json.Contains("\"language\":\"typescript\"", StringComparison.Ordinal) &&
                    e.Json.Contains("\"state\":\"disabled\"", StringComparison.Ordinal) &&
                    e.Json.Contains("Language servers are switched off in Settings.", StringComparison.Ordinal));
            }
        }
        finally
        {
            workspace.Delete(recursive: true);
            scriptDir.Delete(recursive: true);
        }
    }

    private static async Task VerifyDeadConnectionReplacementCancelsIdleTimerAsync(CancellationToken ct)
    {
        var workspace = Directory.CreateTempSubdirectory("assembly-idle-dead-");
        var scriptDir = Directory.CreateTempSubdirectory("assembly-idle-dead-script-");
        var scriptPath = WriteIdleLspScript(scriptDir.FullName);
        var pidLog = Path.Combine(scriptDir.FullName, "dead-pids.log");
        var tsPath = Path.Combine(workspace.FullName, "dead.ts");
        await File.WriteAllTextAsync(tsPath, "export const d = 1;\n", ct);
        var preview = MakePreview(tsPath, "dead.ts", "typescript", "export const d = 1;\n");

        var time = new FakeTimeProvider();
        try
        {
            await using var runtime = new LspRuntime(
                static _ => true,
                serverResolver: MakeResolver(scriptPath, (_, _) => ["--pid-log", pidLog]),
                timeProvider: time,
                idleTimeout: TimeSpan.FromMinutes(5));

            Assert.Equal(1, (await runtime.WarmAsync(workspace.FullName, "typescript", ct)).Started);
            var deadPid = Assert.Single(ReadPidLog(pidLog));
            Assert.Equal(1, runtime.ActiveIdleRunCount);

            using (var proc = Process.GetProcessById(deadPid))
            {
                proc.Kill(entireProcessTree: true);
                await proc.WaitForExitAsync(ct);
            }

            // Replacing the dead entry must cancel and drain its armed idle timer before respawning.
            var newPid = ParseHoverPid(await runtime.FindHoverAsync(new SourceLspLookupArgs(workspace.FullName, preview, 1, 1), ct));
            Assert.NotEqual(deadPid, newPid);
            Assert.True(IsProcessRunning(newPid));
            Assert.Equal(1, runtime.RunningCount);
            Assert.Equal(0, runtime.ActiveIdleRunCount);
        }
        finally
        {
            workspace.Delete(recursive: true);
            scriptDir.Delete(recursive: true);
        }
    }

    private static async Task VerifyPostStartTeardownToctouDoesNotLeakAsync(CancellationToken ct)
    {
        var workspace = Directory.CreateTempSubdirectory("assembly-idle-toctou-");
        var scriptDir = Directory.CreateTempSubdirectory("assembly-idle-toctou-script-");
        var scriptPath = WriteIdleLspScript(scriptDir.FullName);

        try
        {
            // Workspace disable while StartAsync is in flight.
            {
                var initReady = Path.Combine(scriptDir.FullName, "ws-init.ready");
                var initRelease = Path.Combine(scriptDir.FullName, "ws-init.release");
                var pidLog = Path.Combine(scriptDir.FullName, "ws-init.pids");
                var time = new FakeTimeProvider();
                var topics = new RecordingTopics();
                await using var runtime = new LspRuntime(
                    static _ => true,
                    topics,
                    MakeResolver(scriptPath, (_, _) => ["--pid-log", pidLog, "--init-gate", initReady, initRelease]),
                    timeProvider: time,
                    idleTimeout: TimeSpan.FromMinutes(5));

                var warmTask = runtime.WarmAsync(workspace.FullName, "typescript", ct);
                await WaitForFileAsync(initReady, ct);
                var spawnedPid = Assert.Single(ReadPidLog(pidLog));

                await runtime.SetWorkspaceIntelligenceAsync(workspace.FullName, enabled: false, null, ct);
                SignalFile(initRelease);
                var warm = await warmTask;

                Assert.Equal(0, warm.Started);
                Assert.Equal(0, runtime.RunningCount);
                Assert.Equal(0, runtime.ActiveIdleRunCount);
                Assert.False(IsProcessRunning(spawnedPid));
                Assert.Equal("disabled", runtime.ReadStatus(workspace.FullName, "typescript").State);
            }

            // StopAllAsync while StartAsync is in flight.
            {
                var initReady = Path.Combine(scriptDir.FullName, "all-init.ready");
                var initRelease = Path.Combine(scriptDir.FullName, "all-init.release");
                var pidLog = Path.Combine(scriptDir.FullName, "all-init.pids");
                var time = new FakeTimeProvider();
                await using var runtime = new LspRuntime(
                    static _ => true,
                    serverResolver: MakeResolver(scriptPath, (_, _) => ["--pid-log", pidLog, "--init-gate", initReady, initRelease]),
                    timeProvider: time,
                    idleTimeout: TimeSpan.FromMinutes(5));

                var warmTask = runtime.WarmAsync(workspace.FullName, "typescript", ct);
                await WaitForFileAsync(initReady, ct);
                var spawnedPid = Assert.Single(ReadPidLog(pidLog));

                Assert.Equal(0, await runtime.StopAllAsync(ct));
                SignalFile(initRelease);
                var warm = await warmTask;

                Assert.Equal(0, warm.Started);
                Assert.Equal(0, runtime.RunningCount);
                Assert.Equal(0, runtime.ActiveIdleRunCount);
                Assert.False(IsProcessRunning(spawnedPid));
                var status = runtime.ReadStatus(workspace.FullName, "typescript");
                Assert.Equal("disabled", status.State);
                Assert.Equal("Language servers are switched off in Settings.", status.Detail);
            }

            // DisposeAsync while StartAsync is in flight.
            {
                var initReady = Path.Combine(scriptDir.FullName, "disp-init.ready");
                var initRelease = Path.Combine(scriptDir.FullName, "disp-init.release");
                var pidLog = Path.Combine(scriptDir.FullName, "disp-init.pids");
                var time = new FakeTimeProvider();
                var runtime = new LspRuntime(
                    static _ => true,
                    serverResolver: MakeResolver(scriptPath, (_, _) => ["--pid-log", pidLog, "--init-gate", initReady, initRelease]),
                    timeProvider: time,
                    idleTimeout: TimeSpan.FromMinutes(5));

                var warmTask = runtime.WarmAsync(workspace.FullName, "typescript", ct);
                await WaitForFileAsync(initReady, ct);
                var spawnedPid = Assert.Single(ReadPidLog(pidLog));

                await runtime.DisposeAsync();
                SignalFile(initRelease);
                var warm = await warmTask;

                Assert.Equal(0, warm.Started);
                Assert.Equal(0, runtime.RunningCount);
                Assert.Equal(0, runtime.ActiveIdleRunCount);
                Assert.False(IsProcessRunning(spawnedPid));
            }
        }
        finally
        {
            workspace.Delete(recursive: true);
            scriptDir.Delete(recursive: true);
        }
    }

    private static async Task VerifyWorkspaceSwitchAndDisposeDrainCleanlyAsync(CancellationToken ct)
    {
        var wsA = Directory.CreateTempSubdirectory("assembly-idle-wsa-");
        var wsB = Directory.CreateTempSubdirectory("assembly-idle-wsb-");
        var scriptDir = Directory.CreateTempSubdirectory("assembly-idle-switch-script-");
        var scriptPath = WriteIdleLspScript(scriptDir.FullName);
        var pidLog = Path.Combine(scriptDir.FullName, "switch.pids");
        var time = new FakeTimeProvider();

        try
        {
            var runtime = new LspRuntime(
                static _ => true,
                serverResolver: MakeResolver(scriptPath, (_, _) => ["--pid-log", pidLog]),
                timeProvider: time,
                idleTimeout: TimeSpan.FromMinutes(5));

            Assert.Equal(1, (await runtime.WarmAsync(wsA.FullName, "typescript", ct)).Started);
            var pidA = Assert.Single(ReadPidLog(pidLog));
            Assert.Equal(1, runtime.ActiveIdleRunCount);

            // Switching to wsB evicts wsA and drains wsA's idle timer immediately.
            Assert.Equal(1, (await runtime.WarmAsync(wsB.FullName, "typescript", ct)).Started);
            var pids = ReadPidLog(pidLog);
            Assert.Equal(2, pids.Length);
            var pidB = pids[1];

            Assert.False(IsProcessRunning(pidA));
            Assert.True(IsProcessRunning(pidB));
            Assert.Equal(1, runtime.RunningCount);
            Assert.Equal(1, runtime.ActiveIdleRunCount);
            Assert.Equal("Released when switching to another workspace.", runtime.ReadStatus(wsA.FullName, "typescript").Detail);

            // DisposeAsync drains wsB's armed idle timer without throwing TaskCanceledException.
            await runtime.DisposeAsync();
            Assert.Equal(0, runtime.RunningCount);
            Assert.Equal(0, runtime.ActiveIdleRunCount);
            Assert.False(IsProcessRunning(pidB));
        }
        finally
        {
            wsA.Delete(recursive: true);
            wsB.Delete(recursive: true);
            scriptDir.Delete(recursive: true);
        }
    }

    private static async Task VerifyInfiniteTimeoutOptOutAndBoundsValidationAsync(CancellationToken ct)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new LspRuntime(static _ => true, idleTimeout: TimeSpan.FromSeconds(-2)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LspRuntime(static _ => true, idleTimeout: TimeSpan.FromMilliseconds((double)uint.MaxValue)));

        var workspace = Directory.CreateTempSubdirectory("assembly-idle-inf-");
        var scriptDir = Directory.CreateTempSubdirectory("assembly-idle-inf-script-");
        var scriptPath = WriteIdleLspScript(scriptDir.FullName);
        var tsPath = Path.Combine(workspace.FullName, "inf.ts");
        await File.WriteAllTextAsync(tsPath, "export const inf = 1;\n", ct);
        var preview = MakePreview(tsPath, "inf.ts", "typescript", "export const inf = 1;\n");
        var time = new FakeTimeProvider();

        try
        {
            await using var runtime = new LspRuntime(
                static _ => true,
                serverResolver: MakeResolver(scriptPath),
                timeProvider: time,
                idleTimeout: Timeout.InfiniteTimeSpan);

            Assert.Equal(1, (await runtime.WarmAsync(workspace.FullName, "typescript", ct)).Started);
            Assert.Equal(0, runtime.ActiveIdleRunCount);

            time.Advance(TimeSpan.FromDays(7));
            Assert.Equal(1, runtime.RunningCount);
            Assert.Equal(0, runtime.ActiveIdleRunCount);

            var pid = ParseHoverPid(await runtime.FindHoverAsync(new SourceLspLookupArgs(workspace.FullName, preview, 1, 1), ct));
            Assert.True(runtime.CloseDocument(new SourceCloseDocumentArgs(workspace.FullName, tsPath, "typescript")).Closed);
            time.Advance(TimeSpan.FromDays(7));
            Assert.Equal(1, runtime.RunningCount);
            Assert.Equal(0, runtime.ActiveIdleRunCount);
            Assert.True(IsProcessRunning(pid));
        }
        finally
        {
            workspace.Delete(recursive: true);
            scriptDir.Delete(recursive: true);
        }
    }
}
