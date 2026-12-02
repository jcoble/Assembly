using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Assembly.Application.Common;
using Assembly.Application.Common.Agents;
using Assembly.Application.Features.Preferences;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Common.Processes;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Topics;
using Assembly.Infrastructure.Updates;
using Assembly.Infrastructure.Updates.Providers;

namespace Assembly.Tests.Infrastructure.Updates;

public sealed class ProviderOpsLifecycleTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("assembly-provider-ops-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    [Fact]
    public void ProviderPolicyStore_migrates_existing_valid_agents_once_and_persists_holds()
    {
        var dbPath = Path.Combine(_root, "assembly.db");
        var topics = new Topics();
        using var db = AppDatabase.Open(dbPath, TimeProvider.System, topics);
        var prefs = new PreferenceStore(db);
        var store = new ProviderPolicyStore(prefs, db.Writer);

        var binDir = Directory.CreateDirectory(Path.Combine(_root, "bin")).FullName;
        var fakeScript = Path.Combine(binDir, "index.js");
        File.WriteAllText(fakeScript, "// entry\n");

        var validClaude = new AgentDescriptor("claude", "Claude Code", "/usr/bin/env", [fakeScript], null, VendorFamily: "claude");
        var brokenCodex = new AgentDescriptor("codex", "Codex", "/usr/bin/env", [Path.Combine(binDir, "missing.js")], null, VendorFamily: "codex");

        store.MigrateFromAgentsIfNeeded([validClaude, brokenCodex]);
        Assert.Equal(["claude"], store.ReadProvisioned());

        // Subsequent migrations are no-ops even if provisioned list changes manually.
        store.SetProvisioned("claude", false);
        store.MigrateFromAgentsIfNeeded([validClaude]);
        Assert.Empty(store.ReadProvisioned());

        // Holds persist independently per machine + provider.
        store.SetHold("workbox", "claude", true);
        Assert.True(store.HasHold("workbox", "claude"));
        store.SetHold("workbox", "claude", false);
        Assert.False(store.HasHold("workbox", "claude"));
    }

    [Fact]
    public async Task ProviderOpsStore_cancel_kills_entire_spawned_process_group_with_zero_leaked_children()
    {
        var topics = new Topics();
        using var ops = new ProviderOpsStore(topics, TimeProvider.System);
        var pidFile = Path.Combine(_root, "child.pid");

        var (op, token) = ops.Start("local", "claude", "cli", "install", "cli", 1, 2, "Running installer");
        var script = $"sleep 60 & echo $! > \"{pidFile}\"; wait";
        var task = ProviderInstallerExecutor.RunGroupCommandAsync("/bin/sh", ["-c", script], _root,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "/bin:/usr/bin" },
            null, TimeSpan.FromMinutes(1), token);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!File.Exists(pidFile) || string.IsNullOrWhiteSpace(File.ReadAllText(pidFile)))
            await Task.Delay(10, deadline.Token);

        var childPid = int.Parse(File.ReadAllText(pidFile).Trim());
        Assert.True(ProcessGroup.IsRunning(childPid));

        Assert.True(ops.Cancel(op.OpId));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (ProcessGroup.IsRunning(childPid) && sw.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(10, deadline.Token);
        Assert.False(ProcessGroup.IsRunning(childPid), "Grandchild sleep process must terminate on op cancellation.");
    }

    [Fact]
    public async Task Managed_node_installer_verifies_sha256_checksum_and_rejects_tampered_tarball()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        var agentsPath = Path.Combine(home, "agents.json");
        AgentsFile.EnsureEmptyFile(agentsPath);
        var agents = new AgentsFile(agentsPath);
        var topics = new Topics();
        agents.BindOwner("local", topics);
        var loginEnv = new LoginEnvironmentSnapshot("/bin/sh", _root, home);

        var tarBytes = BuildFakeNodeArchive();
        var goodSha = Convert.ToHexStringLower(SHA256.HashData(tarBytes));
        var badSha = new string('f', 64);

        var platform = (OperatingSystem.IsMacOS() ? "darwin" : "linux") + "-" +
                       (System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64");
        var archiveName = $"node-v22.14.0-{platform}.tar.gz";

        // 1. Tampered checksum throws checksum_mismatch and leaves current link absent.
        var badHandler = new StaticHttpHandler(new()
        {
            [$"https://node.local/SHASUMS256.txt"] = Encoding.UTF8.GetBytes($"{badSha}  {archiveName}\n"),
            [$"https://node.local/{archiveName}"] = tarBytes
        });
        var execBad = new ProviderInstallerExecutor(loginEnv, agents, new AgentsOnlyLauncher(() => agents), home, _root,
            new HttpClient(badHandler), TimeProvider.System, () => [], () => "", nodeDistBaseUrl: "https://node.local");
        var err = await Assert.ThrowsAsync<Assembly.Application.Common.Calls.CallFailed>(() => execBad.EnsureManagedNodeAsync(_ => { }, CancellationToken.None));
        Assert.Equal("checksum_mismatch", err.Reason);
        Assert.False(Directory.Exists(Path.Combine(home, "runtimes", "node", "current")));

        // 2. Verified checksum installs v22.14.0 and makes it visible via LoginEnvironmentSnapshot.
        var goodHandler = new StaticHttpHandler(new()
        {
            [$"https://node.local/SHASUMS256.txt"] = Encoding.UTF8.GetBytes($"{goodSha}  {archiveName}\n"),
            [$"https://node.local/{archiveName}"] = tarBytes
        });
        var execGood = new ProviderInstallerExecutor(loginEnv, agents, new AgentsOnlyLauncher(() => agents), home, _root,
            new HttpClient(goodHandler), TimeProvider.System, () => [], () => "", nodeDistBaseUrl: "https://node.local");
        await execGood.EnsureManagedNodeAsync(_ => { }, CancellationToken.None);
        Assert.True(File.Exists(Path.Combine(home, "runtimes", "node", "current", "bin", "node")));
    }

    [Fact]
    public async Task Uninstaller_preserves_custom_providers_shared_bundles_for_pins_and_gemini_root()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "user-home")).FullName;
        var geminiSettings = Path.Combine(owningHome, ".gemini", "settings.json");
        var antigravityToken = Path.Combine(owningHome, ".gemini", "antigravity-cli", "oauth_creds.json");
        var antigravityShare = Directory.CreateDirectory(Path.Combine(owningHome, ".local", "share", "antigravity")).FullName;
        var localBin = Directory.CreateDirectory(Path.Combine(owningHome, ".local", "bin")).FullName;
        var agyBin = Path.Combine(localBin, "agy");
        Directory.CreateDirectory(Path.GetDirectoryName(antigravityToken)!);
        File.WriteAllText(geminiSettings, "{\"kept\":true}");
        File.WriteAllText(antigravityToken, "{\"token\":\"x\"}");
        File.WriteAllText(Path.Combine(antigravityShare, "cache.bin"), "data");
        File.WriteAllText(agyBin, "#!/bin/sh\necho '1.4.5'\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(agyBin, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // Shared bundle referenced by claude + codex + retired adapter pin.
        var bundleDir = Directory.CreateDirectory(Path.Combine(home, "adapters", "bundles", "bundle-1")).FullName;
        File.WriteAllText(Path.Combine(bundleDir, InstalledCalls.Manifest), "{\"versions\":{\"claude-agent-acp\":\"1.0.0\",\"codex-acp\":\"1.0.0\"}}");
        var claudeEntry = Path.Combine(bundleDir, "claude-entry.js");
        var codexEntry = Path.Combine(bundleDir, "codex-entry.js");
        File.WriteAllText(claudeEntry, "// c");
        File.WriteAllText(codexEntry, "// x");

        var customPath = Path.Combine(_root, "custom-agent");
        File.WriteAllText(customPath, "#!/bin/sh\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(customPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var agentsPath = Path.Combine(home, "agents.json");
        File.WriteAllText(agentsPath, $$$"""
            [
              {"id":"claude","vendorFamily":"claude","name":"Claude Code","command":"/bin/sh","args":["{{{claudeEntry}}}"],"env":{}},
              {"id":"codex","vendorFamily":"codex","name":"Codex","command":"/bin/sh","args":["{{{codexEntry}}}"],"env":{}},
              {"id":"antigravity","vendorFamily":"antigravity","name":"Antigravity","command":"{{{agyBin}}}","args":["acp"],"env":{},"cli":"{{{agyBin}}}"},
              {"id":"custom-echo","name":"Echo","origin":"custom","command":"{{{customPath}}}","args":[],"env":{}}
            ]
            """);

        var topics = new Topics();
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", topics);
        var loginEnv = new LoginEnvironmentSnapshot("/bin/sh", owningHome, home);
        IReadOnlyList<string> pins = [claudeEntry];

        var uninstaller = new ProviderUninstaller(loginEnv, agents, new AgentsOnlyLauncher(() => agents), home, owningHome, TimeProvider.System, () => pins);

        // 1. Uninstall claude: bundle-1 stays (codex + pin still reference it), custom-echo stays.
        var r1 = await uninstaller.UninstallAsync(BuiltinProviderCatalog.All["claude"], "local", "all", false, false, false, CancellationToken.None);
        Assert.True(r1.Succeeded);
        Assert.DoesNotContain(agents, a => a.Id == "claude");
        Assert.Contains(agents, a => a.Id == "codex");
        Assert.Contains(agents, a => a.Id == "custom-echo");
        Assert.True(Directory.Exists(bundleDir));

        // 2. Uninstall codex while retired SharedAdapter pin STILL references bundle-1: bundle-1 still preserved!
        var currentLink = Path.Combine(home, "adapters", "current");
        File.CreateSymbolicLink(currentLink, Path.Combine("bundles", "bundle-1"));
        var r2 = await uninstaller.UninstallAsync(BuiltinProviderCatalog.All["codex"], "local", "all", false, false, false, CancellationToken.None);
        Assert.True(r2.Succeeded);
        Assert.True(Directory.Exists(bundleDir), "Active/retired adapter pin must keep shared bundle alive.");

        // Release pin and GC: bundle-1 is removed and even a dangling adapters/current symlink is cleaned up.
        pins = [];
        uninstaller.GarbageCollectUnreferencedBundles();
        Assert.False(Directory.Exists(bundleDir));
        Assert.Null(new DirectoryInfo(currentLink).LinkTarget);

        // 3. Uninstall antigravity (with ownership + token wipe): removes agy + antigravity dirs + oauth_creds, NEVER touches ~/.gemini/settings.json!
        var r3 = await uninstaller.UninstallAsync(BuiltinProviderCatalog.All["antigravity"], "local", "all", cliInstalledByAssembly: true, removePreexistingCli: false, wipeConfigAndAuth: true, CancellationToken.None);
        Assert.True(r3.Succeeded);
        Assert.False(File.Exists(agyBin));
        Assert.False(Directory.Exists(antigravityShare));
        Assert.False(File.Exists(antigravityToken));
        Assert.True(File.Exists(geminiSettings), "~/.gemini root & user settings.json must NEVER be deleted.");
        Assert.Contains(agents, a => a.Id == "custom-echo");
    }

    [Fact]
    public async Task Detector_reports_preexisting_builtin_cli_missing_agents_registration_and_executor_registers_it()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "home-builtin")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "user-builtin")).FullName;
        var localBin = Directory.CreateDirectory(Path.Combine(owningHome, ".local", "bin")).FullName;
        var agyBin = Path.Combine(localBin, "agy");
        File.WriteAllText(agyBin, "#!/bin/sh\necho '1.4.5'\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(agyBin, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var agentsPath = Path.Combine(home, "agents.json");
        AgentsFile.EnsureEmptyFile(agentsPath);
        var topics = new Topics();
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", topics);

        using var db = AppDatabase.Open(Path.Combine(home, "assembly.db"), TimeProvider.System, topics);
        var policyStore = new ProviderPolicyStore(new PreferenceStore(db), db.Writer);
        var loginEnv = new LoginEnvironmentSnapshot("/bin/sh", owningHome, home);
        await loginEnv.RefreshAsync(CancellationToken.None);

        var detector = new LocalProviderDetector(loginEnv, agents, new AgentsOnlyLauncher(() => agents), home, owningHome, TimeProvider.System, policyStore);
        var detected = (await detector.DetectAllAsync("local", refreshEnvironment: false, ct: CancellationToken.None)).ToDictionary(d => d.Provider);

        Assert.Equal(400, BuiltinProviderCatalog.All["claude"].EstimatedDownloadMb);
        Assert.Equal(18, BuiltinProviderCatalog.All["claude"].EstimatedAdapterDownloadMb);
        Assert.Equal(450, BuiltinProviderCatalog.All["codex"].EstimatedDownloadMb);
        Assert.Equal(16, BuiltinProviderCatalog.All["codex"].EstimatedAdapterDownloadMb);
        Assert.Equal(270, BuiltinProviderCatalog.All["antigravity"].EstimatedDownloadMb);
        Assert.Equal(0, BuiltinProviderCatalog.All["antigravity"].EstimatedAdapterDownloadMb);

        Assert.Equal(detected["claude"].CliStatus == "missing" ? 400 : detected["claude"].CliStatus == "outdated" ? 400 : 18,
            detected["claude"].EstimatedDownloadMb);
        Assert.Equal(detected["codex"].CliStatus == "missing" ? 450 : detected["codex"].CliStatus == "outdated" ? 450 : 16,
            detected["codex"].EstimatedDownloadMb);
        Assert.Equal("installed", detected["antigravity"].CliStatus);
        Assert.Equal("missing", detected["antigravity"].AdapterStatus);
        Assert.Equal(0, detected["antigravity"].EstimatedDownloadMb);
        Assert.False(detected["antigravity"].CliInstalledByAssembly);

        // Registering pre-existing antigravity CLI populates agents.json cleanly and transitions AdapterStatus -> builtin.
        using var http = new HttpClient(new StaticHttpHandler([]));
        var exec = new ProviderInstallerExecutor(loginEnv, agents, new AgentsOnlyLauncher(() => agents), home, owningHome,
            http, TimeProvider.System, () => [], () => "antigravity");
        var outcome = await exec.InstallAsync(
            BuiltinProviderCatalog.All["antigravity"],
            "local",
            "adapter",
            forceRepair: false,
            updateOutdated: false,
            resetCustomPath: false,
            adapterTagOverride: null,
            adapterManifestShaOverride: null,
            targetVersionOverride: null,
            wantProvidersOverride: "antigravity",
            _ => { },
            CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.ErrorDetail);
        Assert.Contains(agents, a => a.Id == "antigravity" && a.Command == detected["antigravity"].CliPath && a.Args.SequenceEqual(["acp"]));

        var after = (await detector.DetectAllAsync("local", refreshEnvironment: false, targetProvider: "antigravity", ct: CancellationToken.None)).Single();
        Assert.Equal("builtin", after.AdapterStatus);
    }

    private static byte[] BuildFakeNodeArchive()
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
        {
            var top = new PaxTarEntry(TarEntryType.Directory, "node-v22.14.0-test/");
            tar.WriteEntry(top);
            var bin = new PaxTarEntry(TarEntryType.Directory, "node-v22.14.0-test/bin/");
            tar.WriteEntry(bin);
            var nodeContent = Encoding.UTF8.GetBytes("#!/bin/sh\necho 'v22.14.0'\n");
            var nodeEntry = new PaxTarEntry(TarEntryType.RegularFile, "node-v22.14.0-test/bin/node")
            {
                DataStream = new MemoryStream(nodeContent),
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            };
            tar.WriteEntry(nodeEntry);
        }
        return ms.ToArray();
    }

    private sealed class StaticHttpHandler(Dictionary<string, byte[]> responses) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            return Task.FromResult(responses.TryGetValue(url, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
