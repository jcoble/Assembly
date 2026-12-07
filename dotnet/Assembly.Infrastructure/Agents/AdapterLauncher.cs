using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Acp.Messages;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Security;
using Assembly.Infrastructure.Agents.OpenAi;
using Assembly.Infrastructure.Remote.Forwarding;
using Assembly.Infrastructure.Transcript;
using Assembly.Infrastructure.Updates;

namespace Assembly.Infrastructure.Agents;

/// <summary>Starts configured ACP adapters; session checkout preparation belongs to the Engine.</summary>
public sealed partial class AdapterLauncher(IReadOnlyList<AgentDescriptor> agents, string checkouts, IPermissionPolicy permissions,
    RuntimeProxyRegistry? proxyRegistry = null, bool isRemoteHost = false) : IAgentLauncher, ICliAuthStatusProvider
{
    private sealed record OpenAiRuntimeBinding(
        ISecretStore Secrets,
        OpenAiSessionStore Sessions,
        HttpClient? Http,
        TimeProvider Time);

    private OpenAiRuntimeBinding? _openAi;

    public IReadOnlyList<AgentDescriptor> Agents => agents.ToArray();

    public string RuntimeTag(string agentId) => proxyRegistry?.RuntimeTag(agentId) ?? "";

    public void ApplyRuntimeEnvironment(string agentId, IDictionary<string, string?> environment)
    {
        if (agents.FirstOrDefault(a => a.Id == agentId) is { Cli.Length: > 0 } descriptor &&
            AccountContext.ExecutableVariable(descriptor.VendorFamily) is { } variable)
            environment[variable] = descriptor.Cli;
        ApplyProxyLease(agentId, environment);
    }

    private void ApplyProxyLease(string agentId, IDictionary<string, string?> environment)
    {
        if (proxyRegistry?.GetActiveLease(agentId) is not { } lease) return;
        environment["HTTPS_PROXY"] = lease.ProxyUrl;
        environment["https_proxy"] = lease.ProxyUrl;
        environment["ALL_PROXY"] = lease.ProxyUrl;
        environment["all_proxy"] = lease.ProxyUrl;
    }

    Task<AuthStatus?> ICliAuthStatusProvider.CheckCliAuthStatusAsync(AgentDescriptor descriptor,
        IReadOnlyDictionary<string, string> environment, CancellationToken ct) =>
        CliCommand.CheckAuthStatusAsync(descriptor, environment, TimeProvider.System, ct);

    /// <summary>Binds secret storage and session persistence for in-process OpenAI-compatible ACP links.</summary>
    internal void BindOpenAiRuntime(ISecretStore secrets, string home, HttpClient? http = null, TimeProvider? time = null) =>
        _openAi = new OpenAiRuntimeBinding(secrets, new OpenAiSessionStore(home), http, time ?? TimeProvider.System);

    /// <summary>Creates either an in-process OpenAI ACP link or an external ACP adapter process link.</summary>
    internal IAgentLink CreateLink(
        AgentDescriptor descriptor,
        string workingDirectory,
        IPermissionPolicy policy,
        IReadOnlyDictionary<string, string>? environment = null,
        bool replaceEnvironment = false)
    {
        if (descriptor.Api is not null)
        {
            var runtime = _openAi
                ?? throw new CallFailed("OpenAI-compatible provider runtime is not configured.", "openai_runtime_unavailable");
            return new OpenAiAcpLink(
                descriptor,
                runtime.Secrets,
                runtime.Sessions,
                new OpenAiEndpointClient(runtime.Http),
                policy,
                TranscriptLog.Discard(),
                runtime.Time);
        }
        return AgentConnection.Start(
            new(descriptor.Command, descriptor.Args.ToArray(), workingDirectory, environment ?? descriptor.Env, replaceEnvironment),
            policy,
            TranscriptLog.Discard());
    }

    /// <summary>
    /// Checkouts were in <c>home/threads</c> until sessions were renamed: moves that folder to <paramref name="checkouts"/>
    /// when only the old one exists. When both do, both are left as they are and the log says so.
    /// </summary>
    public static void MoveOldCheckouts(string home, string checkouts, TextWriter log)
    {
        var old = Path.Combine(home, "threads");
        if (!Directory.Exists(old))
            return;
        if (Directory.Exists(checkouts))
        {
            log.WriteLine($"checkouts: both {old} and {checkouts} exist; left both as they are");
            return;
        }

        Directory.Move(old, checkouts);
        log.WriteLine($"checkouts: moved {old} to {checkouts}");
    }

    public void ValidateFolder(string folder)
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
            throw new CallFailed(File.Exists(folder) ? $"This session's folder isn't a folder: {folder}" : $"This session's folder no longer exists: {folder}");
    }

    public ContextLimitPolicy? ContextLimit(AgentDescriptor descriptor, IReadOnlyDictionary<string, string> effectiveEnvironment) =>
        ContextLimitResolver.Resolve(descriptor, effectiveEnvironment);

    public Task<IAgentLink> LaunchAsync(string agentId, StageTimes stages, CancellationToken cancellationToken)
    {
        var captured = ConfigTargetIdentity.Capture(this, agentId);
        return LaunchConfiguredAsync(captured.Descriptor, captured.Environment, stages, cancellationToken);
    }
}
