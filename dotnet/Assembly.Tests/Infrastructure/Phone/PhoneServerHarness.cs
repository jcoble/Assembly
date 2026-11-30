using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Git;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Chat.SourceControl.PullRequests;
using Assembly.Application.Features.Projects;
using Assembly.Application.Features.Terminal;
using Assembly.Application.Features.Workflows;
using Assembly.Engine.Mcp;
using Assembly.Engine.Sessions;
using Assembly.Infrastructure.Chat;
using Assembly.Infrastructure.Chat.Attachments;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Engine.Needs;
using Assembly.Infrastructure.Git;
using Assembly.Infrastructure.Machines;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Phone;
using Assembly.Infrastructure.Terminal;
using Assembly.Infrastructure.Workflows;
using Assembly.Tests.Draft.Terminal;
using Assembly.Tests.Features.Chat.Sessions;
using Microsoft.Extensions.Time.Testing;
using Topics = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Infrastructure.Phone;

/// <summary>Real isolated <see cref="PhoneHost"/> on <c>127.0.0.1:0</c> backed by real SQLite, Engine, LiveHub, Git, and FakePty.</summary>
internal sealed class PhoneServerHarness : IAsyncDisposable
{
    private readonly string _root;
    public AppDatabase Db { get; }
    public Topics Topics { get; }
    public FakeTimeProvider Time { get; }
    public RowStore Rows { get; }
    public SessionSummaries Summaries { get; }
    public SessionStore Sessions { get; }
    public LiveHub Hub { get; }
    public AttachmentStore Attachments { get; }
    public BackgroundWork Work { get; }
    public SessionRegistry Registry { get; }
    public EngineRuntime Engine { get; }
    public NeedAnswers Answers { get; }
    public FakePtyStarter Pty { get; }
    public TerminalHost Terminals { get; }
    public GitCli Git { get; }
    public PhoneHost Host { get; }
    public Uri Address { get; }
    public HttpClient Http { get; }
    public StringWriter Log { get; }

    private PhoneServerHarness(
        string root, AppDatabase db, Topics topics, FakeTimeProvider time, RowStore rows, SessionSummaries summaries,
        SessionStore sessions, LiveHub hub, AttachmentStore attachments, BackgroundWork work, SessionRegistry registry,
        EngineRuntime engine, NeedAnswers answers, FakePtyStarter pty, TerminalHost terminals, GitCli git,
        PhoneHost host, StringWriter log)
    {
        _root = root;
        Db = db;
        Topics = topics;
        Time = time;
        Rows = rows;
        Summaries = summaries;
        Sessions = sessions;
        Hub = hub;
        Attachments = attachments;
        Work = work;
        Registry = registry;
        Engine = engine;
        Answers = answers;
        Pty = pty;
        Terminals = terminals;
        Git = git;
        Host = host;
        Address = host.Address ?? throw new InvalidOperationException("Phone listener did not start");
        Http = new HttpClient { BaseAddress = Address };
        Log = log;
    }

