using Assembly.Application.Common.Calls;

namespace Assembly.Infrastructure.Native;

/// <summary>Owner-only desktop OS actions (<c>native/revealInFinder</c>, <c>native/openPath</c>). Never registered on remote hosts.</summary>
internal sealed class NativeFeature(
    TimeProvider? time = null,
    Func<RevealCommand, CancellationToken, Task>? run = null,
    Func<string?>? display = null,
    Func<bool>? isMacOs = null,
    Func<bool>? isLinux = null) : IFeature
{
    private readonly Func<RevealCommand, CancellationToken, Task> _run =
        run ?? ((command, ct) => HostReveal.RunAsync(command, time ?? TimeProvider.System, ct));
    private readonly Func<string?> _display = display ?? HostReveal.ReadLinuxDisplay;
    private readonly Func<bool> _isMacOs = isMacOs ?? OperatingSystem.IsMacOS;
    private readonly Func<bool> _isLinux = isLinux ?? OperatingSystem.IsLinux;

    public void Register(ICallRegistry calls)
    {
        calls.Read("native", "revealInFinder", NativeJson.Default.RevealInFinderArgs,
            NativeJson.Default.RevealInFinderResult, RevealInFinderAsync);
        calls.Read("native", "openPath", NativeJson.Default.OpenPathArgs,
            NativeJson.Default.OpenPathResult, OpenPathAsync);
    }

    internal async Task<RevealInFinderResult> RevealInFinderAsync(RevealInFinderArgs args, CallContext call)
    {
        if (call.Peer is not OwnerPeer)
            throw new CallFailed("Owner access is required.", "forbidden");

        call.Cancellation.ThrowIfCancellationRequested();
        var (fullPath, isDirectory) = HostReveal.ValidatePath(args.Path, args.Machine);
        var command = HostReveal.BuildCommand(fullPath, isDirectory, _isMacOs(), _isLinux(), _display);
        await _run(command, call.Cancellation);
        return new RevealInFinderResult(true, fullPath);
    }

    internal async Task<OpenPathResult> OpenPathAsync(OpenPathArgs args, CallContext call)
    {
        if (call.Peer is not OwnerPeer)
            throw new CallFailed("Owner access is required.", "forbidden");

        call.Cancellation.ThrowIfCancellationRequested();
        var (fullPath, isDirectory) = HostReveal.ValidateOpenPath(args.Path, args.Machine);
        var command = HostReveal.BuildOpenCommand(fullPath, isDirectory, _isMacOs(), _isLinux(), _display);
        await _run(command, call.Cancellation);
        return new OpenPathResult(true, fullPath);
    }
}
