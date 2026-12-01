using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Git;
using Assembly.Application.Common.GitHub;
using Assembly.Application.Common.Security;
using Assembly.Application.Features.Chat.SourceControl;
using Assembly.Application.Features.GitHub;
using Assembly.Infrastructure.Engine.Handoff;
using Assembly.Infrastructure.Git;
using Assembly.Infrastructure.GitHub;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Assembly.Tests.Features.GitHub;

public sealed class GitHubGitAuthTests
{
    [Fact]
    public void ApplyAuthEnvironment_preserves_existing_config_appends_three_entries_and_leaves_args_clean()
    {
        const string token = "gho_secret+token/123=";
        var start = new ProcessStartInfo("git");
        start.ArgumentList.Add("-C");
        start.ArgumentList.Add("/tmp/repo");
        start.ArgumentList.Add("fetch");
        start.Environment["GIT_CONFIG_COUNT"] = "2";
        start.Environment["GIT_CONFIG_KEY_0"] = "user.name";
        start.Environment["GIT_CONFIG_VALUE_0"] = "Existing User";
        start.Environment["GIT_CONFIG_KEY_1"] = "core.autocrlf";
        start.Environment["GIT_CONFIG_VALUE_1"] = "false";

        GitHubGitAuth.ApplyAuthEnvironment(start, token);

        var expectedBasic = "AUTHORIZATION: basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + token));
        Assert.Equal("5", start.Environment["GIT_CONFIG_COUNT"]);
        Assert.Equal("user.name", start.Environment["GIT_CONFIG_KEY_0"]);
        Assert.Equal("Existing User", start.Environment["GIT_CONFIG_VALUE_0"]);
        Assert.Equal("core.autocrlf", start.Environment["GIT_CONFIG_KEY_1"]);
        Assert.Equal("false", start.Environment["GIT_CONFIG_VALUE_1"]);
        Assert.Equal("credential.https://github.com.helper", start.Environment["GIT_CONFIG_KEY_2"]);
        Assert.Equal("", start.Environment["GIT_CONFIG_VALUE_2"]);
        Assert.Equal("http.https://github.com/.extraheader", start.Environment["GIT_CONFIG_KEY_3"]);
        Assert.Equal("", start.Environment["GIT_CONFIG_VALUE_3"]);
        Assert.Equal("http.https://github.com/.extraheader", start.Environment["GIT_CONFIG_KEY_4"]);
        Assert.Equal(expectedBasic, start.Environment["GIT_CONFIG_VALUE_4"]);
        Assert.DoesNotContain(start.ArgumentList, arg => arg.Contains(token, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("https://github.com/owner/repo.git", true)]
    [InlineData("https://GitHub.com/owner/repo", true)]
    [InlineData("https://github.com:443/owner/repo.git", true)]
    [InlineData("https://alice@github.com/owner/repo.git", true)]
    [InlineData("HTTPS://github.com/owner/repo.git", false)]
    [InlineData("http://github.com/owner/repo.git", false)]
    [InlineData("https://github.com:8443/owner/repo.git", false)]
    [InlineData("git@github.com:owner/repo.git", false)]
    [InlineData("ssh://git@github.com/owner/repo.git", false)]
    [InlineData("https://gitlab.com/owner/repo.git", false)]
    [InlineData("https://github.com.evil.example/owner/repo.git", false)]
    [InlineData("https://github.com@evil.example/owner/repo.git", false)]
    public void IsGitHubHttpsUrl_only_accepts_lowercase_https_github_default_port(string url, bool expected)
    {
        Assert.Equal(expected, GitHubGitAuth.IsGitHubHttpsUrl(url));
    }

    [Fact]
    public async Task GitCli_skips_token_lookup_for_non_network_commands_and_non_github_remotes()
    {
        var root = Path.Combine(Path.GetTempPath(), "assembly-git-scope-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var provider = new CountingTokenProvider("gho_should_not_be_read");
            var git = new GitCli(tokenProvider: provider);
            await git.RunAsync(root, ["init", "-b", "main"], null, null, default);
            await git.RunAsync(root, ["remote", "add", "origin", "git@github.com:owner/repo.git"], null, null, default);

            // Routine non-network commands must never touch the token provider or keychain.
            await git.RunAsync(root, ["status", "--porcelain=v2"], null, null, default);
            await git.RunAsync(root, ["-c", "color.ui=false", "--no-pager", "log", "-n", "1"], null, null, default);
            await git.RunAsync(root, ["rev-parse", "--show-toplevel"], null, null, default);
            await git.RunAsync(root, ["config", "--list"], null, null, default);
            await foreach (var _ in git.ReadAsync(root, ["status", "-z"], null, default)) { }

            // Non-GitHub-HTTPS clone targets must never touch the token provider.
            await git.RunAsync(root, ["clone", "--", "http://127.0.0.1:1/nope.git", Path.Combine(root, "c1")], null, null, default);
            await git.RunAsync(root, ["clone", "--", "https://gitlab.invalid/owner/repo.git", Path.Combine(root, "c2")], null, null, default);
            await git.RunAsync(root, ["clone", "--", "HTTPS://github.com/owner/repo.git", Path.Combine(root, "c3")], null, null, default);

            // SSH remote fetch / non-GitHub ls-remote must never touch the token provider.
            await git.RunAsync(root, ["ls-remote", "https://gitlab.invalid/owner/repo.git"], null, null, default);
            await git.RunAsync(root, ["fetch", "--dry-run"], null, null, default);

            Assert.Equal(0, provider.Calls);

            // url.https://github.com/.insteadOf rewriting a configured remote DOES match.
            var configOutput = "remote.origin.url\ngh:owner/repo.git\0url.https://github.com/.insteadof\ngh:\0";
            Assert.True(GitHubGitAuth.HasMatchingRemote(configOutput, explicitUrlTarget: null, includeSubmodules: false));
            var unrelatedConfig = "remote.origin.url\ngl:owner/repo.git\0url.https://github.com/.insteadof\ngh:\0";
            Assert.False(GitHubGitAuth.HasMatchingRemote(unrelatedConfig, explicitUrlTarget: null, includeSubmodules: false));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GitCli_scrubs_raw_escaped_and_base64_tokens_from_stdout_stderr_and_ReadAsync_errors()
    {
        const string token = "gho_scrub+secret/tok=99";
        var escaped = Uri.EscapeDataString(token);
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + token));
        var sample = $"raw={token} esc={escaped} hdr=AUTHORIZATION: basic {b64}";

        var scrubbed = GitHubGitAuth.Scrub(sample, token);
        Assert.DoesNotContain(token, scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain(escaped, scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain(b64, scrubbed, StringComparison.Ordinal);
        Assert.Equal("raw=[redacted] esc=[redacted] hdr=AUTHORIZATION: basic [redacted]", scrubbed);

        // Verify real GitCli RunAsync and ReadAsync scrub leaked tokens from process stdout/stderr/CallFailed.
        var root = Path.Combine(Path.GetTempPath(), "assembly-git-scrub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await using var leakServer = await StartLeakingSmartHttpServerAsync(token, escaped, b64);
        try
        {
            var provider = new CountingTokenProvider(token);
            var git = new GitCli(time: null, tokenProvider: provider, testGitHubOrigin: leakServer.Address);
            var origin = leakServer.Address.GetLeftPart(UriPartial.Authority);

            // 1. RunAsync stdout leak via advertised ref name.
            var stdoutRun = await git.RunAsync(root, ["ls-remote", $"{origin}/leak/stdout.git"], null, null, default);
            Assert.Equal(0, stdoutRun.ExitCode);
            Assert.Contains("[redacted]", stdoutRun.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(token, stdoutRun.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(escaped, stdoutRun.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(b64, stdoutRun.Output, StringComparison.Ordinal);

            // 2. RunAsync stderr leak via smart-HTTP ERR packet.
            var stderrRun = await git.RunAsync(root, ["ls-remote", $"{origin}/leak/stderr.git"], null, null, default);
            Assert.NotEqual(0, stderrRun.ExitCode);
            Assert.Contains("[redacted]", stderrRun.Error, StringComparison.Ordinal);
            Assert.DoesNotContain(token, stderrRun.Error, StringComparison.Ordinal);
            Assert.DoesNotContain(escaped, stderrRun.Error, StringComparison.Ordinal);
            Assert.DoesNotContain(b64, stderrRun.Error, StringComparison.Ordinal);

            // 3. ReadAsync stdout leak and thrown CallFailed stderr leak.
            var readRecords = new List<string>();
            await foreach (var record in git.ReadAsync(root, ["ls-remote", $"{origin}/leak/stdout.git"], null, default))
                readRecords.Add(record);
            var combinedRead = string.Concat(readRecords);
            Assert.Contains("[redacted]", combinedRead, StringComparison.Ordinal);
            Assert.DoesNotContain(token, combinedRead, StringComparison.Ordinal);
            Assert.DoesNotContain(escaped, combinedRead, StringComparison.Ordinal);
            Assert.DoesNotContain(b64, combinedRead, StringComparison.Ordinal);

            var readFail = await Assert.ThrowsAsync<CallFailed>(async () =>
            {
                await foreach (var _ in git.ReadAsync(root, ["ls-remote", $"{origin}/leak/stderr.git"], null, default))
                {
                }
            });
            Assert.Contains("[redacted]", readFail.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(token, readFail.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(escaped, readFail.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(b64, readFail.Message, StringComparison.Ordinal);

            // 4. GitHubGitAuthScope takes precedence over tokenProvider and restores prior value on Dispose.
            var scopedHeaders = new ConcurrentQueue<string[]>();
            const string scopedToken = "gho_scoped_override_token";
            var expectedScoped = "basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + scopedToken));
            await using var scopeServer = await StartSmartHttpServerAsync(root, expectedScoped, scopedHeaders);
            var scopedGit = new GitCli(time: null, tokenProvider: provider, testGitHubOrigin: scopeServer.Address);
            Assert.Null(GitHubGitAuthScope.Current);
            using (GitHubGitAuthScope.Use(scopedToken))
            {
                Assert.Equal(scopedToken, GitHubGitAuthScope.Current);
                await scopedGit.RunAsync(root, ["ls-remote", $"{scopeServer.Address.GetLeftPart(UriPartial.Authority)}/owner/repo.git"], null, null, default);
            }
            Assert.Null(GitHubGitAuthScope.Current);
            var seen = Assert.Single(scopedHeaders);
            Assert.Equal(expectedScoped, Assert.Single(seen), StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GitHubSettingsGitTokenProvider_returns_token_when_connected_and_null_when_signed_out_or_keychain_unavailable()
    {
        await using var f = new GitHubFixture();
        var provider = new GitHubSettingsGitTokenProvider(f.Settings);

        // Signed out -> null quietly.
        Assert.Null(await provider.TryGetTokenAsync(default));

        // Signed in -> returns OAuth token.
        f.Enqueue("/user", """{"login":"octocat"}""");
        await f.SignInAsync("gho_live_git_token", "octocat");
        Assert.Equal("gho_live_git_token", await provider.TryGetTokenAsync(default));

        // Locked/unavailable keychain -> null quietly (never breaks SSH/local/public operations).
        f.Secrets.Unavailable = true;
        Assert.Null(await provider.TryGetTokenAsync(default));

        // Internal keychain/storage timeout (non-caller OperationCanceledException) -> null quietly.
        var timeoutProvider = new GitHubSettingsGitTokenProvider(new GitHubSettings(f.Database, new TimeoutSecretStore(), f.Http));
        Assert.Null(await timeoutProvider.TryGetTokenAsync(default));

        // Caller cancellation still propagates OperationCanceledException.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => provider.TryGetTokenAsync(cts.Token));
    }

    [Fact]
    public void GitErrors_classifies_github_https_password_and_403_errors_while_preserving_ssh_and_other_hosts()
    {
        var embeddedUser = GitErrors.From("fetch", "fatal: could not read Password for 'https://alice@github.com': terminal prompts disabled");
        Assert.Equal("github_auth_failed", embeddedUser.Reason);

        var forbidden403 = GitErrors.From("push", "remote: Permission to owner/repo.git denied to alice.\nfatal: unable to access 'https://github.com/owner/repo.git/': The requested URL returned error: 403");
        Assert.Equal("github_auth_failed", forbidden403.Reason);

        var bare403 = GitErrors.From("push", "fatal: unable to access 'https://github.com/owner/repo.git/': The requested URL returned error: 403");
        Assert.Equal("github_auth_failed", bare403.Reason);

        var cloneRedacted = GitErrors.From("clone", "fatal: Authentication failed for '[repository]/'", gitHubHttps: true);
        Assert.Equal("github_auth_failed", cloneRedacted.Reason);

        var sshFailure = GitErrors.From("push", "git@github.com: Permission denied (publickey).\nfatal: Could not read from remote repository.");
        Assert.Equal("git_auth_failed", sshFailure.Reason);

        var gitlabPassword = GitErrors.From("fetch", "fatal: could not read Password for 'https://alice@gitlab.com': terminal prompts disabled");
        Assert.Equal("git_auth_failed", gitlabPassword.Reason);

        var lookalikeHost = GitErrors.From("fetch", "fatal: Authentication failed for 'https://github.com.evil.example/owner/repo.git/'");
        Assert.Equal("git_auth_failed", lookalikeHost.Reason);

        var nonAuth = GitErrors.From("status", "fatal: not a git repository");
        Assert.Null(nonAuth.Reason);
    }

    [Fact]
    public async Task Real_git_smart_http_clone_fetch_and_push_authenticate_with_single_header_and_zero_persisted_credentials()
    {
        const string freshToken = "gho_real_smart_http_token_42";
        var expectedHeader = "basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + freshToken));
        var staleHeader = "AUTHORIZATION: basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:stale_old_token"));

        var root = Path.Combine(Path.GetTempPath(), "assembly-smart-http-" + Guid.NewGuid().ToString("N"));
        var bareRepo = Path.Combine(root, "bare.git");
        var seedRepo = Path.Combine(root, "seed");
        var clonedRepo = Path.Combine(root, "cloned");
        var helperMarker = Path.Combine(root, "broken-helper-ran");
        var helperScript = Path.Combine(root, "broken-helper.sh");
        Directory.CreateDirectory(bareRepo);
        Directory.CreateDirectory(seedRepo);

        var seenAuthHeaders = new ConcurrentQueue<string[]>();
        await using var server = await StartSmartHttpServerAsync(bareRepo, expectedHeader, seenAuthHeaders);
        try
        {
            var plainGit = new GitCli();
            await RunCheckedAsync(plainGit, bareRepo, ["init", "--bare", "-b", "main"]);
            await RunCheckedAsync(plainGit, seedRepo, ["init", "-b", "main"]);
            await File.WriteAllTextAsync(Path.Combine(seedRepo, "README.md"), "seed\n");
            await RunCheckedAsync(plainGit, seedRepo, ["add", "README.md"]);
            await RunCheckedAsync(plainGit, seedRepo, ["-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", "commit", "-m", "initial"]);
            await RunCheckedAsync(plainGit, seedRepo, ["remote", "add", "origin", bareRepo]);
            await RunCheckedAsync(plainGit, seedRepo, ["push", "-u", "origin", "main"]);

            // Broken credential helper script that would record execution and fail if Git ever invoked it.
            await File.WriteAllTextAsync(helperScript, $"#!/bin/sh\necho ran >> \"{helperMarker}\"\nexit 1\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(helperScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var origin = server.Address;
            var remoteUrl = $"{origin.GetLeftPart(UriPartial.Authority)}/owner/repo.git";
            var provider = new CountingTokenProvider(freshToken);
            var authGit = new GitCli(time: null, tokenProvider: provider, testGitHubOrigin: origin);

            // 1. Real git clone over smart HTTP with OAuth token injection (no gh CLI, GIT_TERMINAL_PROMPT=0).
            Directory.CreateDirectory(clonedRepo);
            var writer = new GitWriter(authGit);
            var cloned = await writer.CloneAsync(remoteUrl, clonedRepo, default);
            Assert.Equal("Copied repository", cloned.Message);
            Assert.Equal("seed\n", await File.ReadAllTextAsync(Path.Combine(clonedRepo, "README.md")));

            // 2. Pollute cloned repo with a stale http.<origin>/.extraheader AND broken credential helpers.
            var originAuthority = origin.GetLeftPart(UriPartial.Authority);
            await RunCheckedAsync(plainGit, clonedRepo, ["config", $"http.{originAuthority}/.extraheader", staleHeader]);
            await RunCheckedAsync(plainGit, clonedRepo, ["config", "credential.helper", helperScript]);
            await RunCheckedAsync(plainGit, clonedRepo, ["config", $"credential.{originAuthority}.helper", helperScript]);

            // 3. Real git fetch & push must clear stale extraheader, suppress broken credential helpers, and succeed.
            var sync = new GitSync(authGit);
            await sync.FetchAsync(clonedRepo, default);

            await File.WriteAllTextAsync(Path.Combine(clonedRepo, "pushed.txt"), "from-oauth\n");
            await RunCheckedAsync(plainGit, clonedRepo, ["add", "pushed.txt"]);
            await RunCheckedAsync(plainGit, clonedRepo, ["-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", "commit", "-m", "oauth push"]);
            var pushed = await sync.PushAsync(clonedRepo, "main", default);
            Assert.Equal("Pushed main", pushed.Message);

            // Verify bare repo actually received the pushed commit.
            var bareHead = await RunCheckedAsync(plainGit, bareRepo, ["log", "-1", "--format=%s", "main"]);
            Assert.Equal("oauth push", bareHead.Trim());

            // Verify broken credential helper was never invoked.
            Assert.False(File.Exists(helperMarker));

            // Verify EVERY HTTP request had exactly one Authorization header matching ONLY the fresh token.
            Assert.NotEmpty(seenAuthHeaders);
            foreach (var headers in seenAuthHeaders)
            {
                var single = Assert.Single(headers);
                Assert.Equal(expectedHeader, single, StringComparer.OrdinalIgnoreCase);
            }

            // Verify zero fresh credentials were persisted to .git/config.
            var gitConfigText = await File.ReadAllTextAsync(Path.Combine(clonedRepo, ".git", "config"));
            Assert.DoesNotContain(freshToken, gitConfigText, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + freshToken)), gitConfigText, StringComparison.Ordinal);

            // Verify signed-out (null token) fails cleanly with GIT_TERMINAL_PROMPT=0 instead of hanging.
            var unauthGit = new GitCli(time: null, tokenProvider: new CountingTokenProvider(null), testGitHubOrigin: origin);
            var unauthSync = new GitSync(unauthGit);
            await Assert.ThrowsAsync<CallFailed>(() => unauthSync.FetchAsync(clonedRepo, default));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task HandoffCheckout_authenticates_private_github_https_ls_remote_and_clone_without_persisting_credentials()
    {
        const string freshToken = "gho_handoff_oauth_token_77";
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + freshToken));
        var expectedHeader = "basic " + b64;

        var root = Path.Combine(Path.GetTempPath(), "assembly-handoff-oauth-" + Guid.NewGuid().ToString("N"));
        var bareRepo = Path.Combine(root, "bare.git");
        var seedRepo = Path.Combine(root, "seed");
        var checkouts = Path.Combine(root, "checkouts");
        Directory.CreateDirectory(bareRepo);
        Directory.CreateDirectory(seedRepo);

        var seenAuthHeaders = new ConcurrentQueue<string[]>();
        await using var server = await StartSmartHttpServerAsync(bareRepo, expectedHeader, seenAuthHeaders);
        try
        {
            var plainGit = new GitCli();
            await RunCheckedAsync(plainGit, bareRepo, ["init", "--bare", "-b", "published"]);
            await RunCheckedAsync(plainGit, seedRepo, ["init", "-b", "published"]);
            await File.WriteAllTextAsync(Path.Combine(seedRepo, "README.md"), "handoff-private\n");
            await RunCheckedAsync(plainGit, seedRepo, ["add", "README.md"]);
            await RunCheckedAsync(plainGit, seedRepo, ["-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", "commit", "-m", "seed"]);
            await RunCheckedAsync(plainGit, seedRepo, ["remote", "add", "origin", bareRepo]);
            await RunCheckedAsync(plainGit, seedRepo, ["push", "-u", "origin", "published"]);
            var head = (await RunCheckedAsync(plainGit, seedRepo, ["rev-parse", "HEAD"])).Trim();

            var remoteUrl = $"{server.Address.GetLeftPart(UriPartial.Authority)}/owner/repo.git";
            var source = new WorkspaceCheck(remoteUrl, "published", head);
            var authGit = new GitCli(time: null, tokenProvider: new CountingTokenProvider(freshToken), testGitHubOrigin: server.Address);

            // 1. Desktop HandoffGit.Bind routes default HandoffWorkspace.PrepareTargetAsync ls-remote + clone through Desktop's OAuth token.
            string desktopTarget;
            using (HandoffGit.Bind(authGit))
            {
                desktopTarget = await HandoffWorkspace.PrepareTargetAsync(checkouts, "b1234567-1111-4111-8111-111111111111", source, default);
            }
            Assert.Equal("handoff-private\n", await File.ReadAllTextAsync(Path.Combine(desktopTarget, "README.md")));
            var desktopConfig = await File.ReadAllTextAsync(Path.Combine(desktopTarget, ".git", "config"));
            Assert.DoesNotContain(freshToken, desktopConfig, StringComparison.Ordinal);
            Assert.DoesNotContain(b64, desktopConfig, StringComparison.Ordinal);

            // 2. Forwarded GitHubGitAuthScope authenticates a tokenProvider-less GitCli (Remote host pattern).
            var scopedGit = new GitCli(time: null, tokenProvider: null, testGitHubOrigin: server.Address);
            string scopedTarget;
            using (GitHubGitAuthScope.Use(freshToken))
            {
                scopedTarget = await HandoffWorkspace.PrepareTargetAsync(checkouts, "c1234567-1111-4111-8111-111111111111", source, default, scopedGit);
            }
            Assert.Equal("handoff-private\n", await File.ReadAllTextAsync(Path.Combine(scopedTarget, "README.md")));
            var scopedConfig = await File.ReadAllTextAsync(Path.Combine(scopedTarget, ".git", "config"));
            Assert.DoesNotContain(freshToken, scopedConfig, StringComparison.Ordinal);
            Assert.DoesNotContain(b64, scopedConfig, StringComparison.Ordinal);

            Assert.True(seenAuthHeaders.Count >= 4);
            foreach (var headers in seenAuthHeaders)
                Assert.Equal(expectedHeader, Assert.Single(headers), StringComparer.OrdinalIgnoreCase);

            // 3. Without token provider or scope, private handoff ls-remote fails cleanly and leaks nothing.
            var failed = await Assert.ThrowsAsync<CallFailed>(() =>
                HandoffWorkspace.PrepareTargetAsync(checkouts, "d1234567-1111-4111-8111-111111111111", source, default, scopedGit));
            Assert.DoesNotContain(freshToken, failed.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(b64, failed.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<string> RunCheckedAsync(IGit git, string folder, IReadOnlyList<string> args)
    {
        var run = await git.RunAsync(folder, args, null, TimeSpan.FromSeconds(30), default);
        Assert.True(run.ExitCode == 0, $"git {string.Join(' ', args)} failed ({run.ExitCode}): {run.Error}\n{run.Output}");
        return run.Output;
    }

    private static async Task<SmartHttpServer> StartLeakingSmartHttpServerAsync(string token, string escaped, string b64)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.Run(async context =>
        {
            var path = context.Request.Path.Value ?? "";
            context.Response.ContentType = "application/x-git-upload-pack-advertisement";
            const string header = "# service=git-upload-pack\n";
            static string Pkt(string line) => $"{Encoding.UTF8.GetByteCount(line) + 4:x4}{line}";
            if (path.StartsWith("/leak/stdout.git", StringComparison.Ordinal))
            {
                var sha = new string('a', 40);
                var body = Pkt(header) + "0000"
                    + Pkt($"{sha} refs/heads/{token}\n")
                    + Pkt($"{sha} refs/heads/{escaped}\n")
                    + Pkt($"{sha} refs/heads/{b64}\n")
                    + "0000";
                await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(body), context.RequestAborted);
                return;
            }
            var errBody = Pkt(header) + "0000" + Pkt($"ERR leaked raw={token} esc={escaped} b64={b64}\n");
            await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(errBody), context.RequestAborted);
        });
        await app.StartAsync();
        var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        return new SmartHttpServer(app, address);
    }

    private static async Task<SmartHttpServer> StartSmartHttpServerAsync(string bareRepo, string expectedAuthHeader, ConcurrentQueue<string[]> seenAuthHeaders)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.Run(async context =>
        {
            var authValues = context.Request.Headers.Authorization.Where(v => v is not null).Select(v => v!).ToArray();
            seenAuthHeaders.Enqueue(authValues);
            if (authValues.Length != 1 || !string.Equals(authValues[0], expectedAuthHeader, StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = "Basic realm=\"GitHub\"";
                return;
            }

            var path = context.Request.Path.Value ?? "";
            if (context.Request.Method == HttpMethods.Get && path == "/owner/repo.git/info/refs")
            {
                var service = context.Request.Query["service"].ToString();
                if (service is not ("git-upload-pack" or "git-receive-pack"))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                var subcommand = service == "git-upload-pack" ? "upload-pack" : "receive-pack";
                var payload = await RunGitBytesAsync(subcommand, ["--stateless-rpc", "--advertise-refs", bareRepo], null, context.RequestAborted);
                var headerLine = $"# service={service}\n";
                var pktLine = $"{headerLine.Length + 4:x4}{headerLine}0000";
                context.Response.ContentType = $"application/x-{service}-advertisement";
                await context.Response.Body.WriteAsync(Encoding.ASCII.GetBytes(pktLine), context.RequestAborted);
                await context.Response.Body.WriteAsync(payload, context.RequestAborted);
                return;
            }

            if (context.Request.Method == HttpMethods.Post && path is "/owner/repo.git/git-upload-pack" or "/owner/repo.git/git-receive-pack")
            {
                var service = path.EndsWith("git-upload-pack", StringComparison.Ordinal) ? "git-upload-pack" : "git-receive-pack";
                var subcommand = service == "git-upload-pack" ? "upload-pack" : "receive-pack";
                using var input = new MemoryStream();
                await context.Request.Body.CopyToAsync(input, context.RequestAborted);
                var payload = await RunGitBytesAsync(subcommand, ["--stateless-rpc", bareRepo], input.ToArray(), context.RequestAborted);
                context.Response.ContentType = $"application/x-{service}-result";
                await context.Response.Body.WriteAsync(payload, context.RequestAborted);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status404NotFound;
        });

        await app.StartAsync();
        var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        return new SmartHttpServer(app, address);
    }

    private static async Task<byte[]> RunGitBytesAsync(string subcommand, string[] args, byte[]? stdin, CancellationToken ct)
    {
        var start = new ProcessStartInfo("git")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(subcommand);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start git.");
        using var reg = ct.Register(() => { try { process.Kill(entireProcessTree: true); } catch { } });
        if (stdin is not null && stdin.Length > 0)
            await process.StandardInput.BaseStream.WriteAsync(stdin, ct);
        process.StandardInput.Close();
        using var stdout = new MemoryStream();
        var readErr = process.StandardError.ReadToEndAsync(ct);
        await process.StandardOutput.BaseStream.CopyToAsync(stdout, ct);
        await process.WaitForExitAsync(ct);
        var err = await readErr;
        if (process.ExitCode != 0) throw new InvalidOperationException($"git {subcommand} failed ({process.ExitCode}): {err}");
        return stdout.ToArray();
    }

    private sealed class SmartHttpServer(WebApplication app, Uri address) : IAsyncDisposable
    {
        internal Uri Address { get; } = address;
        public async ValueTask DisposeAsync()
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private sealed class TimeoutSecretStore : ISecretStore
    {
        public Task<byte[]?> GetAsync(string service, string account, CancellationToken ct) =>
            Task.FromException<byte[]?>(new OperationCanceledException("internal keychain timeout"));
        public Task PutAsync(string service, string account, ReadOnlyMemory<byte> value, CancellationToken ct) =>
            Task.CompletedTask;
        public Task DeleteAsync(string service, string account, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class CountingTokenProvider(string? token) : IGitHubGitTokenProvider
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Task<string?> TryGetTokenAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _calls);
            return Task.FromResult(token);
        }
    }
}
