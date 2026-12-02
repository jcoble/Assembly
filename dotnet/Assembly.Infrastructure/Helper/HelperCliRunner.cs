using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Acp.JsonRpc;
using Assembly.Application.Common.Acp.Messages;
using Assembly.Application.Common.Agents;
using Assembly.Infrastructure.Agents;

namespace Assembly.Infrastructure.Helper;

/// <summary>
/// Runs one disposable ACP utility session for <see cref="HelperFeature"/> and applies the configured
/// model via <c>session/set_config_option</c> when the adapter advertises it.
/// </summary>
internal sealed class HelperCliRunner
{
    private readonly IReadOnlyList<AgentDescriptor> _agents;
    private readonly TimeProvider _time;
    private readonly TextWriter _log;
    private readonly Func<AgentDescriptor, string, IPermissionPolicy, IAgentLink> _startDescriptor;

    internal HelperCliRunner(IReadOnlyList<AgentDescriptor> agents, TimeProvider time, TextWriter log)
        : this(agents, time, log, (descriptor, temp, policy) => AgentConnection.Start(descriptor.ToCommand(temp), policy, TranscriptLog.Discard())) { }

    internal HelperCliRunner(
        IReadOnlyList<AgentDescriptor> agents,
        TimeProvider time,
        TextWriter log,
        Func<AgentCommand, IPermissionPolicy, IAgentLink> start)
        : this(agents, time, log, (descriptor, temp, policy) => start(descriptor.ToCommand(temp), policy)) { }

    internal HelperCliRunner(
        IReadOnlyList<AgentDescriptor> agents,
        TimeProvider time,
        TextWriter log,
        Func<AgentDescriptor, string, IPermissionPolicy, IAgentLink> startDescriptor)
    {
        _agents = agents;
        _time = time;
        _log = log;
        _startDescriptor = startDescriptor;
    }

