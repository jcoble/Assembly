using System.Security.Cryptography;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Infrastructure.Remote.Install;

namespace Assembly.Tests.Infrastructure.Remote;

/// <summary>An install starts from whatever's on the machine: nothing, one of its own, or somebody else's, which it never touches.</summary>
public sealed partial class RemoteReleaseInstallTests
{
    private string UnitFile => Path.Combine(Home, ".config/systemd/user/assembly-host.service");

    /// <summary>What this installer leaves behind, with a backend that can be told apart from a new one.</summary>
    private void AlreadyInstalled()
    {
        Directory.CreateDirectory(Path.Combine(Installed, "bin"));
        Directory.CreateDirectory(Path.Combine(Installed, "serve"));
        Directory.CreateDirectory(Path.GetDirectoryName(UnitFile)!);
        var server = Path.Combine(Installed, "bin/assembly-remote-server");
        File.WriteAllText(server, "current-backend");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(server, (UnixFileMode)0b111_101_101);
        File.WriteAllText(Path.Combine(Installed, "serve/backend-manifest.json"), "{\n  \"packageType\": \"assembly-remote-backend\"\n}\n");
        File.WriteAllText(UnitFile, $"[Service]\nExecStart={Installed}/bin/assembly-remote-server serve --port 9797\n");
    }

