using System.Collections.Concurrent;
using System.Net.WebSockets;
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
using Assembly.Infrastructure.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Infrastructure.Phone;

/// <summary>Tracks live phone WebSockets so host shutdown closes every connection promptly.</summary>
internal sealed class PhoneSocketTracker : IDisposable
{
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _gate = new();
    private readonly HashSet<(WebSocket Socket, CancellationTokenSource Stop)> _open = [];

    public CancellationToken Stopping => _stopping.Token;

    internal event Action<string?>? Watched;

    internal void NotifyWatched(string? sessionId) => Watched?.Invoke(sessionId);

    public IDisposable Track(WebSocket socket, CancellationTokenSource stop)
    {
        var entry = (socket, stop);
        lock (_gate) _open.Add(entry);
        return new Removal(() => { lock (_gate) _open.Remove(entry); });
    }

    public void CloseAll()
    {
        _stopping.Cancel();
        (WebSocket Socket, CancellationTokenSource Stop)[] snapshot;
        lock (_gate) snapshot = [.. _open];
        foreach (var (socket, stop) in snapshot)
        {
            try { stop.Cancel(); } catch (ObjectDisposedException) { }
            try { socket.Abort(); } catch (ObjectDisposedException) { }
        }
    }

    public static async Task CloseQuietlyAsync(WebSocket socket)
    {
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", limit.Token); }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException) { }
        }
    }

    public void Dispose() => _stopping.Dispose();

    private sealed class Removal(Action remove) : IDisposable
    {
        private Action? _remove = remove;
        public void Dispose() => Interlocked.Exchange(ref _remove, null)?.Invoke();
    }
}

/// <summary>Services required to host the isolated phone-only HTTP/WS API on a backend host.</summary>
internal sealed record PhoneServerServices(
    IAppDatabase Db,
    PhoneDevices Devices,
    PhonePairing Pairing,
    EngineRuntime Engine,
    IEngineDoor Door,
    NeedAnswers Answers,
    LiveHub Hub,
    RowStore Rows,
    SessionStore Sessions,
    SessionSummaries Summaries,
    AttachmentStore Attachments,
    IMachine LocalMachine,
    ITerminals Terminals,
    IGit Git,
    CheckoutWrites CheckoutWrites,
    PullRequestReader PullRequests,
    TopicSet Topics,
    TimeProvider Time,
    TextWriter Log,
    SessionBranches? Branches = null,
    WorkflowCommandRecovery? WorkflowRecovery = null);

/// <summary>
/// Isolated phone-only Kestrel listener serving ONLY <c>/phone/v1/*</c>.
/// Never exposes desktop <c>/socket</c>, <c>/socket/bulk</c>, <c>/socket/terminal</c>, or <c>/mcp</c>.
/// A bad or busy bind logs a clear message and returns null without failing host startup.
/// </summary>
internal sealed class PhoneServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly PhoneSocketTracker _sockets;
    private readonly PhonePush? _push;

    public Uri Address { get; }
    internal PhoneFilesGitHandlers FilesGit { get; }
    internal PhoneSocketTracker Sockets => _sockets;

    private PhoneServer(WebApplication app, Uri address, PhoneSocketTracker sockets, PhonePush? push, PhoneFilesGitHandlers filesGit)
    {
        _app = app;
        Address = address;
        _sockets = sockets;
        _push = push;
        FilesGit = filesGit;
    }

    public static async Task<PhoneServer?> TryStartAsync(PhoneConfig config, PhoneServerServices services, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(config.Bind)) return null;
        if (!PhoneConfig.TryParseBind(config.Bind, out var endpoint) || endpoint is null)
        {
            services.Log.WriteLine($"Phone listener not started on {config.Bind}: invalid bind address");
            return null;
        }

        var sockets = new PhoneSocketTracker();
        var orderLocks = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);
        async Task<OwnerPromptAccepted> OrderChatAsync(string key, Func<Task<OwnerPromptAccepted>> run, CancellationToken token)
        {
            var gate = orderLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(token);
            try { return await run(); }
            finally { gate.Release(); }
        }

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = ApiServer.ShutdownTimeout);
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            // Each phone route enforces its own exact byte limit and returns a JSON 413; Bearer admission runs first.
            kestrel.Limits.MaxRequestBodySize = null;
            kestrel.Listen(endpoint);
        });

        var app = builder.Build();
        app.Lifetime.ApplicationStopping.Register(sockets.CloseAll);
        app.UseWebSockets();
        // Bearer admission runs BEFORE any route handler reads a request body (except POST /phone/v1/pair).
        app.Use((context, next) => PhonePairRoutes.RequireDeviceAsync(context, next, services.Devices));

        var reads = new PhoneReadHandlers(services.Db, services.Devices, services.Sessions, services.Summaries,
            services.Rows, services.Attachments, services.LocalMachine, services.Engine, services.Git);
        var filesGit = new PhoneFilesGitHandlers(reads, services.Git, services.CheckoutWrites, services.PullRequests, services.Branches);
        var terminals = new PhoneTerminalHandlers(reads, services.Devices, services.Terminals, services.Topics, sockets);
        var runs = new PhoneRunsHandlers(services.Engine, services.Time, services.WorkflowRecovery);
        var live = new PhoneLiveSocket(services.Devices, reads, services.Hub, services.Topics, services.Engine, sockets);

        PhonePairRoutes.Register(app, services.Devices, services.Pairing);
        PhoneChatRoutes.Map(app, services.Door, services.Db.Writer, PhonePairRoutes.PeerOf, OrderChatAsync,
            PhoneDevices.EnsureCurrentPeer, id => reads.LocalSession(id) is not null);
        PhoneNeedsRoutes.Map(app, PhonePairRoutes.PeerOf, services.Engine, services.Answers, PhoneDevices.EnsureCurrentPeer);
        PhoneDeviceRoutes.Register(app, reads, filesGit, terminals, runs);
        PhoneLiveRoutes.Register(app, live, terminals);

        try
        {
            await app.StartAsync(ct);
            var listening = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var uri = new Uri(listening);
            services.Log.WriteLine($"Assembly phone listener on {uri}");
            var push = PhonePush.TryCreateFromKeyFile(config.FcmServiceAccountPath, services.Time, services.Log);
            push?.Start(services.Db, services.Devices, services.Engine);
            return new PhoneServer(app, uri, sockets, push, filesGit);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            services.Log.WriteLine($"Phone listener not started on {config.Bind}: {error.Message}");
            sockets.CloseAll();
            sockets.Dispose();
            await app.DisposeAsync();
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_push is not null) await _push.DisposeAsync();
        _sockets.CloseAll();
        try { await _app.StopAsync(CancellationToken.None); }
        finally
        {
            await _app.DisposeAsync();
            _sockets.Dispose();
        }
    }
}
