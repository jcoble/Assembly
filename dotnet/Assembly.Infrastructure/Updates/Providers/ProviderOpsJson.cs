using System.Text.Json;
using System.Text.Json.Serialization;

namespace Assembly.Infrastructure.Updates.Providers;

internal sealed record ProviderCatalogRecipeDto(
    string Id,
    string Name,
    string Icon,
    bool HasExternalAdapter,
    string AdapterKind,
    string? AdapterName,
    string CliBinaryName,
    bool SupportsProxy,
    double EstimatedDownloadMb,
    string InstallSummary,
    string KeptConfigNote,
    IReadOnlyList<string> LaunchArgs,
    int SortOrder);

internal sealed record ProviderPolicyDto(
    string Provider,
    bool Provisioned,
    bool Enabled,
    bool AutoSyncRemotes,
    IReadOnlyList<string> MachineHolds,
    IReadOnlyList<string> PausedMachines);

internal sealed record ProviderDetectionDto(
    string Machine,
    string Provider,
    string CliStatus,
    string? CliVersion,
    string? LatestVersion,
    string? CliPath,
    string? Manager,
    bool? CliInstalledByAssembly,
    string AdapterStatus,
    string? AdapterVersion,
    string? LatestAdapterVersion,
    string? NodeStatus,
    double? EstimatedDownloadMb,
    bool? CustomPathMissing = null,
    bool? PausedSync = null,
    bool? RegionBlocked = null,
    bool? AuthHint = null,
    string? HealthCode = null,
    string? Detail = null);

internal sealed record ProviderCatalogDto(
    string LocalOs,
    string LocalMachineLabel,
    IReadOnlyList<string> Provisioned,
    IReadOnlyList<string> Disabled,
    IReadOnlyDictionary<string, IReadOnlyList<string>> MachineHolds,
    bool AutoUpdateTools,
    bool AutoDownloadUpdates,
    IReadOnlyList<ProviderCatalogRecipeDto> Recipes,
    IReadOnlyList<ProviderPolicyDto> Policies,
    IReadOnlyList<ProviderDetectionDto> Detections,
    IReadOnlyDictionary<string, IReadOnlyList<ProviderDetectionDto>> DetectionsByMachine);

internal sealed record ProviderProvisionOpDto(
    string OpId,
    string Machine,
    string Provider,
    string Component,
    string Kind,
    string State,
    string Phase,
    int StepIndex,
    int StepCount,
    string StepText,
    int? Percent,
    long? BytesDownloaded,
    long? BytesTotal,
    bool Cancellable,
    string? ErrorCode,
    string? ErrorDetail,
    string? RecoveryAction,
    string? PrereqCommand,
    long UpdatedMs);

internal sealed record ProviderUninstallMachineImpactDto(
    string Machine,
    string? Label,
    bool Connected,
    bool CliInstalled,
    bool AdapterInstalled,
    bool CliInstalledByAssembly,
    string? CliManager,
    string? CliPath,
    bool HasSharedBundle);