    /// <summary>Every file's path and contents under a folder, so "nothing changed" is checked rather than assumed.</summary>
    private static string[] Contents(string folder) =>
        [.. Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(file => file + " " + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file))))];

    private async Task Refused(Func<Task> install, string reason, string words)
    {
        var before = Contents(Installed);
        var unit = File.Exists(UnitFile) ? File.ReadAllText(UnitFile) : null;
        var failed = await Assert.ThrowsAsync<CallFailed>(install);
        Assert.Equal(reason, failed.Reason);
        Assert.Equal(words, failed.Message);
        Assert.Equal(before, Contents(Installed));
        Assert.Equal(unit, File.Exists(UnitFile) ? File.ReadAllText(UnitFile) : null);
        Assert.DoesNotContain("restart", SystemctlLog, StringComparison.Ordinal);
        Assert.DoesNotContain("stop", SystemctlLog, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_machine_with_nothing_gets_everything_then_its_own_install_is_recognized_next_time()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (install, _, _, _) = Fixture();
        var phases = new List<string>();
        await install.InstallLatestAsync(new("box", "fixture-host", 9798), phases.Add, default);

        Assert.Contains("Checking what's on the remote machine…", phases);
        Assert.Contains($"--port 9798 --home {Installed}/serve --agents {Installed}/serve/agents.json --token-file {Home}/.config/assembly-host/env", File.ReadAllText(UnitFile), StringComparison.Ordinal);
        // The host makes the token itself on first start, in a folder only this account can read.
        if (!OperatingSystem.IsWindows()) Assert.Equal((UnixFileMode)0b111_000_000, File.GetUnixFileMode(Path.Combine(Home, ".config/assembly-host")));

        await install.InstallLatestAsync(new("box", "fixture-host", 9798), _ => { }, default);
        await install.UpdateToolsAsync(new("box", "fixture-host", 9798), new(true, []), _ => { }, default);
    }

    [Fact]
    public async Task A_folder_this_installer_did_not_make_stops_the_install_by_name_with_nothing_changed()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (install, _, _, _) = Fixture();
        Directory.CreateDirectory(Path.Combine(Installed, "serve"));
        File.WriteAllText(Path.Combine(Installed, "serve/assembly.db"), "someone's data");
        File.WriteAllText(Path.Combine(Installed, "notes"), "someone's notes");
        File.Delete(Path.Combine(Bin, "ss"));
        Script("ss", "#!/bin/sh\nexit 0\n");
        await Refused(() => install.InstallLatestAsync(Machine, _ => { }, default), "install_unrecognized",
            "The folder ~/assembly-host on box isn't an install this app made, so nothing was changed. Assembly won't write there: move it aside yourself if it's not needed.");
    }

    [Fact]
    public async Task A_service_this_installer_did_not_make_stops_the_install_by_name_with_nothing_changed()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (install, _, _, _) = Fixture();
        Directory.CreateDirectory(Installed);
        Directory.CreateDirectory(Path.GetDirectoryName(UnitFile)!);
        File.WriteAllText(UnitFile, "[Service]\nExecStart=/opt/someone-else/server\n");
        await Refused(() => install.InstallLatestAsync(Machine, _ => { }, default), "install_unrecognized",
            "The service assembly-host.service on box isn't an install this app made, so nothing was changed. Assembly won't write there: move it aside yourself if it's not needed.");
    }

    [Theory]
    [InlineData("users:((\"other-thing\",pid=2147483646,fd=5))", "other-thing")]
    [InlineData("", "a program this account can't see")]
    public async Task A_port_something_else_holds_stops_the_install_and_says_what_holds_it(string users, string holder)
    {
        if (!OperatingSystem.IsLinux()) return;
        var (install, _, _, _) = Fixture();
        Directory.CreateDirectory(Installed);
        File.Delete(Path.Combine(Bin, "ss"));
        Script("ss", $"#!/bin/sh\nprintf '%s\\n' 'LISTEN 0 128 127.0.0.1:9797 0.0.0.0:* {users}'\n");
        await Refused(() => install.InstallLatestAsync(Machine, _ => { }, default), "port_taken",
            $"Port 9797 on box is in use by {holder}, so nothing was changed. Change the port in Settings, or free it there.");
    }

    [Fact]
    public async Task Tools_are_only_changed_beside_a_backend_this_installer_made()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (install, _, _, _) = Fixture();
        Directory.CreateDirectory(Installed);
        await Refused(() => install.UpdateToolsAsync(Machine, new(true, []), _ => { }, default), "install_unrecognized",
            "The backend on box isn't one this app installed, so its adapters and CLIs weren't changed.");
    }

    [Fact]
    public async Task Development_installs_the_same_way_from_this_checkouts_package_with_nothing_downloaded()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (_, shell, _, serverSha) = Fixture();
        // The tool script is the real one's seam: a stand-in node says what it was asked and leaves a real agents file.
        File.Delete(Path.Combine(Bin, "node"));
        Script("node", "#!/bin/sh\necho \"$*\" >>\"$HOME/node.log\"\nprintf '[]' >\"$HOME/assembly-host/serve/agents.json\"\n");
        var built = 0;
        var development = new CheckoutPackages(shell, _ => { built++; return Task.FromResult(Path.Combine(Github, Archive)); });
        var feed = new RemoteReleaseFeed(new HttpClient(new RemoteReleaseFeedTests.Handler([])), LastSigner!.PublicKey);
        var install = new RemoteReleaseInstall(feed, shell, TimeProvider.System, packages: development);
        var phases = new List<string>();

        var receipt = await install.InstallLatestAsync(Machine, phases.Add, default);

        Assert.Equal(Version, receipt.Version);
        Assert.Equal(1, built);
        Assert.Equal(serverSha, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(Installed, "bin/assembly-remote-server")))));
        Assert.Contains("payload/scripts/dev-remote-tools.ts", File.ReadAllText(Path.Combine(Home, "node.log")), StringComparison.Ordinal);
        Assert.Contains("Building this checkout for the remote machine…", phases);
        Assert.Contains("Sending the backend to the remote machine…", phases);
        Assert.Contains("Installing adapters and CLIs on the remote machine…", phases);
        Assert.False(File.Exists(Path.Combine(Github, "fetched")));
    }

    [Fact]
    public async Task A_first_install_that_stopped_partway_carries_on_at_the_next_press()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (_, shell, _, _) = Fixture();
        File.Delete(Path.Combine(Bin, "node"));
        Script("node", "#!/bin/sh\necho 'no network' >&2\nexit 1\n");
        var development = new CheckoutPackages(shell, _ => Task.FromResult(Path.Combine(Github, Archive)));
        var feed = new RemoteReleaseFeed(new HttpClient(new RemoteReleaseFeedTests.Handler([])), LastSigner!.PublicKey);
        var install = new RemoteReleaseInstall(feed, shell, TimeProvider.System, packages: development);

        await Assert.ThrowsAsync<CallFailed>(() => install.InstallLatestAsync(Machine, _ => { }, default));
        Assert.False(File.Exists(Path.Combine(Installed, "bin/assembly-remote-server")));

        File.Delete(Path.Combine(Bin, "node"));
        Script("node", "#!/bin/sh\nprintf '[]' >\"$HOME/assembly-host/serve/agents.json\"\n");
        Assert.Equal(Version, (await install.InstallLatestAsync(Machine, _ => { }, default)).Version);
    }

    [Fact]
    public async Task A_port_held_by_a_real_program_is_named_and_a_free_one_is_free()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (_, shell, _, _) = Fixture();
        File.Delete(Path.Combine(Bin, "ss"));
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var holder = (await shell.RunAsync("fixture-host", RemoteMachineCheck.Command(port), null, default)).Split('\t')[2];
        Assert.DoesNotContain(holder, new[] { "free", "ours", "another" });
        Assert.DoesNotContain("user@", holder, StringComparison.Ordinal);
        listener.Stop();
        Assert.Equal("fresh\tnone\tfree", await shell.RunAsync("fixture-host", RemoteMachineCheck.Command(port), null, default));
    }

    [Fact]
    public async Task ResetUnrecognized_wipes_only_assembly_host_and_preserves_local_share_ssh_and_cli_homes()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (install, _, _, _) = Fixture();
        Directory.CreateDirectory(Path.Combine(Installed, "serve"));
        File.WriteAllText(Path.Combine(Installed, "stale-file"), "old-unrecognized");
        Directory.CreateDirectory(Path.Combine(Home, ".config/assembly-host"));
        File.WriteAllText(Path.Combine(Home, ".config/assembly-host/env"), "ASSEMBLY_TOKEN=stale\n");
        Directory.CreateDirectory(Path.GetDirectoryName(UnitFile)!);
        File.WriteAllText(UnitFile, "[Service]\nExecStart=/opt/someone-else/server\n");

        // Paths that MUST NEVER be touched by resetUnrecognized.
        var localShare = Path.Combine(Home, ".local/share/assembly/keep.txt");
        var sshConfig = Path.Combine(Home, ".ssh/config");
        var claudeHome = Path.Combine(Home, ".claude/history.jsonl");
        var codexHome = Path.Combine(Home, ".codex/auth.json");
        var geminiHome = Path.Combine(Home, ".gemini/settings.json");
        var gitRepo = Path.Combine(Home, "dev/my-repo/README.md");
        foreach (var path in new[] { localShare, sshConfig, claudeHome, codexHome, geminiHome, gitRepo })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "keep-" + Path.GetFileName(path));
        }

        File.Delete(Path.Combine(Bin, "ss"));
        Script("ss", "#!/bin/sh\nexit 0\n");
        await Assert.ThrowsAsync<CallFailed>(() => install.InstallLatestAsync(Machine, _ => { }, default));

        // Restore ss stub that reports the freshly started loopback listener after install.
        File.Delete(Path.Combine(Bin, "ss"));
        Script("ss", "#!/bin/sh\nif [ -f \"$HOME/assembly-host/bin/assembly-remote-server\" ]; then printf 'LISTEN 0 128 127.0.0.1:9797 0.0.0.0:*\\n'; fi\n");

        var receipt = await install.InstallLatestAsync(Machine, _ => { }, default, resetUnrecognized: true);
        Assert.Equal(Version, receipt.Version);
        Assert.False(File.Exists(Path.Combine(Installed, "stale-file")));
        Assert.Equal("keep-keep.txt", File.ReadAllText(localShare));
        Assert.Equal("keep-config", File.ReadAllText(sshConfig));
        Assert.Equal("keep-history.jsonl", File.ReadAllText(claudeHome));
        Assert.Equal("keep-auth.json", File.ReadAllText(codexHome));
        Assert.Equal("keep-settings.json", File.ReadAllText(geminiHome));
        Assert.Equal("keep-README.md", File.ReadAllText(gitRepo));
    }

    [Fact]
    public async Task ResetUnrecognized_still_refuses_without_wiping_when_another_program_holds_port()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (install, _, _, _) = Fixture();
        Directory.CreateDirectory(Installed);
        File.WriteAllText(Path.Combine(Installed, "notes"), "someone's notes");
        File.Delete(Path.Combine(Bin, "ss"));
        Script("ss", "#!/bin/sh\nprintf '%s\\n' 'LISTEN 0 128 127.0.0.1:9797 0.0.0.0:* users:((\"nginx\",pid=2147483646,fd=5))'\n");

        await Refused(() => install.InstallLatestAsync(Machine, _ => { }, default, resetUnrecognized: true), "port_taken",
            "Port 9797 on box is in use by nginx, so nothing was changed. Change the port in Settings, or free it there.");
    }

    [Fact]
    public async Task Checkout_env_without_explicit_push_opt_in_pulls_from_GitHub_releases_and_never_calls_UploadAsync()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (install, shell, handler, serverSha) = Fixture();
        var packages = Assembly.Infrastructure.Updates.UpdateSources.RemotePackagesForHost(shell, Home, checkout: Repository(), pushCheckoutRemotes: false);
        Assert.Null(packages);
        Assert.False(Assembly.Infrastructure.Updates.UpdateSources.ShouldPushCheckoutRemotes(k => k == "ASSEMBLY_DEV_CHECKOUT" ? Repository() : null));
        Assert.False(Assembly.Infrastructure.Updates.UpdateSources.ShouldPushCheckoutRemotes(k => k switch { "ASSEMBLY_DEV_CHECKOUT" => Repository(), "ASSEMBLY_PUSH_CHECKOUT_REMOTES" => "0", _ => null }));
        Assert.True(Assembly.Infrastructure.Updates.UpdateSources.ShouldPushCheckoutRemotes(k => k switch { "ASSEMBLY_DEV_CHECKOUT" => Repository(), "ASSEMBLY_PUSH_CHECKOUT_REMOTES" => "1", _ => null }));
        Assert.IsType<CheckoutPackages>(Assembly.Infrastructure.Updates.UpdateSources.RemotePackagesForHost(shell, Home, checkout: Repository(), pushCheckoutRemotes: true));

        var uploadShell = new RecordingUploadShell(Home, Github, Path.Combine(_root, "python"), Bin);
        var feed = new RemoteReleaseFeed(new HttpClient(handler), LastSigner!.PublicKey);
        var releaseInstall = new RemoteReleaseInstall(feed, uploadShell, TimeProvider.System, Version, packages);
        await using var jobs = new RemoteReleaseJobs(releaseInstall, (name, _) => name == "box" ? Machine : null, (_, _) => Task.CompletedTask, feed);
        var source = Assembly.Infrastructure.Updates.UpdateSources.ForHost(new HttpClient(handler), TimeProvider.System, jobs, checkout: Repository(), home: Home);

        await source.InstallAsync("box", _ => { }, default);

        Assert.Equal(0, uploadShell.Uploads);
        Assert.Equal(serverSha, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(Installed, "bin/assembly-remote-server")))));
        Assert.Contains(Base + Archive, File.ReadAllText(Path.Combine(Github, "fetched")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FallbackRemotePackages_prefers_signed_release_falls_back_only_on_release_missing_and_never_masks_invalid_signatures()
    {
        var primaryPkg = new StubPackage();
        var fallbackPkg = new StubPackage();
        int fallbackCalls = 0;

        // 1. Signed GitHub release exists -> primary wins, fallback is never touched.
        var whenPresent = new FallbackRemotePackages(
            new DelegatePackages(_ => Task.FromResult<IRemotePackage>(primaryPkg)),
            new DelegatePackages(_ => { fallbackCalls++; return Task.FromResult<IRemotePackage>(fallbackPkg); }));
        Assert.Same(primaryPkg, await whenPresent.PrepareAsync(default));
        Assert.Equal(0, fallbackCalls);

        // 2. Signed GitHub release not published yet (release_missing) -> fallback checkout package is used.
        var whenMissing = new FallbackRemotePackages(
            new DelegatePackages(_ => throw new CallFailed("No published release.", "release_missing")),
            new DelegatePackages(_ => { fallbackCalls++; return Task.FromResult<IRemotePackage>(fallbackPkg); }));
        Assert.Same(fallbackPkg, await whenMissing.PrepareAsync(default));
        Assert.Equal(1, fallbackCalls);

        // 3. Invalid signature / unavailable feed -> NEVER masks error with local checkout fallback.
        var whenInvalid = new FallbackRemotePackages(
            new DelegatePackages(_ => throw new CallFailed("Bad signature.", "release_invalid")),
            new DelegatePackages(_ => { fallbackCalls++; return Task.FromResult<IRemotePackage>(fallbackPkg); }));
        var failed = await Assert.ThrowsAsync<CallFailed>(() => whenInvalid.PrepareAsync(default));
        Assert.Equal("release_invalid", failed.Reason);
        Assert.Equal(1, fallbackCalls);

        // 4. RemotePackagesForHost wires FallbackRemotePackages only when fallback checkout is set without dev checkout.
        var feed = new RemoteReleaseFeed(new HttpClient(new RemoteReleaseFeedTests.Handler([])));
        var shell = new RemoteReleaseShell();
        Assert.IsType<FallbackRemotePackages>(Assembly.Infrastructure.Updates.UpdateSources.RemotePackagesForHost(
            shell, Home, checkout: null, releaseFeed: feed, releaseVersion: "0.1.75", fallbackCheckout: Repository()));
        Assert.Null(Assembly.Infrastructure.Updates.UpdateSources.RemotePackagesForHost(
            shell, Home, checkout: Repository(), pushCheckoutRemotes: false, releaseFeed: feed, releaseVersion: "0.1.75", fallbackCheckout: Repository()));
    }

    private sealed class DelegatePackages(Func<CancellationToken, Task<IRemotePackage>> prepare) : IRemotePackages
    {
        public Task<IRemotePackage> PrepareAsync(CancellationToken ct) => prepare(ct);
    }

    private sealed class StubPackage : IRemotePackage
    {
        public Task<ReceivedPackage> ReceiveAsync(string target, string stage, Action<string> phase, CancellationToken ct) => throw new NotImplementedException();
        public Task<AdapterArguments> InstallAdaptersAsync(string target, string quotedStage, bool keep, Action<string> phase, CancellationToken ct) => throw new NotImplementedException();
        public Task<AdapterArguments?> UpdateToolsAsync(string target, string quotedStage, Assembly.Infrastructure.Updates.ToolsBehind tools, Action<string> phase, CancellationToken ct) => throw new NotImplementedException();
    }

    private sealed class RecordingUploadShell(string home, string github, string pythonPath, string bin) : RemoteReleaseShell
    {
        internal int Uploads;
        internal override Task<string> RunAsync(string target, string command, Action<string>? line, CancellationToken ct) =>
            RunProcessAsync(new Assembly.Application.Common.Agents.AgentCommand("sh", ["-c", "cd \"$HOME\"; " + command], home), new Dictionary<string, string>
            {
                ["HOME"] = home,
                ["GITHUB_FIXTURE"] = github,
                ["PYTHONPATH"] = pythonPath,
                ["PATH"] = $"{bin}:/usr/bin:/bin"
            }, line, ct);
        internal override Task UploadAsync(string target, string file, string remotePath, CancellationToken ct)
        {
            Interlocked.Increment(ref Uploads);
            throw new InvalidOperationException("UploadAsync must not be called when ASSEMBLY_PUSH_CHECKOUT_REMOTES!=1");
        }
    }
}
