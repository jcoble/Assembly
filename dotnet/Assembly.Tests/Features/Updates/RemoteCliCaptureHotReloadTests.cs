using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Agents;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Updates;
using Assembly.Remote.Serve;
using Assembly.Tests.Infrastructure.Http;

namespace Assembly.Tests.Features.Updates;

public sealed class RemoteCliCaptureHotReloadTests
{
    [Fact]
    public async Task ServeRun_starts_with_empty_agents_and_updates_reloadAgents_publishes_cli_locator_without_restart()
    {
        var temporary = Directory.CreateTempSubdirectory("assembly-hot-reload-").FullName;
        const string token = "hot-reload-token";
        using var stop = new CancellationTokenSource();
        Task<int>? serving = null;
        try
        {
            var home = Directory.CreateDirectory(Path.Combine(temporary, "remote")).FullName;
            var bin = Directory.CreateDirectory(Path.Combine(temporary, "bin")).FullName;
            var tokenFile = Path.Combine(home, "token");
            var agentsPath = Path.Combine(home, "agents.json");
            File.WriteAllText(tokenFile, $"ASSEMBLY_TOKEN={token}\n");
            AgentsFile.EnsureEmptyFile(agentsPath);
            Assert.Equal("[]\n", File.ReadAllText(agentsPath));

            var agyBin = Path.Combine(bin, "agy");
            File.WriteAllText(agyBin, "#!/bin/sh\necho '1.4.5'\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(agyBin, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
            serving = ServeRun.RunAsync(new(0, home, tokenFile, agentsPath), null, null, (uri, _) => ready.TrySetResult(uri), stop.Token);
            if (await Task.WhenAny(ready.Task, serving).WaitAsync(TimeSpan.FromSeconds(15)) == serving)
                await serving;
            var address = await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));

            using var socket = await ApiTests.OpenOwnerSocketAsync(address, token);
            // Initially empty agents.json still serves valid empty CLI locator.
            var before = await CallAsync(socket, 1, "engine", "cli_locators", "{}");
            Assert.Empty(before.GetProperty("targets").EnumerateArray());
            Assert.True(File.Exists(Path.Combine(home, "cli-capture.json")));

            // Runtime installation appends built-in antigravity via agents.json without restarting ServeRun.
            var recipe = BuiltinProviderCatalog.All["antigravity"];
            var descriptor = new[]
            {
                new
                {
                    id = recipe.Id,
                    vendorFamily = recipe.Id,
                    name = recipe.Name,
                    command = agyBin,
                    args = new[] { "acp" },
                    env = new Dictionary<string, string>(),
                    cli = agyBin
                }
            };
            File.WriteAllText(agentsPath, JsonSerializer.Serialize(descriptor));

            var reloaded = await CallAsync(socket, 2, "updates", "reloadAgents", "{}");
            Assert.True(reloaded.GetProperty("locatorPublished").GetBoolean());
            Assert.False(string.IsNullOrEmpty(reloaded.GetProperty("revision").GetString()));

            var after = await CallAsync(socket, 3, "engine", "cli_locators", "{}");
            var targets = after.GetProperty("targets").EnumerateArray().ToArray();
            var entry = Assert.Single(targets);
            Assert.Equal(recipe.Id, entry.GetProperty("providerId").GetString());
        }
        finally
        {
            await stop.CancelAsync();
            if (serving is not null) await serving;
            try { Directory.Delete(temporary, true); }
            catch (IOException) { }
        }
    }

    private static async Task<JsonElement> CallAsync(ClientWebSocket socket, int id, string feature, string method, string argsJson)
    {
        var payload = $"{{\"t\":\"call\",\"id\":{id},\"feature\":\"{feature}\",\"method\":\"{method}\",\"args\":{argsJson}}}";
        await socket.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, default);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var buf = new byte[64 * 1024];
        while (true)
        {
            var res = await socket.ReceiveAsync(buf, deadline.Token);
            using var doc = JsonDocument.Parse(buf.AsMemory(0, res.Count));
            var root = doc.RootElement;
            if (root.GetProperty("t").GetString() == "result" && root.GetProperty("id").GetInt32() == id)
                return root.GetProperty("result").Clone();
            if (root.GetProperty("t").GetString() == "error" && root.GetProperty("id").GetInt32() == id)
                throw new InvalidOperationException(root.GetRawText());
        }
    }
}