internal sealed record ProviderInspectUninstallReply(
    bool CanProceedSafely,
    IReadOnlyList<ActiveSessionBlockRef> BlockingSessions,
    int OpenTerminalsCount,
    IReadOnlyList<ProviderUninstallMachineImpactDto> AffectedMachines,
    IReadOnlyList<string> OfflineMachines,
    IReadOnlyList<string> PreservedPaths,
    IReadOnlyList<string> OptionalWipePaths,
    bool CliInstalledByAssembly,
    string? CliManager,
    string? CliPath,
    bool HasExternalAdapter,
    string? KeptConfigNote,
    string? ShellCommandName,
    bool SshUnreachable = false,
    string? ErrorDetail = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ProviderCatalogArgs;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ProviderDetectNowArgs(string? Machine = null, string? Provider = null);

internal sealed record ProviderDetectNowReply(
    string? Machine,
    ProviderCatalogDto Catalog,
    IReadOnlyList<ProviderDetectionDto> Snapshot,
    IReadOnlyList<ProviderDetectionDto> Detections);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ProviderProvisionArgs(
    [property: JsonRequired] string Provider,
    bool Provisioned = true,
    bool? IncludeOutdatedCliUpdate = null,
    bool? UpdateOutdated = null,
    IReadOnlyList<string>? Machines = null);

internal sealed record ProviderProvisionReply(
    IReadOnlyList<string> Provisioned,
    ProviderPolicyDto Policy,
    IReadOnlyList<ProviderProvisionOpDto> Operations);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ProviderInstallArgs(
    [property: JsonRequired] string Machine,
    [property: JsonRequired] string Provider,
    string Component = "all",
    string? Channel = null,
    bool ForceRepair = false,
    bool UpdateOutdated = false,
    bool ResetCustomPath = false);

internal sealed record ProviderInstallReply(
    string OpId,
    bool Started,
    ProviderProvisionOpDto? Operation,
    string? Reason = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ProviderUpdateComponentArgs(
    [property: JsonRequired] string Machine,
    [property: JsonRequired] string Provider,
    string Component = "all");

internal sealed record ProviderUpdateComponentReply(
    string OpId,
    bool Started,
    bool? Deferred = null,
    string? DeferReason = null,
    string? Reason = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ProviderCancelOpArgs([property: JsonRequired] string OpId, string? Machine = null);

internal sealed record ProviderCancelOpReply(bool Cancelled);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ProviderInspectUninstallArgs(
    [property: JsonRequired] string Scope,
    string? Machine = null,
    string? Provider = null,
    string? Component = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ProviderUninstallArgs(
    [property: JsonRequired] string Scope,
    string? Machine = null,
    string Provider = "",
    string? Component = null,
    bool RemovePreexistingCli = false,
    bool WipeConfigAndAuth = false,
    bool StopActiveSessions = false);

internal sealed record ProviderUninstallReply(
    IReadOnlyList<ProviderProvisionOpDto> Operations,
    IReadOnlyList<string> OfflineMachinesMarkedDisabled,
    IReadOnlyList<string> OfflineMachines,
    bool Uninstalled);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record UninstallRemoteArgs(
    [property: JsonRequired] string Name,
    bool DeleteRemoteData = false,
    bool PurgeLocalCache = false,
    bool StopActiveSessions = false);

internal sealed record UninstallRemoteReply(
    bool Uninstalled,
    string? RetiredMachineId = null,
    int PreservedHistoryCount = 0,
    bool SshUnreachable = false,
    string? ErrorCode = null,
    string? ErrorDetail = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record RemoteLocalInstallArgs(
    [property: JsonRequired] string Provider,
    string Component = "all",
    bool ForceRepair = false,
    bool UpdateOutdated = false,
    bool ResetCustomPath = false,
    string? AdapterTag = null,
    string? AdapterManifestSha256 = null,
    string? TargetVersion = null,
    string? WantProvidersCsv = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record RemoteLocalUninstallArgs(
    [property: JsonRequired] string Provider,
    string Component = "all",
    bool RemovePreexistingCli = false,
    bool WipeConfigAndAuth = false,
    bool CliInstalledByAssembly = false,
    string? ExpectedCliPath = null,
    string? ExpectedCliManager = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool StopActiveSessions = false);

internal sealed record RemoteLocalOpReply(
    bool Succeeded,
    bool CliInstalledByAssembly = false,
    string? CliPath = null,
    string? CliManager = null,
    string? AgentsRevision = null,
    string? ErrorCode = null,
    string? ErrorDetail = null,
    string? RecoveryAction = null,
    string? PrereqCommand = null);

internal sealed record RemoteOpStartedReply(string OpId);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record RemoteOpWaitArgs(
    [property: JsonRequired] string OpId,
    int LastSeq = 0,
    int WaitMs = 20_000);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record RemoteOpCancelArgs([property: JsonRequired] string OpId);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record RemoteStopSessionsArgs([property: JsonRequired] string[] SessionIds);

internal sealed record RemoteOpStatusReply(
    string OpId,
    int Seq,
    string State,
    string? Phase = null,
    int? StepIndex = null,
    int? StepCount = null,
    string? StepText = null,
    int? Percent = null,
    long? BytesDownloaded = null,
    long? BytesTotal = null,
    RemoteLocalOpReply? Result = null);

internal sealed record UninstallRemoteStatusReply(
    string OpId,
    bool Done,
    UninstallRemoteReply? Result = null);

internal sealed record CliOwnershipRecord(bool InstalledByAssembly, string? Path, string? Manager);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ProviderCatalogArgs))]
[JsonSerializable(typeof(ProviderCatalogDto))]
[JsonSerializable(typeof(ProviderCatalogRecipeDto))]
[JsonSerializable(typeof(ProviderPolicyDto))]
[JsonSerializable(typeof(ProviderDetectionDto))]
[JsonSerializable(typeof(ProviderDetectNowArgs))]
[JsonSerializable(typeof(ProviderDetectNowReply))]
[JsonSerializable(typeof(ProviderProvisionArgs))]
[JsonSerializable(typeof(ProviderProvisionReply))]
[JsonSerializable(typeof(ProviderInstallArgs))]
[JsonSerializable(typeof(ProviderInstallReply))]
[JsonSerializable(typeof(ProviderUpdateComponentArgs))]
[JsonSerializable(typeof(ProviderUpdateComponentReply))]
[JsonSerializable(typeof(ProviderCancelOpArgs))]
[JsonSerializable(typeof(ProviderCancelOpReply))]
[JsonSerializable(typeof(ProviderInspectUninstallArgs))]
[JsonSerializable(typeof(ProviderUninstallMachineImpactDto))]
[JsonSerializable(typeof(ProviderInspectUninstallReply))]
[JsonSerializable(typeof(ProviderUninstallArgs))]
[JsonSerializable(typeof(ProviderUninstallReply))]
[JsonSerializable(typeof(UninstallRemoteArgs))]
[JsonSerializable(typeof(UninstallRemoteReply))]
[JsonSerializable(typeof(UninstallRemoteStatusReply))]
[JsonSerializable(typeof(ProviderProvisionOpDto))]
[JsonSerializable(typeof(RemoteLocalInstallArgs))]
[JsonSerializable(typeof(RemoteLocalUninstallArgs))]
[JsonSerializable(typeof(RemoteLocalOpReply))]
[JsonSerializable(typeof(RemoteOpStartedReply))]
[JsonSerializable(typeof(RemoteOpWaitArgs))]
[JsonSerializable(typeof(RemoteOpCancelArgs))]
[JsonSerializable(typeof(RemoteStopSessionsArgs))]
[JsonSerializable(typeof(RemoteOpStatusReply))]
[JsonSerializable(typeof(IReadOnlyList<ProviderDetectionDto>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(Dictionary<string, List<string>>))]
[JsonSerializable(typeof(Dictionary<string, CliOwnershipRecord>))]
internal sealed partial class ProviderOpsJson : JsonSerializerContext;
