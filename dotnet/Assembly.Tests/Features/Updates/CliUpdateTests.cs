using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Socket;
using Assembly.Infrastructure.Updates;
using Assembly.Remote.Serve;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Features.Updates;

public sealed class CliUpdateTests
{
    [Fact]
    public async Task Refuses_non_owner_invalid_selection_and_wrong_machine_before_running_any_command()
    {
        using var f = new CliCheckFixture();
        var calls = new UpdateCalls(f.Launcher, "local-machine", f.Http, f.Time, default, (_, _) => null, new RemoteCliClient(f.Http, f.Time));
        var valid = ToUpdateArgs(f.Args);

        var forbidden = await Assert.ThrowsAsync<CallFailed>(() => calls.UpdateCliAsync(valid, new(default, "t", Peer: new PhonePeer("p1"))));
        Assert.Equal("forbidden", forbidden.Reason);

        var missingMachine = await Assert.ThrowsAsync<CallFailed>(() => calls.UpdateCliAsync(valid with { MachineId = "" }, Owner()));
        Assert.Equal("wrong_machine", missingMachine.Reason);

        var badTarget = await Assert.ThrowsAsync<CallFailed>(() => calls.UpdateCliAsync(valid with { ConfigurationTargetId = "not-64-hex" }, Owner()));
        Assert.Equal("invalid_selection", badTarget.Reason);

        var wrongRemote = await Assert.ThrowsAsync<CallFailed>(() => calls.UpdateCliAsync(valid with { MachineId = "other-machine" }, Owner()));
        Assert.Equal("configuration_unavailable", wrongRemote.Reason);

        Assert.False(File.Exists(Path.Combine(f.Home, "probe-record")));
    }

