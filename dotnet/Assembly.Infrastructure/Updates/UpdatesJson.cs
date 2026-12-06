using System.Text.Json.Serialization;

namespace Assembly.Infrastructure.Updates;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CliCheckArgs([property: JsonRequired] string MachineId, [property: JsonRequired] string ProviderId,
    [property: JsonRequired] string AccountContext, [property: JsonRequired] string ConfigurationTargetId);

internal sealed record CliCheckResult(string MachineId, string ProviderId, string AccountContext, string ConfigurationTargetId,
    string? InstalledVersion, string Manager, string Source, CliCandidate? Candidate, string Comparison, string? Reason);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CliUpdateArgs([property: JsonRequired] string MachineId, [property: JsonRequired] string ProviderId,
    [property: JsonRequired] string AccountContext, [property: JsonRequired] string ConfigurationTargetId);

internal sealed record CliUpdateResult(string MachineId, string ProviderId, string AccountContext, string ConfigurationTargetId,
    string? PreviousVersion, string? InstalledVersion, bool Updated, string Message);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record InstalledArgs;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CancelArgs(string? Machine = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record StartArgs(string? Machine = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record InstallArgs([property: JsonRequired] string Machine, bool ResetUnrecognized = false);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CheckArgs(string? Machine = null);

/// <summary>False when one was already running, so this click joined it.</summary>
internal sealed record UpdateStarted(bool Started);

/// <summary>The check finished. What it found goes out on the machines topic, like every other check's.</summary>
internal sealed record UpdateChecked(bool Checked);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CliCheckArgs))]
[JsonSerializable(typeof(CliCheckResult))]
[JsonSerializable(typeof(CliUpdateArgs))]
[JsonSerializable(typeof(CliUpdateResult))]
[JsonSerializable(typeof(InstalledArgs))]
[JsonSerializable(typeof(CancelArgs))]
[JsonSerializable(typeof(StartArgs))]
[JsonSerializable(typeof(InstallArgs))]
[JsonSerializable(typeof(CheckArgs))]
[JsonSerializable(typeof(InstalledTools))]
[JsonSerializable(typeof(UpdateStarted))]
[JsonSerializable(typeof(UpdateChecked))]
[JsonSerializable(typeof(ApplyPreviewArgs))]
[JsonSerializable(typeof(ApplyPreviewSession))]
[JsonSerializable(typeof(ApplyPreviewTerminal))]
[JsonSerializable(typeof(ApplyPreviewMachine))]
[JsonSerializable(typeof(ApplyPreviewReply))]
[JsonSerializable(typeof(ApplyAllArgs))]
[JsonSerializable(typeof(ApplyAllReply))]
[JsonSerializable(typeof(CancelApplyWaitArgs))]
[JsonSerializable(typeof(CancelApplyWaitReply))]
internal sealed partial class UpdatesJson : JsonSerializerContext;
