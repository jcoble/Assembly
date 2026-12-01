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

    [Fact]
    public async Task OpenPath_refuses_executables_scripts_application_bundles_and_symlinks_to_executables()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-openpath-exec-");
        try
        {
            var commandScript = Path.Combine(temp.FullName, "run.command");
            await File.WriteAllTextAsync(commandScript, "#!/bin/sh\necho hi\n");

            var shellScript = Path.Combine(temp.FullName, "deploy.sh");
            await File.WriteAllTextAsync(shellScript, "#!/bin/sh\necho hi\n");

            var desktopFile = Path.Combine(temp.FullName, "launcher.desktop");
            await File.WriteAllTextAsync(desktopFile, "[Desktop Entry]\nType=Application\n");

            var appBundle = Path.Combine(temp.FullName, "Calculator.app");
            Directory.CreateDirectory(appBundle);

            var workflowBundle = Path.Combine(temp.FullName, "Auto.workflow");
            Directory.CreateDirectory(workflowBundle);

            var chmodExec = Path.Combine(temp.FullName, "plain.txt");
            await File.WriteAllTextAsync(chmodExec, "#!/bin/sh\necho hi\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(chmodExec, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var symlinkToScript = Path.Combine(temp.FullName, "innocent.txt");
            File.CreateSymbolicLink(symlinkToScript, shellScript);

            var launched = 0;
            var feature = new NativeFeature(
                TimeProvider.System,
                run: (_, _) => { launched++; return Task.CompletedTask; },
                display: () => ":99",
                isMacOs: () => false,
                isLinux: () => true);
            var owner = new CallContext(default, "t", Peer: new OwnerPeer());

            foreach (var blocked in new[] { commandScript, shellScript, desktopFile, appBundle, workflowBundle, symlinkToScript })
            {
                var err = await Assert.ThrowsAsync<CallFailed>(() => feature.OpenPathAsync(new(blocked), owner));
                Assert.Equal("executable_path", err.Reason);
            }

            if (!OperatingSystem.IsWindows())
            {
                var chmodErr = await Assert.ThrowsAsync<CallFailed>(() => feature.OpenPathAsync(new(chmodExec), owner));
                Assert.Equal("executable_path", chmodErr.Reason);
            }

            Assert.Equal(0, launched);

            // Regular log file and non-bundle directory remain openable.
            var safeLog = Path.Combine(temp.FullName, "session.jsonl");
            await File.WriteAllTextAsync(safeLog, "{}\n");
            var logResult = await feature.OpenPathAsync(new(safeLog), owner);
            Assert.True(logResult.Opened);
            var dirResult = await feature.OpenPathAsync(new(temp.FullName), owner);
            Assert.True(dirResult.Opened);
            Assert.Equal(2, launched);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
