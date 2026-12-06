using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Projects;
using Assembly.Desktop.Serve;
using Assembly.Engine.Sessions;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Engine.Workflows;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Transcript;
using Assembly.Tests.Features.Chat.Sessions;
using Assembly.Tests.Integration;
using Microsoft.Extensions.Time.Testing;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Infrastructure.Transcript;

public sealed class ProviderConversationDiscoveryTests
{
    [Fact]
    public async Task Claude_discovery_parses_leading_snapshots_and_filters_subagents_symlinks_and_missing_cwds()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-claude-discover-");
        try
        {
            var claudeHome = Path.Combine(temp.FullName, "claude-home");
            var projectDir = Path.Combine(claudeHome, "projects", "-tmp-repo");
            var subagentsDir = Path.Combine(projectDir, "sess-main", "subagents");
            var outsideDir = Path.Combine(temp.FullName, "outside");
            var validCwd = Path.Combine(temp.FullName, "real-repo");
            var deletedCwd = Path.Combine(temp.FullName, "deleted-repo");
            Directory.CreateDirectory(projectDir);
            Directory.CreateDirectory(subagentsDir);
            Directory.CreateDirectory(outsideDir);
            Directory.CreateDirectory(validCwd);

            var canonicalCwd = WorkflowPaths.Canonical(validCwd, "cwd");
            var mainTranscript = Path.Combine(projectDir, "claude-main-1.jsonl");
            await File.WriteAllLinesAsync(mainTranscript,
            [
                """{"type":"file-history-snapshot","messageId":"m0","snapshot":{}}""",
                """{"type":"summary","summary":"Fix external session discovery"}""",
                $$$"""{"type":"user","sessionId":"claude-main-1","cwd":{{{System.Text.Json.JsonSerializer.Serialize(validCwd)}}},"gitBranch":"lane/tsk-1768","timestamp":"2026-12-06T10:00:00Z","message":{"role":"user","content":"<system-reminder>ignore</system-reminder>Scan CLI transcripts"}}""",
                """{"type":"assistant","sessionId":"claude-main-1","timestamp":"2026-12-06T10:00:10Z","message":{"role":"assistant","model":"claude-sonnet-4-6","content":[{"type":"text","text":"External transcripts are now scanned safely."}]}}"""
            ]);

            // Filename-stem fallback when sessionId is omitted on lines.
            var stemTranscript = Path.Combine(projectDir, "claude-stem-2.jsonl");
            await File.WriteAllLinesAsync(stemTranscript,
            [
                $$$"""{"type":"user","cwd":{{{System.Text.Json.JsonSerializer.Serialize(validCwd)}}},"timestamp":"2026-12-05T09:00:00Z","message":{"role":"user","content":"Check failing tests"}}""",
                """{"type":"assistant","timestamp":"2026-12-05T09:00:05Z","message":{"role":"assistant","model":"claude-opus-4-6","content":[{"type":"text","text":"All green."}]}}"""
            ]);

            // Must be skipped: agent-*.jsonl, subagents/ directory, isSidechain: true, missing cwd, symlink.
            await File.WriteAllTextAsync(
                Path.Combine(projectDir, "agent-helper-1.jsonl"),
                $$$"""{"type":"user","sessionId":"agent-helper-1","cwd":{{{System.Text.Json.JsonSerializer.Serialize(validCwd)}}},"message":{"role":"user","content":"Helper prompt"}}""");
            await File.WriteAllTextAsync(
                Path.Combine(subagentsDir, "nested-subagent.jsonl"),
                $$$"""{"type":"user","sessionId":"nested-subagent","cwd":{{{System.Text.Json.JsonSerializer.Serialize(validCwd)}}},"message":{"role":"user","content":"Subagent prompt"}}""");
            await File.WriteAllTextAsync(
                Path.Combine(projectDir, "sidechain-1.jsonl"),
                $$$"""{"type":"user","isSidechain":true,"sessionId":"sidechain-1","cwd":{{{System.Text.Json.JsonSerializer.Serialize(validCwd)}}},"message":{"role":"user","content":"Sidechain prompt"}}""");
            await File.WriteAllTextAsync(
                Path.Combine(projectDir, "missing-cwd.jsonl"),
                $$$"""{"type":"user","sessionId":"missing-cwd","cwd":{{{System.Text.Json.JsonSerializer.Serialize(deletedCwd)}}},"message":{"role":"user","content":"Gone folder"}}""");

            var outsideTranscript = Path.Combine(outsideDir, "outside-secret.jsonl");
            await File.WriteAllTextAsync(
                outsideTranscript,
                $$$"""{"type":"user","sessionId":"symlink-secret","cwd":{{{System.Text.Json.JsonSerializer.Serialize(validCwd)}}},"message":{"role":"user","content":"Should not follow symlink"}}""");
            File.CreateSymbolicLink(Path.Combine(projectDir, "symlink-secret.jsonl"), outsideTranscript);

            var launcher = new FakeLauncher
            {
                Agents =
                [
                    new AgentDescriptor(
                        "claude",
                        "Claude Code",
                        "claude-agent-acp",
                        [],
                        new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = claudeHome },
                        VendorFamily: "claude")
                ]
            };

