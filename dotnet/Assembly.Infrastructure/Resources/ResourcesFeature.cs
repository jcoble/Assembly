using Assembly.Application.Common;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Terminal;

namespace Assembly.Infrastructure.Resources;

/// <summary>
/// Owner-only Resource Manager (<c>resource-manager/*</c>) RPCs: on-demand CPU/RAM/RSS sampling,
/// verified owned process-tree stopping, workspace disk usage &amp; bounded cancellable disk scans,
/// and safe Playwright session management. Zero background polling when closed.
/// </summary>
internal sealed class ResourcesFeature : IFeature, IDisposable
{
    internal const string FeatureName = "resource-manager";

    private readonly ResourceSampleService _samples;
    private readonly ResourceDiskService _disk;
    private readonly PlaywrightProcessService _playwright;
    private readonly Lock _rootGate = new();
    private string? _activeSourceRoot;

    public ResourcesFeature(
        IAppDatabase db,
        TerminalHost? terminals,
        SessionRegistry? sessions,
        BackgroundWork work,
        TimeProvider time,
        string appHome,
        IResourceProcessSystem? system = null,
        string? userHome = null,
        Func<CancellationToken, IReadOnlyList<string>>? extraAuthorizedRoots = null,
        Action<string>? onScanStep = null)
    {
        var processSystem = system ?? new UnixResourceProcessSystem();
        _samples = new ResourceSampleService(db, terminals, sessions, work, processSystem, time);
        _disk = new ResourceDiskService(db, terminals, processSystem, time, appHome, userHome, extraAuthorizedRoots, onScanStep);
        _playwright = new PlaywrightProcessService(processSystem, work, time);
    }

    internal string? ActiveSourceRoot
    {
        get { lock (_rootGate) return _activeSourceRoot; }
    }

    public void Register(ICallRegistry calls)
    {
        calls.Read(FeatureName, "readSample", ResourcesJson.Default.ResourceEmptyArgs, ResourcesJson.Default.ResourceSampleDto, ReadSampleAsync);
        calls.Read(FeatureName, "readTotals", ResourcesJson.Default.ResourceEmptyArgs, ResourcesJson.Default.ResourceSampleTotalsDto, ReadTotalsAsync);
        calls.Write(FeatureName, "stopProcessTree", ResourcesJson.Default.ResourceStopProcessTreeArgs, ResourcesJson.Default.ResourceStopReceiptDto, StopProcessTreeAsync);

        calls.Read(FeatureName, "readSnapshot", ResourcesJson.Default.ResourceEmptyArgs, ResourcesJson.Default.ResourceSnapshotDto, ReadSnapshotAsync);
        calls.Read(FeatureName, "cancelSnapshot", ResourcesJson.Default.ResourceEmptyArgs, ResourcesJson.Default.ResourceCancelResultDto, CancelSnapshotAsync);
        calls.Write(FeatureName, "stopOwnedResource", ResourcesJson.Default.ResourceStopOwnedArgs, ResourcesJson.Default.ResourceCommandReceiptDto, StopOwnedResourceAsync);

        calls.Read(FeatureName, "restartLanguageServer", ResourcesJson.Default.ResourceRootArgs, ResourcesJson.Default.ResourceUnavailableDto, RestartLanguageServerAsync);
        calls.Read(FeatureName, "applyMemoryPressure", ResourcesJson.Default.ResourceMemoryPressureArgs, ResourcesJson.Default.ResourceUnavailableDto, ApplyMemoryPressureAsync);
        calls.Read(FeatureName, "readLanguageServerLog", ResourcesJson.Default.ResourceRootArgs, ResourcesJson.Default.ResourceUnavailableDto, ReadLanguageServerLogAsync);
        calls.Write(FeatureName, "setActiveSourceRoot", ResourcesJson.Default.ResourceRootArgs, ResourcesJson.Default.ResourceSetActiveSourceRootResultDto, SetActiveSourceRootAsync);

        calls.Read(FeatureName, "readDiskUsage", ResourcesJson.Default.ReadDiskUsageArgs, ResourcesJson.Default.DiskUsageReportDto, ReadDiskUsageAsync);
        calls.Write(FeatureName, "reclaimDiskEntry", ResourcesJson.Default.DiskReclaimArgs, ResourcesJson.Default.DiskReclaimReceiptDto, ReclaimDiskEntryAsync);
        calls.Read(FeatureName, "readDiskScan", ResourcesJson.Default.ReadDiskScanArgs, ResourcesJson.Default.DiskScanReportDto, ReadDiskScanAsync);
        calls.Read(FeatureName, "cancelDiskScan", ResourcesJson.Default.ResourceEmptyArgs, ResourcesJson.Default.ResourceCancelResultDto, CancelDiskScanAsync);
        calls.Write(FeatureName, "cleanupWorkspaceDisk", ResourcesJson.Default.CleanupWorkspaceDiskArgs, ResourcesJson.Default.ResourceCleanupReceiptDto, CleanupWorkspaceDiskAsync);

        calls.Read(FeatureName, "listPlaywrightSessions", ResourcesJson.Default.ResourceEmptyArgs, ResourcesJson.Default.IReadOnlyListPlaywrightSessionInfoDto, ListPlaywrightSessionsAsync);
        calls.Write(FeatureName, "killAllPlaywrightSessions", ResourcesJson.Default.ResourceEmptyArgs, ResourcesJson.Default.PlaywrightCleanupResultDto, KillAllPlaywrightSessionsAsync);
        calls.Write(FeatureName, "killPlaywrightSession", ResourcesJson.Default.KillPlaywrightSessionArgs, ResourcesJson.Default.PlaywrightCleanupResultDto, KillPlaywrightSessionAsync);

        calls.Closed(connection =>
        {
            _samples.CancelForConnection(connection);
            _disk.CancelForConnection(connection);
        });
    }