    internal async Task<UtilityResult> RunAsync(string agentId, string? model, string prompt, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var descriptor = _agents.FirstOrDefault(agent => agent.Id == agentId);
        if (descriptor is null || descriptor.Invalid() is not null)
            return new(UtilityStatus.Unavailable, null, "utility_unconfigured");
        var temp = Directory.CreateTempSubdirectory("assembly-utility-").FullName;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120), _time);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        using var reading = new CancellationTokenSource();
        IAgentLink? link = null;
        string? session = null;
        Task? updates = null;
        PromptRun? run = null;
        var finished = false;
        var disposed = true;
        var result = new UtilityResult(UtilityStatus.Failed, null, "utility_failed");
        try
        {
            var permissions = new UtilityPermissions();
            link = _startDescriptor(descriptor, temp, permissions);
            disposed = false;
            await link.Client.InitializeAsync(new("Assembly utility", "1"), false, descriptor.VendorFamily, lifetime.Token);
            var created = await link.Client.NewSessionAsync(new(temp, []), lifetime.Token);
            session = created.SessionId;
            if (string.IsNullOrWhiteSpace(session)) throw new InvalidDataException("No utility session id.");
            if (!string.IsNullOrWhiteSpace(model)
                && ConfigOptions.Model(created.ConfigOptions) is { } modelOption
                && modelOption.Values.Contains(model, StringComparer.Ordinal)
                && !string.Equals(modelOption.Current, model, StringComparison.Ordinal))
            {
                await link.Client.SetConfigOptionAsync(session, modelOption.Id, model, lifetime.Token);
            }
            var output = new AcpUtilityOutput(session);
            var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            updates = ReadUpdates();
            run = link.Client.PromptAsync(session, [TextBlock.Of(prompt)], lifetime.Token);
            var completed = Task.WhenAll(run.Inserted, run.Ended);
            var first = await Task.WhenAny(completed, observed.Task, link.Exited).WaitAsync(lifetime.Token);
            if (first == link.Exited) throw new IOException("The utility adapter exited.");
            if (first == observed.Task) await observed.Task;
            if (output.Failure is not null) throw new InvalidDataException(output.Failure);
            await completed.WaitAsync(lifetime.Token);
            await observed.Task.WaitAsync(lifetime.Token);
            var ended = await run.Ended;
            finished = true;
            result = permissions.Used || output.Failure == "utility_used_tools"
                ? new(UtilityStatus.Failed, null, "utility_used_tools")
                : ended.Error?.IsAuthRequired == true ? new(UtilityStatus.Unavailable, null, "utility_auth_required")
                : ended.Error is not null || ended.StopReason != "end_turn" ? new(UtilityStatus.Failed, null, "utility_failed")
                : output.Result();

            async Task ReadUpdates()
            {
                try
                {
                    await foreach (var update in link.Client.Updates.ReadAllAsync(reading.Token))
                    {
                        output.Read(update);
                        if (output.Failure is not null || output.Ended) observed.TrySetResult();
                    }
                    observed.TrySetException(new IOException("The utility update stream ended."));
                }
                catch (OperationCanceledException) when (reading.IsCancellationRequested) { }
                catch (Exception error) { observed.TrySetException(error); }
            }
        }
        catch (JsonRpcException error) when (error.Error.IsAuthRequired)
        { result = new(UtilityStatus.Unavailable, null, "utility_auth_required"); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        { result = new(UtilityStatus.Failed, null, "utility_timeout"); }
        catch (Exception error)
        {
            var reason = error is InvalidDataException && error.Message.StartsWith("utility_", StringComparison.Ordinal)
                ? error.Message : "utility_failed";
            result = new(reason == "utility_auth_required" ? UtilityStatus.Unavailable : UtilityStatus.Failed, null, reason);
            _log.WriteLine($"utility model: {reason}");
        }
        finally
        {
            if (link is not null)
            {
                using var closing = new CancellationTokenSource(TimeSpan.FromSeconds(5), _time);
                if (session is not null)
                {
                    try
                    {
                        if (!finished) await link.Client.CancelAsync(session, closing.Token);
                    }
                    catch (Exception) { result = new(UtilityStatus.Failed, null, "utility_cleanup_failed"); }
                    using var close = new CancellationTokenSource(TimeSpan.FromSeconds(5), _time);
                    try { await link.Client.CloseSessionAsync(session, close.Token); }
                    catch (Exception) { result = new(UtilityStatus.Failed, null, "utility_cleanup_failed"); }
                }
                reading.Cancel();
                if (updates is not null) await updates;
                try { await link.DisposeAsync(); disposed = true; }
                catch (Exception) { result = new(UtilityStatus.Failed, null, "utility_cleanup_failed"); }
                if (run is not null && disposed)
                {
                    try { await run.Inserted; await run.Ended; }
                    catch (Exception) { /* Disposal resolves the exact owned prompt's pending tasks. */ }
                }
            }
            try { if (disposed) Directory.Delete(temp, recursive: true); }
            catch (Exception) { result = new(UtilityStatus.Failed, null, "utility_cleanup_failed"); }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private sealed class UtilityPermissions : IPermissionPolicy
    {
        public bool AllowAutomaticBoardUpdates => false;
        private int _used;
        internal bool Used => Volatile.Read(ref _used) != 0;
        public Task<PermissionOutcome> DecideAsync(RequestPermissionRequest request, CancellationToken cancellationToken)
        { Interlocked.Exchange(ref _used, 1); return Task.FromResult(PermissionOutcome.Cancelled); }
        public Task<ElicitationResponse> ElicitAsync(ElicitationRequest request, CancellationToken cancellationToken)
        { Interlocked.Exchange(ref _used, 1); return Task.FromResult(ElicitationResponse.Cancel); }
        public ValueTask<bool> ElicitUrlAsync(string? sessionId, Uri url, string host, CancellationToken ct)
        { Interlocked.Exchange(ref _used, 1); return ValueTask.FromResult(false); }
    }
}
