using System.Text.Json;
using Assembly.Application.Features.Workflows;
using Assembly.Application.Features.Workflows.Contracts;
using Assembly.Desktop.Serve;
using Assembly.Engine;
using Assembly.Engine.Contracts;
using Assembly.Engine.Effects;
using Assembly.Engine.Messages;
using Assembly.Engine.Sessions;
using Assembly.Engine.Workflows.Runs;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Engine.Relays;
using Assembly.Tests.Features.Chat.Sessions;
using Assembly.Tests.Infrastructure.Http;
using Assembly.Tests.Infrastructure.Remote;

namespace Assembly.Tests.Integration;

/// <summary>
/// Kind 3 end-to-end flow: parent session -&gt; MCP <c>start_session</c> helper +
/// <c>agents/readChildTranscript</c>, workflow run create/pause/resume/decide/complete,
/// Build Board updates, and cross-machine message relay delivery via <see cref="TwoHosts"/>.
/// </summary>
public sealed class AgentsHelpersWorkflowsFlowTests
{
    private const string Token = "integration-agents-wf-token";

    [Fact]
    public async Task Parent_spawns_helper_via_MCP_reads_child_transcript_drives_workflow_and_updates_board()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-int-agents-wf-");
        try
        {
            var home = Path.Combine(temp.FullName, "home");
            var repo = Path.Combine(temp.FullName, "repo");
            Directory.CreateDirectory(home);
            await IntegrationSocket.InitGitRepoAsync(repo);
            Directory.CreateDirectory(Path.Combine(repo, ".assembly", "workflows"));
            await File.WriteAllTextAsync(
                Path.Combine(repo, ".assembly", "workflows", "gate.yml"),
                "name: Gate Flow\nsteps:\n  approve:\n    gate:\n      prompt: Ship it?\n");

            var launcher = new FakeLauncher();
            EngineRuntime? engine = null;
            await using var backend = await DesktopBackend.StartAsync(home, Token, port: 0, launcher, TextWriter.Null,
                engineStarted: runtime => engine = runtime);
            using var control = await IntegrationSocket.ConnectAsync(backend.Address, "/socket", Token);
            using var bulk = await IntegrationSocket.ConnectAsync(backend.Address, "/socket/bulk", Token);
            using var http = new HttpClient { BaseAddress = backend.Address };

            // 1. Add project, create parent session, and start a turn to obtain its live MCP bearer token.
            var added = await IntegrationSocket.CallAsync(control, 1, "projects", "add", new { machine = "local", path = repo });
            var projectId = added.GetProperty("project").GetProperty("id").GetString()!;
            var created = await IntegrationSocket.CallAsync(control, 2, "sessions", "create", new
            {
                agent = "claude",
                clientId = "agents-parent-1",
                projectId,
                title = "Orchestrator Parent"
            });
            var parentId = created.GetProperty("sessionId").GetString()!;

            await IntegrationSocket.QueueTurnAsync(control, 20, parentId, "Spawn a helper and verify board.");
            var parentAgent = await launcher.NextAsync();
            var parentOpen = await parentAgent.StartAsync(acpSessionId: "acp-parent", canSteer: true);
            var parentMcpToken = IntegrationSocket.ExtractMcpBearerToken(parentOpen);
            var parentPrompt = await parentAgent.ReadAsync("session/prompt");
            await parentAgent.InsertAsync(parentPrompt, "parent-p1");

            // 2. Parent invokes real MCP start_session to spawn a child helper and streams helper output.
            var startedHelper = await IntegrationSocket.CallMcpToolAsync(http, parentMcpToken, 1, "start_session", new
            {
                prompt = "Audit the repository layout.",
                title = "Layout Auditor",
                provider = "codex"
            });
            var helperId = startedHelper.GetProperty("sessionId").GetString()!;
            Assert.True(Guid.TryParse(helperId, out _));

            var helperAgent = await launcher.NextAsync();
            await helperAgent.StartAsync(acpSessionId: "acp-helper");
            var helperPrompt = await helperAgent.ReadAsync("session/prompt");
            await helperAgent.TextAsync("Repository layout verified cleanly.", messageId: "hm1", acpSessionId: "acp-helper");
            await helperAgent.FinishAsync(helperPrompt, """{"stopReason":"end_turn"}""");

            using var helperLive = await ApiTests.OpenRowsAsync(backend.Address, Token, helperId, after: 0);
            await ApiTests.ReadUntilTurnEndsAsync(helperLive);

            // 3. Read child transcript via agents/readChildTranscript on /socket.
            var childTranscript = await IntegrationSocket.CallAsync(control, 3, "agents", "readChildTranscript", new
            {
                parentSessionId = parentId,
                childId = helperId,
                limit = 20
            });
            Assert.Equal(helperId, childTranscript.GetProperty("childId").GetString());
            Assert.Equal(parentId, childTranscript.GetProperty("parentSessionId").GetString());
            Assert.Contains(childTranscript.GetProperty("entries").EnumerateArray(),
                entry => entry.GetProperty("text").GetString()!.Contains("Repository layout verified cleanly."));

            // Parent posts a Build Board card via real MCP board_update.
            var boardArgs = JsonSerializer.SerializeToElement(
                new BoardUpdateArgs("TSK-1748", "Integration Flow Task", "running", "Verifying Build Board MCP + socket updates.",
                    null, null, null, null, null, null),
                Assembly.Infrastructure.Workflows.WorkflowJson.Default.BoardUpdateArgs);
            await IntegrationSocket.CallMcpToolAsync(http, parentMcpToken, 2, "board_update", boardArgs);

            // Helper's reply is forwarded to the running parent via _session/steering before parent settles.
            var steering = await parentAgent.ReadAsync("_session/steering");
            Assert.Contains("Repository layout verified cleanly.",
                steering.GetProperty("params").GetProperty("prompt")[0].GetProperty("text").GetString());
            await parentAgent.ReplyAsync(steering, """{"outcome":"injected"}""");

            // Finish parent turn cleanly.
            await parentAgent.UpdateAsync("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn"}""", "acp-parent");
            await helperAgent.CloseAsync();
            await parentAgent.CloseAsync();

            // 4. Create workflow run, wait for gate step to enter waiting, pause -> resume -> approve gate -> verify completion.
            var gateWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string? createdRunId = null;
            using var runSub = engine!.Publisher.Register(ev =>
            {
                if (ev.EntityKind == "step" && ev.Data.RunId == createdRunId && ev.Data.State == "waiting")
                    gateWaiting.TrySetResult();
            }, out _);

            var createdRun = await IntegrationSocket.CallAsync(control, 4, "workflow", "createRun", new
            {
                workflowPath = ".assembly/workflows/gate.yml",
                projectId,
                repoRoot = repo,
                ownerSessionId = parentId,
                requestKey = "int-gate-flow",
                task = new { key = "TSK-1748", title = "Integration Workflow Gate", body = "Verify pause/resume/decide." },
                inputs = new { }
            });
            var runId = createdRunId = createdRun.GetProperty("run").GetProperty("id").GetString()!;
            var stepId = createdRun.GetProperty("steps")[0].GetProperty("id").GetString()!;

            var initialRun = await IntegrationSocket.CallAsync(bulk, 5, "workflow", "run", new { runId });
            if (initialRun.GetProperty("steps")[0].GetProperty("state").GetString() != "waiting")
                await gateWaiting.Task.WaitAsync(IntegrationSocket.Wait);

            var waitingRun = await IntegrationSocket.CallAsync(bulk, 6, "workflow", "run", new { runId });
            var runVersion = waitingRun.GetProperty("run").GetProperty("version").GetInt64();

            var paused = await IntegrationSocket.CallAsync(control, 7, "engine", "command",
                JsonSerializer.SerializeToElement(new WindowCommand(Guid.NewGuid(), runId, runVersion, 0, new PauseWorkflow()),
                    EngineSocketJson.Default.WindowCommand));
            Assert.True(paused.GetProperty("applied").GetBoolean(), paused.GetRawText());

            var runAfterPause = await IntegrationSocket.CallAsync(bulk, 8, "workflow", "run", new { runId });
            Assert.True(runAfterPause.GetProperty("run").GetProperty("paused").GetBoolean());
            runVersion = runAfterPause.GetProperty("run").GetProperty("version").GetInt64();

            var resumed = await IntegrationSocket.CallAsync(control, 9, "engine", "command",
                JsonSerializer.SerializeToElement(new WindowCommand(Guid.NewGuid(), runId, runVersion, 0, new ResumeWorkflow()),
                    EngineSocketJson.Default.WindowCommand));
            Assert.True(resumed.GetProperty("applied").GetBoolean(), resumed.GetRawText());

            var runAfterResume = await IntegrationSocket.CallAsync(bulk, 10, "workflow", "run", new { runId });
            Assert.False(runAfterResume.GetProperty("run").GetProperty("paused").GetBoolean());
            runVersion = runAfterResume.GetProperty("run").GetProperty("version").GetInt64();

            var approved = await IntegrationSocket.CallAsync(control, 11, "engine", "command",
                JsonSerializer.SerializeToElement(new WindowCommand(Guid.NewGuid(), runId, runVersion, 0, new DecideWorkflowStep(stepId, "approve")),
                    EngineSocketJson.Default.WindowCommand));
            Assert.True(approved.GetProperty("applied").GetBoolean(), approved.GetRawText());

            var completedRun = await IntegrationSocket.CallAsync(bulk, 12, "workflow", "run", new { runId });
            Assert.Equal("succeeded", completedRun.GetProperty("run").GetProperty("state").GetString());

            // 5. Build Board card override + note + ownerState read.
            var cardChanged = await IntegrationSocket.CallAsync(control, 13, "board", "changeCard", new
            {
                machineId = "local",
                key = "TSK-1748",
                action = "snooze",
                at = 12_345_678L
            });
            Assert.True(cardChanged.GetProperty("changed").GetBoolean());

            var noteAdded = await IntegrationSocket.CallAsync(control, 14, "board", "addNote", new
            {
                machineId = "local",
                target = "card:TSK-1748",
                body = "Integration flow passed",
                nowMs = 999_999L
            });
            Assert.True(noteAdded.GetProperty("added").GetBoolean());

            var ownerState = await IntegrationSocket.CallAsync(control, 15, "board", "ownerState", new { machineId = "local" });
            Assert.Contains(ownerState.GetProperty("notes").EnumerateArray(),
                n => n.GetProperty("body").GetString() == "Integration flow passed");
        }
        finally
        {
            Directory.Delete(temp.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task Cross_machine_relay_delivers_agent_message_once_with_receipts_on_both_hosts()
    {
        var delivered = new DeliveryRecorder();
        await using var hosts = new TwoHosts(forwardCommands: true, effects: delivered, macEffects: delivered,
            machineLauncher: new FakeLauncher(), checkouts: Path.GetTempPath());
        await hosts.Start();

        var sender = Guid.NewGuid().ToString();
        var recipient = Guid.NewGuid().ToString();
        hosts.Mac.Fixture.SeedSession(sender);
        hosts.Remote.Fixture.SeedSession(recipient);
        Assert.True(hosts.Mac.Fixture.Apply(
            new RegisterForeignSession(hosts.Remote.Runtime.Machine, "codex", "Remote Worker"),
            recipient,
            actor: new(ActorKind.System, "machine:" + hosts.Remote.Runtime.Machine)).Applied);
        Assert.True(hosts.Remote.Fixture.Db.Writer.Write("int.sender", scope => hosts.Remote.Runtime.Commands.ApplyPreparedSessionTitle(
            scope,
            new(Guid.NewGuid(), hosts.Remote.Runtime.Machine, new(ActorKind.System, "machine:" + hosts.Mac.Runtime.Machine), sender, 0, 0, 1000),
            EngineCommands.PrepareSessionTitle(new RegisterForeignSession(hosts.Mac.Runtime.Machine, "codex", "Mac Parent")))).Applied);

        var prompt = PreparedHelperPrompt.Prepare(new(sender, recipient, "Run cross-machine check", "prompt"), "Mac Parent", 0);
        Assert.True(hosts.Mac.Fixture.Db.Writer.Write("int.prompt", scope => hosts.Mac.Runtime.Commands.ApplyPreparedHelperPrompt(
            scope,
            new(Guid.NewGuid(), hosts.Mac.Runtime.Machine, new(ActorKind.Session, sender), "msg-cross-1", 0, 0, 1000),
            prompt)).Applied);

        await hosts.StartMirror();
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sub = hosts.Mac.Topics.Subscribe("__engine_committed", null, _ => { }, (_, _) =>
        {
            if (hosts.Mac.Fixture.State("engine_message", "msg-cross-1") == "next_turn") settled.TrySetResult();
        });
        await using var relay = new MachineRelay(
            hosts.Mac.Runtime, hosts.Mac.Forwarder!, hosts.Connections, hosts.Mac.Topics,
            hosts.Mac.Fixture.Time, hosts.MirrorLog, hosts.Mac.Needs);
        try
        {
            relay.Start();
            if (hosts.Mac.Fixture.State("engine_message", "msg-cross-1") == "next_turn") settled.TrySetResult();
            await settled.Task.WaitAsync(IntegrationSocket.Wait);

            var sent = Assert.Single(delivered.Messages);
            Assert.Equal("msg-cross-1", sent.MessageId);
            Assert.Contains("Run cross-machine check", sent.Text);
            Assert.Equal(1, hosts.Remote.Fixture.Count("engine_message"));
            Assert.Equal(1, hosts.Remote.Fixture.Number("SELECT COUNT(*) FROM engine_command_receipt WHERE command_id LIKE 'relay-send/v1/%'"));
            Assert.Equal(1, hosts.Mac.Fixture.Number("SELECT COUNT(*) FROM engine_command_receipt WHERE command_id LIKE 'relay-outcome/v1/%'"));
        }
        finally
        {
            hosts.Mac.Topics.Unsubscribe(sub);
        }
    }

    private sealed class DeliveryRecorder : IEngineEffects
    {
        internal List<DeliverMessage> Messages { get; } = [];
        public Task<EffectReceipt> ExecuteAsync(Effect effect, CancellationToken ct)
        {
            lock (Messages) Messages.Add(effect.Payload.Deserialize(EngineJson.Default.DeliverMessage)!);
            return Task.FromResult(new EffectReceipt(EffectDisposition.Confirmed,
                JsonSerializer.SerializeToElement(new MessageEffectData("next_turn", "turn-1", null), EngineJson.Default.MessageEffectData), null));
        }
        public Task<EffectReceipt> ReconcileAsync(Effect effect, CancellationToken ct) =>
            throw new InvalidOperationException("Unexpected duplicate reconciliation");
    }
}