            await using var harness = await DiscoveryHarness.CreateAsync(temp.FullName, launcher);
            var ownerCall = new CallContext(default, "t", Peer: new OwnerPeer());
            var result = await harness.Discovery.ListAsync(new ListProviderConversationsArgs(), ownerCall);

            Assert.Equal(2, result.Sessions.Count);
            var first = result.Sessions[0];
            Assert.Equal("claude-main-1", first.NativeSessionId);
            Assert.Equal("claude", first.Provider);
            Assert.Equal("local", first.Machine);
            Assert.Equal("icons/asterisk.svg", first.Icon);
            Assert.Equal(canonicalCwd, first.Cwd);
            Assert.Equal("lane/tsk-1768", first.BranchHint);
            Assert.Equal("claude-sonnet-4-6", first.Model);
            Assert.Equal("Fix external session discovery", first.Title);
            Assert.Equal(2, first.MessageCount);
            Assert.Contains("External transcripts are now scanned safely.", first.LatestTurnPreview);
            Assert.Contains("claude --resume claude-main-1", first.ResumeCommand);

            var second = result.Sessions[1];
            Assert.Equal("claude-stem-2", second.NativeSessionId);
            Assert.Equal("Check failing tests", second.Title);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Codex_discovery_scans_sessions_and_archived_strips_injected_prefixes_and_skips_subagents()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-codex-discover-");
        try
        {
            var codexHome = Path.Combine(temp.FullName, "codex-home");
            var activeDir = Path.Combine(codexHome, "sessions", "2026", "12", "06");
            var archivedDir = Path.Combine(codexHome, "archived_sessions");
            var validCwd = Path.Combine(temp.FullName, "codex-repo");
            Directory.CreateDirectory(activeDir);
            Directory.CreateDirectory(archivedDir);
            Directory.CreateDirectory(validCwd);

            var cwdJson = System.Text.Json.JsonSerializer.Serialize(validCwd);
            var canonicalCwd = WorkflowPaths.Canonical(validCwd, "cwd");
            var activeFile = Path.Combine(activeDir, "rollout-2026-12-06T10-00-00-codex-active-1.jsonl");
            await File.WriteAllLinesAsync(activeFile,
            [
                $$$$"""{"type":"session_meta","timestamp":"2026-12-06T10:00:00Z","payload":{"id":"codex-active-1","cwd":{{{{cwdJson}}}},"source":"cli","git":{"branch":"feature/history"}}}""",
                """{"type":"response_item","timestamp":"2026-12-06T10:00:01Z","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"# AGENTS.md instructions\nDo not use this as title"}]}}""",
                """{"type":"response_item","timestamp":"2026-12-06T10:00:02Z","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"<environment_context>env</environment_context>Wire remote history discovery"}]}}""",
                """{"type":"turn_context","timestamp":"2026-12-06T10:00:03Z","payload":{"model":"gpt-5.4-codex"}}""",
                """{"type":"event_msg","timestamp":"2026-12-06T10:00:04Z","payload":{"type":"agent_message","message":"Discovery endpoint is wired."}}"""
            ]);

            var archivedFile = Path.Combine(archivedDir, "rollout-2026-12-05T08-00-00-codex-archived-2.jsonl");
            await File.WriteAllLinesAsync(archivedFile,
            [
                $$$"""{"type":"session_meta","timestamp":"2026-12-05T08:00:00Z","payload":{"id":"codex-archived-2","cwd":{{{cwdJson}}},"source":"cli"}}""",
                """{"type":"event_msg","timestamp":"2026-12-05T08:00:01Z","payload":{"type":"user_message","message":"Audit archived sessions"}}""",
                """{"type":"event_msg","timestamp":"2026-12-05T08:00:02Z","payload":{"type":"agent_message","message":"Archived sessions look good."}}"""
            ]);

            // Subagent rollouts via source.subagent and parent_thread_id must be skipped.
            await File.WriteAllLinesAsync(
                Path.Combine(activeDir, "rollout-subagent-1.jsonl"),
                [
                    $$$$$$"""{"type":"session_meta","timestamp":"2026-12-06T11:00:00Z","payload":{"id":"codex-sub-1","cwd":{{{{{{cwdJson}}}}}},"source":{"subagent":{"thread_spawn":{"parent_thread_id":"codex-active-1"}}}}}""",
                    """{"type":"event_msg","timestamp":"2026-12-06T11:00:01Z","payload":{"type":"user_message","message":"Subagent task"}}"""
                ]);
            await File.WriteAllLinesAsync(
                Path.Combine(activeDir, "rollout-subagent-2.jsonl"),
                [
                    $$$"""{"type":"session_meta","timestamp":"2026-12-06T11:05:00Z","payload":{"id":"codex-sub-2","cwd":{{{cwdJson}}},"parent_thread_id":"codex-active-1"}}""",
                    """{"type":"event_msg","timestamp":"2026-12-06T11:05:01Z","payload":{"type":"user_message","message":"Nested subagent"}}"""
                ]);

            var launcher = new FakeLauncher
            {
                Agents =
                [
                    new AgentDescriptor(
                        "codex",
                        "Codex",
                        "codex-acp",
                        [],
                        new Dictionary<string, string> { ["CODEX_HOME"] = codexHome },
                        VendorFamily: "codex")
                ]
            };

            await using var harness = await DiscoveryHarness.CreateAsync(temp.FullName, launcher);
            var ownerCall = new CallContext(default, "t", Peer: new OwnerPeer());
            var result = await harness.Discovery.ListAsync(new ListProviderConversationsArgs(), ownerCall);

            Assert.Equal(2, result.Sessions.Count);
            var active = result.Sessions[0];
            Assert.Equal("codex-active-1", active.NativeSessionId);
            Assert.Equal("codex", active.Provider);
            Assert.Equal("local", active.Machine);
            Assert.Equal("icons/square-terminal.svg", active.Icon);
            Assert.Equal(canonicalCwd, active.Cwd);
            Assert.Equal("feature/history", active.BranchHint);
            Assert.Equal("gpt-5.4-codex", active.Model);
            Assert.Equal("Wire remote history discovery", active.Title);
            Assert.Contains("Discovery endpoint is wired.", active.LatestTurnPreview);
            Assert.Contains("codex resume codex-active-1", active.ResumeCommand);

            var archived = result.Sessions[1];
            Assert.Equal("codex-archived-2", archived.NativeSessionId);
            Assert.Equal("Audit archived sessions", archived.Title);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Discovery_sorts_newest_first_enforces_limit_and_cancellation_and_imports_end_to_end()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-discover-import-");
        try
        {
            var claudeHome = Path.Combine(temp.FullName, "claude-home");
            var projectsDir = Path.Combine(claudeHome, "projects", "-work-app");
            var workspaceDir = Path.Combine(temp.FullName, "workspace");
            Directory.CreateDirectory(projectsDir);
            Directory.CreateDirectory(workspaceDir);

            var canonicalWorkspace = WorkflowPaths.Canonical(workspaceDir, "cwd");
            for (var i = 1; i <= 3; i++)
            {
                var path = Path.Combine(projectsDir, $"sess-{i}.jsonl");
                var iso = $"2026-12-0{i}T12:00:00Z";
                await File.WriteAllLinesAsync(path,
                [
                    $$$"""{"type":"user","sessionId":"sess-{{{i}}}","cwd":{{{System.Text.Json.JsonSerializer.Serialize(workspaceDir)}}},"timestamp":"{{{iso}}}","message":{"role":"user","content":"Task number {{{i}}}"}}""",
                    $$$"""{"type":"assistant","sessionId":"sess-{{{i}}}","timestamp":"{{{iso}}}","message":{"role":"assistant","model":"claude-sonnet-4-6","content":[{"type":"text","text":"Completed task {{{i}}}."}]}}"""
                ]);
                File.SetLastWriteTimeUtc(path, new DateTime(2026, 12, i, 12, 0, 0, DateTimeKind.Utc));
            }

            // Two descriptors pointing to the same home must not scan/return duplicates.
            var launcher = new FakeLauncher
            {
                Agents =
                [
                    new AgentDescriptor(
                        "claude",
                        "Claude Code",
                        "claude-agent-acp",
                        [],
                        new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = claudeHome },
                        VendorFamily: "claude"),
                    new AgentDescriptor(
                        "claude-alias",
                        "Claude Alias",
                        "claude-agent-acp",
                        [],
                        new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = claudeHome },
                        VendorFamily: "claude")
                ]
            };

