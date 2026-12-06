using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Transcript;

namespace Assembly.Infrastructure.Agents;

public sealed partial class AdapterLauncher
{
    public bool CanRunTerminalAuthentication => true;

    public Task<IAgentLink> LaunchConfiguredAsync(AgentDescriptor descriptor, IReadOnlyDictionary<string, string> effectiveEnvironment,
        StageTimes stages, CancellationToken cancellationToken) =>
        StartConfiguredAsync(descriptor, effectiveEnvironment, permissions, stages, cancellationToken);

    public Task<IAgentLink> LaunchSignInAsync(AgentDescriptor descriptor, IReadOnlyDictionary<string, string> effectiveEnvironment,
        IPermissionPolicy policy, StageTimes stages, CancellationToken cancellationToken) =>
        StartConfiguredAsync(descriptor, effectiveEnvironment, policy, stages, cancellationToken);

    private Task<IAgentLink> StartConfiguredAsync(AgentDescriptor descriptor, IReadOnlyDictionary<string, string> effectiveEnvironment,
        IPermissionPolicy policy, StageTimes stages, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ConfigTargetIdentity.Validate(this, descriptor, effectiveEnvironment);
        if (descriptor.Api is not null)
        {
            var openAiLink = CreateLink(descriptor, checkouts, policy);
            stages.Mark("adapter");
            return Task.FromResult(openAiLink);
        }
        // Node can start successfully even when its adapter entry was removed. Refuse before opening that dead link.
        var entry = descriptor.Args.FirstOrDefault();
        if (entry is not null && Path.IsPathFullyQualified(entry) &&
            entry.Replace('\\', '/').Contains("/node_modules/@agentclientprotocol/", StringComparison.Ordinal) && !File.Exists(entry))
            throw new CallFailed($"The adapter for {descriptor.Name} is not installed. Update agents and try again.", "adapter_not_installed");
        // The complete environment was captured by the caller. Do not read ambient state a second time.
        var environment = effectiveEnvironment.ToDictionary(pair => pair.Key, pair => pair.Value, ConfigTargetIdentity.EnvironmentComparer);
        if (descriptor.Cli is { Length: > 0 } cli)
        {
            var variable = AccountContext.ExecutableVariable(descriptor.VendorFamily);
            if (variable is not null) environment[variable] = cli;
        }
        if (proxyRegistry?.GetActiveLease(descriptor.Id) is { } lease)
        {
            environment["HTTPS_PROXY"] = lease.ProxyUrl;
            environment["https_proxy"] = lease.ProxyUrl;
            environment["ALL_PROXY"] = lease.ProxyUrl;
            environment["all_proxy"] = lease.ProxyUrl;
        }
        Directory.CreateDirectory(checkouts);
        var link = AgentConnection.Start(new(descriptor.Command, descriptor.Args.ToArray(), checkouts,
            environment,
            ReplaceEnvironment: true), policy, TranscriptLog.Discard());
        stages.Mark("adapter");
        return Task.FromResult<IAgentLink>(link);
    }
}