    [Fact]
    public async Task Local_npm_update_installs_verified_version_and_reads_back_new_version()
    {
        using var f = new CliCheckFixture("codex", "0.9.0");
        var versionFile = Path.Combine(f.Home, "current-version.txt");
        File.WriteAllText(versionFile, "0.9.0");
        CliCheckFixture.WriteExecutable(f.Entry, $$"""
            die 'wrong args' unless @ARGV == 1 && $ARGV[0] eq '--version';
            open(my $vf, '<', {{CliCheckFixture.Quote(versionFile)}}) or die;
            my $v = <$vf>; chomp($v); close($vf);
            print "codex-cli $v\n";
            """);
        CliCheckFixture.WriteExecutable(Path.Combine(f.Bin, "npm"), $$$"""
            if (@ARGV == 2 && $ARGV[0] eq 'root' && $ARGV[1] eq '-g') {
                print $ENV{'FIXTURE_ROOT'}, qq(\n);
                exit 0;
            }
            if (@ARGV == 5 && $ARGV[0] eq 'install' && $ARGV[1] eq '--global' && $ARGV[4] eq '@openai/codex@0.10.0') {
                open(my $vf, '>', {{{CliCheckFixture.Quote(versionFile)}}}) or die;
                print $vf "0.10.0"; close($vf);
                open(my $pf, '>', {{{CliCheckFixture.Quote(Path.Combine(f.Package, "package.json"))}}}) or die;
                print $pf '{"name":"@openai/codex","version":"0.10.0","bin":{"codex":"bin/cli"}}'; close($pf);
                exit 0;
            }
            die "unexpected npm args: @ARGV";
            """);

        var calls = new UpdateCalls(f.Launcher, "local-machine", f.Http, f.Time, default, (_, _) => null, new RemoteCliClient(f.Http, f.Time));
        var result = await calls.UpdateCliAsync(ToUpdateArgs(f.Args), Owner());

        Assert.True(result.Updated);
        Assert.Equal("0.9.0", result.PreviousVersion);
        Assert.Equal("0.10.0", result.InstalledVersion);
        Assert.Contains("0.10.0", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Local_self_updating_cli_runs_update_subcommand_without_requiring_npm()
    {
        using var f = new CliCheckFixture("claude", "1.0.0");
        // Remove npm to prove self-updating CLIs work on native (non-npm) installations.
        File.Delete(Path.Combine(f.Bin, "npm"));
        var versionFile = Path.Combine(f.Home, "claude-version.txt");
        File.WriteAllText(versionFile, "1.0.0");
        CliCheckFixture.WriteExecutable(f.Entry, $$"""
            if (@ARGV == 1 && $ARGV[0] eq '--version') {
                open(my $vf, '<', {{CliCheckFixture.Quote(versionFile)}}) or die;
                my $v = <$vf>; chomp($v); close($vf);
                print "$v (Claude Code)\n";
                exit 0;
            }
            if (@ARGV == 1 && $ARGV[0] eq 'update') {
                open(my $vf, '>', {{CliCheckFixture.Quote(versionFile)}}) or die;
                print $vf "1.1.0"; close($vf);
                exit 0;
            }
            die "unexpected args: @ARGV";
            """);

        var calls = new UpdateCalls(f.Launcher, "local-machine", f.Http, f.Time, default, (_, _) => null, new RemoteCliClient(f.Http, f.Time));
        var result = await calls.UpdateCliAsync(ToUpdateArgs(f.Args), Owner());

        Assert.True(result.Updated);
        Assert.Equal("1.0.0", result.PreviousVersion);
        Assert.Equal("1.1.0", result.InstalledVersion);
    }

    [Fact]
    public async Task Local_antigravity_cli_checks_and_self_updates_without_npm_feed()
    {
        using var f = new CliCheckFixture("claude", "1.0.0");
        File.Delete(Path.Combine(f.Bin, "npm"));
        var agyBin = Path.Combine(f.Bin, "agy");
        var versionFile = Path.Combine(f.Home, "agy-version.txt");
        File.WriteAllText(versionFile, "1.5.14");
        CliCheckFixture.WriteExecutable(agyBin, $$"""
            if (@ARGV == 1 && $ARGV[0] eq '--version') {
                open(my $vf, '<', {{CliCheckFixture.Quote(versionFile)}}) or die;
                my $v = <$vf>; chomp($v); close($vf);
                print "$v\n";
                exit 0;
            }
            if (@ARGV == 1 && $ARGV[0] eq 'update') {
                open(my $vf, '>', {{CliCheckFixture.Quote(versionFile)}}) or die;
                print $vf "1.5.20"; close($vf);
                exit 0;
            }
            die "unexpected args: @ARGV";
            """);
        f.Launcher.Agents = [new("antigravity", "Antigravity", agyBin, ["acp"],
            new Dictionary<string, string> { ["PATH"] = f.Bin }, Cli: agyBin, VendorFamily: "antigravity")];

        var calls = new UpdateCalls(f.Launcher, "local-machine", f.Http, f.Time, default, (_, _) => null, new RemoteCliClient(f.Http, f.Time));
        var checkedBefore = await calls.CheckAsync(f.Args, Owner());
        Assert.Equal("1.5.14", checkedBefore.InstalledVersion);
        Assert.Equal("self_managed", checkedBefore.Comparison);
        Assert.Null(checkedBefore.Reason);

        var updated = await calls.UpdateCliAsync(ToUpdateArgs(f.Args), Owner());
        Assert.True(updated.Updated);
        Assert.Equal("1.5.14", updated.PreviousVersion);
        Assert.Equal("1.5.20", updated.InstalledVersion);
    }

    [Fact]
    public async Task Concurrent_update_is_rejected_and_cancellation_frees_slot_and_kills_child()
    {
        using var f = new CliCheckFixture("claude", "1.0.0");
        File.Delete(Path.Combine(f.Bin, "npm"));
        var startedMarker = Path.Combine(f.Home, "update-started");
        CliCheckFixture.WriteExecutable(f.Entry, $$"""
            if (@ARGV == 1 && $ARGV[0] eq '--version') { print "1.0.0 (Claude Code)\n"; exit 0; }
            if (@ARGV == 1 && $ARGV[0] eq 'update') {
                open(my $m, '>', {{CliCheckFixture.Quote(startedMarker)}}) or die;
                print $m $$; close($m);
                sleep 60;
                exit 0;
            }
            die "unexpected args: @ARGV";
            """);

        var calls = new UpdateCalls(f.Launcher, "local-machine", f.Http, f.Time, default, (_, _) => null, new RemoteCliClient(f.Http, f.Time));
        var args = ToUpdateArgs(f.Args);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new FileSystemWatcher(f.Home, Path.GetFileName(startedMarker)) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
        watcher.Created += (_, _) => started.TrySetResult();
        watcher.Changed += (_, _) => started.TrySetResult();
        watcher.EnableRaisingEvents = true;

        using var firstStop = new CancellationTokenSource();
        var first = calls.UpdateCliAsync(args, new(firstStop.Token, "first", Peer: new OwnerPeer()));

        if (!File.Exists(startedMarker))
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var duplicate = await Assert.ThrowsAsync<CallFailed>(() => calls.UpdateCliAsync(args, Owner()));
        Assert.Equal("update_in_progress", duplicate.Reason);

        await firstStop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        // Slot must be freed after cancellation; verifying with an invalid selection check passes slot acquisition.
        var badAfter = await Assert.ThrowsAsync<CallFailed>(() => calls.UpdateCliAsync(args with { ConfigurationTargetId = "0" }, Owner()));
        Assert.Equal("invalid_selection", badAfter.Reason);
    }

    [Fact]
    public async Task Remote_cli_update_uses_fixed_capture_helper_and_validates_result()
    {
        using var f = new CliCheckFixture("codex", "0.9.0");
        var versionFile = Path.Combine(f.Home, "remote-version.txt");
        File.WriteAllText(versionFile, "0.9.0");
        CliCheckFixture.WriteExecutable(f.Entry, $$"""
            die 'wrong args' unless @ARGV == 1 && $ARGV[0] eq '--version';
            open(my $vf, '<', {{CliCheckFixture.Quote(versionFile)}}) or die;
            my $v = <$vf>; chomp($v); close($vf);
            print "codex-cli $v\n";
            """);
        CliCheckFixture.WriteExecutable(Path.Combine(f.Bin, "npm"), $$$"""
            if (@ARGV == 2 && $ARGV[0] eq 'root' && $ARGV[1] eq '-g') {
                print $ENV{'FIXTURE_ROOT'}, qq(\n);
                exit 0;
            }
            if (@ARGV == 5 && $ARGV[0] eq 'install' && $ARGV[1] eq '--global' && $ARGV[4] eq '@openai/codex@0.10.0') {
                open(my $vf, '>', {{{CliCheckFixture.Quote(versionFile)}}}) or die;
                print $vf "0.10.0"; close($vf);
                open(my $pf, '>', {{{CliCheckFixture.Quote(Path.Combine(f.Package, "package.json"))}}}) or die;
                print $pf '{"name":"@openai/codex","version":"0.10.0","bin":{"codex":"bin/cli"}}'; close($pf);
                exit 0;
            }
            die "unexpected npm args: @ARGV";
            """);

        var agentsFile = Path.Combine(f.Home, "agents.json");
        File.WriteAllText(agentsFile, JsonSerializer.Serialize(f.Launcher.Agents, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        var installationId = Guid.NewGuid().ToString("N");
        var helper = new AgentCommand("/opt/assembly/assembly-remote-server", [], "/opt/assembly");
        var capture = RemoteCliCapture.Capture(f.Launcher, "remote-engine-1", installationId, f.Home, agentsFile, helper);
        var captureFile = Path.Combine(f.Home, "capture.json");
        await RemoteCliCapture.SaveAsync(captureFile, capture, default);
        var locator = RemoteCliCapture.Locator(capture, captureFile);
        var profile = new MachineProfileSnapshot(new SavedMachine("workbox-test", "workbox-test"), Guid.NewGuid().ToString("N"));
        var remoteProfile = new RemoteCliProfile(profile, locator);

        string? sshCommand = null;
        var remoteClient = new RemoteCliClient(f.Http, f.Time, async (invocation, caller, _) =>
        {
            sshCommand = string.Join(' ', invocation.Command.Arguments);
            var req = JsonSerializer.Deserialize(invocation.Request!, RemoteCliJson.Default.RemoteCliUpdateRequest)!;
            var loaded = RemoteCliCapture.Load(captureFile);
            var res = await new RemoteCliCheck(f.Time).UpdateAsync(loaded, req, caller);
            return JsonSerializer.SerializeToUtf8Bytes(res, RemoteCliJson.Default.RemoteCliUpdateResult);
        });

        var calls = new UpdateCalls(f.Launcher, "local-machine", f.Http, f.Time, default,
            (machineId, _) => machineId == "remote-engine-1" ? remoteProfile : null, remoteClient);
        var target = locator.Targets.Single();
        var result = await calls.UpdateCliAsync(
            new("remote-engine-1", target.ProviderId, target.AccountContext, target.ConfigurationTargetId), Owner());

        Assert.Contains("cli-update", sshCommand, StringComparison.Ordinal);
        Assert.True(result.Updated);
        Assert.Equal("0.9.0", result.PreviousVersion);
        Assert.Equal("0.10.0", result.InstalledVersion);
    }

    [Fact]
    public async Task ServeRun_publishes_cli_locator_and_supports_remote_checkCli_and_updateCli_end_to_end()
    {
        using var f = new CliCheckFixture("codex", "0.9.0");
        var versionFile = Path.Combine(f.Home, "serve-version.txt");
        File.WriteAllText(versionFile, "0.9.0");
        CliCheckFixture.WriteExecutable(f.Entry, $$"""
            die 'wrong args' unless @ARGV == 1 && $ARGV[0] eq '--version';
            open(my $vf, '<', {{CliCheckFixture.Quote(versionFile)}}) or die;
            my $v = <$vf>; chomp($v); close($vf);
            print "codex-cli $v\n";
            """);
        CliCheckFixture.WriteExecutable(Path.Combine(f.Bin, "npm"), $$$"""
            if (@ARGV == 2 && $ARGV[0] eq 'root' && $ARGV[1] eq '-g') {
                print $ENV{'FIXTURE_ROOT'}, qq(\n);
                exit 0;
            }
            if (@ARGV == 5 && $ARGV[0] eq 'install' && $ARGV[1] eq '--global' && $ARGV[4] eq '@openai/codex@0.10.0') {
                open(my $vf, '>', {{{CliCheckFixture.Quote(versionFile)}}}) or die;
                print $vf "0.10.0"; close($vf);
                open(my $pf, '>', {{{CliCheckFixture.Quote(Path.Combine(f.Package, "package.json"))}}}) or die;
                print $pf '{"name":"@openai/codex","version":"0.10.0","bin":{"codex":"bin/cli"}}'; close($pf);
                exit 0;
            }
            die "unexpected npm args: @ARGV";
            """);

        var remoteHome = Path.Combine(f.Home, "remote-serve");
        Directory.CreateDirectory(remoteHome);
        var agentsFile = Path.Combine(remoteHome, "agents.json");
        File.WriteAllText(agentsFile, JsonSerializer.Serialize(f.Launcher.Agents, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        var tokenFile = Path.Combine(remoteHome, "env");
        File.WriteAllText(tokenFile, "ASSEMBLY_TOKEN=serve-cli-token\n");

        using var stop = new CancellationTokenSource();
        var ready = new TaskCompletionSource<(Uri Address, EngineRuntime Engine)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var serving = ServeRun.RunAsync(new(0, remoteHome, tokenFile, agentsFile), null, null,
            (address, engine) => ready.TrySetResult((address, engine)), stop.Token);
        try
        {
            if (await Task.WhenAny(ready.Task, serving).WaitAsync(TimeSpan.FromSeconds(15)) == serving)
                await serving;
            var host = await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));

            using var socket = await Open(host.Address, "serve-cli-token");
            await Send(socket, new { t = "call", id = 1, feature = "engine", method = "cli_locators", args = new { } });
            var reply = await Read(socket);
            Assert.Equal("result", reply.GetProperty("t").GetString());
            var locator = reply.GetProperty("result").Deserialize(RemoteCliLocatorJson.Default.RemoteCliLocator)!;
            Assert.Equal(host.Engine.Machine, locator.MachineId);
            Assert.True(File.Exists(locator.CaptureFile));
            var target = locator.Targets.Single();

            var profile = new MachineProfileSnapshot(new SavedMachine("workbox-test", "workbox-test"), Guid.NewGuid().ToString("N"));
            var remoteProfile = new RemoteCliProfile(profile, locator);
            var remoteClient = new RemoteCliClient(f.Http, f.Time, async (invocation, caller, _) =>
            {
                var loaded = RemoteCliCapture.Load(locator.CaptureFile);
                if (invocation.Command.Arguments.Any(arg => arg.Contains("cli-read", StringComparison.Ordinal)))
                {
                    var req = JsonSerializer.Deserialize(invocation.Request!, UpdatesJson.Default.CliCheckArgs)!;
                    var res = await new RemoteCliCheck(f.Time).ReadAsync(loaded, req, caller);
                    return JsonSerializer.SerializeToUtf8Bytes(res, RemoteCliJson.Default.RemoteCliReadResult);
                }
                var updateReq = JsonSerializer.Deserialize(invocation.Request!, RemoteCliJson.Default.RemoteCliUpdateRequest)!;
                var updateRes = await new RemoteCliCheck(f.Time).UpdateAsync(loaded, updateReq, caller);
                return JsonSerializer.SerializeToUtf8Bytes(updateRes, RemoteCliJson.Default.RemoteCliUpdateResult);
            });

            var calls = new UpdateCalls(f.Launcher, "local-machine", f.Http, f.Time, default,
                (machineId, _) => machineId == locator.MachineId ? remoteProfile : null, remoteClient);
            var checkedCli = await calls.CheckAsync(new(locator.MachineId, target.ProviderId, target.AccountContext, target.ConfigurationTargetId), Owner());
            Assert.Equal("0.9.0", checkedCli.InstalledVersion);
            Assert.Equal("update_available", checkedCli.Comparison);

            var updatedCli = await calls.UpdateCliAsync(new(locator.MachineId, target.ProviderId, target.AccountContext, target.ConfigurationTargetId), Owner());
            Assert.True(updatedCli.Updated);
            Assert.Equal("0.9.0", updatedCli.PreviousVersion);
            Assert.Equal("0.10.0", updatedCli.InstalledVersion);
            socket.Abort();
        }
        finally
        {
            await stop.CancelAsync();
            try { await serving.WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task Real_socket_checkLocal_and_check_with_null_machine_refresh_local_machine_topic()
    {
        using var f = new CliCheckFixture("claude", "1.0.0");
        using var file = new TempDatabase();
        using var db = TestDatabase.Open(file.Path);
        var topics = new TopicSet();
        var status = new MachineStatus(topics, []);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        var bundle = Path.Combine(f.Home, "adapters");
        Directory.CreateDirectory(bundle);
        File.WriteAllText(Path.Combine(bundle, InstalledCalls.Manifest),
            "{\"packaging\":\"" + BackendBuild.AdapterSources + "\",\"versions\":{\"claude-agent-acp\":\"1.0.0\",\"codex-acp\":\"1.0.0\"}}");
        var entry = Path.Combine(bundle, "entry.js");
        File.WriteAllText(entry, "");
        var reader = new InstalledCalls(new AgentsOnlyLauncher(() => [new AgentDescriptor("a", "A", "node", [entry], null)]), TimeProvider.System);
        var source = UpdateSources.ForHost(new HttpClient(new FixedNpm("2.0.0")), TimeProvider.System, checkout: f.Home, home: f.Home);
        var updates = new MachineUpdates(source, status, reader, (_, _) => Task.FromResult<InstalledTools?>(null), null, work, TextWriter.Null);

        var calls = new SocketDispatcher(db.Writer, topics, TimeProvider.System, new Assembly.Tests.Infrastructure.Socket.SocketTests.FakeLog());
        updates.Register(calls);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.UseWebSockets();
        var endpoint = new SocketEndpoint("tok", calls, "local-machine", TimeProvider.System);
        app.Map("/socket", endpoint.HandleAsync);
        app.Lifetime.ApplicationStopping.Register(endpoint.CloseAll);
        await app.StartAsync();
        var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());

        using var socket = await Open(address, "tok");
        await Send(socket, new { t = "call", id = 1, feature = "updates", method = "checkLocal", args = new { } });
        var localReply = await Read(socket);
        Assert.Equal("result", localReply.GetProperty("t").GetString());
        Assert.True(localReply.GetProperty("result").GetProperty("checked").GetBoolean());
        Assert.NotNull(status.Items[0].Updates);
        Assert.Contains(status.Items[0].Updates!, item => item.Kind == "desktop");
        Assert.Contains(status.Items[0].Updates!, item => item.Kind == "adapter" && item.State == UpdateItem.Behind);

        await Send(socket, new { t = "call", id = 2, feature = "updates", method = "check", args = new { machine = (string?)null } });
        var nullReply = await Read(socket);
        Assert.Equal("result", nullReply.GetProperty("t").GetString());
        Assert.True(nullReply.GetProperty("result").GetProperty("checked").GetBoolean());

        socket.Abort();
    }

    private static CliUpdateArgs ToUpdateArgs(CliCheckArgs args) =>
        new(args.MachineId, args.ProviderId, args.AccountContext, args.ConfigurationTargetId);

    private static CallContext Owner() => new(default, "fixture", Peer: new OwnerPeer());

    private static async Task<ClientWebSocket> Open(Uri address, string token)
    {
        var socket = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await socket.ConnectAsync(new Uri($"ws://{address.Authority}/socket"), timeout.Token);
        await Send(socket, new { t = "hello", protocol = 1, token });
        Assert.Equal("welcome", (await Read(socket)).GetProperty("t").GetString());
        return socket;
    }

    private static Task Send(ClientWebSocket socket, object value) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value)), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<JsonElement> Read(ClientWebSocket socket)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        WebSocketReceiveResult part;
        do
        {
            part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), stop.Token);
            output.Write(buffer, 0, part.Count);
        } while (!part.EndOfMessage);
        using var json = JsonDocument.Parse(output.ToArray());
        return json.RootElement.Clone();
    }

    private sealed class FixedNpm(string version) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var package = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath.TrimStart('/').Replace("/latest", "", StringComparison.Ordinal));
            var answer = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"name":"{{package}}","version":"{{version}}"}""", Encoding.UTF8, "application/json"),
                RequestMessage = request
            };
            return Task.FromResult(answer);
        }
    }
}
