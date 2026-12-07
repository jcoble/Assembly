using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Transcript;
using Assembly.Infrastructure.Updates;

namespace Assembly.Infrastructure.Agents;

public sealed partial class AdapterLauncher
{
    private readonly AsyncLocal<int> _remoteSignInScope = new();

    public bool CanRunTerminalAuthentication => true;

    internal IDisposable EnterRemoteSignInScope()
    {
        _remoteSignInScope.Value++;
        return new RemoteSignInScope(_remoteSignInScope);
    }

    public Task<IAgentLink> LaunchConfiguredAsync(AgentDescriptor descriptor, IReadOnlyDictionary<string, string> effectiveEnvironment,
        StageTimes stages, CancellationToken cancellationToken) =>
        StartConfiguredAsync(descriptor, effectiveEnvironment, permissions, stages, isSignIn: false, cancellationToken);

    public Task<IAgentLink> LaunchSignInAsync(AgentDescriptor descriptor, IReadOnlyDictionary<string, string> effectiveEnvironment,
        IPermissionPolicy policy, StageTimes stages, CancellationToken cancellationToken) =>
        StartConfiguredAsync(descriptor, effectiveEnvironment, policy, stages, isSignIn: true, cancellationToken);

    private Task<IAgentLink> StartConfiguredAsync(AgentDescriptor descriptor, IReadOnlyDictionary<string, string> effectiveEnvironment,
        IPermissionPolicy policy, StageTimes stages, bool isSignIn, CancellationToken ct)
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
        var environment = new Dictionary<string, string?>(effectiveEnvironment.Count, ConfigTargetIdentity.EnvironmentComparer);
        foreach (var pair in effectiveEnvironment)
            environment[pair.Key] = pair.Value;
        if (isSignIn)
            BuiltinProviderCatalog.ApplySignInEnvironment(descriptor, environment, isRemoteHost || _remoteSignInScope.Value > 0);
        if (descriptor.Cli is { Length: > 0 } cli)
        {
            var variable = AccountContext.ExecutableVariable(descriptor.VendorFamily);
            if (variable is not null) environment[variable] = cli;
        }
        ApplyProxyLease(descriptor.Id, environment);
        var cleanEnvironment = environment
            .Where(pair => pair.Value is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value!, ConfigTargetIdentity.EnvironmentComparer);
        Directory.CreateDirectory(checkouts);
        var link = AgentConnection.Start(new(descriptor.Command, descriptor.Args.ToArray(), checkouts,
            cleanEnvironment,
            ReplaceEnvironment: true), policy, TranscriptLog.Discard());
        stages.Mark("adapter");
        return Task.FromResult<IAgentLink>(link);
    }

    private sealed class RemoteSignInScope(AsyncLocal<int> slot) : IDisposable
    {
        private int _disposed;
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) slot.Value--; }
    }
}
