using System.Text.Json;
using Assembly.Application.Common.Calls;

namespace Assembly.Infrastructure.Updates.Providers;

/// <summary>
/// Registers the owner-side <c>provider_ops</c> WebSocket topic and <c>providers/*</c> + <c>machines/uninstallRemote</c>
/// RPCs on <see cref="DesktopBackend"/>.
/// </summary>
internal sealed class ProviderOpsFeature(
    ProviderOpsStore opsStore,
    ProviderProvisioningService provisioning,
    RemoteHostUninstallService remoteHostUninstall) : IFeature
{
    public void Register(ICallRegistry calls)
    {
        calls.Topic(ProviderOpsStore.TopicName, ProviderOpsJson.Default.ProviderProvisionOpDto,
            op => op.Machine,
            (key, _) => [.. opsStore.Snapshot(key)]);

        calls.Read("providers", "catalog", ProviderOpsJson.Default.ProviderCatalogArgs, ProviderOpsJson.Default.ProviderCatalogDto,
            (_, call) => call.Peer is OwnerPeer
                ? provisioning.CatalogAsync(call.Cancellation)
                : throw new CallFailed("Owner access is required.", "forbidden"));

        calls.Read("providers", "detectNow", ProviderOpsJson.Default.ProviderDetectNowArgs, ProviderOpsJson.Default.ProviderDetectNowReply,
            (args, call) => call.Peer is OwnerPeer
                ? provisioning.DetectNowAsync(args, call.Cancellation)
                : throw new CallFailed("Owner access is required.", "forbidden"));

        calls.Read("providers", "provision", ProviderOpsJson.Default.ProviderProvisionArgs, ProviderOpsJson.Default.ProviderProvisionReply,
            (args, call) => call.Peer is OwnerPeer
                ? provisioning.ProvisionAsync(args, call.Cancellation)
                : throw new CallFailed("Owner access is required.", "forbidden"));

        calls.Read("providers", "install", ProviderOpsJson.Default.ProviderInstallArgs, ProviderOpsJson.Default.ProviderInstallReply,
            (args, call) => call.Peer is OwnerPeer
                ? provisioning.InstallAsync(args, call.Cancellation)
                : throw new CallFailed("Owner access is required.", "forbidden"));

        calls.Read("providers", "updateComponent", ProviderOpsJson.Default.ProviderUpdateComponentArgs, ProviderOpsJson.Default.ProviderUpdateComponentReply,
            (args, call) => call.Peer is OwnerPeer
                ? provisioning.UpdateComponentAsync(args, call.Cancellation)
                : throw new CallFailed("Owner access is required.", "forbidden"));

        calls.Read("providers", "cancelOp", ProviderOpsJson.Default.ProviderCancelOpArgs, ProviderOpsJson.Default.ProviderCancelOpReply,
            (args, call) => call.Peer is OwnerPeer
                ? Task.FromResult(provisioning.CancelOp(args))
                : throw new CallFailed("Owner access is required.", "forbidden"));

        calls.Read("providers", "inspectUninstall", ProviderOpsJson.Default.ProviderInspectUninstallArgs, ProviderOpsJson.Default.ProviderInspectUninstallReply,
            (args, call) => call.Peer is OwnerPeer
                ? provisioning.InspectUninstallAsync(args, call.Cancellation)
                : throw new CallFailed("Owner access is required.", "forbidden"));

        calls.Read("providers", "uninstall", ProviderOpsJson.Default.ProviderUninstallArgs, ProviderOpsJson.Default.ProviderUninstallReply,
            (args, call) => call.Peer is OwnerPeer
                ? provisioning.UninstallAsync(args, call.Cancellation)
                : throw new CallFailed("Owner access is required.", "forbidden"));

        calls.Read("machines", "uninstallRemote", ProviderOpsJson.Default.UninstallRemoteArgs, ProviderOpsJson.Default.UninstallRemoteReply,
            (args, call) => call.Peer is OwnerPeer
                ? remoteHostUninstall.UninstallAsync(args, call.Cancellation)
                : throw new CallFailed("Owner access is required.", "forbidden"));
    }
}