    internal async Task<ResourceSampleDto> ReadSampleAsync(ResourceEmptyArgs _, CallContext call)
    {
        RequireOwner(call);
        return await _samples.ReadSampleAsync(call.Cancellation);
    }

    internal async Task<ResourceSampleTotalsDto> ReadTotalsAsync(ResourceEmptyArgs _, CallContext call)
    {
        RequireOwner(call);
        return await _samples.ReadTotalsAsync(call.Cancellation);
    }

    internal async Task<Func<IWriteScope, ResourceStopReceiptDto>> StopProcessTreeAsync(
        ResourceStopProcessTreeArgs args,
        CallContext call)
    {
        RequireOwner(call);
        var receipt = await _samples.StopProcessTreeAsync(args, call.Cancellation);
        return _ => receipt;
    }

    internal async Task<ResourceSnapshotDto> ReadSnapshotAsync(ResourceEmptyArgs _, CallContext call)
    {
        RequireOwner(call);
        return await _samples.ReadSnapshotAsync(call.Connection, call.Cancellation);
    }

    internal Task<ResourceCancelResultDto> CancelSnapshotAsync(ResourceEmptyArgs _, CallContext call)
    {
        RequireOwner(call);
        _samples.CancelSnapshots();
        return Task.FromResult(new ResourceCancelResultDto(true));
    }

    internal async Task<Func<IWriteScope, ResourceCommandReceiptDto>> StopOwnedResourceAsync(
        ResourceStopOwnedArgs args,
        CallContext call)
    {
        RequireOwner(call);
        var receipt = await _samples.StopOwnedResourceAsync(args, call.Cancellation);
        return _ => receipt;
    }

    internal Task<ResourceUnavailableDto> RestartLanguageServerAsync(ResourceRootArgs args, CallContext call)
    {
        RequireOwner(call);
        return Task.FromResult(new ResourceUnavailableDto(
            false,
            "Language-server restart is not available in this backend yet."));
    }

    internal Task<ResourceUnavailableDto> ApplyMemoryPressureAsync(ResourceMemoryPressureArgs args, CallContext call)
    {
        RequireOwner(call);
        return Task.FromResult(new ResourceUnavailableDto(
            false,
            "Memory-pressure actions are not available in this backend yet."));
    }

