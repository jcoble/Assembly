using System.Text.Json;
using Assembly.Infrastructure.SourceIntelligence;
using Assembly.Tests.Support;
using Microsoft.Extensions.Time.Testing;

namespace Assembly.Tests.Infrastructure.SourceIntelligence;

/// <summary>
/// Kind 1 (idle TTL boundaries, open-document &amp; active-lease retention, concurrency/teardown races,
/// and infinite opt-out), Kind 2 (stale workspace diagnostic &amp; idle child-process leak regression),
/// and Kind 3 (WebSocket round-trip idle eviction, topic pushes, and transparent recovery).
/// </summary>
public sealed partial class SourceIntelligenceIdleEvictionTests
{
    [Fact]
    public async Task Warm_and_csharp_start_with_no_open_docs_evict_after_idle_ttl_and_restart_transparently_on_next_open()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = cts.Token;
        var workspace = Directory.CreateTempSubdirectory("assembly-idle-warm-");
        var scriptDir = Directory.CreateTempSubdirectory("assembly-idle-warm-script-");
        var scriptPath = WriteIdleLspScript(scriptDir.FullName);
        var pidLog = Path.Combine(scriptDir.FullName, "pids.log");
        var tsPath = Path.Combine(workspace.FullName, "main.ts");
        await File.WriteAllTextAsync(tsPath, "export const value = 1;\n", ct);
        await File.WriteAllTextAsync(Path.Combine(workspace.FullName, "Demo.csproj"), "<Project />\n", ct);
        await File.WriteAllTextAsync(Path.Combine(workspace.FullName, "Cargo.toml"), "[package]\nname = \"demo\"\n", ct);
        await File.WriteAllTextAsync(Path.Combine(workspace.FullName, "tsconfig.json"), "{}\n", ct);

