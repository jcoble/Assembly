using System.Text.Json;
using System.Threading.Channels;
using Assembly.Application.Common;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Acp.Messages;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Terminals;
using Assembly.Application.Features.Agents;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Domain.Sessions;
using Assembly.Engine;
using Assembly.Engine.Contracts;
using Assembly.Engine.Effects;
using Assembly.Engine.Hosting;
using Assembly.Engine.Providers;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Engine.Auth;
using Assembly.Infrastructure.Topics;
using Assembly.Infrastructure.Updates;
using Assembly.Tests.Core.Acp;
using Assembly.Tests.Engine;

namespace Assembly.Tests.Infrastructure.Agents;

public sealed class ProviderAuthFlowRegressionTests : IAsyncDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(8);
    private readonly string _root = Directory.CreateTempSubdirectory("assembly-auth-flow-").FullName;

    [Fact]
    public void BuiltinProviderCatalog_declarative_recipes_match_auth_signout_and_env_contract()
    {
        Assert.True(BuiltinProviderCatalog.TryGet("claude", out var claude));
        Assert.Null(claude.RemoteSignInExtraEnv);
        Assert.Equal(["NO_BROWSER", "SSH_CONNECTION", "SSH_CLIENT", "SSH_TTY", "CLAUDE_CODE_REMOTE"], claude.AuthEnvKeysToStrip);
        Assert.Equal(["auth", "logout"], claude.CliLogoutArgs);
        Assert.Equal(["auth", "status", "--json"], claude.CliAuthStatusArgs);
        Assert.Equal(CliAuthStatusMode.JsonLoggedIn, claude.AuthStatusMode);

        Assert.True(BuiltinProviderCatalog.TryGet("codex", out var codex));
        Assert.Equal("1", codex.RemoteSignInExtraEnv!["NO_BROWSER"]);
        Assert.Null(codex.AuthEnvKeysToStrip);
        Assert.Equal(["logout"], codex.CliLogoutArgs);
        Assert.Equal(["login", "status"], codex.CliAuthStatusArgs);
        Assert.Equal(CliAuthStatusMode.ExitAndText, codex.AuthStatusMode);

        Assert.True(BuiltinProviderCatalog.TryGet("antigravity", out var antigravity));
        Assert.Null(antigravity.RemoteSignInExtraEnv);
        Assert.Null(antigravity.CliLogoutArgs);
        Assert.Null(antigravity.CliAuthStatusArgs);
        Assert.Equal(CliAuthStatusMode.None, antigravity.AuthStatusMode);

        Assert.True(BuiltinProviderCatalog.TryGet("muse", out var muse));
        Assert.Null(muse.RemoteSignInExtraEnv);
        Assert.Null(muse.CliLogoutArgs);
        Assert.Null(muse.CliAuthStatusArgs);
        Assert.Equal(CliAuthStatusMode.None, muse.AuthStatusMode);
    }

    [Fact]
    public async Task AdapterLauncher_sign_in_injects_remote_no_browser_only_for_codex_and_strips_remote_vars_for_claude()
    {
        var adapterScript = WriteExecutable("acp-env-probe.sh", """
            #!/bin/sh
            env > "$ENV_CAPTURE_FILE"
            IFS= read -r line || exit 0
            id=$(printf '%s\n' "$line" | sed -n 's/.*"id":[[:space:]]*\([0-9]*\).*/\1/p')
            printf '{"jsonrpc":"2.0","id":%s,"result":{"protocolVersion":2,"authMethods":[]}}\n' "${id:-0}"
            while IFS= read -r _; do :; done
            """);
        var pathValue = Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin";
        var claudeCapture = Path.Combine(_root, "claude.env");
        var codexLocalCapture = Path.Combine(_root, "codex-local.env");
        var codexRemoteCapture = Path.Combine(_root, "codex-remote.env");
        var codexDeviceCapture = Path.Combine(_root, "codex-device.env");

        var claudeDescriptor = new AgentDescriptor("claude", "Claude", adapterScript, [],
            new Dictionary<string, string>
            {
                ["PATH"] = pathValue,
                ["ENV_CAPTURE_FILE"] = claudeCapture,
                ["NO_BROWSER"] = "1",
                ["SSH_CONNECTION"] = "1.2.3.4 22 5.6.7.8 4444",
                ["SSH_CLIENT"] = "1.2.3.4 4444 22",
                ["SSH_TTY"] = "/dev/pts/2",
                ["CLAUDE_CODE_REMOTE"] = "true"
            },
            Cli: "/fake/bin/claude", VendorFamily: "claude");

        var codexLocalDescriptor = new AgentDescriptor("codex", "Codex", adapterScript, [],
            new Dictionary<string, string> { ["PATH"] = pathValue, ["ENV_CAPTURE_FILE"] = codexLocalCapture },
            Cli: "/fake/bin/codex", VendorFamily: "codex");

        var codexRemoteDescriptor = new AgentDescriptor("codex", "Codex", adapterScript, [],
            new Dictionary<string, string> { ["PATH"] = pathValue, ["ENV_CAPTURE_FILE"] = codexRemoteCapture },
            Cli: "/fake/bin/codex", VendorFamily: "codex");

        var checkouts = Path.Combine(_root, "checkouts");
        var localLauncher = new AdapterLauncher([claudeDescriptor, codexLocalDescriptor], checkouts, new DenyPermission(), isRemoteHost: false);
        var remoteLauncher = new AdapterLauncher([claudeDescriptor, codexRemoteDescriptor], checkouts, new DenyPermission(), isRemoteHost: true);

        var capturedRemoteClaude = ConfigTargetIdentity.Capture(remoteLauncher, "claude");
        await using (var remoteClaudeLink = await remoteLauncher.LaunchSignInAsync(
            capturedRemoteClaude.Descriptor, capturedRemoteClaude.Environment, new DenyPermission(), new StageTimes(TimeProvider.System), CancellationToken.None))
        {
            await remoteClaudeLink.Client.InitializeAsync(new("assembly-test", "0.1.0"), true, "claude", CancellationToken.None);
        }

        var capturedLocalCodex = ConfigTargetIdentity.Capture(localLauncher, "codex");
        await using (var localCodexLink = await localLauncher.LaunchSignInAsync(
            capturedLocalCodex.Descriptor, capturedLocalCodex.Environment, new DenyPermission(), new StageTimes(TimeProvider.System), CancellationToken.None))
        {
            await localCodexLink.Client.InitializeAsync(new("assembly-test", "0.1.0"), true, "codex", CancellationToken.None);
        }

        var capturedRemoteCodex = ConfigTargetIdentity.Capture(remoteLauncher, "codex");
        await using (var remoteCodexLink = await remoteLauncher.LaunchSignInAsync(
            capturedRemoteCodex.Descriptor, capturedRemoteCodex.Environment, new DenyPermission(), new StageTimes(TimeProvider.System), CancellationToken.None))
        {
            await remoteCodexLink.Client.InitializeAsync(new("assembly-test", "0.1.0"), true, "codex", CancellationToken.None);
        }

        // Non-remote AdapterLauncher with SignInRunner(preferDeviceMethod: true) must also enter remote sign-in scope for Codex.
        var deviceRunnerDescriptor = new AgentDescriptor("codex", "Codex", adapterScript, [],
            new Dictionary<string, string> { ["PATH"] = pathValue, ["ENV_CAPTURE_FILE"] = codexDeviceCapture },
            Cli: "/fake/bin/codex", VendorFamily: "codex");
        var deviceLauncher = new AdapterLauncher([deviceRunnerDescriptor], checkouts, new DenyPermission(), isRemoteHost: false);
        var capturedDeviceCodex = ConfigTargetIdentity.Capture(deviceLauncher, "codex");
        var deviceRunner = new SignInRunner(new ChallengeBoard(), new UnusedTerminals(), deviceLauncher, _root, TimeProvider.System, TextWriter.Null, preferDeviceMethod: true);
        await using (var deviceSession = await deviceRunner.StartAsync(
            capturedDeviceCodex.Descriptor with { Env = capturedDeviceCodex.Environment }, null, "op-device", CancellationToken.None))
        {
            Assert.Equal(SignInEnd.Refused, await deviceSession.Completion.WaitAsync(Limit));
        }

        var claudeEnv = ParseCapturedEnv(claudeCapture);
        Assert.Equal("/fake/bin/claude", claudeEnv["CLAUDE_CODE_EXECUTABLE"]);
        Assert.False(claudeEnv.ContainsKey("NO_BROWSER"));
        Assert.False(claudeEnv.ContainsKey("SSH_CONNECTION"));
        Assert.False(claudeEnv.ContainsKey("SSH_CLIENT"));
        Assert.False(claudeEnv.ContainsKey("SSH_TTY"));
        Assert.False(claudeEnv.ContainsKey("CLAUDE_CODE_REMOTE"));

        var codexLocalEnv = ParseCapturedEnv(codexLocalCapture);
        Assert.Equal("/fake/bin/codex", codexLocalEnv["CODEX_PATH"]);
        Assert.False(codexLocalEnv.ContainsKey("NO_BROWSER"));

        var codexRemoteEnv = ParseCapturedEnv(codexRemoteCapture);
        Assert.Equal("1", codexRemoteEnv["NO_BROWSER"]);
        Assert.Equal("/fake/bin/codex", codexRemoteEnv["CODEX_PATH"]);

        var codexDeviceEnv = ParseCapturedEnv(codexDeviceCapture);
        Assert.Equal("1", codexDeviceEnv["NO_BROWSER"]);
    }

    [Fact]
    public async Task SharedAdapter_caches_latest_auth_status_and_falls_back_to_cli_status_when_omitted()
    {
        var probeDir = Directory.CreateDirectory(Path.Combine(_root, "probe")).FullName;
        var descriptor = new AgentDescriptor("claude", "Claude", "claude-acp", [], new Dictionary<string, string>(), VendorFamily: "claude");
        var launcher = new ScriptedAuthLauncher(descriptor);
        await using var pool = new SharedAdapter(launcher, "claude", TimeProvider.System, TextWriter.Null);
        var targetId = ConfigTargetIdentity.Of(descriptor, descriptor.Env!);

        // First probe emits _auth/status_update; second probe on the warm adapter omits it and still observes LatestAuthStatus.
        var probe1 = pool.ProbeAsync(descriptor, targetId, probeDir, CancellationToken.None);
        var link = await launcher.NextAsync().WaitAsync(Limit);
        await link.ReplyInitializeAsync(canLogout: true);
        var session1 = await link.ReadAsync("session/new");
        await link.SendAsync("""{"jsonrpc":"2.0","method":"_auth/status_update","params":{"authStatus":{"kind":"none"}}}""");
        await link.ReplyAsync(session1, """{"sessionId":"s1"}""");
        await link.ReplyCloseAsync();
        var result1 = await probe1.WaitAsync(Limit);
        Assert.Equal(AuthState.NeedsSignIn, ProviderFactsClassifier.Classify(descriptor, result1, 1000).Auth);
        Assert.Equal("none", link.Client.LatestAuthStatus?.Kind);
        Assert.Equal(0, launcher.CliAuthChecks);

        var probe2 = pool.ProbeAsync(descriptor, targetId, probeDir, CancellationToken.None);
        var session2 = await link.ReadAsync("session/new");
        await link.ReplyAsync(session2, """{"sessionId":"s2"}""");
        await link.ReplyCloseAsync();
        var result2 = await probe2.WaitAsync(Limit);
        Assert.Equal(1, launcher.LaunchCount);
        Assert.Equal(AuthState.NeedsSignIn, ProviderFactsClassifier.Classify(descriptor, result2, 1001).Auth);
        Assert.Equal(0, launcher.CliAuthChecks);

        // Fresh adapter with NO _auth/status_update consults ICliAuthStatusProvider fallback.
        await pool.RetireCurrentAsync(CancellationToken.None);
        launcher.CliAuthResult = new AuthStatus("none", null);
        var probe3 = pool.ProbeAsync(descriptor, targetId, probeDir, CancellationToken.None);
        var link2 = await launcher.NextAsync().WaitAsync(Limit);
        await link2.ReplyInitializeAsync(canLogout: true);
        var session3 = await link2.ReadAsync("session/new");
        await link2.ReplyAsync(session3, """{"sessionId":"s3"}""");
        await link2.ReplyCloseAsync();
        var result3 = await probe3.WaitAsync(Limit);
        Assert.Equal(1, launcher.CliAuthChecks);
        Assert.Equal(AuthState.NeedsSignIn, ProviderFactsClassifier.Classify(descriptor, result3, 1002).Auth);
    }

    [Fact]
    public async Task CliCommand_check_auth_status_parses_claude_json_codex_exit_text_and_skips_muse()
    {
        var pathValue = Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin";
        var claudeCli = WriteExecutable("fake-claude-status.sh", """
            #!/bin/sh
            if [ "$1" = "auth" ] && [ "$2" = "status" ] && [ "$3" = "--json" ]; then
              printf '%s\n' "$TEST_CLAUDE_JSON"
              exit 0
            fi
            exit 1
            """);
        var codexCli = WriteExecutable("fake-codex-status.sh", """
            #!/bin/sh
            if [ "$1" = "login" ] && [ "$2" = "status" ]; then
              printf '%s\n' "$TEST_CODEX_STDERR" >&2
              exit "${TEST_CODEX_EXIT:-0}"
            fi
            exit 1
            """);

        var claudeDesc = new AgentDescriptor("claude", "Claude", "acp", [], null, Cli: claudeCli, VendorFamily: "claude");
        var loggedOutClaude = await CliCommand.CheckAuthStatusAsync(claudeDesc,
            new Dictionary<string, string> { ["PATH"] = pathValue, ["TEST_CLAUDE_JSON"] = """{"loggedIn":false}""" },
            TimeProvider.System, CancellationToken.None);
        Assert.Equal("none", loggedOutClaude?.Kind);

        var loggedInClaude = await CliCommand.CheckAuthStatusAsync(claudeDesc,
            new Dictionary<string, string> { ["PATH"] = pathValue, ["TEST_CLAUDE_JSON"] = """{"loggedIn":true}""" },
            TimeProvider.System, CancellationToken.None);
        Assert.Equal("account", loggedInClaude?.Kind);

        var codexDesc = new AgentDescriptor("codex", "Codex", "acp", [], null, Cli: codexCli, VendorFamily: "codex");
        var loggedOutCodex = await CliCommand.CheckAuthStatusAsync(codexDesc,
            new Dictionary<string, string> { ["PATH"] = pathValue, ["TEST_CODEX_EXIT"] = "1", ["TEST_CODEX_STDERR"] = "Not logged in" },
            TimeProvider.System, CancellationToken.None);
        Assert.Equal("none", loggedOutCodex?.Kind);

        var loggedInCodex = await CliCommand.CheckAuthStatusAsync(codexDesc,
            new Dictionary<string, string> { ["PATH"] = pathValue, ["TEST_CODEX_EXIT"] = "0", ["TEST_CODEX_STDERR"] = "Logged in using ChatGPT" },
            TimeProvider.System, CancellationToken.None);
        Assert.Equal("account", loggedInCodex?.Kind);

        var usageErrorCodex = await CliCommand.CheckAuthStatusAsync(codexDesc,
            new Dictionary<string, string> { ["PATH"] = pathValue, ["TEST_CODEX_EXIT"] = "2", ["TEST_CODEX_STDERR"] = "error: unknown command 'login'" },
            TimeProvider.System, CancellationToken.None);
        Assert.Null(usageErrorCodex);

        var museDesc = new AgentDescriptor("muse", "Muse", "muse", [], null, Cli: "/nonexistent/muse", VendorFamily: "muse");
        Assert.Null(await CliCommand.CheckAuthStatusAsync(museDesc, new Dictionary<string, string>(), TimeProvider.System, CancellationToken.None));
    }

    [Fact]
    public async Task ProviderSignOutService_runs_acp_and_cli_logout_unlinks_token_symlink_safely_stops_adapter_and_reprobes_engine()
    {
        var pathValue = Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin";
        var fakeHome = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        var claudeConfigDir = Directory.CreateDirectory(Path.Combine(fakeHome, ".claude")).FullName;
        var symlinkTarget = Path.Combine(_root, "preserved-credentials-target.json");
        await File.WriteAllTextAsync(symlinkTarget, "{\"token\":\"keep-target\"}");
        var symlinkPath = Path.Combine(claudeConfigDir, ".credentials.json");
        File.CreateSymbolicLink(symlinkPath, symlinkTarget);

        var cliLogoutLog = Path.Combine(_root, "cli-logout.log");
        var stateFlag = Path.Combine(_root, "logged-out.flag");
        var claudeCli = WriteExecutable("fake-claude-cli.sh", """
            #!/bin/sh
            if [ "$1" = "auth" ] && [ "$2" = "logout" ]; then
              printf '%s\n' "logout" >> "$LOGOUT_LOG"
              : > "$STATE_FLAG"
              exit 0
            fi
            if [ "$1" = "auth" ] && [ "$2" = "status" ] && [ "$3" = "--json" ]; then
              if [ -f "$STATE_FLAG" ]; then
                printf '{"loggedIn":false}\n'
              else
                printf '{"loggedIn":true}\n'
              fi
              exit 0
            fi
            exit 1
            """);

        var descriptor = new AgentDescriptor("claude", "Claude", "fake-claude-acp", [],
            new Dictionary<string, string>
            {
                ["PATH"] = pathValue,
                ["HOME"] = fakeHome,
                ["LOGOUT_LOG"] = cliLogoutLog,
                ["STATE_FLAG"] = stateFlag
            },
            Cli: claudeCli, VendorFamily: "claude");

        var probeFolder = Directory.CreateDirectory(Path.Combine(_root, "probe-dir")).FullName;
        using var core = new EngineFixture();
        var sessions = SessionStore.Open(core.Db, core.Time, Path.Combine(_root, "checkouts"));
        var rows = RowStore.Open(core.Db);
        using var hub = new LiveHub(rows);
        await using var work = new BackgroundWork(core.Time, TextWriter.Null);
        var launcher = new ScriptedAuthLauncher(descriptor) { UseRealCliAuthStatus = true };
        await using var hosts = new SessionRegistry(hub, sessions, launcher, core.Time, TextWriter.Null, work);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runtime = EngineRuntime.Start(core.Db, new Topics(), core.Time, core.Limits, effectsReady: ready.Task,
            isConfiguredProvider: (provider, account) => provider == "claude" && account == "",
            effectsFactory: rt => new EffectRouter(new AdapterEffects(core.Db, hosts, sessions, rows))
                .Add("probe_provider", new ProviderEffects(core.Db, new(hosts, probeFolder, core.Time), launcher, rt, core.Time)));

        // Seed signed_in provider with a warm adapter cached in SessionRegistry.
        var capturedWarm = ConfigTargetIdentity.Capture(launcher, "claude");
        var seedWarm = ((IProviderAdapters)hosts).ProbeAsync(
            capturedWarm.Descriptor with { Env = capturedWarm.Environment },
            capturedWarm.TargetId,
            probeFolder,
            CancellationToken.None);
        var warmLink = await launcher.NextAsync().WaitAsync(Limit);
        await warmLink.ReplyInitializeAsync(canLogout: true);
        await warmLink.ReplyAsync(await warmLink.ReadAsync("session/new"), """{"sessionId":"warm"}""");
        await warmLink.ReplyCloseAsync();
        await seedWarm.WaitAsync(Limit);
        Assert.False(warmLink.Disposed);

        ((IEngineRuntime)runtime).Write(scope =>
        {
            Assert.True(runtime.Commands.Apply(scope, new(Guid.NewGuid(), runtime.Machine, new(ActorKind.Window, "owner"), "op-login", 0, 0, 1000),
                new StartSignIn("claude", "", null, null)).Applied);
            Assert.True(runtime.Commands.Apply(scope, new(Guid.NewGuid(), runtime.Machine, new(ActorKind.System, "engine.worker"), "begin_sign_in/op-login", 0, 0, 1001),
                new ClaimEffect()).Applied);
            var receipt = new EffectReceipt(EffectDisposition.Confirmed,
                JsonSerializer.SerializeToElement(new SignInEffectData("op-login", "started"), EngineJson.Default.SignInEffectData), null);
            Assert.True(runtime.Commands.Apply(scope, new(Guid.NewGuid(), runtime.Machine, new(ActorKind.System, "engine.worker"), "begin_sign_in/op-login", 1, 0, 1002),
                new CompleteEffect(receipt)).Applied);
            return 0;
        });
        var sink = new EngineAuthSink(runtime, core.Time);
        var binding = new SignInAttemptBinding("op-login", "claude/", "begin_sign_in/op-login", 1);
        Assert.True(sink.Progress(binding, "finishing", null).Applied);
        Assert.True(sink.Progress(binding, "signed_in", null).Applied);

        // Start runtime effects processing, then sign out through ProviderSignOutService.
        var signOutService = new ProviderSignOutService(launcher, hosts, runtime, core.Time, userHome: fakeHome);
        var acpLogoutCalled = false;
        var signOutTask = signOutService.SignOutAsync("claude/", CancellationToken.None);

        // Serve ACP logout link launched by ProviderSignOutService.TryAcpLogoutAsync
        var signOutLink = await launcher.NextAsync().WaitAsync(Limit);
        await signOutLink.ReplyInitializeAsync(canLogout: true);
        var logoutReq = await signOutLink.ReadAsync("auth/logout");
        acpLogoutCalled = true;
        await signOutLink.ReplyAsync(logoutReq, "{}");

        await signOutTask.WaitAsync(Limit);
        Assert.True(warmLink.Disposed);
        Assert.Equal("checking", core.Text("SELECT auth_state FROM engine_provider WHERE id='claude/'"));

        // Release Engine effects so the CheckProvider enqueued by SignOutAsync re-probes via CliCommand -> needs_sign_in.
        ready.TrySetResult();

        var reprobeLink = await launcher.NextAsync().WaitAsync(Limit);
        await reprobeLink.ReplyInitializeAsync(canLogout: true);
        await reprobeLink.ReplyAsync(await reprobeLink.ReadAsync("session/new"), """{"sessionId":"reprobe"}""");
        await reprobeLink.ReplyCloseAsync();

        var deadline = DateTime.UtcNow.Add(Limit);
        while (DateTime.UtcNow < deadline && core.Text("SELECT auth_state FROM engine_provider WHERE id='claude/'") != "needs_sign_in")
            await Task.Delay(20);

        Assert.True(acpLogoutCalled);
        Assert.True(warmLink.Disposed);
        Assert.False(File.Exists(symlinkPath));
        Assert.True(File.Exists(symlinkTarget));
        Assert.Equal("{\"token\":\"keep-target\"}", await File.ReadAllTextAsync(symlinkTarget));
        Assert.Equal("logout", (await File.ReadAllTextAsync(cliLogoutLog)).Trim());
        Assert.Equal("needs_sign_in", core.Text("SELECT auth_state FROM engine_provider WHERE id='claude/'"));
    }

    [Fact]
    public async Task ProviderSignOutService_with_explicit_CODEX_HOME_only_deletes_selected_account_credentials()
    {
        if (OperatingSystem.IsWindows()) return;

        var fakeHome = Directory.CreateDirectory(Path.Combine(_root, "home-codex-multi")).FullName;
        var defaultCodexDir = Directory.CreateDirectory(Path.Combine(fakeHome, ".codex")).FullName;
        var workCodexDir = Directory.CreateDirectory(Path.Combine(fakeHome, "work-codex")).FullName;

        var defaultAuth = Path.Combine(defaultCodexDir, "auth.json");
        var workAuth = Path.Combine(workCodexDir, "auth.json");
        await File.WriteAllTextAsync(defaultAuth, "{\"account\":\"default\"}");
        await File.WriteAllTextAsync(workAuth, "{\"account\":\"work\"}");

        var fakeCodex = WriteExecutable("fake-codex-multi.sh", "#!/bin/sh\nexit 0\n");

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin",
            ["HOME"] = fakeHome,
            ["CODEX_HOME"] = workCodexDir
        };
        var descriptor = new AgentDescriptor("codex", "Codex", "codex-acp", [], env, Cli: fakeCodex, VendorFamily: "codex");
        var account = AccountContext.Of(descriptor, k => env.GetValueOrDefault(k));
        var targetId = $"codex/{account}";

        var probeFolder = Directory.CreateDirectory(Path.Combine(_root, "probe-codex-multi")).FullName;
        using var core = new EngineFixture();
        var sessions = SessionStore.Open(core.Db, core.Time, Path.Combine(_root, "checkouts-codex-multi"));
        var rows = RowStore.Open(core.Db);
        using var hub = new LiveHub(rows);
        await using var work = new BackgroundWork(core.Time, TextWriter.Null);
        var launcher = new ScriptedAuthLauncher(descriptor);
        await using var hosts = new SessionRegistry(hub, sessions, launcher, core.Time, TextWriter.Null, work);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runtime = EngineRuntime.Start(core.Db, new Topics(), core.Time, core.Limits, effectsReady: ready.Task,
            isConfiguredProvider: (provider, acct) => provider == "codex" && acct == account,
            effectsFactory: rt => new EffectRouter(new AdapterEffects(core.Db, hosts, sessions, rows))
                .Add("probe_provider", new ProviderEffects(core.Db, new(hosts, probeFolder, core.Time), launcher, rt, core.Time)));

        var signOutService = new ProviderSignOutService(launcher, hosts, runtime, core.Time, userHome: fakeHome);
        var signOutTask = signOutService.SignOutAsync(targetId, CancellationToken.None);

        var signOutLink = await launcher.NextAsync().WaitAsync(Limit);
        await signOutLink.ReplyInitializeAsync(canLogout: false);
        await signOutTask.WaitAsync(Limit);

        Assert.False(File.Exists(workAuth), "Selected CODEX_HOME auth.json must be deleted on sign-out.");
        Assert.True(File.Exists(defaultAuth), "Default ~/.codex/auth.json must stay untouched when CODEX_HOME points to another account.");
        Assert.Equal("{\"account\":\"default\"}", await File.ReadAllTextAsync(defaultAuth));
    }

    private string WriteExecutable(string name, string content)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, content.TrimStart('\r', '\n').ReplaceLineEndings("\n"));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static Dictionary<string, string> ParseCapturedEnv(string path)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadAllLines(path))
        {
            var idx = line.IndexOf('=');
            if (idx > 0) map[line[..idx]] = line[(idx + 1)..];
        }
        return map;
    }

    public ValueTask DisposeAsync()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        return ValueTask.CompletedTask;
    }

    private sealed class DenyPermission : IPermissionPolicy
    {
        public Task<PermissionOutcome> DecideAsync(RequestPermissionRequest request, CancellationToken ct) =>
            Task.FromResult(PermissionOutcome.Cancelled);
    }

    private sealed class UnusedTerminals : IProgramTerminals
    {
        public Task<ProgramTerminal> StartProgramAsync(ProgramStart start, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<ReadOnlyMemory<byte>> OutputAsync(string terminal, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> ExitedAsync(string terminal, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask WriteAsync(string terminal, ReadOnlyMemory<byte> data, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask CloseAsync(string terminal, CancellationToken ct) => ValueTask.CompletedTask;
    }

    private sealed class ScriptedAuthLauncher(AgentDescriptor descriptor) : IAgentLauncher, ICliAuthStatusProvider
    {
        private readonly Channel<ScriptedLink> _links = Channel.CreateUnbounded<ScriptedLink>();
        public int LaunchCount { get; private set; }
        public int CliAuthChecks { get; private set; }
        public AuthStatus? CliAuthResult { get; set; }
        public bool UseRealCliAuthStatus { get; init; }
        public IReadOnlyList<AgentDescriptor> Agents => [descriptor];
        public bool CanRunTerminalAuthentication => false;
        public void ValidateFolder(string folder) { }
        public Task<ScriptedLink> NextAsync() => _links.Reader.ReadAsync().AsTask();

        public Task<IAgentLink> LaunchConfiguredAsync(AgentDescriptor d, IReadOnlyDictionary<string, string> env, StageTimes stages, CancellationToken ct) =>
            OpenLinkAsync();
        public Task<IAgentLink> LaunchSignInAsync(AgentDescriptor d, IReadOnlyDictionary<string, string> env, IPermissionPolicy policy, StageTimes stages, CancellationToken ct) =>
            OpenLinkAsync();
        public Task<IAgentLink> LaunchAsync(string agentId, StageTimes stages, CancellationToken ct) => OpenLinkAsync();

        public Task<AuthStatus?> CheckCliAuthStatusAsync(AgentDescriptor d, IReadOnlyDictionary<string, string> environment, CancellationToken ct)
        {
            CliAuthChecks++;
            return UseRealCliAuthStatus
                ? CliCommand.CheckAuthStatusAsync(d, environment, TimeProvider.System, ct)
                : Task.FromResult(CliAuthResult);
        }

        private Task<IAgentLink> OpenLinkAsync()
        {
            LaunchCount++;
            var link = new ScriptedLink();
            _links.Writer.TryWrite(link);
            return Task.FromResult<IAgentLink>(link);
        }
    }

    private sealed class ScriptedLink : IAgentLink
    {
        private readonly FakeAgent _agent = new();
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AcpClient Client { get; }
        public Task Exited => _exited.Task;
        public bool Disposed { get; private set; }

        public ScriptedLink() =>
            Client = new(_agent.ClientReads, _agent.ClientWrites, new DenyPermission(), TranscriptLog.Discard());

        public Task<JsonElement> ReadAsync(string expectedMethod) => _agent.ReadAsync(expectedMethod);
        public Task SendAsync(string json) => _agent.SendAsync(json);
        public Task ReplyAsync(JsonElement req, string resultJson) => _agent.ReplyAsync(req, resultJson);

        public async Task ReplyInitializeAsync(bool canLogout)
        {
            var req = await _agent.ReadAsync("initialize");
            var authCaps = canLogout ? """{"auth":{"logout":{}}}""" : "{}";
            await _agent.ReplyAsync(req, $$"""{"protocolVersion":2,"capabilities":{{authCaps}},"authMethods":[]}""");
        }

        public async Task ReplyCloseAsync()
        {
            var req = await _agent.ReadAsync("session/close");
            await _agent.ReplyAsync(req, "{}");
        }

        public async ValueTask DisposeAsync()
        {
            if (Disposed) return;
            Disposed = true;
            _exited.TrySetResult();
            _agent.CloseOutput();
            await Client.DisposeAsync();
        }
    }
}