            await using var harness = await DiscoveryHarness.CreateAsync(temp.FullName, launcher);
            var ownerCall = new CallContext(default, "t", Peer: new OwnerPeer());

            // Cancellation check.
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                harness.Discovery.ListAsync(new ListProviderConversationsArgs(), new CallContext(cancelled.Token, "t", Peer: new OwnerPeer())));

            // Limit & newest-first sort check.
            var limited = await harness.Discovery.ListAsync(new ListProviderConversationsArgs(Limit: 2), ownerCall);
            Assert.True(limited.Truncated);
            Assert.Equal(["sess-3", "sess-2"], limited.Sessions.Select(s => s.NativeSessionId).ToArray());

            // End-to-end discovery -> importProviderConversation flow.
            var chosen = limited.Sessions[0];
            var applyImport = await harness.Import.PrepareImportAsync(
                new ImportProviderConversationArgs(
                    chosen.Provider,
                    chosen.NativeSessionId,
                    chosen.TranscriptPath,
                    chosen.Cwd,
                    chosen.Title),
                ownerCall);
            var imported = harness.Db.Writer.Write("test.discover.import", applyImport);

            Assert.False(imported.AlreadyExisted);
            Assert.Equal(2, imported.ImportedRows);
            var stored = harness.Sessions.Get(imported.SessionId);
            Assert.NotNull(stored);
            Assert.Equal("sess-3", stored!.AcpSessionId);
            Assert.Equal(canonicalWorkspace, stored.WorkingFolder);
            Assert.Equal("Task number 3", stored.Title);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Discovery_fans_out_to_remotes_and_tolerates_not_found_unreachable_and_timeouts()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-remote-discover-");
        try
        {
            var claudeHome = Path.Combine(temp.FullName, "claude-home");
            var projectsDir = Path.Combine(claudeHome, "projects", "-local");
            var localCwd = Path.Combine(temp.FullName, "local-repo");
            Directory.CreateDirectory(projectsDir);
            Directory.CreateDirectory(localCwd);

            var localFile = Path.Combine(projectsDir, "local-1.jsonl");
            await File.WriteAllLinesAsync(localFile,
            [
                $$$"""{"type":"user","sessionId":"local-1","cwd":{{{System.Text.Json.JsonSerializer.Serialize(localCwd)}}},"timestamp":"2026-12-06T09:00:00Z","message":{"role":"user","content":"Local CLI session"}}"""
            ]);
            File.SetLastWriteTimeUtc(localFile, new DateTime(2026, 12, 6, 9, 0, 0, DateTimeKind.Utc));

            var remoteOkSession = new DiscoveredExternalSession(
                NativeSessionId: "remote-1",
                Provider: "codex",
                Icon: "icons/square-terminal.svg",
                TranscriptPath: "/home/dev/.codex/sessions/rollout-remote-1.jsonl",
                Cwd: "/home/dev/work/app",
                Title: "Remote CLI session",
                Model: "gpt-5.4-codex",
                BranchHint: "main",
                UpdatedAtMs: DateTimeOffset.Parse("2026-12-06T11:00:00Z").ToUnixTimeMilliseconds(),
                MessageCount: 4,
                LatestTurnPreview: "Agent: Ready to deploy",
                ResumeCommand: "cd /home/dev/work/app && codex resume remote-1",
                Machine: "local");

            var remoteCalls = new List<string>();
            IReadOnlyList<(string Name, ProviderConversationDiscoveryFeature.RemoteListQuery Query)> Remotes() =>
            [
                ("workbox-ok", (args, _) =>
                {
                    remoteCalls.Add($"workbox-ok:{args.Machine}");
                    return Task.FromResult(new ListProviderConversationsResult([remoteOkSession]));
                }),
                ("workbox-old", (_, _) =>
                {
                    remoteCalls.Add("workbox-old");
                    return Task.FromException<ListProviderConversationsResult>(
                        new CallFailed("there's no call sessions/listProviderConversations", "not_found"));
                }),
                ("workbox-down", (_, _) =>
                {
                    remoteCalls.Add("workbox-down");
                    return Task.FromException<ListProviderConversationsResult>(
                        new MachineUnreachable("workbox-down", "disconnected"));
                }),
                ("workbox-slow", async (_, ct) =>
                {
                    remoteCalls.Add("workbox-slow");
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                    return new ListProviderConversationsResult([]);
                })
            ];

            var launcher = new FakeLauncher
            {
                Agents =
                [
                    new AgentDescriptor(
                        "claude",
                        "Claude Code",
                        "claude-agent-acp",
                        [],
                        new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = claudeHome },
                        VendorFamily: "claude")
                ]
            };

            await using var harness = await DiscoveryHarness.CreateAsync(
                temp.FullName,
                launcher,
                remoteTimeout: TimeSpan.FromMilliseconds(150),
                remoteSources: Remotes);
            var ownerCall = new CallContext(default, "t", Peer: new OwnerPeer());

            // Full scan: local + workbox-ok survive while old/down/slow remotes are skipped cleanly.
            var all = await harness.Discovery.ListAsync(new ListProviderConversationsArgs(), ownerCall);
            Assert.Equal(2, all.Sessions.Count);
            Assert.Equal("remote-1", all.Sessions[0].NativeSessionId);
            Assert.Equal("workbox-ok", all.Sessions[0].Machine);
            Assert.Equal("local-1", all.Sessions[1].NativeSessionId);
            Assert.Equal("local", all.Sessions[1].Machine);
            Assert.Contains("workbox-ok:local", remoteCalls);

            // Targeted local-only scan skips remote fanout.
            remoteCalls.Clear();
            var localOnly = await harness.Discovery.ListAsync(new ListProviderConversationsArgs(Machine: "local"), ownerCall);
            var onlyLocal = Assert.Single(localOnly.Sessions);
            Assert.Equal("local-1", onlyLocal.NativeSessionId);
            Assert.Empty(remoteCalls);

            // Targeted remote-only scan skips local scan.
            var remoteOnly = await harness.Discovery.ListAsync(new ListProviderConversationsArgs(Machine: "workbox-ok"), ownerCall);
            var onlyRemote = Assert.Single(remoteOnly.Sessions);
            Assert.Equal("remote-1", onlyRemote.NativeSessionId);
            Assert.Equal("workbox-ok", onlyRemote.Machine);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Socket_lists_external_provider_conversations_and_imports_discovered_session_end_to_end()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-discover-socket-");
        try
        {
            var home = Path.Combine(temp.FullName, "backend-home");
            var claudeHome = Path.Combine(temp.FullName, "claude-home");
            var projectsDir = Path.Combine(claudeHome, "projects", "-sock-repo");
            var workspaceDir = Path.Combine(temp.FullName, "sock-repo");
            Directory.CreateDirectory(projectsDir);
            Directory.CreateDirectory(workspaceDir);

            var transcriptPath = Path.Combine(projectsDir, "sock-ext-1.jsonl");
            var cwdJson = System.Text.Json.JsonSerializer.Serialize(workspaceDir);
            await File.WriteAllLinesAsync(transcriptPath,
            [
                $$$"""{"type":"user","sessionId":"sock-ext-1","cwd":{{{cwdJson}}},"gitBranch":"main","timestamp":"2026-12-06T12:00:00Z","message":{"role":"user","content":"Socket discovery test prompt"}}""",
                """{"type":"assistant","sessionId":"sock-ext-1","timestamp":"2026-12-06T12:00:05Z","message":{"role":"assistant","model":"claude-sonnet-4-6","content":[{"type":"text","text":"Socket discovery test reply."}]}}"""
            ]);

            var launcher = new FakeLauncher
            {
                Agents =
                [
                    new AgentDescriptor(
                        "claude",
                        "Claude Code",
                        "claude-agent-acp",
                        [],
                        new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = claudeHome },
                        VendorFamily: "claude")
                ]
            };

            const string token = "test-socket-token";
            await using var backend = await DesktopBackend.StartAsync(
                home,
                token,
                port: 0,
                launcher,
                TextWriter.Null,
                loginShell: _ => Task.FromResult<(string?, string?)>(("/bin/sh", null)));

            using var ws = await IntegrationSocket.ConnectAsync(backend.Address, "/socket", token);
            var listed = await IntegrationSocket.CallAsync(ws, 1, "sessions", "listProviderConversations", new { limit = 50 });
            var discovered = Assert.Single(listed.GetProperty("sessions").EnumerateArray());
            Assert.Equal("sock-ext-1", discovered.GetProperty("nativeSessionId").GetString());
            Assert.Equal("claude", discovered.GetProperty("provider").GetString());
            Assert.Equal("local", discovered.GetProperty("machine").GetString());
            Assert.Equal("Socket discovery test prompt", discovered.GetProperty("title").GetString());
            Assert.True(
                !discovered.TryGetProperty("ownedSessionId", out var beforeOwned) || beforeOwned.ValueKind == System.Text.Json.JsonValueKind.Null,
                "External session must not report ownedSessionId before import.");

            var imported = await IntegrationSocket.CallAsync(ws, 2, "sessions", "importProviderConversation", new
            {
                provider = discovered.GetProperty("provider").GetString(),
                nativeSessionId = discovered.GetProperty("nativeSessionId").GetString(),
                transcriptPath = discovered.GetProperty("transcriptPath").GetString(),
                cwd = discovered.GetProperty("cwd").GetString(),
                title = discovered.GetProperty("title").GetString()
            });
            Assert.False(imported.GetProperty("alreadyExisted").GetBoolean());
            Assert.Equal(2, imported.GetProperty("importedRows").GetInt32());
            var createdSessionId = imported.GetProperty("sessionId").GetString();
            Assert.False(string.IsNullOrWhiteSpace(createdSessionId));

            var listedAfter = await IntegrationSocket.CallAsync(ws, 3, "sessions", "listProviderConversations", new { limit = 50 });
            var discoveredAfter = Assert.Single(listedAfter.GetProperty("sessions").EnumerateArray());
            Assert.Equal(createdSessionId, discoveredAfter.GetProperty("ownedSessionId").GetString());

            var page = await IntegrationSocket.CallAsync(ws, 4, "sessions", "page", new { limit = 50, group = "open" });
            var owned = Assert.Single(page.GetProperty("sessions").EnumerateArray());
            Assert.Equal(createdSessionId, owned.GetProperty("sessionId").GetString());
            Assert.Equal("sock-ext-1", owned.GetProperty("acpSessionId").GetString());
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private sealed class DiscoveryHarness : IAsyncDisposable
    {
        public required AppDatabase Db { get; init; }
        public required EngineRuntime Engine { get; init; }
        public required SessionStore Sessions { get; init; }
        public required ProviderConversationDiscoveryFeature Discovery { get; init; }
        public required ProviderImportFeature Import { get; init; }

        public static async Task<DiscoveryHarness> CreateAsync(
            string root,
            FakeLauncher launcher,
            TimeSpan? remoteTimeout = null,
            Func<IReadOnlyList<(string Name, ProviderConversationDiscoveryFeature.RemoteListQuery Query)>>? remoteSources = null)
        {
            var checkouts = Path.Combine(root, "checkouts");
            Directory.CreateDirectory(checkouts);
            var topics = new TopicSet();
            var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(10_000));
            var db = AppDatabase.Open(Path.Combine(root, "app.db"), time, topics);
            var sessions = SessionStore.Open(db, time, checkouts);
            _ = RowStore.Open(db);
            _ = new ProjectStore(db, time);
            var cutover = new SessionCutover(db, sessions, launcher, checkouts, time, owningHome: root);
            var engine = EngineRuntime.Start(db, topics, time, new SessionLimits(() => 4, () => 8), cutover: cutover);
            var discovery = new ProviderConversationDiscoveryFeature(
                db, engine, launcher, connections: null, remoteTimeout: remoteTimeout, remoteSources: remoteSources);
            var import = new ProviderImportFeature(db, engine, sessions, launcher, time);
            await Task.CompletedTask;
            return new DiscoveryHarness
            {
                Db = db,
                Engine = engine,
                Sessions = sessions,
                Discovery = discovery,
                Import = import
            };
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }
}
