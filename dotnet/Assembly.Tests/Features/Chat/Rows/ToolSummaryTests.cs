using System.Text.Json;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Domain.Events;

namespace Assembly.Tests.Features.Chat.Rows;

/// <summary>A tool call's file path carries the folder the call ran in, so its row links to the right file.</summary>
public sealed class ToolSummaryTests
{
    private static JsonElement Input(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string? DetailPath(ToolCallFields fields)
    {
        var tool = new OpenTool("t1");
        tool.Apply(fields);
        return tool.TakeChanges().Detail!.Path;
    }

    private static string? LinePath(ToolCallFields fields)
    {
        var tool = new OpenTool("t1");
        tool.Apply(fields);
        return tool.TakeChanges().Line!.Path;
    }

    [Fact]
    public void A_relative_tool_path_joins_the_call_s_workdir()
        => Assert.Equal("/repo/other/src/a.rs", ToolSummary.Path(Input("""{"file_path":"src/a.rs","workdir":"/repo/other","cwd":"/ignored"}""")));

    [Fact]
    public void A_relative_tool_path_joins_cwd_when_there_is_no_workdir()
        => Assert.Equal("/repo/src/a.rs", ToolSummary.Path(Input("""{"path":"src/a.rs","cwd":"/repo"}""")));

    [Fact]
    public void An_absolute_tool_path_stays_as_is()
    {
        Assert.Equal("/etc/hosts", ToolSummary.Path(Input("""{"file_path":"/etc/hosts","workdir":"/repo"}""")));
        Assert.Equal("~/a.txt", ToolSummary.Path(Input("""{"file_path":"~/a.txt","workdir":"/repo"}""")));
    }

    [Fact]
    public void A_call_with_no_folder_keeps_its_path()
    {
        Assert.Equal("src/a.rs", ToolSummary.Path(Input("""{"file_path":"src/a.rs"}""")));
        Assert.Equal("src/a.rs", ToolSummary.Path(Input("""{"file_path":"src/a.rs","workdir":""}""")));
        Assert.Equal("src/a.rs", ToolSummary.Path(Input("""{"file_path":"src/a.rs","workdir":7}""")));
    }

    [Fact]
    public void A_joined_path_drops_its_dot_parts_and_folds_its_dot_dot_parts()
    {
        Assert.Equal("/repo/src/a.rs", ToolSummary.Path(Input("""{"file_path":"./src/a.rs","workdir":"/repo"}""")));
        Assert.Equal("/repo/src/a.rs", ToolSummary.Path(Input("""{"file_path":"././src/a.rs","workdir":"/repo"}""")));
        Assert.Equal("/w/lib/a.rs", ToolSummary.Path(Input("""{"file_path":"../lib/a.rs","workdir":"/w/app"}""")));
        Assert.Equal("/w/lib/a.rs", ToolSummary.Path(Input("""{"file_path":"src/../../lib/./a.rs","workdir":"/w/app/"}""")));
        Assert.Equal("/a.rs", ToolSummary.Path(Input("""{"file_path":"../a.rs","workdir":"/repo"}""")));
        Assert.Equal("./src/a.rs", ToolSummary.Path(Input("""{"file_path":"./src/a.rs"}""")));
    }

    [Fact]
    public void A_joined_path_that_would_climb_above_the_top_folder_is_no_path()
    {
        Assert.Null(ToolSummary.Path(Input("""{"file_path":"../../a.rs","workdir":"/repo"}""")));
        Assert.Null(ToolSummary.Path(Input("""{"file_path":"../a.rs","workdir":"/"}""")));
        Assert.Null(LinePath(new ToolCallFields(Input: Input("""{"workdir":"/repo"}"""), Paths: ["../../b.rs"])));
    }

    [Fact]
    public void An_absolute_path_keeps_its_dot_dot_parts_since_only_the_join_is_folded()
        => Assert.Equal("/repo/../a.rs", ToolSummary.Path(Input("""{"file_path":"/repo/../a.rs","workdir":"/w"}""")));

    [Fact]
    public void A_relative_folder_leaves_the_path_unchanged()
    {
        Assert.Equal("src/a.rs", ToolSummary.Path(Input("""{"file_path":"src/a.rs","workdir":"sub"}""")));
        Assert.Equal("src/a.rs", ToolSummary.Path(Input("""{"file_path":"src/a.rs","workdir":"sub","cwd":"/repo"}""")));
    }

    [Fact]
    public void A_diff_path_joins_the_call_s_workdir_too()
    {
        var input = Input("""{"command":["apply_patch"],"workdir":"/repo/other"}""");
        Assert.Equal("/repo/other/a.rs", DetailPath(new ToolCallFields(Input: input, Diffs: [new FileDiff(["a.rs"], null)])));
        Assert.Equal("/repo/other/b.rs", LinePath(new ToolCallFields(Input: input, Paths: ["b.rs"])));
        Assert.Equal("/abs/c.rs", LinePath(new ToolCallFields(Input: input, Paths: ["/abs/c.rs"])));
        Assert.Equal("a.rs", LinePath(new ToolCallFields(Diffs: [new FileDiff(["a.rs"], null)])));
    }

    [Fact]
    public void The_summary_still_shows_the_path_the_call_gave()
    {
        var tool = new OpenTool("t1");
        tool.Apply(new ToolCallFields(Name: "Read", Input: Input("""{"file_path":"src/a.rs","workdir":"/repo"}""")));
        var line = tool.TakeChanges().Line!;
        Assert.Equal("src/a.rs", line.Summary);
        Assert.Equal("/repo/src/a.rs", line.Path);
    }

    // Replay reads the stored events through the same OpenTool, so it joins the same way.
    [Fact]
    public void Replay_joins_the_same_way()
    {
        var tool = new OpenTool("t1");
        tool.Apply(new ToolCallFields(Input: Input("""{"file_path":"x.rs"}""")));
        tool.Apply(new ToolCallFields(Input: Input("""{"file_path":"x.rs","cwd":"/w"}"""), Status: "completed"));
        Assert.Equal("/w/x.rs", tool.TakeChanges().Line!.Path);
    }

    // A file tool that names no folder ran in the session's own checkout or worktree, which the agent's open names.
    private static NewRow SessionToolRow(string folder, ToolCallFields fields)
    {
        var rows = Converted.From([
            new TurnStarted(1, "run", "go"),
            new AgentStarted(2, Resumed: false, Folder: folder),
            new ToolCallChanged(3, "t1", true, fields)]);
        return rows.Last("tool");
    }

    [Fact]
    public void A_claude_read_with_no_folder_joins_the_session_s_folder()
    {
        var row = SessionToolRow("/w/app", new ToolCallFields(Name: "Read", Kind: "read", Input: Input("""{"file_path":"../lib/helper.rs"}""")));
        Assert.Equal("/w/lib/helper.rs", Converted.Text(row, "path"));
        Assert.Equal("../lib/helper.rs", Converted.Text(row, "summary"));
    }

    [Fact]
    public void A_codex_read_with_no_input_joins_the_session_s_folder()
    {
        var row = SessionToolRow("/w/app", new ToolCallFields(Kind: "read", Title: "Read helper.rs", Paths: ["../lib/helper.rs"]));
        Assert.Equal("/w/lib/helper.rs", Converted.Text(row, "path"));
        Assert.Equal("src/a.rs", Converted.Text(SessionToolRow("/w/app",
            new ToolCallFields(Kind: "edit", Diffs: [new FileDiff(["src/a.rs"], null)])), "path"));
    }

    [Fact]
    public void The_call_s_own_absolute_folder_wins_over_the_session_s()
    {
        var row = SessionToolRow("/w/app", new ToolCallFields(Kind: "execute", Input: Input("""{"command":["cat","a.rs"],"cwd":"/other"}"""), Paths: ["a.rs"]));
        Assert.Equal("/other/a.rs", Converted.Text(row, "path"));
        Assert.Equal("/abs/a.rs", ToolSummary.Path(Input("""{"file_path":"/abs/a.rs"}"""), "/w/app"));
    }

    [Fact]
    public void A_relative_call_folder_sits_inside_the_session_s_folder()
    {
        Assert.Equal("sub/src/a.rs", ToolSummary.Path(Input("""{"file_path":"src/a.rs","workdir":"sub"}"""), "/w/app"));
        Assert.Equal("/w/lib/a.rs", ToolSummary.Path(Input("""{"file_path":"../../lib/a.rs","workdir":"sub"}"""), "/w/app"));
    }

    // Spec decision 5: a path inside the session's folder opens as a session file, and follows a moved worktree.
    [Fact]
    public void A_session_path_that_stays_inside_the_folder_stays_relative_and_folded()
    {
        Assert.Equal("src/a.rs", ToolSummary.Path(Input("""{"file_path":"src/a.rs"}"""), "/w/app"));
        Assert.Equal("src/a.rs", ToolSummary.Path(Input("""{"file_path":"./src/../src/a.rs"}"""), "/w/app"));
        Assert.Equal("src/a.rs", ToolSummary.Path(Input("""{"file_path":"../app/src/a.rs"}"""), "/w/app/"));
        Assert.Equal("/w/lib/x.rs", ToolSummary.Path(Input("""{"file_path":"../lib/x.rs"}"""), "/w/app"));
        Assert.Equal("/w/application/x.rs", ToolSummary.Path(Input("""{"file_path":"../application/x.rs"}"""), "/w/app"));
    }

    [Fact]
    public void A_call_folder_under_home_is_not_joined_onto_the_session_s_folder()
    {
        Assert.Equal("src/a.rs", ToolSummary.Path(Input("""{"file_path":"src/a.rs","cwd":"~/x"}"""), "/w/app"));
        Assert.Equal("src/a.rs", ToolSummary.Path(Input("""{"file_path":"src/a.rs","workdir":"~"}"""), "/w/app"));
    }

    [Fact]
    public void A_session_join_that_climbs_above_the_top_folder_is_no_path()
    {
        Assert.Null(ToolSummary.Path(Input("""{"file_path":"../../a.rs"}"""), "/w"));
        Assert.Equal("src/a.rs", ToolSummary.Path(Input("""{"file_path":"src/a.rs"}"""), "relative/folder"));
    }

    [Theory]
    [InlineData("file_path")]
    [InlineData("path")]
    [InlineData("TargetFile")]
    [InlineData("target_file")]
    [InlineData("filePath")]
    [InlineData("AbsolutePath")]
    public void All_supported_path_keys_resolve_against_the_session_folder(string key)
    {
        var input = Input($$"""{"{{key}}":"src/a.rs","description":"Edit file"}""");
        Assert.Equal("src/a.rs", ToolSummary.Path(input, "/w/app"));
        Assert.Equal("/elsewhere/b.rs", ToolSummary.Path(Input($$"""{"{{key}}":"/elsewhere/b.rs"}"""), "/w/app"));
    }

    [Fact]
    public void Antigravity_codex_and_claude_edit_payloads_keep_their_path_and_never_let_description_shadow_it()
    {
        var antigravity = new OpenTool("t-agy", sessionFolder: "/work");
        antigravity.Apply(new ToolCallFields(
            Name: "create_file",
            Kind: "edit",
            Title: "Run create_file?",
            Status: "completed",
            Input: Input("""{"CodeContent":"hi\n","Description":"Create note.txt","Overwrite":true,"TargetFile":"/work/note.txt"}"""),
            Diffs: [new FileDiff(["/work/note.txt"], "--- /dev/null\n+++ /work/note.txt\n@@ -0,0 +1,1 @@\n+hi\n")]));
        var agyLine = antigravity.TakeChanges().Line!;
        Assert.Equal("/work/note.txt", agyLine.Path);
        Assert.Equal("/work/note.txt", agyLine.Summary);
        Assert.Equal(1, agyLine.Added);

        var codex = new OpenTool("t-codex", sessionFolder: "/work");
        codex.Apply(new ToolCallFields(
            Name: "apply_patch",
            Kind: "edit",
            Title: "Editing files",
            Status: "completed",
            Diffs: [new FileDiff(["src/a.rs"], "--- a/src/a.rs\n+++ b/src/a.rs\n@@ -1,1 +1,2 @@\n-old\n+new\n+more\n")]));
        var codexLine = codex.TakeChanges().Line!;
        Assert.Equal("src/a.rs", codexLine.Path);
        Assert.Equal("Editing files", codexLine.Summary);
        Assert.Equal(2, codexLine.Added);
        Assert.Equal(1, codexLine.Removed);

        var otherDiff = new OpenTool("t-other-diff", sessionFolder: "/work");
        otherDiff.Apply(new ToolCallFields(
            Name: "apply_patch",
            Kind: "other",
            Title: "Editing files",
            Status: "completed",
            Input: Input("""{"description":"Patch helper","filePath":"src/a.rs"}"""),
            Diffs: [new FileDiff(["src/a.rs"], "--- a/src/a.rs\n+++ b/src/a.rs\n@@ -1,1 +1,1 @@\n-old\n+new\n")]));
        var otherDiffLine = otherDiff.TakeChanges().Line!;
        Assert.Equal("src/a.rs", otherDiffLine.Path);
        Assert.Equal("src/a.rs", otherDiffLine.Summary);

        var claude = new OpenTool("t-claude", sessionFolder: "/work");
        claude.Apply(new ToolCallFields(
            Name: "Edit",
            Kind: "edit",
            Status: "completed",
            Input: Input("""{"description":"Update helper","file_path":"/work/src/helper.rs"}""")));
        var claudeLine = claude.TakeChanges().Line!;
        Assert.Equal("/work/src/helper.rs", claudeLine.Path);
        Assert.Equal("/work/src/helper.rs", claudeLine.Summary);

        Assert.Equal("/work/src/helper.rs", ToolSummary.Of(Input("""{"description":"Update helper","target_file":"/work/src/helper.rs"}"""), "read"));
        Assert.Equal("/work/src/helper.rs", ToolSummary.Of(Input("""{"description":"Delete helper","AbsolutePath":"/work/src/helper.rs"}"""), "delete"));
        Assert.Equal("/work/src/helper.rs", ToolSummary.Of(Input("""{"description":"Move helper","filePath":"/work/src/helper.rs"}"""), "move"));
    }

    [Fact]
    public void Execute_and_search_calls_still_prioritize_command_description_and_query_over_paths()
    {
        Assert.Equal("cat a.rs", ToolSummary.Of(Input("""{"command":"cat a.rs","description":"Read a.rs","file_path":"/repo/a.rs"}"""), "execute"));
        Assert.Equal("List files", ToolSummary.Of(Input("""{"description":"List files","path":"/repo"}"""), "execute"));
        Assert.Equal("Find helper", ToolSummary.Of(Input("""{"description":"Find helper","query":"helper","path":"/repo"}"""), "search"));
        Assert.Equal("helper", ToolSummary.Of(Input("""{"query":"helper","path":"/repo"}"""), "search"));
        Assert.Equal("*.rs", ToolSummary.Of(Input("""{"pattern":"*.rs","file_path":"/repo/a.rs"}"""), "search"));
    }
}
