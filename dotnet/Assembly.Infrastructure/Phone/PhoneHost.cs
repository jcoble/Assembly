using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Engine;
using Assembly.Application.Common.Git;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Chat.SourceControl.PullRequests;
using Assembly.Application.Features.Terminal;
using Assembly.Engine.Workflows;
using Assembly.Infrastructure.Chat.Attachments;
using Assembly.Infrastructure.Chat.SourceControl;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Engine.Checkouts;
using Assembly.Infrastructure.Engine.Needs;
using Assembly.Infrastructure.Engine.Workflows;
using Assembly.Infrastructure.Git;
using Assembly.Infrastructure.Remote;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Infrastructure.Phone;

/// <summary>
/// Owns a host's phone schema, paired-device store, in-memory pairing code, owner admin RPCs, and optional
/// isolated phone-only HTTP/WS listener. Keeps host composition (<c>ServeRun</c> / <c>DesktopBackend</c>) minimal.
/// </summary>
public sealed class PhoneHost : IAsyncDisposable
{
    private readonly PhoneServer? _server;

    internal PhoneDevices Devices { get; }
    internal PhonePairing Pairing { get; }
    internal PhoneFilesGitHandlers? FilesGit => _server?.FilesGit;
    internal PhoneSocketTracker? Sockets => _server?.Sockets;
    public IFeature AdminCalls { get; }
    public Uri? Address => _server?.Address;

    private PhoneHost(PhoneDevices devices, PhonePairing pairing, IFeature adminCalls, PhoneServer? server)
    {
        Devices = devices;
        Pairing = pairing;
        AdminCalls = adminCalls;
        _server = server;
    }

    internal static async Task<PhoneHost> StartAsync(
        PhoneConfig config,
        IAppDatabase db,
        EngineRuntime engine,
        IEngineDoor door,
        NeedAnswers answers,
        LiveHub hub,
        RowStore rows,
        SessionStore sessions,
        SessionSummaries summaries,
        AttachmentStore attachments,
        IMachine localMachine,
        ITerminals terminals,
        IGit git,
        CheckoutWrites checkoutWrites,
        PullRequestReader pullRequests,
        TopicSet topics,
        TimeProvider time,
        TextWriter log,
        SessionBranches? branches = null,
        WorkflowCommandRecovery? workflowRecovery = null,
        RemoteConnections? connections = null,
        CancellationToken ct = default)
    {
        PhoneSchema.Open(db);
        var devices = new PhoneDevices(db, topics, time);
        var pairing = new PhonePairing(time);
        Func<string, string, JsonElement, CancellationToken, Task<JsonElement>>? forward = connections is null
            ? null
            : (machine, method, args, token) => ForwardAsync(db, connections, machine, method, args, token);
        var adminCalls = new PhoneAdminCalls(devices, pairing, () => config.PublicUrl ?? PhoneConfig.Load().PublicUrl, engine.Machine, forward);
        var services = new PhoneServerServices(db, devices, pairing, engine, door, answers, hub, rows, sessions,
            summaries, attachments, localMachine, terminals, git, checkoutWrites, pullRequests, topics, time, log,
            branches, workflowRecovery);
        var server = await PhoneServer.TryStartAsync(config, services, ct);
        return new PhoneHost(devices, pairing, adminCalls, server);
    }

    private static Task<JsonElement> ForwardAsync(IAppDatabase db, RemoteConnections connections, string machine,
        string method, JsonElement args, CancellationToken ct)
    {
        var remote = connections.ByName(machine);
        if (remote is null)
        {
            try { remote = connections.ByEngineMachine(db, machine); }
            catch (KeyNotFoundException) { }
        }
        if (remote is null) throw RemoteConnections.Disconnected(machine);
        return remote.CallAsync(PhoneAdminCalls.Feature, method, args, bulk: false, ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
    }
}
