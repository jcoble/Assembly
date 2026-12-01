using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Agents;
using Assembly.Infrastructure.Updates;

namespace Assembly.Tests.Infrastructure.Updates;

public sealed class CliCommandMuseTests : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("assembly-cli-muse-").FullName;

    [Fact]
    public void Parses_live_muse_version_output_with_parenthetical_build_suffix()
    {
        Assert.True(CliCommand.Supports("muse"));
        Assert.True(CliCommand.UpdatesItself("muse"));
        Assert.Equal("1.4.25", CliCommand.ReadVersion("muse", "Muse Code 1.4.25 (1.4.25-R9361.1)"));
        Assert.Equal("1.4.25", CliCommand.ReadVersion("muse", "Muse Code 1.4.25"));
        Assert.Null(CliCommand.ReadVersion("muse", "Muse Code 1.4.25 (unclosed"));
        Assert.Null(CliCommand.ReadVersion("muse", "unrelated output"));
    }

    [Fact]
    public async Task Probe_sets_MUSE_NO_AUTO_UPDATE_and_update_uses_MUSE_SYNC_UPDATE_without_invoking_muse_update()
    {
        var bin = Directory.CreateDirectory(Path.Combine(_work, "bin")).FullName;
        var versionFile = Path.Combine(_work, "version.txt");
        var logFile = Path.Combine(_work, "invocations.log");
        File.WriteAllText(versionFile, "1.4.25");

        var museCli = Path.Combine(bin, "muse");
        File.WriteAllText(museCli, $$"""
            #!/usr/bin/env bash
            set -eu
            printf 'args=%s|NO_AUTO=%s|SYNC=%s|INSTALL=%s\n' "$*" "${MUSE_NO_AUTO_UPDATE:-}" "${MUSE_SYNC_UPDATE:-}" "${MUSE_LAUNCHER_INSTALL:-}" >> "{{logFile}}"
            for arg in "$@"; do
              if [ "$arg" = "update" ]; then
                echo "error: unrecognized subcommand 'update'" >&2
                exit 2
              fi
            done
            if [ "${MUSE_SYNC_UPDATE:-0}" = "1" ] && [ "${MUSE_NO_AUTO_UPDATE:-0}" != "1" ]; then
              printf '1.4.26' > "{{versionFile}}"
            fi
            ver=$(cat "{{versionFile}}")
            printf 'Muse Code %s (%s-R9361.1)\n' "$ver" "$ver"
            """);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(museCli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["PATH"] = $"{bin}:/usr/bin:/bin" };
        var descriptor = new AgentDescriptor("muse", "Muse", museCli, ["acp"], env, Cli: museCli, VendorFamily: "muse");
        var launcher = new StaticLauncher(descriptor);
        var cmd = new CliCommand(TimeProvider.System);

        var before = await cmd.ProbeAsync(launcher, descriptor, env, CancellationToken.None);
        Assert.Equal("1.4.25", before.Version);

        var outcome = await cmd.UpdateAsync(launcher, descriptor, env, targetVersion: null, CancellationToken.None);
        Assert.True(outcome.Updated);
        Assert.Equal("1.4.25", outcome.PreviousVersion);
        Assert.Equal("1.4.26", outcome.InstalledVersion);

        var lines = File.ReadAllLines(logFile);
        Assert.DoesNotContain(lines, line => line.Contains("args=update", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("args=--version|NO_AUTO=1|", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("args=--version|NO_AUTO=0|SYNC=1|", StringComparison.Ordinal));
    }

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { }
    }

    private sealed class StaticLauncher(AgentDescriptor descriptor) : IAgentLauncher
    {
        public IReadOnlyList<AgentDescriptor> Agents => [descriptor];
        public bool CanRunTerminalAuthentication => false;
        public void ValidateFolder(string folder) { }
        public Task<IAgentLink> LaunchAsync(string agentId, StageTimes stages, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<IAgentLink> LaunchConfiguredAsync(AgentDescriptor d, IReadOnlyDictionary<string, string> env,
            StageTimes stages, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IAgentLink> LaunchSignInAsync(AgentDescriptor d, IReadOnlyDictionary<string, string> env,
            IPermissionPolicy policy, StageTimes stages, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
