using System.Text.Json;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Database;
using Assembly.Domain.Rows;
using Assembly.Engine.Hosting;
using Assembly.Engine.Messages;
using Assembly.Engine.NeedsMe;
using Assembly.Engine.Sessions;
using Assembly.Infrastructure.Engine;
using Assembly.Tests.Features.Chat.Sessions;

namespace Assembly.Tests.Infrastructure.Http;

public sealed partial class EngineHostTests
{
    [Fact]
    public async Task Generic_v1_adapter_delivers_plans_terminals_subagents_and_v2_config_confirmation_end_to_end()
    {
        var home = Directory.CreateTempSubdirectory("assembly-engine-v1-parity-").FullName;
        var launcher = new FakeLauncher
        {
            Agents = [new("custom-v1", "Custom V1", "custom-v1-cli", [], null)],
        };
        try
        {
            await using var running = await Host.Start("desktop", home, null, launcher: launcher);
            using var socket = await running.Open();
            using var bulk = await running.Open(bulk: true);

            await Command(socket, "v1-sess", new StartSession("custom-v1", "m1", home, "V1 Parity", null, null, null));
            await running.WaitState("sessions", "v1-sess", "idle");

            using var rowsSocket = await running.Open();
            await SubscribeRows(rowsSocket, "v1-sess");

            await Command(socket, "turn-1", new SendMessage(null, "v1-sess", "Run", "prompt"));
            var agent = await launcher.NextAsync();

            var init = await agent.ReadAsync("initialize");
            await agent.ReplyAsync(init, """{"protocolVersion":1,"agentInfo":{"name":"generic-v1-cli","version":"1.0.0"},"agentCapabilities":{"loadSession":true,"sessionCapabilities":{"resume":{},"close":{}}}}""");

            var open = await agent.ReadAsync("session/new");
            await agent.ReplyAsync(open, """{"sessionId":"acp-v1","modes":{"currentModeId":"ask","availableModes":[{"id":"ask","name":"Ask"},{"id":"auto","name":"Auto"}]},"configOptions":[{"id":"model","category":"model","type":"select","name":"Model","currentValue":"m1","options":[{"value":"m1","name":"M1"}]}]}""");

            var prompt = await agent.ReadAsync("session/prompt");

            // Legacy V1 plan, V1 terminal metadata, V1 subagent_spawned + completion, and message without messageId.
            await agent.UpdateAsync("""{"sessionUpdate":"plan","entries":[{"content":"Inspect repo","priority":"high","status":"completed"}]}""", "acp-v1");
            await agent.UpdateAsync("""{"sessionUpdate":"tool_call","toolCallId":"cmd-1","title":"Run tests","kind":"execute","status":"in_progress","_meta":{"terminal_info":{"terminal_id":"term-1","command":"echo ok","cwd":"/work"},"terminal_output_delta":{"terminal_id":"term-1","data":"ok\n"}}}""", "acp-v1");
            await agent.UpdateAsync("""{"sessionUpdate":"tool_call_update","toolCallId":"cmd-1","status":"completed","_meta":{"terminal_exit":{"terminal_id":"term-1","exit_code":0,"signal":null}}}""", "acp-v1");
            await agent.UpdateAsync("""{"sessionUpdate":"subagent_spawned","subagentSessionId":"child-v1","name":"Reviewer","canCancel":true}""", "acp-v1");
            await agent.UpdateAsync("""{"sessionUpdate":"subagent_state_update","subagentSessionId":"child-v1","state":"completed"}""", "acp-v1");
            await agent.UpdateAsync("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"All done."}}""", "acp-v1");
            await agent.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
            await agent.CloseAsync();
            await running.WaitState("sessions", "v1-sess", "idle");

            // Confirm persisted rows over bulk socket include Plan, Tool (with terminalId), Subagent, and Message.
            await Send(bulk, new { t = "call", id = 50, feature = "rows", method = "page", args = new { session = "v1-sess", before = long.MaxValue, limit = 100 } });
            var page = await Read(bulk);
            var rows = page.GetProperty("result").GetProperty("rows").EnumerateArray().ToList();
            Assert.Contains(rows, r => r.GetProperty("kind").GetString() == RowKind.Plan);
            Assert.Contains(rows, r => r.GetProperty("kind").GetString() == RowKind.Subagent);
            Assert.Contains(rows, r => r.GetProperty("kind").GetString() == RowKind.Tool);
            Assert.Contains(rows, r => r.GetProperty("kind").GetString() == RowKind.Message
                && r.GetProperty("payload").GetProperty("text").GetString() == "All done.");

            // Confirm config options saved in SQLite use canonical V2 configId (including synthesized mode).
            var (savedOptions, pendingModel) = ((IEngineRuntime)running.Runtime).Read(scope =>
                scope.QueryFirst("SELECT options, pending_model FROM session_config WHERE session_id=$id",
                    r => (r.IsNull(0) ? null : r.Text(0), r.IsNull(1) ? null : r.Text(1)),
                    new SqlArg("$id", "v1-sess")), default);
            Assert.NotNull(savedOptions);
            Assert.Null(pendingModel);
            using var parsedOptions = JsonDocument.Parse(savedOptions!);
            Assert.Equal(["model", "mode"], parsedOptions.RootElement.EnumerateArray().Select(o => o.GetProperty("configId").GetString()));
        }
        finally { Directory.Delete(home, true); }
    }
}