    public static async Task<PhoneServerHarness> StartAsync(string? fcmServiceAccount = null)
    {
        var root = Path.Combine(Path.GetTempPath(), $"assembly-phone-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var checkouts = Path.Combine(root, "sessions");
        Directory.CreateDirectory(checkouts);
        var topics = new Topics();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var db = AppDatabase.Open(Path.Combine(root, "assembly.db"), time, topics);
        WorkflowSchema.Open(db);
        var rows = RowStore.Open(db);
        var summaries = SessionSummaries.Load(rows);
        var sessions = SessionStore.Open(db, time, checkouts, summaries);
        _ = new ProjectStore(db, time);
        var hub = new LiveHub(rows, topics: topics, summaries: summaries, summaryChanged: sessions.PublishSummary);
        var attachments = new AttachmentStore(Path.Combine(root, "attachments"));
        var log = new StringWriter();
        var work = new BackgroundWork(time, log);
        var launcher = new FakeLauncher();
        var limits = new SessionLimits(() => 4, () => 8);
        var engine = EngineRuntime.Start(db, topics, time, limits);
        var registry = new SessionRegistry(hub, sessions, launcher, time, log, work, images: attachments);
        var answers = new NeedAnswers(new McpGate(engine, limits, time), engine, registry, time);
        var localMachine = new LocalMachine(hub, sessions, registry, attachments);
        var machines = new MachineSet(localMachine);
        var sources = new Assembly.Infrastructure.Engine.Sessions.SessionRowSources(db, sessions, machines);
        var door = new EngineDoor(engine, sessions, machines, attachments, time, answers, hub, sources);
        var pty = new FakePtyStarter();
        var terminals = new TerminalHost(pty, topics, time, ("/bin/sh", null), SessionTerminalFolders.ExistingFolder(checkouts, sessions));
        var git = new GitCli();
        var checkoutWrites = new CheckoutWrites();
        var prReader = new PullRequestReader(git, Assembly.Application.Common.GitHub.UnavailableGitHubApi.Instance, new GitTextPatch(git));
        var config = new PhoneConfig("127.0.0.1:0", "https://workbox.example.ts.net", fcmServiceAccount);
        var host = await PhoneHost.StartAsync(config, db, engine, door, answers, hub, rows, sessions, summaries,
            attachments, localMachine, terminals, git, checkoutWrites, prReader, topics, time, log);
        return new PhoneServerHarness(root, db, topics, time, rows, summaries, sessions, hub, attachments, work,
            registry, engine, answers, pty, terminals, git, host, log);
    }

    public async Task<(string DeviceId, string DeviceToken)> PairAsync(string deviceName = "Pixel 9", string machineName = "Workbox")
    {
        Host.Devices.NameMachine(machineName);
        var (code, _) = Host.Pairing.Issue();
        using var response = await Http.PostAsJsonAsync("/phone/v1/pair", new { code, deviceName });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (body.GetProperty("deviceId").GetString()!, body.GetProperty("deviceToken").GetString()!);
    }

    public HttpRequestMessage Authed(HttpMethod method, string path, string token, HttpContent? content = null)
    {
        var req = new HttpRequestMessage(method, path) { Content = content };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    public async Task<ClientWebSocket> ConnectWsAsync(string path, string token, CancellationToken ct = default)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        var uri = new UriBuilder(Address) { Scheme = "ws", Path = path }.Uri;
        await ws.ConnectAsync(uri, ct);
        return ws;
    }

    public string CreateLocalSession(string folder, string name = "Main chat")
    {
        var created = Sessions.Create("claude", "", workingFolder: folder);
        var id = created.SessionId;
        Sessions.SetTitle(id, name, "owner");
        var now = Time.GetUtcNow().ToUnixTimeMilliseconds();
        Db.Writer.Write("test.seed-session", scope => scope.Execute("""
            INSERT INTO engine_session(id,version,machine,created_ms,updated_ms,provider,model,folder,title,state,
                activity_state,parent_id,run_id,holder,epoch,cancel_requested)
            VALUES($id,0,$machine,$now,$now,'claude','model',$folder,$title,'idle','idle',NULL,NULL,'local',0,0)
            """, new SqlArg("$id", id), new("$machine", Engine.Machine), new("$now", now),
            new("$folder", folder), new("$title", name)));
        return id;
    }

    public void SeedRunningWorkflow(string runId, string ownerSessionId, string stepId = "step-1")
    {
        var now = Time.GetUtcNow().ToUnixTimeMilliseconds();
        Db.Writer.Write("test.seed-run", scope =>
        {
            scope.Execute("""
                INSERT INTO engine_run(id,version,machine,created_ms,updated_ms,owner_session_id,state,owner_loss_limit_ms,definition_hash,title,definition_path)
                VALUES($id,0,$machine,$now,$now,$owner,'running',60000,'workflow','TSK-1698','/tmp/phone-workflow.yaml')
                """, new SqlArg("$id", runId), new("$machine", Engine.Machine), new("$now", now), new("$owner", ownerSessionId));
            scope.Execute("UPDATE engine_session SET run_id=$run WHERE id=$owner",
                new SqlArg("$run", runId), new("$owner", ownerSessionId));
            return scope.Execute("""
                INSERT INTO engine_step(id,version,machine,created_ms,updated_ms,run_id,name,session_id,state,attempt,max_attempts,required,rule_skippable)
                VALUES($step,0,$machine,$now,$now,$run,'Build',NULL,'running',1,2,1,0)
                """, new SqlArg("$step", stepId), new("$machine", Engine.Machine), new("$now", now), new("$run", runId));
        });
    }

    public async Task<string> InitGitRepoAsync()
    {
        var repo = Path.Combine(_root, $"repo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(repo);
        await RunGitAsync(repo, "init", "-b", "main");
        await RunGitAsync(repo, "config", "user.email", "test@example.com");
        await RunGitAsync(repo, "config", "user.name", "Test User");
        await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "hello\n");
        await RunGitAsync(repo, "add", "README.md");
        await RunGitAsync(repo, "commit", "-m", "initial");
        return repo;
    }

    public async Task RunGitAsync(string repo, params string[] args)
    {
        var result = await Git.RunAsync(repo, args, null, null, CancellationToken.None);
        Assert.Equal(0, result.ExitCode);
    }

    public static async Task<string?> ReceiveTextAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var res = await ws.ReceiveAsync(buffer, ct);
            if (res.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, res.Count);
            if (res.EndOfMessage) return Encoding.UTF8.GetString(ms.ToArray());
        }
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await Host.DisposeAsync();
        await Answers.DisposeAsync();
        await Engine.DisposeAsync();
        await Terminals.DisposeAsync();
        await Registry.DisposeAsync();
        await Work.DisposeAsync();
        Hub.Dispose();
        Db.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
