using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;

namespace Assembly.Infrastructure.Updates;

/// <summary>Owner-selected CLI component check and verified CLI update on its exact machine.</summary>
internal sealed class UpdateCalls(IAgentLauncher launcher, string machine, HttpClient http, TimeProvider time,
    CancellationToken hostStop, Func<string, CancellationToken, RemoteCliProfile?> remoteLocator,
    RemoteCliClient remoteClient) : IFeature
{
    private readonly Lock _updatingGate = new();
    private readonly HashSet<(string MachineId, string ProviderId)> _updating = [];

    public void Register(ICallRegistry calls)
    {
        calls.Read("updates", "checkCli", UpdatesJson.Default.CliCheckArgs, UpdatesJson.Default.CliCheckResult, CheckAsync);
        calls.Read("updates", "updateCli", UpdatesJson.Default.CliUpdateArgs, UpdatesJson.Default.CliUpdateResult, UpdateCliAsync);
    }

    internal async Task<CliCheckResult> CheckAsync(CliCheckArgs args, CallContext call)
    {
        if (call.Peer is not OwnerPeer) throw Refuse("forbidden");
        ValidateSelection(args.MachineId, args.ProviderId, args.AccountContext, args.ConfigurationTargetId, Refuse);
        if (args.MachineId != machine)
        {
            using var remoteStop = CancellationTokenSource.CreateLinkedTokenSource(call.Cancellation, call.Closed, hostStop);
            remoteStop.Token.ThrowIfCancellationRequested();
            var binding = RemoteBinding(args.MachineId, args.ProviderId, args.AccountContext, args.ConfigurationTargetId, remoteStop.Token, Refuse)
                ?? throw Refuse("configuration_unavailable");
            return await remoteClient.CheckAsync(binding, args,
                () => RemoteBinding(args.MachineId, args.ProviderId, args.AccountContext, args.ConfigurationTargetId, remoteStop.Token, Refuse),
                remoteStop.Token, hostStop);
        }
        var captured = ConfigTargetIdentity.Capture(launcher, args.ProviderId, args.ConfigurationTargetId);
        CliCommand.RequireSelectedConfiguration(launcher, captured.Descriptor, captured.Environment);
        if (AccountContext.Of(captured.Descriptor, key => captured.Environment.GetValueOrDefault(key)) != args.AccountContext)
            throw Refuse("selection_changed");
        if (!CliCommand.Supports(captured.Descriptor.VendorFamily)) throw Refuse("unsupported_provider");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20), time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(call.Cancellation, call.Closed, hostStop, deadline.Token);
        CliInstalled? installed = null; CliCandidate? candidate = null; string? reason = null;
        var family = captured.Descriptor.VendorFamily!;
        var hasReleaseFeed = CliReleaseSource.Supports(family);
        var command = new CliCommand(time);
        try
        {
            try { installed = await command.ProbeAsync(launcher, captured.Descriptor, captured.Environment, stop.Token); }
            catch (CallFailed error) { reason = error.Reason ?? "probe_failed"; }
            if (hasReleaseFeed)
            {
                try { candidate = await new CliReleaseSource(http, time).LatestAsync(family, stop.Token); }
                catch (CallFailed) { reason ??= "release_unverified"; }
            }
            CliCommand.RequireSelectedConfiguration(launcher, captured.Descriptor, captured.Environment);
            if (AccountContext.Of(captured.Descriptor, key => captured.Environment.GetValueOrDefault(key)) != args.AccountContext)
                throw Refuse("selection_changed");
            if (installed is not null) await CliCommand.RequireUnchangedAsync(installed, stop.Token);
            stop.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            call.Cancellation.ThrowIfCancellationRequested(); call.Closed.ThrowIfCancellationRequested(); hostStop.ThrowIfCancellationRequested();
            installed = null; candidate = null; reason = "timeout";
        }
        catch (CallFailed) { throw Refuse("selection_changed"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { throw Refuse("installation_changed"); }
        var comparison = reason is not null || installed is null ? "unverified"
            : installed.Manager == "homebrew" ? "external_managed"
            : !hasReleaseFeed && CliCommand.UpdatesItself(family) ? "self_managed"
            : candidate is null ? "unverified"
            : installed.Manager is not ("npm" or "pnpm" or "native" or "standalone") ? "unsupported"
            : CliVersion.Compare(installed.Version, candidate.Version);
        if (comparison == "unsupported") reason = "unsupported_installation";
        else if (comparison == "external_managed") reason = "external_managed";
        return new(args.MachineId, args.ProviderId, args.AccountContext, args.ConfigurationTargetId,
            installed?.Version, installed?.Manager ?? "unknown", installed?.Source ?? "unknown", candidate, comparison, reason);
    }

    internal async Task<CliUpdateResult> UpdateCliAsync(CliUpdateArgs args, CallContext call)
    {
        if (call.Peer is not OwnerPeer) throw RefuseUpdate("forbidden");
        ValidateSelection(args.MachineId, args.ProviderId, args.AccountContext, args.ConfigurationTargetId, RefuseUpdate);
        var slot = (args.MachineId, args.ProviderId);
        lock (_updatingGate)
        {
            if (!_updating.Add(slot))
                throw new CallFailed("An update for this provider CLI is already running.", "update_in_progress");
        }
        try
        {
            if (args.MachineId != machine)
            {
                using var remoteStop = CancellationTokenSource.CreateLinkedTokenSource(call.Cancellation, call.Closed, hostStop);
                remoteStop.Token.ThrowIfCancellationRequested();
                var binding = RemoteBinding(args.MachineId, args.ProviderId, args.AccountContext, args.ConfigurationTargetId, remoteStop.Token, RefuseUpdate)
                    ?? throw RefuseUpdate("configuration_unavailable");
                return await remoteClient.UpdateAsync(binding, args,
                    () => RemoteBinding(args.MachineId, args.ProviderId, args.AccountContext, args.ConfigurationTargetId, remoteStop.Token, RefuseUpdate),
                    remoteStop.Token, hostStop);
            }
            var captured = ConfigTargetIdentity.Capture(launcher, args.ProviderId, args.ConfigurationTargetId);
            CliCommand.RequireSelectedConfiguration(launcher, captured.Descriptor, captured.Environment);
            if (AccountContext.Of(captured.Descriptor, key => captured.Environment.GetValueOrDefault(key)) != args.AccountContext)
                throw RefuseUpdate("selection_changed");
            if (!CliCommand.Supports(captured.Descriptor.VendorFamily)) throw RefuseUpdate("unsupported_provider");
            using var deadline = new CancellationTokenSource(CliCommand.InstallTimeout, time);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(call.Cancellation, call.Closed, hostStop, deadline.Token);
            try
            {
                string? targetVersion = null;
                if (!CliCommand.UpdatesItself(captured.Descriptor.VendorFamily!))
                {
                    try { targetVersion = (await new CliReleaseSource(http, time).LatestAsync(captured.Descriptor.VendorFamily!, stop.Token)).Version; }
                    catch (CallFailed) { targetVersion = null; }
                }
                CliCommand.RequireSelectedConfiguration(launcher, captured.Descriptor, captured.Environment);
                if (AccountContext.Of(captured.Descriptor, key => captured.Environment.GetValueOrDefault(key)) != args.AccountContext)
                    throw RefuseUpdate("selection_changed");
                var command = new CliCommand(time);
                var preProbe = await command.ProbeAsync(launcher, captured.Descriptor, captured.Environment, stop.Token);
                if (preProbe.Manager is "npm" or "pnpm" && targetVersion is null && !CliCommand.UpdatesItself(captured.Descriptor.VendorFamily!))
                    throw new CallFailed("Verified release version is unavailable.", "release_unverified");
                var outcome = await command.UpdateAsync(launcher, captured.Descriptor, captured.Environment, targetVersion, stop.Token);
                stop.Token.ThrowIfCancellationRequested();
                return new(args.MachineId, args.ProviderId, args.AccountContext, args.ConfigurationTargetId,
                    outcome.PreviousVersion, outcome.InstalledVersion, outcome.Updated, outcome.Message);
            }
            catch (OperationCanceledException)
            {
                call.Cancellation.ThrowIfCancellationRequested(); call.Closed.ThrowIfCancellationRequested(); hostStop.ThrowIfCancellationRequested();
                throw new CallFailed("CLI update timed out.", "timeout");
            }
        }
        finally
        {
            lock (_updatingGate) _updating.Remove(slot);
        }
    }

    private static void ValidateSelection(string? machineId, string? providerId, string? accountContext,
        string? configurationTargetId, Func<string, CallFailed> refuse)
    {
        if (string.IsNullOrEmpty(machineId)) throw refuse("wrong_machine");
        if (string.IsNullOrEmpty(providerId) || !AccountContext.IsValid(accountContext) ||
            configurationTargetId is null || configurationTargetId.Length != 64 ||
            configurationTargetId.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw refuse("invalid_selection");
    }

    private RemoteCliBinding? RemoteBinding(string machineId, string providerId, string accountContext,
        string configurationTargetId, CancellationToken cancel, Func<string, CallFailed> refuse)
    {
        var saved = remoteLocator(machineId, cancel);
        if (saved is null || saved.Locator.MachineId != machineId) return null;
        var locator = saved.Locator;
        locator.Validate();
        var target = locator.Targets.SingleOrDefault(target => target.ProviderId == providerId &&
            target.AccountContext == accountContext && target.ConfigurationTargetId == configurationTargetId);
        if (target is null) return null;
        if (!CliCommand.Supports(target.VendorFamily)) throw refuse("unsupported_provider");
        return new(saved.Profile.Profile, locator.MachineId, locator.InstallationId, locator.CaptureFile,
            new(locator.HelperExecutable, locator.HelperArguments.ToArray(), locator.HelperWorkingDirectory),
            target.VendorFamily, target.ProviderId, target.AccountContext, target.ConfigurationTargetId, saved.Profile.Generation);
    }

    private static CallFailed Refuse(string reason) => new("CLI check unavailable.", reason);
    private static CallFailed RefuseUpdate(string reason) => new("CLI update unavailable.", reason);
}
