using System.Text.Json.Serialization;

namespace Assembly.Infrastructure.Resources;

internal sealed record ResourceEmptyArgs;

internal sealed record ResourceSampleProcessDto(
    int Pid,
    string Name,
    double CpuPercent,
    long PhysicalFootprintBytes,
    long RssBytes);

internal sealed record ResourceSampleAppPartDto(
    string Label,
    int Pid,
    double CpuPercent,
    long PhysicalFootprintBytes,
    long RssBytes);

internal sealed record ResourceSampleCategoryDto(
    string Label,
    double CpuPercent,
    long PhysicalFootprintBytes,
    long RssBytes,
    int ProcessCount);

internal sealed record ResourceSampleTotalsDto(
    double CpuPercent,
    long PhysicalFootprintBytes,
    long RssBytes,
    int ProcessCount,
    int ActiveSourceDirectoryReads);

internal sealed record ResourceConversationDiagnosticsDto(
    int DurableSessionRows,
    int LiveSessionOverlays,
    int LiveRuntimeHandles,
    int SidecarProcesses,
    int ActiveTurns,
    int PendingPermissions,
    int PendingInputs,
    int LiveToolCalls,
    int BackgroundWork,
    int SuspendableSessions,
    int AdapterPools);

internal sealed record ResourceDatabaseDiagnosticsDto(
    int SessionStoreOpenHandles,
    int SessionStoreActiveReads,
    int SessionStoreActiveWrites);

internal sealed record ResourceTerminalDiagnosticsDto(
    int LiveSessions,
    int TranscriptProjections,
    int UserPtys,
    int AgentToolPtys,
    int RunConfigurations,
    int BrowserAutomations,
    int ExitedSessionsRetained);

internal sealed record ResourceStreamDiagnosticsDto(
    int Workers,
    int Channels,
    int QueuedFrames,
    long QueuedBytes);

internal sealed record ResourceLanguageServerDiagnosticsDto(int RunningProcesses);

internal sealed record ResourceBrowserDiagnosticsDto(int NativeViews);

internal sealed record ResourceGcDiagnosticsDto(
    long TotalMemoryBytes,
    long HeapSizeBytes,
    long FragmentedBytes,
    long TotalCommittedBytes,
    long MemoryLoadBytes,
    long HighMemoryLoadThresholdBytes,
    long TotalAvailableMemoryBytes,
    long PinnedObjectsCount,
    int Gen0Collections,
    int Gen1Collections,
    int Gen2Collections,
    double PauseTimePercentage);

internal sealed record ResourceDiagnosticsDto(
    ResourceConversationDiagnosticsDto Conversations,
    ResourceDatabaseDiagnosticsDto Database,
    ResourceTerminalDiagnosticsDto Terminals,
    ResourceStreamDiagnosticsDto Streams,
    ResourceLanguageServerDiagnosticsDto LanguageServers,
    ResourceBrowserDiagnosticsDto Browser,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ResourceGcDiagnosticsDto? Gc = null);

internal sealed record ResourceSampleSessionDto(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OwnedId,
    string Label,
    string Kind,
    int RootPid,
    IReadOnlyList<ResourceSampleProcessDto> Processes);

internal sealed record ResourceSampleGroupDto(
    string Workspace,
    IReadOnlyList<ResourceSampleSessionDto> Sessions);

internal sealed record ResourceSampleAppDto(IReadOnlyList<ResourceSampleAppPartDto> Parts);

internal sealed record ResourceSampleDto(
    long GeneratedAtMs,
    ResourceSampleTotalsDto Totals,
    ResourceDiagnosticsDto Diagnostics,
    ResourceSampleAppDto App,
    IReadOnlyList<ResourceSampleCategoryDto> ProcessCategories,
    IReadOnlyList<ResourceSampleGroupDto> Groups);

internal sealed record ResourceStopProcessTreeArgs(
    int RootPid,
    string? OwnedId = null,
    IReadOnlyList<int>? ExpectedPids = null);

internal sealed record ResourceStopReceiptDto(
    string Action,
    int RootPid,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OwnedId,
    string Signal,
    string FollowUpSignal,
    int GraceSeconds,
    IReadOnlyList<int> StoppedPids,
    IReadOnlyList<int> AlreadyGonePids,
    string Message);

internal sealed record ResourceProcessDto(
    int Pid,
    int Ppid,
    int Pgid,
    double CpuPercent,
    long RssBytes,
    long ElapsedSeconds,
    string User,
    string Command,
    IReadOnlyList<int> ListeningPorts,
    string Owner,
    string? OwnerId,
    string? Root,
    long RegistryGeneration,
    bool CanStop,
    string? ProjectId,
    string? WorkspaceId,
    string? SessionName);

internal sealed record ResourceSnapshotDto(
    long Generation,
    long CapturedAtMs,
    IReadOnlyList<ResourceProcessDto> Processes,
    double TotalCpuPercent,
    long TotalRssBytes);

internal sealed record ResourceCancelResultDto(bool Cancelled);

internal sealed record ResourceStopOwnedArgs(
    int Pid,
    int? ExpectedPgid,
    long ExpectedGeneration,
    string? OwnerId,
    string? ExpectedRoot);

internal sealed record ResourceCommandReceiptDto(
    string Action,
    int Pid,
    int Pgid,
    string Owner,
    string? OwnerId,
    long RegistryGeneration,
    string Signal);

