using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Git;

namespace Assembly.Infrastructure.Chat.SourceControl;

/// <summary>Project PR actions verify origin on the owning machine and run GitHub API calls on Desktop.</summary>
internal sealed class ProjectPullRequestActions(ProjectPullRequestReads projects, GitOperations operations,
    GitSessionOperations producer, MachineForward? forward)
{
    private static readonly JsonElement Empty = JsonDocument.Parse("{}").RootElement.Clone();

    internal void Register(ICallRegistry calls)
    {
        _ = calls;
        _ = forward;
    }

    internal async Task<GitOperationHost> HostAsync(GitOperationHostArgs args, CallContext call)
    {
        RequireScope(args.Session, args.ProjectId, args.Action, args.Machine);
        using var target = await Capture(args.ProjectId!, args.ExpectedSource, call);
        return new(operations.InstanceId, operations.Machine);
    }

    internal async Task<GitOperationStatus> StartAsync(GitOperationStart args, CallContext call)
    {
        RequireScope(args.Session, args.ProjectId, args.Action, args.Machine);
        using var target = await Capture(args.ProjectId!, args.ExpectedSource, call);
        RequireTarget(args, target);
        return target.Owner is null ? StartLocal(args, target) : StartRemoteOnDesktop(args, target);
    }

    internal Task<GitOperationStatus> StatusAsync(GitOperationArgs args, CallContext call)
    {
        RequireScope(args.Session, args.ProjectId, args.Action, args.Machine);
        using var acceptedScope = operations.RetainAcceptedProject(args, out var target);
        call.SourceGuard = target.RetainOwner();
        operations.RequireScope(args);
        return Task.FromResult(operations.Status(args.OperationId));
    }

    internal Task<JsonElement> StopAsync(GitOperationArgs args, CallContext call, bool release)
    {
        RequireScope(args.Session, args.ProjectId, args.Action, args.Machine);
        using var acceptedScope = operations.RetainAcceptedProject(args, out var target);
        call.SourceGuard = target.RetainOwner();
        operations.RequireScope(args);
        if (release) operations.Release(args.OperationId);
        else operations.Cancel(args.OperationId);
        return Task.FromResult(Empty);
    }

    private async Task<ProjectPullRequestReads.Target> Capture(string id, ExpectedSource? source, CallContext call)
    {
        var target = await projects.CaptureAsync(id, source ?? throw Changed(), call);
        call.SourceGuard = target.Retain();
        return target;
    }

    private GitOperationStatus StartLocal(GitOperationStart request, ProjectPullRequestReads.Target target)
    {
        var execute = producer.PrepareProject(request, target.Root.RootPath, target.Repository, target.EnsureCurrent);
        return operations.StartProject(request, async ct =>
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, target.Changed);
            return await execute(stop.Token);
        }, target.Retain(), target);
    }

    private GitOperationStatus StartRemoteOnDesktop(GitOperationStart request, ProjectPullRequestReads.Target target)
    {
        var execute = producer.PrepareRemoteProject(request, target.Root.RootPath, target.Repository,
            ct => projects.VerifyRemoteOriginAsync(target, ct), target.EnsureCurrent);
        return operations.StartProject(request, async ct =>
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, target.Changed);
            return await execute(stop.Token);
        }, target.Retain(), target);
    }

    private static void RequireScope(string? session, string? project, string? action, string? machine)
    {
        if (session is not null || string.IsNullOrWhiteSpace(project) || machine is not null || !GitOperations.ProjectPrAction(action))
            throw new CallFailed("forbidden");
    }

    private static void RequireTarget(GitOperationStart request, ProjectPullRequestReads.Target target)
    {
        RequireScope(request.Session, request.ProjectId, request.Action, request.Machine);
        if (request.ProjectId != target.Root.Id || request.ExpectedSource != target.Source || request.ExpectedCheckoutRoot != target.Root.RootPath ||
            !string.Equals(request.ExpectedRepository, target.Repository, StringComparison.OrdinalIgnoreCase))
            throw Changed();
    }

    private static CallFailed Changed() => new("The project repository or owning source changed. Refresh and try again.", "source_changed");
}
