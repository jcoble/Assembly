using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Engine;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Desktop.Serve;
using Assembly.Infrastructure.Chat;
using Assembly.Infrastructure.Chat.Attachments;
using Assembly.Infrastructure.Chat.Files;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Resources;
using Assembly.Infrastructure.Transcript;
using Assembly.Tests.Features.Chat.Sessions;
using Assembly.Tests.Support;
using Microsoft.Extensions.Time.Testing;

namespace Assembly.Tests.Integration;

/// <summary>
/// Kind 3 end-to-end flow: path traversal &amp; symlink escape refusals, read-only viewed-folder write guards,
/// peer authorization (<see cref="OwnerPeer"/> vs <see cref="PhonePeer"/> &amp; invalid socket tokens), and
/// session/machine attachment &amp; engine isolation.
/// </summary>
public sealed class AuthSecurityPathBoundaryFlowTests
{
    private const string Token = "integration-security-token";
    private static readonly byte[] TinyPng = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 1, 2, 3];

    [Fact]
    public async Task Path_traversal_symlink_escapes_readonly_folder_view_and_session_isolation_are_enforced()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-int-security-");
        try
        {
            var home = Path.Combine(temp.FullName, "home");
            var repo = Path.Combine(temp.FullName, "repo");
            var outside = Path.Combine(temp.FullName, "outside");
            Directory.CreateDirectory(home);
            Directory.CreateDirectory(outside);
            await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), "top-secret");
            await IntegrationSocket.InitGitRepoAsync(repo);
            File.CreateSymbolicLink(Path.Combine(repo, "escape.txt"), Path.Combine(outside, "secret.txt"));

            var launcher = new FakeLauncher();
            EngineRuntime? engine = null;
            await using var backend = await DesktopBackend.StartAsync(
                home, Token, port: 0, launcher, TextWriter.Null,
                engineStarted: runtime => engine = runtime);

            // 1. Invalid hello tokens are rejected on every socket endpoint with close code 4401.
            foreach (var path in new[] { "/socket", "/socket/bulk", "/socket/terminal" })
            {
                using var badSocket = new ClientWebSocket();
                using var limit = new CancellationTokenSource(IntegrationSocket.Wait);
                await badSocket.ConnectAsync(new Uri($"ws://{backend.Address.Authority}{path}"), limit.Token);
                await IntegrationSocket.SendAsync(badSocket, new { t = "hello", protocol = 1, token = "wrong-token" }, limit.Token);
                var buf = new byte[1024];
                var received = await badSocket.ReceiveAsync(buf, limit.Token);
                Assert.Equal(WebSocketMessageType.Close, received.MessageType);
                Assert.Equal(4401, (int)badSocket.CloseStatus!);
            }

            using var control = await IntegrationSocket.ConnectAsync(backend.Address, "/socket", Token);
            using var bulk = await IntegrationSocket.ConnectAsync(backend.Address, "/socket/bulk", Token);

            var added = await IntegrationSocket.CallAsync(control, 1, "projects", "add", new { machine = "local", path = repo });
            var projectId = added.GetProperty("project").GetProperty("id").GetString()!;
            var sessionA = (await IntegrationSocket.CallAsync(control, 2, "sessions", "create", new
            {
                agent = "claude",
                clientId = "sec-a",
                projectId,
                title = "Session A"
            })).GetProperty("sessionId").GetString()!;
            var sessionB = (await IntegrationSocket.CallAsync(control, 3, "sessions", "create", new
            {
                agent = "claude",
                clientId = "sec-b",
                projectId,
                title = "Session B"
            })).GetProperty("sessionId").GetString()!;

            // 2. Path traversal and symlink escapes are refused across list, listBatch, read, and action.
            Assert.Equal("error", (await IntegrationSocket.CallRawAsync(control, 4, "files", "list", new
            {
                session = sessionA,
                dir = "../outside"
            })).GetProperty("t").GetString());

            Assert.Equal("error", (await IntegrationSocket.CallRawAsync(control, 5, "files", "listBatch", new
            {
                session = sessionA,
                dirs = new[] { "", "../outside" }
            })).GetProperty("t").GetString());

            Assert.Equal("error", (await IntegrationSocket.CallRawAsync(bulk, 6, "files", "read", new
            {
                session = sessionA,
                path = "../outside/secret.txt",
                offset = 0
            })).GetProperty("t").GetString());

            Assert.Equal("error", (await IntegrationSocket.CallRawAsync(bulk, 7, "files", "read", new
            {
                session = sessionA,
                path = "escape.txt",
                offset = 0
            })).GetProperty("t").GetString());

            Assert.Equal("error", (await IntegrationSocket.CallRawAsync(control, 8, "files", "action", new
            {
                session = sessionA,
                kind = "createFile",
                path = "../outside/pwned.txt"
            })).GetProperty("t").GetString());
            Assert.False(File.Exists(Path.Combine(outside, "pwned.txt")));

            // 3. Read-only viewed folder guard refuses writes while a session is actively working in that folder.
            var viewId = FolderView.Id(projectId, repo);
            var runningReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var runningSub = engine!.Publisher.Register(ev =>
            {
                if (ev.EntityKind == "session" && ev.EntityId == sessionA && ev.Data.State == "running")
                    runningReached.TrySetResult();
            }, out _);
            await IntegrationSocket.CallAsync(control, 9, "send", "send", new
            {
                session = sessionA,
                text = "Hold repo open",
                clientId = "hold-view-1"
            });
            var agent = await launcher.NextAsync();
            await agent.StartAsync(acpSessionId: "acp-sec-a");
            var prompt = await agent.ReadAsync("session/prompt");
            await agent.InsertAsync(prompt, "sec-a-inserted");
            await runningReached.Task.WaitAsync(IntegrationSocket.Wait);

            var viewWriteRefused = await IntegrationSocket.CallRawAsync(control, 10, "files", "action", new
            {
                session = viewId,
                kind = "createFile",
                path = "blocked-in-view.txt"
            });
            Assert.Equal("error", viewWriteRefused.GetProperty("t").GetString());
            Assert.False(File.Exists(Path.Combine(repo, "blocked-in-view.txt")));

            await agent.UpdateAsync("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn"}""", "acp-sec-a");
            await agent.CloseAsync();

            // 4. Session attachment isolation: image uploaded for Session A cannot be sent by Session B.
            var begun = await IntegrationSocket.CallAsync(bulk, 11, "browser", "markupBegin", new
            {
                session = sessionA,
                mimeType = "image/png",
                size = TinyPng.Length,
                name = "private-a.png"
            });
            var uploadId = begun.GetProperty("uploadId").GetString()!;
            await IntegrationSocket.CallAsync(bulk, 12, "browser", "markupChunk", new
            {
                uploadId,
                offset = 0,
                data = Convert.ToBase64String(TinyPng)
            });
            var savedPath = (await IntegrationSocket.CallAsync(bulk, 13, "browser", "markupCommit", new { uploadId }))
                .GetProperty("path").GetString()!;

            var crossSessionSend = await IntegrationSocket.CallRawAsync(control, 14, "browser", "sendMarkup", new
            {
                session = sessionB,
                text = "Try stealing Session A attachment",
                attachmentPath = savedPath,
                attachmentName = "stolen.png"
            });
            Assert.Equal("error", crossSessionSend.GetProperty("t").GetString());

            // 5. Machine isolation: EngineReader refuses foreign machine identity on local OwnerPrompts.
            Assert.NotNull(engine);
            Assert.Throws<InvalidOperationException>(() =>
                engine!.Reader.OwnerPrompts(new OwnerPromptReadArgs(sessionA, "foreign-machine-id"), _ => 0, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(temp.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task Non_owner_phone_peer_is_refused_across_owner_only_features()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-int-peer-");
        try
        {
            var phone = new CallContext(CancellationToken.None, "phone-conn", Peer: new PhonePeer("pixel-9"));

            // Files path target calls require OwnerPeer.
            await using var rig = new FilesRig();
            var targetFile = Path.Combine(temp.FullName, "file.txt");
            await File.WriteAllTextAsync(targetFile, "hello");
            var filesErr = await Assert.ThrowsAsync<CallFailed>(() =>
                rig.CallAsync("read", JsonSerializer.Serialize(new { target = new { path = targetFile }, offset = 0 }), new PhonePeer("pixel-9")));
            Assert.Equal("forbidden", filesErr.Reason);

            // Resource manager and child transcript features require OwnerPeer.
            using var dbFile = new TempDatabase();
            using var db = TestDatabase.Open(dbFile.Path);
            var time = new FakeTimeProvider();
            await using var work = new BackgroundWork(time, TextWriter.Null);
            using var resources = new ResourcesFeature(db, null, null, work, time, temp.FullName);
            var resErr = await Assert.ThrowsAsync<CallFailed>(() => resources.ReadSampleAsync(new(), phone));
            Assert.Equal("forbidden", resErr.Reason);

            var sessions = SessionStore.Open(db, time, temp.FullName);
            await using var engine = EngineRuntime.Start(db, new Assembly.Infrastructure.Topics.Topics(), time, new Assembly.Engine.Sessions.SessionLimits(() => 4, () => 8));
            var transcript = new AgentsTranscriptFeature(db, engine, sessions, new FakeLauncher());
            var txErr = await Assert.ThrowsAsync<CallFailed>(() =>
                transcript.ReadChildTranscriptAsync(new ReadChildTranscriptArgs("p1", "c1"), phone));
            Assert.Equal("forbidden", txErr.Reason);
        }
        finally
        {
            Directory.Delete(temp.FullName, recursive: true);
        }
    }
}
