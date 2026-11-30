using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Native;

namespace Assembly.Tests.Infrastructure.Native;

public sealed class NativeOpenPathTests
{
    [Fact]
    public async Task OpenPath_rejects_non_owner_traversal_control_chars_relative_remote_missing_and_honors_cancellation()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-openpath-");
        try
        {
            var file = Path.Combine(temp.FullName, "sample.txt");
            await File.WriteAllTextAsync(file, "hello");
            var launched = new List<RevealCommand>();
            var feature = new NativeFeature(
                TimeProvider.System,
                run: (cmd, _) => { launched.Add(cmd); return Task.CompletedTask; },
                display: () => ":99",
                isMacOs: () => false,
                isLinux: () => true);

            var owner = new CallContext(default, "t", Peer: new OwnerPeer());
            var forbidden = await Assert.ThrowsAsync<CallFailed>(() =>
                feature.OpenPathAsync(new(file), new(default, "t", Peer: new PhonePeer("p1"))));
            Assert.Equal("forbidden", forbidden.Reason);

            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                feature.OpenPathAsync(new(file), new(cancelled.Token, "t", Peer: new OwnerPeer())));

            await Assert.ThrowsAsync<CallBadArguments>(() => feature.OpenPathAsync(new(""), owner));
            await Assert.ThrowsAsync<CallBadArguments>(() => feature.OpenPathAsync(new("relative/sample.txt"), owner));
            await Assert.ThrowsAsync<CallBadArguments>(() => feature.OpenPathAsync(new(temp.FullName + "/../etc/passwd"), owner));
            await Assert.ThrowsAsync<CallBadArguments>(() => feature.OpenPathAsync(new(temp.FullName + "/./sample.txt"), owner));
            await Assert.ThrowsAsync<CallBadArguments>(() => feature.OpenPathAsync(new(file + "\0bad"), owner));
            await Assert.ThrowsAsync<CallBadArguments>(() => feature.OpenPathAsync(new(file + "\n"), owner));

            var remoteMachine = await Assert.ThrowsAsync<CallFailed>(() =>
                feature.OpenPathAsync(new(file, "workbox-test"), owner));
            Assert.Equal("remote_path", remoteMachine.Reason);

            var remoteUri = await Assert.ThrowsAsync<CallFailed>(() =>
                feature.OpenPathAsync(new("assembly-remote://workbox-test/home/user/repo"), owner));
            Assert.Equal("remote_path", remoteUri.Reason);

            var missing = await Assert.ThrowsAsync<CallFailed>(() =>
                feature.OpenPathAsync(new(Path.Combine(temp.FullName, "missing.txt")), owner));
            Assert.Equal("not_found", missing.Reason);

            Assert.Empty(launched);

            var fileResult = await feature.OpenPathAsync(new(file), owner);
            Assert.True(fileResult.Opened);
            Assert.Equal(file, fileResult.Path);
            Assert.Single(launched);
            Assert.Equal("xdg-open", launched[0].FileName);
            Assert.Equal([file], launched[0].Arguments);

            var macLaunched = new List<RevealCommand>();
            var mac = new NativeFeature(
                TimeProvider.System,
                run: (cmd, _) => { macLaunched.Add(cmd); return Task.CompletedTask; },
                isMacOs: () => true,
                isLinux: () => false);
            await mac.OpenPathAsync(new(temp.FullName), owner);
            Assert.Equal("/usr/bin/open", macLaunched[0].FileName);
            Assert.Equal([temp.FullName], macLaunched[0].Arguments);

            var headless = new NativeFeature(
                TimeProvider.System,
                run: (_, _) => Task.CompletedTask,
                display: () => null,
                isMacOs: () => false,
                isLinux: () => true);
            var noDisplay = await Assert.ThrowsAsync<CallFailed>(() => headless.OpenPathAsync(new(file), owner));
            Assert.Equal("no_display", noDisplay.Reason);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
