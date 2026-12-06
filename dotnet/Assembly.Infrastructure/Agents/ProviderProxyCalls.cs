using System.Net;
using System.Net.Sockets;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Remote.Forwarding;

namespace Assembly.Infrastructure.Agents;

/// <summary>
/// Owner-only RPC surface for in-app US proxy preferences/lifecycle on Desktop (<c>providers/proxyStatus</c>,
/// <c>providers/proxySave</c>) and ephemeral lease handoff on Remote (<c>providers/setProxyLease</c>,
/// <c>providers/clearProxyLease</c>).
/// </summary>
internal sealed class ProviderProxyCalls(
    RuntimeProxyRegistry? registry = null,
    UsProxyCoordinator? coordinator = null,
    Func<IPAddress, int, CancellationToken, Task<bool>>? probeTcpAsync = null) : IFeature
{
    private static readonly TimeSpan ReachabilityProbeTimeout = TimeSpan.FromSeconds(2);
    private readonly Func<IPAddress, int, CancellationToken, Task<bool>> _probeTcpAsync = probeTcpAsync ?? ProbeTcpConnectAsync;

    public void Register(ICallRegistry calls)
    {
        var json = ProxyJsonContext.Default;
        if (coordinator is not null)
        {
            calls.Read("providers", "proxyStatus", json.ProxyStatusArgs, json.ProxyStatusReply, StatusAsync);
            calls.Write("providers", "proxySave", json.ProxySaveArgs, json.ProxyStatusReply,
                async (args, call) =>
                {
                    var reply = await SaveAsync(args, call);
                    return _ => reply;
                }, order: args => $"providers/proxy/{args?.Machine?.Length ?? 0}:{args?.Machine}/{args?.Provider?.Length ?? 0}:{args?.Provider}");
        }

        if (registry is not null)
        {
            calls.Write("providers", "setProxyLease", json.SetProxyLeaseArgs, json.ProxyLeaseReply,
                async (args, call) =>
                {
                    var reply = await SetLeaseAsync(args, call);
                    return _ => reply;
                }, order: args => $"providers/proxyLease/{args?.Provider?.Length ?? 0}:{args?.Provider}");

            calls.Write("providers", "clearProxyLease", json.ClearProxyLeaseArgs, json.ProxyLeaseReply,
                async (args, call) =>
                {
                    var reply = ClearLease(args, call);
                    await Task.CompletedTask;
                    return _ => reply;
                }, order: args => $"providers/proxyLease/{args?.Provider?.Length ?? 0}:{args?.Provider}");
        }
    }

    internal async Task<ProxyStatusReply> StatusAsync(ProxyStatusArgs args, CallContext call)
    {
        RequireOwner(call);
        if (args is null || coordinator is null) throw Refusal("bad_args");
        return await coordinator.GetStatusAsync(args.Machine, args.Provider, call.Cancellation);
    }

    internal async Task<ProxyStatusReply> SaveAsync(ProxySaveArgs args, CallContext call)
    {
        RequireOwner(call);
        if (args is null || coordinator is null) throw Refusal("bad_args");
        return await coordinator.SaveModeAsync(args.Machine, args.Provider, args.Mode, call.Cancellation);
    }

    internal async Task<ProxyLeaseReply> SetLeaseAsync(SetProxyLeaseArgs args, CallContext call)
    {
        RequireOwner(call);
        if (args is null || registry is null || string.IsNullOrWhiteSpace(args.Provider)
            || string.IsNullOrWhiteSpace(args.ProxyUrl) || string.IsNullOrWhiteSpace(args.Mode))
            throw Refusal("bad_args");
        if (!RuntimeProxyRegistry.TryParseEndpoint(args.ProxyUrl, out var address, out var port))
            throw Refusal("bad_args");

        if (args.ProbeReachability)
        {
            var reachable = await _probeTcpAsync(address, port, call.Cancellation);
            if (!reachable)
                return new ProxyLeaseReply(args.Provider, Active: false, args.Mode, Reachable: false, Error: "proxy_unreachable");
        }

        registry.SetLease(args.Provider, call.Connection, args.ProxyUrl, args.Mode, call.Closed);
        return new ProxyLeaseReply(args.Provider, Active: true, args.Mode, Reachable: true);
    }

    internal ProxyLeaseReply ClearLease(ClearProxyLeaseArgs args, CallContext call)
    {
        RequireOwner(call);
        if (args is null || registry is null || string.IsNullOrWhiteSpace(args.Provider))
            throw Refusal("bad_args");
        registry.ClearLease(args.Provider, call.Connection);
        return new ProxyLeaseReply(args.Provider, Active: false, "off", Reachable: false);
    }

    private static async Task<bool> ProbeTcpConnectAsync(IPAddress address, int port, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ReachabilityProbeTimeout);
        using var client = new TcpClient(address.AddressFamily);
        try
        {
            await client.ConnectAsync(address, port, deadline.Token);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void RequireOwner(CallContext call)
    {
        if (call.Peer is not OwnerPeer) throw Refusal("forbidden");
        call.Cancellation.ThrowIfCancellationRequested();
    }

    private static CallFailed Refusal(string reason) => new("Provider proxy controls are unavailable.", reason);
}
