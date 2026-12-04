using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Assembly.Application.Common.Git;
using Assembly.Application.Common.Projects;
using Assembly.Application.Features.Chat.SourceControl;
using Assembly.Application.Features.Projects;
using Assembly.Infrastructure.Chat;
using Assembly.Infrastructure.Chat.SourceControl;
using Assembly.Infrastructure.Git;
using Assembly.Infrastructure.Projects;

namespace Assembly.Tests.Draft.SourceControl;

public sealed partial class NewProjectTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_project_persists_custom_title_and_git_init_defaults_to_unborn_main(bool remote)
    {
        await using var h = await Harness.Start();
        var parent = remote ? h.RemoteParent : h.LocalParent;
        var request = new NewProjectCreate(remote ? "workbox-test" : "local", parent, "repo-dir", "git", null, Title: "  Custom Harbor  ");
        using var client = await h.Open();
        var instance = (await h.Call(client, 1, "operation_host", new { action = "createProject" })).GetProperty("result").GetProperty("instanceId").GetString()!;
        var id = Guid.NewGuid();
        await h.Subscribe(client, id);
        var args = new GitOperationStart(instance, id, null, "createProject", JsonSerializer.SerializeToElement(request, ProjectsJson.Default.NewProjectCreate));
        Assert.Equal("result", (await h.Call(client, 2, "start", args)).GetProperty("t").GetString());
        var status = await h.Terminal(client);
        Assert.Equal("succeeded", status.GetProperty("state").GetString());
        var result = status.GetProperty("result").Deserialize(ProjectsJson.Default.NewProjectResult)!;
        Assert.Equal("Custom Harbor", result.Project.Title);
        Assert.Equal("Custom Harbor", h.Store.Get(result.Project.Id)!.Title);
        var gitStatus = await new GitStatusReader(new GitCli()).ReadAsync(result.Inspection.RootPath, default);
        Assert.Null(gitStatus.Head);
        Assert.Equal("main", gitStatus.Branch);
        Assert.NotEqual(0, (await new GitCli().RunAsync(result.Inspection.RootPath, ["rev-parse", "--verify", "HEAD"], null, null, default)).ExitCode);
    }

    [Fact]
    public async Task GitWriter_InitAsync_falls_back_only_when_b_flag_is_unsupported_and_never_masks_fs_errors()
    {
        var dir = Directory.CreateTempSubdirectory("git-init-fallback-").FullName;
        try
        {
            var oldGit = new ScriptedGit(args => args switch
            {
                ["init", "-b", "main"] => new(129, "", "error: unknown switch `b'"),
                ["init"] => new(0, "Initialized empty Git repository", ""),
                ["symbolic-ref", "HEAD", "refs/heads/main"] => new(0, "", ""),
                _ => new(0, "", "")
            });
            await new GitWriter(oldGit).InitAsync(dir, default);
            Assert.Equal(["init -b main", "init", "symbolic-ref HEAD refs/heads/main"], oldGit.Log);

            var permGit = new ScriptedGit(args => args switch
            {
                ["init", "-b", "main"] => new(128, "", "fatal: cannot mkdir: Permission denied"),
                _ => new(0, "", "")
            });
            await Assert.ThrowsAsync<Assembly.Application.Common.Calls.CallFailed>(() => new GitWriter(permGit).InitAsync(dir, default));
            Assert.Equal(["init -b main"], permGit.Log);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Unborn_repo_normalizes_empty_expected_head_and_uses_switch_c_for_branch_creation()
    {
        var dir = Directory.CreateTempSubdirectory("git-unborn-branch-").FullName;
        try
        {
            var git = new GitCli();
            await new GitWriter(git).InitAsync(dir, default);
            var branches = new GitBranches(git);
            var created = await branches.CreateAsync(dir, "feature/unborn", "", default);
            Assert.Equal("feature/unborn", created.Status.Branch);
            Assert.Null(created.Status.Head);

            var switched = await branches.SwitchAsync(dir, "feature/second", create: true, expectedHead: "", default);
            Assert.Equal("feature/second", switched.Status.Branch);
            Assert.Null(switched.Status.Head);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InspectPath_uses_lightweight_porcelain_resolves_linked_worktree_and_existing_project_and_custom_add_title(bool remote)
    {
        var counting = new RecordingGit();
        await using var h = await Harness.Start(localGit: remote ? null : counting, remoteGit: remote ? counting : null);
        var machine = remote ? "workbox-test" : "local";
        var parent = remote ? h.RemoteParent : h.LocalParent;
        var mainDir = Path.Combine(parent, "main-repo");
        var linkedDir = Path.Combine(parent, "linked-wt");
        var bareDir = Path.Combine(parent, "bare.git");
        var bareWt = Path.Combine(parent, "bare-wt");
        Directory.CreateDirectory(mainDir);
        var git = new GitCli();
        await new GitWriter(git).InitAsync(mainDir, default);
        await File.WriteAllTextAsync(Path.Combine(mainDir, "a.txt"), "hello");
        Assert.Equal(0, (await git.RunAsync(mainDir, ["add", "a.txt"], null, null, default)).ExitCode);
        Assert.Equal(0, (await git.RunAsync(mainDir, ["-c", "user.name=T", "-c", "user.email=t@t", "-c", "commit.gpgsign=false", "commit", "-m", "init"], null, null, default)).ExitCode);
        Assert.Equal(0, (await git.RunAsync(mainDir, ["worktree", "add", "-b", "wt", linkedDir], null, null, default)).ExitCode);

        Directory.CreateDirectory(bareDir);
        Assert.Equal(0, (await git.RunAsync(bareDir, ["init", "--bare"], null, null, default)).ExitCode);
        Assert.Equal(0, (await git.RunAsync(mainDir, ["push", bareDir, "HEAD:refs/heads/main"], null, null, default)).ExitCode);
        Assert.Equal(0, (await git.RunAsync(bareDir, ["worktree", "add", bareWt, "main"], null, null, default)).ExitCode);

        var localFolders = new LocalProjectFolders(counting);
        IProjectFolders? ResolveFolders(string m) => m == "local" ? localFolders : m == "workbox-test" ? new RemoteProjectFolders(h.Hosts.Connections, "workbox-test") : null;
        var calls = new DirectRegistry(h.Hosts.Mac.Fixture.Db.Writer);
        new ProjectsFeature(h.Store, ResolveFolders, h.Hosts.Mac.Fixture.Db).Register(calls);

        // Add main repo with custom explicit title.
        var added = await calls.InvokeAsync<ProjectAddResult>("projects", "add",
            JsonSerializer.SerializeToElement(new ProjectAddArgs(machine, mainDir, "  Harbor Custom  "), ProjectsJson.Default.ProjectAddArgs),
            ProjectsJson.Default.ProjectAddResult);
        Assert.Equal("Harbor Custom", added.Project.Title);
        Assert.False(added.AlreadyExisted);

        // Inspect linked worktree: lightweight porcelain ONLY (no status/rev-list/log), finds existingProject on mainCheckoutPath.
        counting.Clear();
        var inspected = await calls.InvokeAsync<ProjectInspectPathResult>("projects", "inspectPath",
            JsonSerializer.SerializeToElement(new ProjectInspectPathArgs(machine, linkedDir), ProjectsJson.Default.ProjectInspectPathArgs),
            ProjectsJson.Default.ProjectInspectPathResult);
        Assert.True(inspected.IsLinkedWorktree);
        Assert.Equal(mainDir, inspected.MainCheckoutPath);
        Assert.NotNull(inspected.ExistingProject);
        Assert.Equal(added.Project.Id, inspected.ExistingProject!.Id);
        Assert.DoesNotContain(counting.Commands, c => c is ["status", ..] or ["rev-list", ..] or ["log", ..]);
        Assert.Contains(counting.Commands, c => c is ["worktree", "list", "--porcelain", "-z"]);

        // Adding the linked worktree returns the existing main project rather than creating a duplicate.
        var duplicate = await calls.InvokeAsync<ProjectAddResult>("projects", "add",
            JsonSerializer.SerializeToElement(new ProjectAddArgs(machine, linkedDir, "Should Not Duplicate"), ProjectsJson.Default.ProjectAddArgs),
            ProjectsJson.Default.ProjectAddResult);
        Assert.True(duplicate.AlreadyExisted);
        Assert.Equal(added.Project.Id, duplicate.Project.Id);

        // Bare repo's linked worktree filters !row.IsBare so MainCheckoutPath is the non-bare checkout (not the bare dir).
        var inspectedBareWt = await calls.InvokeAsync<ProjectInspectPathResult>("projects", "inspectPath",
            JsonSerializer.SerializeToElement(new ProjectInspectPathArgs(machine, bareWt), ProjectsJson.Default.ProjectInspectPathArgs),
            ProjectsJson.Default.ProjectInspectPathResult);
        Assert.Equal(bareWt, inspectedBareWt.MainCheckoutPath);
        Assert.False(inspectedBareWt.IsLinkedWorktree);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InspectPath_resolves_nested_git_subfolder_to_repo_root_while_add_refuses_it(bool remote)
    {
        await using var h = await Harness.Start();
        var machine = remote ? "workbox-test" : "local";
        var parent = remote ? h.RemoteParent : h.LocalParent;
        var repoRoot = Path.Combine(parent, "nested-repo");
        var subDir = Path.Combine(repoRoot, "sub", "dir");
        var linkedWt = Path.Combine(parent, "nested-wt");
        var linkedSubDir = Path.Combine(linkedWt, "packages", "web");
        Directory.CreateDirectory(subDir);
        var git = new GitCli();
        await new GitWriter(git).InitAsync(repoRoot, default);
        await File.WriteAllTextAsync(Path.Combine(repoRoot, "a.txt"), "hello");
        Assert.Equal(0, (await git.RunAsync(repoRoot, ["add", "a.txt"], null, null, default)).ExitCode);
        Assert.Equal(0, (await git.RunAsync(repoRoot, ["-c", "user.name=T", "-c", "user.email=t@t", "-c", "commit.gpgsign=false", "commit", "-m", "init"], null, null, default)).ExitCode);
        Assert.Equal(0, (await git.RunAsync(repoRoot, ["worktree", "add", "-b", "wt", linkedWt], null, null, default)).ExitCode);
        Directory.CreateDirectory(linkedSubDir);

        var localFolders = new LocalProjectFolders(git);
        IProjectFolders? ResolveFolders(string m) => m == "local" ? localFolders : m == "workbox-test" ? new RemoteProjectFolders(h.Hosts.Connections, "workbox-test") : null;
        var calls = new DirectRegistry(h.Hosts.Mac.Fixture.Db.Writer);
        new ProjectsFeature(h.Store, ResolveFolders, h.Hosts.Mac.Fixture.Db).Register(calls);

        var added = await calls.InvokeAsync<ProjectAddResult>("projects", "add",
            JsonSerializer.SerializeToElement(new ProjectAddArgs(machine, repoRoot, "Nested Harbor"), ProjectsJson.Default.ProjectAddArgs),
            ProjectsJson.Default.ProjectAddResult);

        // projects/inspectPath on /repo/sub/dir succeeds and resolves to repoRoot + ExistingProject.
        var fromSub = await calls.InvokeAsync<ProjectInspectPathResult>("projects", "inspectPath",
            JsonSerializer.SerializeToElement(new ProjectInspectPathArgs(machine, subDir), ProjectsJson.Default.ProjectInspectPathArgs),
            ProjectsJson.Default.ProjectInspectPathResult);
        Assert.True(fromSub.Inspection.IsGit);
        Assert.Equal(repoRoot, fromSub.Inspection.RootPath);
        Assert.Equal("nested-repo", fromSub.Inspection.Title);
        Assert.False(fromSub.IsLinkedWorktree);
        Assert.Equal(repoRoot, fromSub.MainCheckoutPath);
        Assert.Equal(added.Project.Id, fromSub.ExistingProject?.Id);

        // projects/inspectPath on a subfolder inside a linked worktree resolves to the linked worktree + main checkout + ExistingProject.
        var fromLinkedSub = await calls.InvokeAsync<ProjectInspectPathResult>("projects", "inspectPath",
            JsonSerializer.SerializeToElement(new ProjectInspectPathArgs(machine, linkedSubDir), ProjectsJson.Default.ProjectInspectPathArgs),
            ProjectsJson.Default.ProjectInspectPathResult);
        Assert.True(fromLinkedSub.Inspection.IsGit);
        Assert.Equal(linkedWt, fromLinkedSub.Inspection.RootPath);
        Assert.True(fromLinkedSub.IsLinkedWorktree);
        Assert.Equal(repoRoot, fromLinkedSub.MainCheckoutPath);
        Assert.Equal(added.Project.Id, fromLinkedSub.ExistingProject?.Id);

        // projects/add on a nested subfolder still refuses cleanly.
        var addErr = await Assert.ThrowsAsync<Assembly.Application.Common.Calls.CallFailed>(() =>
            calls.InvokeAsync<ProjectAddResult>("projects", "add",
                JsonSerializer.SerializeToElement(new ProjectAddArgs(machine, subDir), ProjectsJson.Default.ProjectAddArgs),
                ProjectsJson.Default.ProjectAddResult));
        Assert.Contains("inside the repository", addErr.Message);
    }

    private sealed class DirectRegistry(Assembly.Application.Common.Database.IAtomicWriter writer) : Assembly.Application.Common.Calls.ICallRegistry
    {
        private readonly Dictionary<string, Func<JsonElement, Assembly.Application.Common.Calls.CallContext, Task<JsonElement>>> _handlers = [];
        public void Read<TArgs, TResult>(string feature, string method, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TArgs> args,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> result,
            Func<TArgs, Assembly.Application.Common.Calls.CallContext, Task<TResult>> handler, bool bulk = false) =>
            _handlers[$"{feature}/{method}"] = async (json, call) =>
                JsonSerializer.SerializeToElement(await handler(json.Deserialize(args)!, call), result);
        public void Write<TArgs, TResult>(string feature, string method, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TArgs> args,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> result,
            Func<TArgs, Assembly.Application.Common.Calls.CallContext, Task<Func<Assembly.Application.Common.Database.IWriteScope, TResult>>> handler,
            Func<TArgs, string?>? order = null, Action<TArgs, Assembly.Application.Common.Calls.CallContext>? failed = null, bool bulk = false) =>
            _handlers[$"{feature}/{method}"] = async (json, call) =>
            {
                var commit = await handler(json.Deserialize(args)!, call);
                return JsonSerializer.SerializeToElement(writer.Write($"{feature}/{method}", commit), result);
            };
        public void Save<T>(string feature, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, Action<string, T, Assembly.Application.Common.Database.IWriteScope> save) { }
        public void Closed(Action<string> connection) { }
        public void Topic<T>(string topic, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, Func<T, string> key,
            Func<string?, Assembly.Application.Common.Calls.CallContext, IReadOnlyList<T>> state, bool terminal = false)
        { }
        public void Rows(string topic, Func<string, long?, Assembly.Application.Common.Calls.CallContext, (long Seq, IReadOnlyList<string> Rows)> state,
            Action<string, Assembly.Application.Common.Calls.CallContext>? opened = null)
        { }
        internal async Task<T> InvokeAsync<T>(string feature, string method, JsonElement args, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> output) =>
            (await _handlers[$"{feature}/{method}"](args, new(default, "c1", Peer: new Assembly.Application.Common.Calls.OwnerPeer()))).Deserialize(output)!;
    }

    private sealed class ScriptedGit(Func<string[], GitRun> run) : IGit
    {
        internal List<string> Log { get; } = [];
        public Task<GitRun> RunAsync(string folder, IReadOnlyList<string> args, string? input, TimeSpan? limit, CancellationToken ct)
        {
            Log.Add(string.Join(' ', args));
            return Task.FromResult(run([.. args]));
        }
        public async IAsyncEnumerable<string> ReadAsync(string folder, IReadOnlyList<string> args, IReadOnlyList<string>? input, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class RecordingGit : IGit
    {
        private readonly GitCli _inner = new();
        internal ConcurrentQueue<string[]> Commands { get; } = new();
        internal void Clear() => Commands.Clear();
        public Task<GitRun> RunAsync(string folder, IReadOnlyList<string> args, string? input, TimeSpan? limit, CancellationToken ct)
        {
            Commands.Enqueue([.. args]);
            return _inner.RunAsync(folder, args, input, limit, ct);
        }
        public async IAsyncEnumerable<string> ReadAsync(string folder, IReadOnlyList<string> args, IReadOnlyList<string>? input, [EnumeratorCancellation] CancellationToken ct)
        {
            Commands.Enqueue([.. args]);
            await foreach (var row in _inner.ReadAsync(folder, args, input, ct)) yield return row;
        }
    }
}