        var time = new FakeTimeProvider();
        var topics = new RecordingTopics();
        try
        {
            await using var runtime = new LspRuntime(
                static _ => true,
                topics,
                MakeResolver(scriptPath, (_, _) => ["--pid-log", pidLog]),
                timeProvider: time);

            // Start TS (WarmAsync), C# (EnsureCsharpLanguageServerAsync), and Rust (SetWorkspaceIntelligenceAsync) with 0 open docs.
            var warm = await runtime.WarmAsync(workspace.FullName, "typescript", ct);
            Assert.Equal(1, warm.Started);
            var cs = await runtime.EnsureCsharpLanguageServerAsync(workspace.FullName, ct);
            Assert.True(cs.Running);
            var rust = await runtime.SetWorkspaceIntelligenceAsync(workspace.FullName, enabled: true, "rust", ct);
            Assert.Equal(3, rust.RunningServers);
            Assert.Equal(3, runtime.RunningCount);
            Assert.Equal(3, runtime.ActiveIdleRunCount);

            var initialPids = ReadPidLog(pidLog);
            Assert.Equal(3, initialPids.Length);
            Assert.All(initialPids, pid => Assert.True(IsProcessRunning(pid)));

            // Passive reads just before the 5-minute default TTL must not reset the idle timer.
            time.Advance(LspRuntime.DefaultIdleTimeout - TimeSpan.FromSeconds(1));
            Assert.Equal("ready", runtime.ReadStatus(workspace.FullName, "typescript").State);
            Assert.Equal("ready", runtime.ReadStatus(workspace.FullName, "csharp").State);
            Assert.Equal("ready", runtime.ReadStatus(workspace.FullName, "rust").State);
            Assert.Equal(3, runtime.RunningCount);
            Assert.NotEmpty(runtime.SnapshotStatuses());
            Assert.NotEmpty(runtime.SnapshotDiagnosticsUpdates());
            Assert.Equal(3, runtime.ActiveIdleRunCount);

            // Crossing the exact default TTL boundary evicts all three idle servers.
            time.Advance(TimeSpan.FromSeconds(1));
            await runtime.WaitForIdleRunsAsync(ct);

            Assert.Equal(0, runtime.RunningCount);
            Assert.Equal(0, runtime.ActiveIdleRunCount);
            Assert.All(initialPids, pid => Assert.False(IsProcessRunning(pid)));
            foreach (var lang in new[] { "typescript", "csharp", "rust" })
            {
                var status = runtime.ReadStatus(workspace.FullName, lang);
                Assert.Equal("not-running", status.State);
                Assert.Equal("Stopped after being idle with no open documents.", status.Detail);
            }

            // Next query transparently spawns a fresh server PID.
            var preview = MakePreview(tsPath, "main.ts", "typescript", await File.ReadAllTextAsync(tsPath, ct));
            var hover = await runtime.FindHoverAsync(new SourceLspLookupArgs(workspace.FullName, preview, 1, 1), ct);
            var restartedPid = ParseHoverPid(hover);
            Assert.DoesNotContain(restartedPid, initialPids);
            Assert.True(IsProcessRunning(restartedPid));
            Assert.Equal(1, runtime.RunningCount);
            Assert.Equal(0, runtime.ActiveIdleRunCount);
        }
        finally
        {
            workspace.Delete(recursive: true);
            scriptDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Open_documents_and_activity_prevent_or_reset_eviction_and_evict_per_server_bucket()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = cts.Token;
        var workspace = Directory.CreateTempSubdirectory("assembly-idle-docs-");
        var scriptDir = Directory.CreateTempSubdirectory("assembly-idle-docs-script-");
        var scriptPath = WriteIdleLspScript(scriptDir.FullName);
        var aTs = Path.Combine(workspace.FullName, "a.ts");
        var bTs = Path.Combine(workspace.FullName, "b.ts");
        var unopenedTs = Path.Combine(workspace.FullName, "unopened.ts");
        var sveltePath = Path.Combine(workspace.FullName, "App.svelte");
        await File.WriteAllTextAsync(aTs, "export const a = 1;\n", ct);
        await File.WriteAllTextAsync(bTs, "export const b = 2;\n", ct);
        await File.WriteAllTextAsync(unopenedTs, "export const c = 3;\n", ct);
        await File.WriteAllTextAsync(sveltePath, "<script lang=\"ts\">const s = 1;</script>\n", ct);

        var ttl = TimeSpan.FromSeconds(30);
        var time = new FakeTimeProvider();
        try
        {
            await using var runtime = new LspRuntime(
                static _ => true,
                serverResolver: MakeResolver(scriptPath),
                timeProvider: time,
                idleTimeout: ttl);

            var previewA = MakePreview(aTs, "a.ts", "typescript", "export const a = 1;\n");
            var previewB = MakePreview(bTs, "b.ts", "typescript", "export const b = 2;\n");
            var previewSvelte = MakePreview(sveltePath, "App.svelte", "svelte", "<script lang=\"ts\">const s = 1;</script>\n");

            var tsPid = ParseHoverPid(await runtime.FindHoverAsync(new SourceLspLookupArgs(workspace.FullName, previewA, 1, 1), ct));
            Assert.Equal(tsPid, ParseHoverPid(await runtime.FindHoverAsync(new SourceLspLookupArgs(workspace.FullName, previewB, 1, 1), ct)));
            var sveltePid = ParseHoverPid(await runtime.FindHoverAsync(new SourceLspLookupArgs(workspace.FullName, previewSvelte, 1, 1), ct));
            Assert.NotEqual(tsPid, sveltePid);
            Assert.Equal(2, runtime.RunningCount);
            Assert.Equal(0, runtime.ActiveIdleRunCount);

            // Open documents keep both servers alive indefinitely.
            time.Advance(TimeSpan.FromHours(1));
            Assert.Equal(2, runtime.RunningCount);
            Assert.True(IsProcessRunning(tsPid));
            Assert.True(IsProcessRunning(sveltePid));

            // Closing 1 of 2 TS documents must not arm idle eviction.
            Assert.True(runtime.CloseDocument(new SourceCloseDocumentArgs(workspace.FullName, aTs, "typescript")).Closed);
            Assert.Equal(0, runtime.ActiveIdleRunCount);
            time.Advance(TimeSpan.FromHours(1));
            Assert.Equal(2, runtime.RunningCount);
            Assert.True(IsProcessRunning(tsPid));

            // Closing the last TS document arms TS idle timer only; Svelte remains pinned by its open doc.
            Assert.True(runtime.CloseDocument(new SourceCloseDocumentArgs(workspace.FullName, bTs, "typescript")).Closed);
            Assert.Equal(1, runtime.ActiveIdleRunCount);

            // Closing an already-unopened document returns false and must not reset the timer.
            time.Advance(TimeSpan.FromSeconds(20));
            Assert.False(runtime.CloseDocument(new SourceCloseDocumentArgs(workspace.FullName, unopenedTs, "typescript")).Closed);
            Assert.True(IsProcessRunning(tsPid));

            // WarmAsync resets the timer before expiry.
            await runtime.WarmAsync(workspace.FullName, "typescript", ct);
            time.Advance(TimeSpan.FromSeconds(20)); // Past original 30s deadline; 20s since WarmAsync.
            Assert.Equal(2, runtime.RunningCount);
            Assert.True(IsProcessRunning(tsPid));

            // ListWorkspaceDiagnosticsAsync resets the timer before expiry.
            await runtime.ListWorkspaceDiagnosticsAsync(workspace.FullName, ct);
            time.Advance(TimeSpan.FromSeconds(20)); // Past WarmAsync deadline; 20s since diagnostics.
            Assert.Equal(2, runtime.RunningCount);
            Assert.True(IsProcessRunning(tsPid));

            // Reopening a document cancels idle eviction indefinitely.
            Assert.Equal(tsPid, ParseHoverPid(await runtime.FindHoverAsync(new SourceLspLookupArgs(workspace.FullName, previewA, 1, 1), ct)));
            time.Advance(TimeSpan.FromHours(1));
            Assert.Equal(2, runtime.RunningCount);
            Assert.True(IsProcessRunning(tsPid));

            // Closing the reopened TS document while Svelte stays open evicts only the TS bucket.
            Assert.True(runtime.CloseDocument(new SourceCloseDocumentArgs(workspace.FullName, aTs, "typescript")).Closed);
            time.Advance(ttl);
            await runtime.WaitForIdleRunsAsync(ct);

            Assert.Equal(1, runtime.RunningCount);
            Assert.Equal(0, runtime.ActiveIdleRunCount);
            Assert.False(IsProcessRunning(tsPid));
            Assert.Equal("not-running", runtime.ReadStatus(workspace.FullName, "typescript").State);
            Assert.True(IsProcessRunning(sveltePid));
            Assert.Equal("ready", runtime.ReadStatus(workspace.FullName, "svelte").State);
        }
        finally
        {
            workspace.Delete(recursive: true);
            scriptDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Concurrent_open_or_query_races_and_teardown_transitions_drain_cleanly()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = cts.Token;

        await VerifyActiveLeaseAndBoundaryQueryRacesAsync(ct);
        await VerifyCrossLanguageStopDoesNotSuppressEvictionAsync(ct);
        await VerifyTeardownSupersedesEvictingAndCancelsSleepingRunsAsync(ct);
        await VerifyDeadConnectionReplacementCancelsIdleTimerAsync(ct);
        await VerifyPostStartTeardownToctouDoesNotLeakAsync(ct);
        await VerifyWorkspaceSwitchAndDisposeDrainCleanlyAsync(ct);
        await VerifyInfiniteTimeoutOptOutAndBoundsValidationAsync(ct);
    }

    [Fact]
    public async Task Closing_last_document_evicts_idle_process_and_clears_stale_diagnostics_after_ttl()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = cts.Token;
        var workspace = Directory.CreateTempSubdirectory("assembly-idle-reg-");
        var scriptDir = Directory.CreateTempSubdirectory("assembly-idle-reg-script-");
        var scriptPath = WriteIdleLspScript(scriptDir.FullName);
        var mainPath = Path.Combine(workspace.FullName, "main.ts");
        var helperPath = Path.Combine(workspace.FullName, "helper.ts");
        await File.WriteAllTextAsync(mainPath, "export const main = 1;\n", ct);
        await File.WriteAllTextAsync(helperPath, "export const helper = 2;\n", ct);

        var normalizedRoot = LspServerDiscovery.NormalizeRoot(workspace.FullName)!;
        var helperUri = LspProtocol.PathToFileUri(Path.Combine(normalizedRoot, "helper.ts"));
        var ttl = TimeSpan.FromMinutes(5);
        var time = new FakeTimeProvider();
        var topics = new RecordingTopics();

        try
        {
            await using var runtime = new LspRuntime(
                static _ => true,
                topics,
                MakeResolver(scriptPath, (_, _) => ["--extra-diag-uri", helperUri]),
                timeProvider: time,
                idleTimeout: ttl);

            var preview = MakePreview(mainPath, "main.ts", "typescript", "export const main = 1;\n");
            var pid = ParseHoverPid(await runtime.FindHoverAsync(new SourceLspLookupArgs(workspace.FullName, preview, 1, 1), ct));
            await topics.WaitFor(e =>
                e.Topic == LspRuntime.DiagnosticsTopic &&
                e.Json.Contains("Workspace helper diagnostic", StringComparison.Ordinal));

            // CloseDocument clears main.ts diagnostics, but helper.ts remains cached while the process lives.
            Assert.True(runtime.CloseDocument(new SourceCloseDocumentArgs(workspace.FullName, mainPath, "typescript")).Closed);
            var afterClose = await runtime.ListWorkspaceDiagnosticsAsync(workspace.FullName, ct);
            Assert.Contains(afterClose.Diagnostics, d => d.Message == "Workspace helper diagnostic");
            Assert.DoesNotContain(afterClose.Diagnostics, d => d.Message == "Primary file diagnostic");
            Assert.Equal(1, runtime.RunningCount);
            Assert.True(IsProcessRunning(pid));

            // Advancing past TTL evicts the idle process and clears stale cached diagnostics via PublishDiagnostics.
            time.Advance(ttl);
            await runtime.WaitForIdleRunsAsync(ct);

            Assert.Equal(0, runtime.RunningCount);
            Assert.Equal(0, runtime.ActiveIdleRunCount);
            Assert.False(IsProcessRunning(pid));
            var afterEvict = await runtime.ListWorkspaceDiagnosticsAsync(workspace.FullName, ct);
            Assert.Empty(afterEvict.Diagnostics);
            Assert.Contains(topics.Snapshot(), e =>
            {
                if (e.Topic != LspRuntime.DiagnosticsTopic || e.Key != LspRuntime.DiagnosticsKey(null, normalizedRoot))
                    return false;
                using var doc = JsonDocument.Parse(e.Json);
                return doc.RootElement.GetProperty("diagnostics").GetArrayLength() == 0;
            });
        }
        finally
        {
            workspace.Delete(recursive: true);
            scriptDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Socket_round_trip_idle_eviction_pushes_not_running_clears_diagnostics_and_recovers_on_reopen()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = cts.Token;
        var workspace = Directory.CreateTempSubdirectory("assembly-idle-ws-");
        var scriptDir = Directory.CreateTempSubdirectory("assembly-idle-ws-script-");
        var scriptPath = WriteIdleLspScript(scriptDir.FullName);
        var mainPath = Path.Combine(workspace.FullName, "main.ts");
        var helperPath = Path.Combine(workspace.FullName, "helper.ts");
        const string mainContent = "export const main = 1;\n";
        await File.WriteAllTextAsync(mainPath, mainContent, ct);
        await File.WriteAllTextAsync(helperPath, "export const helper = 2;\n", ct);

        var normalizedRoot = LspServerDiscovery.NormalizeRoot(workspace.FullName)!;
        var helperUri = LspProtocol.PathToFileUri(Path.Combine(normalizedRoot, "helper.ts"));
        var ttl = TimeSpan.FromMinutes(5);
        var time = new FakeTimeProvider();

        try
        {
            await using var harness = await IdleSocketHarness.StartAsync(
                MakeResolver(scriptPath, (_, _) => ["--extra-diag-uri", helperUri]),
                time,
                ttl,
                ct);
            using var socket = await harness.OpenAsync(ct);
            var changes = new List<JsonElement>();

            // Subscribe to status and diagnostics push topics.
            await SendAsync(socket, new { t = "sub", id = 100, topic = LspRuntime.LspStatusTopic }, ct);
            Assert.Equal("state", (await ReadAsync(socket, ct)).GetProperty("t").GetString());
            await SendAsync(socket, new { t = "sub", id = 101, topic = LspRuntime.DiagnosticsTopic }, ct);
            Assert.Equal("state", (await ReadAsync(socket, ct)).GetProperty("t").GetString());

            // Hover opens main.ts and triggers workspace diagnostics on helper.ts.
            var preview = new
            {
                path = mainPath,
                relativePath = "main.ts",
                fileName = "main.ts",
                language = "typescript",
                byteCount = mainContent.Length,
                content = mainContent,
                lineCount = 2
            };
            await SendAsync(socket, new { t = "call", id = 1, feature = "sourceIntelligence", method = "hover", args = new { root = workspace.FullName, preview, line = 1, column = 1 } }, ct);
            var firstHover = await ReadUntilIdAsync(socket, 1, changes, ct);
            var firstPid = int.Parse(firstHover.GetProperty("result").GetProperty("contents")[0].GetString()!["pid:".Length..], System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(IsProcessRunning(firstPid));

            await ReadUntilChangeAsync(socket, f =>
                f.TryGetProperty("sub", out var sub) && sub.GetInt64() == 101 &&
                f.GetRawText().Contains("Workspace helper diagnostic", StringComparison.Ordinal),
                changes, ct);

            // Closing main.ts leaves helper.ts diagnostic cached until idle TTL expires.
            await SendAsync(socket, new { t = "call", id = 2, feature = "sourceIntelligence", method = "closeDocument", args = new { root = workspace.FullName, path = mainPath, language = "typescript" } }, ct);
            var closed = await ReadUntilIdAsync(socket, 2, changes, ct);
            Assert.True(closed.GetProperty("result").GetProperty("closed").GetBoolean());

            await SendAsync(socket, new { t = "call", id = 3, feature = "sourceIntelligence", method = "diagnostics", args = new { root = workspace.FullName } }, ct);
            var beforeEvictDiags = await ReadUntilIdAsync(socket, 3, changes, ct);
            Assert.Contains(beforeEvictDiags.GetProperty("result").GetProperty("diagnostics").EnumerateArray(),
                d => d.GetProperty("message").GetString() == "Workspace helper diagnostic");

            // Advance FakeTimeProvider to expire the idle timer and await pushed status + cleared diagnostics.
            changes.Clear();
            time.Advance(ttl);

            var evictedStatus = await ReadUntilChangeAsync(socket, f =>
                f.TryGetProperty("sub", out var sub) && sub.GetInt64() == 100 &&
                f.TryGetProperty("item", out var item) &&
                item.GetProperty("state").GetString() == "not-running" &&
                item.GetProperty("detail").GetString() == "Stopped after being idle with no open documents.",
                changes, ct);
            Assert.Equal("typescript", evictedStatus.GetProperty("item").GetProperty("language").GetString());

            var clearedDiags = await ReadUntilChangeAsync(socket, f =>
                f.TryGetProperty("sub", out var sub) && sub.GetInt64() == 101 &&
                f.TryGetProperty("item", out var item) &&
                item.GetProperty("root").GetString() == normalizedRoot &&
                item.GetProperty("diagnostics").GetArrayLength() == 0,
                changes, ct);
            Assert.Empty(clearedDiags.GetProperty("item").GetProperty("diagnostics").EnumerateArray());

            await harness.Feature.Lsp!.WaitForIdleRunsAsync(ct);
            Assert.Equal(0, harness.Feature.Lsp.RunningCount);
            Assert.False(IsProcessRunning(firstPid));

            // Subsequent hover transparently respawns a fresh server and succeeds.
            await SendAsync(socket, new { t = "call", id = 4, feature = "sourceIntelligence", method = "hover", args = new { root = workspace.FullName, preview, line = 1, column = 1 } }, ct);
            var secondHover = await ReadUntilIdAsync(socket, 4, changes, ct);
            var secondPid = int.Parse(secondHover.GetProperty("result").GetProperty("contents")[0].GetString()!["pid:".Length..], System.Globalization.CultureInfo.InvariantCulture);
            Assert.NotEqual(firstPid, secondPid);
            Assert.True(IsProcessRunning(secondPid));
            Assert.Equal(1, harness.Feature.Lsp.RunningCount);

            socket.Abort();
        }
        finally
        {
            workspace.Delete(recursive: true);
            scriptDir.Delete(recursive: true);
        }
    }
}
