using Assembly.Application.Common.Agents;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Topics;
using Assembly.Infrastructure.Updates;
using Assembly.Infrastructure.Updates.Providers;
using Assembly.Tests.Features.Chat.Sessions;

namespace Assembly.Tests.Infrastructure.Agents;

public sealed class SharedAdapterRetireTests
{
    [Fact]
    public async Task Detached_native_id_waits_for_exact_retired_instance_exit_while_other_borrower_finishes()
    {
        var launcher = new FakeLauncher();
        await using var pool = new SharedAdapter(launcher, "claude", TimeProvider.System, TextWriter.Null);
        var first = pool.GetAsync(new StageTimes(TimeProvider.System), CancellationToken.None);
        var old = await launcher.NextAsync();
        await Initialize(old);
        var running = await first;
        var other = await pool.GetAsync(new StageTimes(TimeProvider.System), CancellationToken.None);
        Assert.Same(running, other);
        await pool.ReleaseWarmAsync(running, "native-B");
        Assert.False(old.Disposed);
        launcher.Agents = [launcher.Agents[0] with { Args = ["new-target"] }];
        var replacement = pool.GetForSessionAsync("native-B", new StageTimes(TimeProvider.System), CancellationToken.None);
        Assert.False(replacement.IsCompleted);
        Assert.Equal(1, launcher.Launches);
        // Retiring for target replacement never kills the other active borrower.
        Assert.False(old.Disposed);
        await pool.ReleaseAsync(other);
        Assert.True(old.Exited.IsCompleted);
        var next = await launcher.NextAsync();
        await Initialize(next);
        var borrowed = await replacement.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotEqual(running.TargetId, borrowed.TargetId);
        await pool.ReleaseWarmAsync(borrowed, "native-B");
        Assert.True(next.Disposed);
    }

    [Fact]
    public async Task Shutdown_fences_a_pending_native_id_borrow_instead_of_launching_after_dispose()
    {
        var launcher = new FakeLauncher();
        await using var pool = new SharedAdapter(launcher, "claude", TimeProvider.System, TextWriter.Null);
        var getting = pool.GetAsync(new StageTimes(TimeProvider.System), CancellationToken.None);
        var old = await launcher.NextAsync();
        await Initialize(old);
        var running = await getting;
        await pool.RetireAsync(running, "saved");
        var waiting = pool.GetForSessionAsync("saved", new StageTimes(TimeProvider.System), CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        await pool.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(old.Exited.IsCompleted);
        Assert.Equal(1, launcher.Launches);
    }

    [Fact]
    public async Task Warm_last_borrow_stops_immediately_without_idle_grace()
    {
        var launcher = new FakeLauncher();
        await using var pool = new SharedAdapter(launcher, "claude", TimeProvider.System, TextWriter.Null);
        var getting = pool.GetAsync(new StageTimes(TimeProvider.System), CancellationToken.None);
        var link = await launcher.NextAsync();
        await Initialize(link);
        var running = await getting;
        await pool.ReleaseWarmAsync(running, "saved");
        Assert.True(link.Exited.IsCompleted);
        Assert.True(link.Disposed);
    }

    [Fact]
    public async Task ActiveBundlePaths_pins_launch_time_paths_for_current_and_retired_adapters_after_descriptor_changes()
    {
        var root = Directory.CreateTempSubdirectory("assembly-pin-bundle-").FullName;
        try
        {
            var home = Directory.CreateDirectory(Path.Combine(root, "home")).FullName;
            var owningHome = Directory.CreateDirectory(Path.Combine(root, "user")).FullName;
            var bundleA = Directory.CreateDirectory(Path.Combine(home, "adapters", "bundles", "bundle-a")).FullName;
            var bundleB = Directory.CreateDirectory(Path.Combine(home, "adapters", "bundles", "bundle-b")).FullName;
            var entryA = Path.Combine(bundleA, "claude-acp.js");
            var entryB = Path.Combine(bundleB, "claude-acp.js");
            var manifestB = Path.Combine(bundleB, "manifest.json");
            var fakeNode = Path.Combine(root, "node");
            File.WriteAllText(entryA, "// bundle A");
            File.WriteAllText(entryB, "// bundle B");
            File.WriteAllText(manifestB, "{}");
            File.WriteAllText(fakeNode, "#!/bin/sh\n");

            var launcher = new FakeLauncher
            {
                Agents =
                [
                    new AgentDescriptor("claude", "Claude", fakeNode, [entryA], new Dictionary<string, string>())
                ]
            };

            await using var pool = new SharedAdapter(launcher, "claude", TimeProvider.System, TextWriter.Null);
            var borrowA = pool.GetAsync(new StageTimes(TimeProvider.System), CancellationToken.None);
            var linkA = await launcher.NextAsync();
            await Initialize(linkA);
            var runningA = await borrowA;

            // Rewrite descriptor to bundle B (as agents-file.sh does when another provider updates).
            launcher.Agents =
            [
                new AgentDescriptor("claude", "Claude", fakeNode, [entryB, manifestB], new Dictionary<string, string>())
            ];

            // Live current adapter A must still pin bundle A, not bundle B.
            Assert.Contains(entryA, pool.ActiveBundlePaths());
            Assert.DoesNotContain(entryB, pool.ActiveBundlePaths());

            // A new borrow triggers launch of bundle B while A stays alive in _retired.
            var borrowB = pool.GetAsync(new StageTimes(TimeProvider.System), CancellationToken.None);
            var linkB = await launcher.NextAsync();
            await Initialize(linkB);
            var runningB = await borrowB;

            var activeBoth = pool.ActiveBundlePaths();
            Assert.Contains(entryA, activeBoth);
            Assert.Contains(entryB, activeBoth);

            // Bundle GC must preserve bundle A while retired adapter A is still alive.
            var agentsPath = Path.Combine(home, "agents.json");
            AgentsFile.EnsureEmptyFile(agentsPath);
            var agents = new AgentsFile(agentsPath);
            agents.BindOwner("local", new Topics());
            agents.UpsertBuiltin(launcher.Agents[0]);
            var uninstaller = new ProviderUninstaller(
                new LoginEnvironmentSnapshot("/bin/sh", owningHome, home),
                agents,
                launcher,
                home,
                owningHome,
                TimeProvider.System,
                pool.ActiveBundlePaths);

            uninstaller.GarbageCollectUnreferencedBundles();
            Assert.True(Directory.Exists(bundleA), "Bundle A must remain pinned while retired adapter A is live.");
            Assert.True(Directory.Exists(bundleB));

            // Once retired adapter A is released and exits, bundle A is unpinned and GC deletes it cleanly.
            await pool.ReleaseAsync(runningA);
            Assert.True(linkA.Exited.IsCompleted);
            Assert.DoesNotContain(entryA, pool.ActiveBundlePaths());
            Assert.Contains(entryB, pool.ActiveBundlePaths());

            uninstaller.GarbageCollectUnreferencedBundles();
            Assert.False(Directory.Exists(bundleA), "Bundle A should be removed once retired adapter A has exited.");
            Assert.True(Directory.Exists(bundleB));

            await pool.ReleaseWarmAsync(runningB, "done");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    private static async Task Initialize(FakeLink link)
    {
        var request = await link.ReadAsync("initialize");
        await link.ReplyAsync(request, "{\"protocolVersion\":2}");
    }

}