    internal Task<ResourceUnavailableDto> ReadLanguageServerLogAsync(ResourceRootArgs args, CallContext call)
    {
        RequireOwner(call);
        return Task.FromResult(new ResourceUnavailableDto(
            false,
            "Language-server logs are not available in this backend yet."));
    }

    internal Task<Func<IWriteScope, ResourceSetActiveSourceRootResultDto>> SetActiveSourceRootAsync(
        ResourceRootArgs args,
        CallContext call)
    {
        RequireOwner(call);
        var raw = args.Root?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(raw) || raw.Contains('\0') || !Path.IsPathFullyQualified(raw))
            throw new CallBadArguments("A full existing directory path is required.");
        if (raw.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Any(segment => segment == ".."))
            throw new CallBadArguments("Parent traversal segments are not allowed.");
        if (!Directory.Exists(raw))
            throw new CallFailed($"Source root does not exist: {raw}", "not_found");
        var canonical = Path.GetFullPath(raw).TrimEnd('/');
        if (canonical.Length == 0) canonical = "/";
        lock (_rootGate) _activeSourceRoot = canonical;
        return Task.FromResult<Func<IWriteScope, ResourceSetActiveSourceRootResultDto>>(_ => new(canonical));
    }

    internal async Task<DiskUsageReportDto> ReadDiskUsageAsync(ReadDiskUsageArgs args, CallContext call)
    {
        RequireOwner(call);
        return await _disk.ReadDiskUsageAsync(args.Refresh, call.Cancellation);
    }

    internal async Task<Func<IWriteScope, DiskReclaimReceiptDto>> ReclaimDiskEntryAsync(
        DiskReclaimArgs args,
        CallContext call)
    {
        RequireOwner(call);
        var receipt = await _disk.ReclaimDiskEntryAsync(args, call.Cancellation);
        return _ => receipt;
    }

    internal async Task<DiskScanReportDto> ReadDiskScanAsync(ReadDiskScanArgs args, CallContext call)
    {
        RequireOwner(call);
        return await _disk.ReadDiskScanAsync(args, call.Connection, call.Cancellation);
    }

    internal Task<ResourceCancelResultDto> CancelDiskScanAsync(ResourceEmptyArgs _, CallContext call)
    {
        RequireOwner(call);
        _disk.CancelAllScans();
        return Task.FromResult(new ResourceCancelResultDto(true));
    }

    internal async Task<Func<IWriteScope, ResourceCleanupReceiptDto>> CleanupWorkspaceDiskAsync(
        CleanupWorkspaceDiskArgs args,
        CallContext call)
    {
        RequireOwner(call);
        var receipt = await _disk.CleanupWorkspaceDiskAsync(args, call.Cancellation);
        return _ => receipt;
    }

    internal async Task<IReadOnlyList<PlaywrightSessionInfoDto>> ListPlaywrightSessionsAsync(
        ResourceEmptyArgs _,
        CallContext call)
    {
        RequireOwner(call);
        return await _playwright.ListSessionsAsync(call.Cancellation);
    }

    internal async Task<Func<IWriteScope, PlaywrightCleanupResultDto>> KillAllPlaywrightSessionsAsync(
        ResourceEmptyArgs _,
        CallContext call)
    {
        RequireOwner(call);
        var result = await _playwright.KillAllSessionsAsync(call.Cancellation);
        return _ => result;
    }

    internal async Task<Func<IWriteScope, PlaywrightCleanupResultDto>> KillPlaywrightSessionAsync(
        KillPlaywrightSessionArgs args,
        CallContext call)
    {
        RequireOwner(call);
        var result = await _playwright.KillSessionAsync(args.Pgid, call.Cancellation);
        return _ => result;
    }

    public void Dispose()
    {
        _samples.CancelSnapshots();
        _disk.CancelAllScans();
    }

    private static void RequireOwner(CallContext call)
    {
        if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
        call.Cancellation.ThrowIfCancellationRequested();
        call.Closed.ThrowIfCancellationRequested();
    }
}
