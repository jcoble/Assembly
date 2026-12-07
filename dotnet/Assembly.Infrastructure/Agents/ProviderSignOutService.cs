using System.ComponentModel;
using System.Text.Json;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Acp.JsonRpc;
using Assembly.Application.Common.Acp.Messages;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Features.Agents;
using Assembly.Engine;
using Assembly.Engine.Contracts;
using Assembly.Engine.Hosting;
using Assembly.Engine.Providers;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Updates;

namespace Assembly.Infrastructure.Agents;

/// <summary>
/// Performs real provider credential sign-out: ACP logout when advertised, CLI logout, safe token file wipe,
/// idle adapter retirement, Engine auth reset, and immediate re-probe.
/// </summary>
public sealed class ProviderSignOutService(
    IAgentLauncher launcher,
    IProviderAdapters adapters,
    EngineRuntime runtime,
    TimeProvider time,
    string? userHome = null) : IProviderSignOut
{
    private static readonly Implementation ClientInfo = new("assembly-backend", "0.1.0");
    private static readonly TimeSpan AcpLogoutTimeout = TimeSpan.FromSeconds(8);

    public async Task SignOutAsync(string targetId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (captured, fullTargetId) = ResolveTarget(targetId);
        var recipe = BuiltinProviderCatalog.FindRecipe(captured.Descriptor);

        if (captured.Descriptor.Api is null)
            await TryAcpLogoutAsync(captured.Descriptor, captured.Environment, recipe, ct);

        await CliCommand.LogoutAsync(captured.Descriptor, captured.Environment, time, ct);

        if (recipe is { SafeOptionalWipeFiles.Count: > 0 })
            WipeSafeTokenFiles(recipe, captured.Descriptor.VendorFamily, captured.Environment);

        await adapters.InvalidateAndStopAsync(captured.Descriptor.Id, ct);

        var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
        ((IEngineRuntime)runtime).Write(scope =>
        {
            var row = ProviderState.Read(scope, fullTargetId);
            if (row is not null)
            {
                var mark = ProviderTransitions.MarkSignedOut(scope, new CommandContext(
                    Guid.NewGuid(), runtime.Machine, new(ActorKind.Window, "owner"), fullTargetId, row.Version, 0, nowMs));
                if (!mark.Applied && mark.Error is not null)
                    throw new CallFailed("Provider sign-out failed.", mark.Error);
            }
            var version = ProviderState.Read(scope, fullTargetId)?.Version ?? 0;
            var check = runtime.Commands.Apply(scope, new CommandContext(
                Guid.NewGuid(), runtime.Machine, new(ActorKind.Window, "owner"), fullTargetId, version, 0, nowMs),
                new CheckProvider());
            if (!check.Applied && check.Error is not null)
                throw new CallFailed("Provider sign-out check failed.", check.Error);
            return check;
        });
    }

    internal static async Task<SignOutReply> ForwardRemoteAsync(MachineForward forward, SignOutArgs args, CallContext call)
    {
        var raw = await forward.CallAsync(args.Machine!, "providers", "signOut",
            JsonSerializer.SerializeToElement(args with { Machine = null }, ProviderSignOutJson.Default.SignOutArgs), false, call.Cancellation);
        return raw.Deserialize(ProviderSignOutJson.Default.SignOutReply) ?? new SignOutReply(SignedOut: true);
    }

    private ((AgentDescriptor Descriptor, IReadOnlyDictionary<string, string> Environment, string TargetId) Captured, string FullTargetId) ResolveTarget(string targetId)
    {
        foreach (var agent in launcher.Agents)
        {
            try
            {
                var captured = ConfigTargetIdentity.Capture(launcher, agent.Id);
                var account = AccountContext.Of(captured.Descriptor, k => captured.Environment.GetValueOrDefault(k));
                var fullId = captured.Descriptor.Id + "/" + account;
                if (string.Equals(fullId, targetId, StringComparison.Ordinal) ||
                    (string.IsNullOrEmpty(account) && string.Equals(captured.Descriptor.Id, targetId, StringComparison.Ordinal)))
                    return (captured, fullId);
            }
            catch (CallFailed) { }
        }
        throw new CallFailed("The selected provider target is unavailable.", "unavailable");
    }

    private async Task TryAcpLogoutAsync(AgentDescriptor descriptor, IReadOnlyDictionary<string, string> environment,
        BuiltinProviderRecipe? recipe, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(AcpLogoutTimeout, time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        IAgentLink? link = null;
        try
        {
            link = await launcher.LaunchSignInAsync(descriptor, environment, new DenyPermission(), new StageTimes(time), stop.Token);
            var init = await link.Client.InitializeAsync(ClientInfo, launcher.CanRunTerminalAuthentication, descriptor.VendorFamily, stop.Token);
            if (init.CanLogout || (link.Client.DetectedProtocolVersion == 2 && init.AuthMethods.Count > 0 && recipe?.CliLogoutArgs is null))
                await link.Client.LogoutAsync(stop.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception error) when (error is JsonRpcException or IOException or CallFailed or InvalidOperationException or Win32Exception) { }
        finally
        {
            if (link is not null) await link.DisposeAsync();
        }
    }

    private void WipeSafeTokenFiles(BuiltinProviderRecipe recipe, string? vendorFamily, IReadOnlyDictionary<string, string> environment)
    {
        var home = !string.IsNullOrEmpty(userHome) ? userHome
            : environment.GetValueOrDefault(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME");
        if (string.IsNullOrEmpty(home) || !Path.IsPathFullyQualified(home))
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home) || !Path.IsPathFullyQualified(home)) return;

        var canonicalHome = AgentsFile.CanonicalPath(home);
        var configVar = AccountContext.ConfigHomeVariable(vendorFamily);
        var rawConfigHome = configVar is not null ? environment.GetValueOrDefault(configVar) : null;
        var hasExplicitConfigHome = !string.IsNullOrWhiteSpace(rawConfigHome);
        var resolvedConfigHome = hasExplicitConfigHome
            ? BuiltinProviderCatalog.ExpandUserPath(rawConfigHome!, home)
            : null;
        var canonicalConfigHome = resolvedConfigHome is not null && Path.IsPathFullyQualified(resolvedConfigHome) && Directory.Exists(resolvedConfigHome)
            ? AgentsFile.CanonicalPath(resolvedConfigHome)
            : null;

        var rawXdgConfig = environment.GetValueOrDefault("XDG_CONFIG_HOME");
        var hasExplicitXdg = !string.IsNullOrWhiteSpace(rawXdgConfig);
        var resolvedXdg = hasExplicitXdg ? BuiltinProviderCatalog.ExpandUserPath(rawXdgConfig!, home) : null;
        var canonicalXdg = resolvedXdg is not null && Path.IsPathFullyQualified(resolvedXdg) && Directory.Exists(resolvedXdg)
            ? AgentsFile.CanonicalPath(resolvedXdg)
            : null;

        foreach (var template in recipe.SafeOptionalWipeFiles)
        {
            if (hasExplicitConfigHome)
            {
                if (canonicalConfigHome is not null && Path.GetFileName(template) is { Length: > 0 } fileName)
                    DeleteSafeFileOrSymlink(Path.Combine(resolvedConfigHome!, fileName), canonicalConfigHome);
                continue;
            }
            if (hasExplicitXdg && template.StartsWith("~/.config/", StringComparison.Ordinal))
            {
                if (canonicalXdg is not null)
                    DeleteSafeFileOrSymlink(Path.Combine(resolvedXdg!, template["~/.config/".Length..]), canonicalXdg);
                continue;
            }
            var expanded = BuiltinProviderCatalog.ExpandUserPath(template, home);
            DeleteSafeFileOrSymlink(expanded, canonicalHome);
        }
    }

    private static void DeleteSafeFileOrSymlink(string candidatePath, string canonicalRoot)
    {
        var info = new FileInfo(candidatePath);
        if (!File.Exists(candidatePath) && info.LinkTarget is null) return;
        var parent = Path.GetDirectoryName(candidatePath);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return;
        var canonicalParent = AgentsFile.CanonicalPath(parent);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefix = canonicalRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!string.Equals(canonicalParent, canonicalRoot, cmp) && !canonicalParent.StartsWith(prefix, cmp))
            return;
        if (info.LinkTarget is not null) { info.Delete(); return; }
        var canonicalFile = AgentsFile.CanonicalPath(candidatePath);
        if (canonicalFile.StartsWith(prefix, cmp))
            File.Delete(canonicalFile);
    }

    private sealed class DenyPermission : IPermissionPolicy
    {
        public Task<PermissionOutcome> DecideAsync(RequestPermissionRequest request, CancellationToken ct) =>
            Task.FromResult(PermissionOutcome.Cancelled);
    }
}