internal sealed record ResourceRootArgs(string Root);

internal sealed record ResourceMemoryPressureArgs(string Level);

internal sealed record ResourceUnavailableDto(bool Available, string Reason);

internal sealed record ResourceSetActiveSourceRootResultDto(string Root);

internal sealed record ReadDiskUsageArgs(bool Refresh = false);

internal sealed record DiskUsageEntryDto(
    string Id,
    string Label,
    string Path,
    string Category,
    string CategoryLabel,
    long Bytes,
    bool Reclaimable,
    bool Truncated);

internal sealed record DiskUsageSectionDto(
    string Id,
    string Label,
    string Root,
    long Bytes,
    long MeasuredAtMs,
    IReadOnlyList<DiskUsageEntryDto> Entries);

internal sealed record DiskUsageReportDto(
    long GeneratedAtMs,
    long TotalBytes,
    IReadOnlyList<DiskUsageSectionDto> Sections);

internal sealed record DiskReclaimArgs(string Path, string Category, long ExpectedBytes);

internal sealed record DiskReclaimReceiptDto(
    string Action,
    string Path,
    string Category,
    long ListedBytes,
    long ReclaimedBytes,
    string Message);

internal sealed record ResourceDiskRootDto(
    string RepositoryId,
    string WorkspaceId,
    string Path,
    string Kind,
    string Protection);

internal sealed record ReadDiskScanArgs(
    IReadOnlyList<ResourceDiskRootDto>? Roots,
    int? MaxDepth = null,
    int? MaxEntries = null);

internal sealed record WorkspaceDiskItemDto(string Path, long Bytes);

internal sealed record WorkspaceDiskEntryDto(
    string Id,
    string RepositoryId,
    string WorkspaceId,
    string Path,
    string Kind,
    long Bytes,
    long ReclaimableBytes,
    string Protection,
    IReadOnlyList<WorkspaceDiskItemDto> TopLevelItems);

internal sealed record DiskScanReportDto(
    long CapturedAtMs,
    IReadOnlyList<WorkspaceDiskEntryDto> Entries,
    long ScannedBytes,
    long ReclaimableBytes,
    bool Truncated);

internal sealed record CleanupWorkspaceDiskArgs(
    string RepositoryId,
    string WorkspaceId,
    string? RepositoryRoot,
    string Path,
    string Kind,
    string Protection,
    string ExpectedId,
    long ExpectedBytes,
    int? MaxDepth = null,
    int? MaxEntries = null);

internal sealed record ResourceCleanupReceiptDto(
    string Action,
    string EntryId,
    string Path,
    string Protection,
    long BeforeBytes,
    long AfterBytes,
    long ReclaimedBytes,
    string Message);

internal sealed record PlaywrightProcessInfoDto(
    int Pid,
    int Pgid,
    string? Name,
    string? Label,
    string? Elapsed,
    string? Command,
    string? Args);

internal sealed record PlaywrightSessionInfoDto(
    int Pgid,
    string? Label,
    IReadOnlyList<int> Pids,
    IReadOnlyList<PlaywrightProcessInfoDto> Processes);

internal sealed record PlaywrightCleanupFailureDto(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Pgid,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Pid,
    string Message);

internal sealed record PlaywrightCleanupResultDto(
    IReadOnlyList<int> TerminatedPgids,
    IReadOnlyList<int> TerminatedPids,
    IReadOnlyList<PlaywrightCleanupFailureDto> FailedPgids);

internal sealed record KillPlaywrightSessionArgs(int Pgid);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ResourceEmptyArgs))]
[JsonSerializable(typeof(ResourceSampleDto))]
[JsonSerializable(typeof(ResourceSampleTotalsDto))]
[JsonSerializable(typeof(ResourceStopProcessTreeArgs))]
[JsonSerializable(typeof(ResourceStopReceiptDto))]
[JsonSerializable(typeof(ResourceSnapshotDto))]
[JsonSerializable(typeof(ResourceCancelResultDto))]
[JsonSerializable(typeof(ResourceStopOwnedArgs))]
[JsonSerializable(typeof(ResourceCommandReceiptDto))]
[JsonSerializable(typeof(ResourceRootArgs))]
[JsonSerializable(typeof(ResourceMemoryPressureArgs))]
[JsonSerializable(typeof(ResourceUnavailableDto))]
[JsonSerializable(typeof(ResourceSetActiveSourceRootResultDto))]
[JsonSerializable(typeof(ReadDiskUsageArgs))]
[JsonSerializable(typeof(DiskUsageReportDto))]
[JsonSerializable(typeof(DiskReclaimArgs))]
[JsonSerializable(typeof(DiskReclaimReceiptDto))]
[JsonSerializable(typeof(ReadDiskScanArgs))]
[JsonSerializable(typeof(DiskScanReportDto))]
[JsonSerializable(typeof(CleanupWorkspaceDiskArgs))]
[JsonSerializable(typeof(ResourceCleanupReceiptDto))]
[JsonSerializable(typeof(IReadOnlyList<PlaywrightSessionInfoDto>))]
[JsonSerializable(typeof(PlaywrightCleanupResultDto))]
[JsonSerializable(typeof(KillPlaywrightSessionArgs))]
internal sealed partial class ResourcesJson : JsonSerializerContext;
