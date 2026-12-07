using System.Text.Json;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;

namespace Assembly.Infrastructure.Updates;

// Obtained from the owning installation/profile authority, never caller-supplied check arguments.
// No descriptor/environment or authentication token is copied off the remote.
internal sealed record RemoteCliBinding(SavedMachine Profile, string MachineId, string InstallationId,
    string CaptureFile, AgentCommand HelperCommand, string VendorFamily, string ProviderId,
    string AccountContext, string ConfigurationTargetId, string ProfileGeneration);

internal sealed class RemoteCliClient(HttpClient http, TimeProvider time,
    Func<SshCliReadInvocation, CancellationToken, CancellationToken, Task<byte[]>>? readProcess = null)
{
    internal async Task<CliCheckResult> CheckAsync(RemoteCliBinding binding, CliCheckArgs request,
        Func<RemoteCliBinding?> currentBinding, CancellationToken caller, CancellationToken hostStop)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20), time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(caller, hostStop, deadline.Token);
        try { return await CheckCapturedAsync(binding, request, currentBinding, stop.Token, hostStop); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            caller.ThrowIfCancellationRequested(); hostStop.ThrowIfCancellationRequested();
            return new(request.MachineId, request.ProviderId, request.AccountContext, request.ConfigurationTargetId,
                null, "unknown", "unknown", null, "unverified", "timeout");
        }
    }

    private async Task<CliCheckResult> CheckCapturedAsync(RemoteCliBinding binding, CliCheckArgs request,
        Func<RemoteCliBinding?> currentBinding, CancellationToken caller, CancellationToken hostStop)
    {
        RequireSame();
        var hasReleaseFeed = CliReleaseSource.Supports(binding.VendorFamily);
        CliCandidate? candidate = null; string? releaseReason = null;
        if (hasReleaseFeed)
        {
            try { candidate = await new CliReleaseSource(http, time).LatestAsync(binding.VendorFamily, caller); }
            catch (CallFailed) { releaseReason = "release_unverified"; }
        }
        RequireSame();
        var command = FixedInvocation(binding);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, UpdatesJson.Default.CliCheckArgs);
        var read = readProcess ?? new SshUpdateProcess(time).ReadAsync;
        var output = await read(new(command, Request: bytes), caller, hostStop);
        RemoteCliReadResult result;
        try
        {
            using var document = JsonDocument.Parse(output);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                document.RootElement.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() != 1)) throw Failure("invalid_remote_result");
            result = JsonSerializer.Deserialize(output, RemoteCliJson.Default.RemoteCliReadResult) ?? throw Failure("invalid_remote_result");
        }
        catch (JsonException) { throw Failure("invalid_remote_result"); }
        if (result.MachineId != binding.MachineId || result.InstallationId != binding.InstallationId ||
            result.ProviderId != request.ProviderId || result.AccountContext != request.AccountContext ||
            result.ConfigurationTargetId != request.ConfigurationTargetId ||
            result.InstalledVersion is not null && !CliVersion.IsStable(result.InstalledVersion) ||
            result.Manager is not ("npm" or "pnpm" or "native" or "standalone" or "homebrew" or "custom" or "external_managed" or "unknown") ||
            result.Source is not ("npm" or "pnpm" or "native" or "standalone" or "homebrew" or "custom" or "unknown") ||
            result.Reason is not (null or "probe_failed" or "unsupported_provider" or "cli_missing" or "unrecognized_version" or
                "installation_changed" or "selection_changed" or "timeout" or "start_failed" or "output_too_large" or "nonzero_exit" or
                "external_managed" or "permission_denied" or "prereq_missing" or "active_sessions_running"))
            throw Failure("invalid_remote_result");
        RequireSame();
        var reason = result.Reason ?? releaseReason;
        var comparison = reason is not null || result.InstalledVersion is null ? "unverified"
            : result.Manager == "homebrew" ? "external_managed"
            : !hasReleaseFeed && CliCommand.UpdatesItself(binding.VendorFamily) ? "self_managed"
            : candidate is null ? "unverified"
            : result.Manager is not ("npm" or "pnpm" or "native" or "standalone") ? "unsupported"
            : CliVersion.Compare(result.InstalledVersion, candidate.Version);
        if (comparison == "unsupported") reason = "unsupported_installation";
        else if (comparison == "external_managed") reason = "external_managed";
        return new(request.MachineId, request.ProviderId, request.AccountContext, request.ConfigurationTargetId,
            result.InstalledVersion, result.Manager, result.Source, candidate, comparison, reason);

        void RequireSame() => RequireBindingSame(binding, request.MachineId, request.ProviderId, request.AccountContext, request.ConfigurationTargetId, currentBinding, caller, hostStop);
    }

    internal async Task<CliUpdateResult> UpdateAsync(RemoteCliBinding binding, CliUpdateArgs request,
        Func<RemoteCliBinding?> currentBinding, CancellationToken caller, CancellationToken hostStop)
    {
        using var deadline = new CancellationTokenSource(CliCommand.InstallTimeout, time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(caller, hostStop, deadline.Token);
        try { return await UpdateCapturedAsync(binding, request, currentBinding, stop.Token, hostStop); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            caller.ThrowIfCancellationRequested(); hostStop.ThrowIfCancellationRequested();
            throw new CallFailed("CLI update timed out.", "timeout");
        }
    }

    private async Task<CliUpdateResult> UpdateCapturedAsync(RemoteCliBinding binding, CliUpdateArgs request,
        Func<RemoteCliBinding?> currentBinding, CancellationToken caller, CancellationToken hostStop)
    {
        RequireBindingSame(binding, request.MachineId, request.ProviderId, request.AccountContext, request.ConfigurationTargetId, currentBinding, caller, hostStop);
        string? targetVersion = null;
        if (!CliCommand.UpdatesItself(binding.VendorFamily))
        {
            try { targetVersion = (await new CliReleaseSource(http, time).LatestAsync(binding.VendorFamily, caller)).Version; }
            catch (CallFailed) { targetVersion = null; }
        }
        RequireBindingSame(binding, request.MachineId, request.ProviderId, request.AccountContext, request.ConfigurationTargetId, currentBinding, caller, hostStop);
        var command = FixedUpdateInvocation(binding);
        var payload = new RemoteCliUpdateRequest(request.MachineId, request.ProviderId, request.AccountContext, request.ConfigurationTargetId, targetVersion);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, RemoteCliJson.Default.RemoteCliUpdateRequest);
        var output = readProcess is not null
            ? await readProcess(new(command, Request: bytes), caller, hostStop)
            : await new SshUpdateProcess(time).ReadAsync(new(command, Request: bytes), caller, hostStop, CliCommand.InstallTimeout);
        RemoteCliUpdateResult result;
        try
        {
            using var document = JsonDocument.Parse(output);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                document.RootElement.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() != 1)) throw UpdateFailure("invalid_remote_result");
            result = JsonSerializer.Deserialize(output, RemoteCliJson.Default.RemoteCliUpdateResult) ?? throw UpdateFailure("invalid_remote_result");
        }
        catch (JsonException) { throw UpdateFailure("invalid_remote_result"); }
        if (result.MachineId != binding.MachineId || result.InstallationId != binding.InstallationId ||
            result.ProviderId != request.ProviderId || result.AccountContext != request.AccountContext ||
            result.ConfigurationTargetId != request.ConfigurationTargetId ||
            result.PreviousVersion is not null && !CliVersion.IsStable(result.PreviousVersion) ||
            result.InstalledVersion is not null && !CliVersion.IsStable(result.InstalledVersion) ||
            result.Reason is not (null or "probe_failed" or "unsupported_provider" or "cli_missing" or "unrecognized_version" or
                "installation_changed" or "selection_changed" or "timeout" or "start_failed" or "output_too_large" or "nonzero_exit" or
                "unsupported_installation" or "release_unverified" or "npm_missing" or "version_readback_mismatch" or "update_failed" or
                "external_managed" or "permission_denied" or "prereq_missing" or "active_sessions_running"))
            throw UpdateFailure("invalid_remote_result");
        RequireBindingSame(binding, request.MachineId, request.ProviderId, request.AccountContext, request.ConfigurationTargetId, currentBinding, caller, hostStop);
        if (result.Reason is not null)
            throw new CallFailed(SafeUpdateFailureMessage(result.Reason), result.Reason);
        if (result.InstalledVersion is null)
            throw UpdateFailure("invalid_remote_result");
        var message = result.Updated && result.PreviousVersion is not null
            ? $"Updated from {result.PreviousVersion} to {result.InstalledVersion}."
            : $"Already up to date ({result.InstalledVersion}).";
        return new(request.MachineId, request.ProviderId, request.AccountContext, request.ConfigurationTargetId,
            result.PreviousVersion, result.InstalledVersion, result.Updated, message);
    }

    private static void RequireBindingSame(RemoteCliBinding binding, string machineId, string providerId,
        string accountContext, string configurationTargetId, Func<RemoteCliBinding?> currentBinding,
        CancellationToken caller, CancellationToken hostStop)
    {
        caller.ThrowIfCancellationRequested(); hostStop.ThrowIfCancellationRequested();
        var current = currentBinding();
        if (current is null || current.Profile != binding.Profile || current.MachineId != binding.MachineId ||
            current.ProfileGeneration != binding.ProfileGeneration ||
            current.InstallationId != binding.InstallationId || current.CaptureFile != binding.CaptureFile ||
            current.VendorFamily != binding.VendorFamily || current.ProviderId != binding.ProviderId ||
            current.AccountContext != binding.AccountContext || current.ConfigurationTargetId != binding.ConfigurationTargetId ||
            current.HelperCommand.FileName != binding.HelperCommand.FileName ||
            current.HelperCommand.WorkingDirectory != binding.HelperCommand.WorkingDirectory ||
            !current.HelperCommand.Arguments.SequenceEqual(binding.HelperCommand.Arguments) ||
            machineId != binding.MachineId || providerId != binding.ProviderId ||
            accountContext != binding.AccountContext || configurationTargetId != binding.ConfigurationTargetId ||
            !CliCommand.Supports(binding.VendorFamily)) throw Failure("selection_changed");
    }

    internal static AgentCommand FixedInvocation(RemoteCliBinding binding) => FixedSubcommandInvocation(binding, "cli-read");

    internal static AgentCommand FixedUpdateInvocation(RemoteCliBinding binding) => FixedSubcommandInvocation(binding, "cli-update");

    private static AgentCommand FixedSubcommandInvocation(RemoteCliBinding binding, string subcommand)
    {
        var helper = binding.HelperCommand;
        if (!Path.IsPathFullyQualified(binding.CaptureFile) || !Path.IsPathFullyQualified(helper.FileName) ||
            !Path.IsPathFullyQualified(helper.WorkingDirectory) || helper.Environment?.Count > 0 || helper.ReplaceEnvironment ||
            !Guid.TryParseExact(binding.ProfileGeneration, "N", out _) || !Guid.TryParseExact(binding.InstallationId, "N", out _) || string.IsNullOrWhiteSpace(binding.Profile.Ssh) ||
            binding.Profile.Ssh.StartsWith('-') || binding.Profile.Ssh.Any(char.IsControl)) throw Failure("configuration_unavailable");
        var words = new[] { helper.FileName }.Concat(helper.Arguments).Concat([subcommand, "--capture", binding.CaptureFile]);
        var remote = "cd -- " + Quote(helper.WorkingDirectory) + " && exec " + string.Join(' ', words.Select(Quote));
        // Port is the backend listener port. SSH configuration/trust supplies its own port and authentication.
        return new("ssh", ["-T", "-S", "none", "-o", "BatchMode=yes", "-o", "ServerAliveInterval=5",
            "-o", "ServerAliveCountMax=2", "--", binding.Profile.Ssh, remote], Environment.CurrentDirectory);
    }

    private static string SafeUpdateFailureMessage(string reason) => reason switch
    {
        "unsupported_installation" => "This CLI was not installed with npm; update it the way it was installed.",
        "npm_missing" => "npm is required to update this CLI.",
        "release_unverified" => "Verified release version is unavailable.",
        "version_readback_mismatch" => "CLI version did not advance after update.",
        "timeout" => "CLI update timed out.",
        "cli_missing" => "CLI executable is missing.",
        "external_managed" => "Managed outside Assembly (Homebrew/system); update via your package manager.",
        "permission_denied" => "Permission denied updating CLI.",
        "prereq_missing" => "Required install/update prerequisite is missing.",
        "active_sessions_running" => "Active sessions are using this CLI; wait until finished or stop sessions first.",
        _ => "CLI update unavailable."
    };

    private static string Quote(string value)
    {
        if (value.IndexOf('\0') >= 0) throw Failure("configuration_unavailable");
        return "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
    }
    private static CallFailed Failure(string reason) => new("CLI check unavailable.", reason);
    private static CallFailed UpdateFailure(string reason) => new("CLI update unavailable.", reason);
}
