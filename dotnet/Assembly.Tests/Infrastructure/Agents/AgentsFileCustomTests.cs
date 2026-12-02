using System.Text.Json.Nodes;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Topics;

namespace Assembly.Tests.Infrastructure.Agents;

public sealed class AgentsFileCustomTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("assembly-agents-custom-").FullName;
    private string FilePath => Path.Combine(_home, "agents.json");
    private readonly Topics _topics = new();

    private const string InitialJson = """
        [
          {
            "id": "codex",
            "name": "Codex",
            "vendorFamily": "codex",
            "command": "node",
            "args": ["codex.js"],
            "env": { "CODEX_HOME": "/fixture/codex", "EXTRA": "preserve" },
            "customSibling": { "keep": 42 }
          },
          {
            "id": "claude",
            "name": "Claude Code",
            "vendorFamily": "claude",
            "command": "node",
            "args": ["claude.js"]
          }
        ]
        """;

    private AgentsFile OpenBound()
    {
        File.WriteAllText(FilePath, InitialJson);
        var file = new AgentsFile(FilePath);
        file.BindOwner("engine-1", _topics);
        return file;
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("antigravity")]
    [InlineData("muse")]
    [InlineData("CODEX")]
    public void Built_in_provider_ids_cannot_be_added_overwritten_or_removed(string builtIn)
    {
        var store = OpenBound();
        var rev = store.Revision;

        var addErr = Assert.Throws<CallFailed>(() => store.Add(
            builtIn, "Spoof", "custom", "/bin/echo", [], null, null, 2, null));
        Assert.Contains(addErr.Reason, new[] { "provider_builtin_protected", "provider_id_invalid" });

        if (builtIn is "claude" or "codex")
        {
            var updateErr = Assert.Throws<CallFailed>(() => store.Update(
                builtIn, rev, "Renamed", "/bin/echo", [], null, null, 2, null));
            Assert.Equal("provider_builtin_protected", updateErr.Reason);

            var removeErr = Assert.Throws<CallFailed>(() => store.Remove(builtIn, rev));
            Assert.Equal("provider_builtin_protected", removeErr.Reason);
        }
    }

    [Theory]
    [InlineData("", new string[0])]
    [InlineData("   ", new string[0])]
    [InlineData("/bin/echo\0evil", new string[0])]
    [InlineData("/bin/echo\r\nevil", new string[0])]
    [InlineData("/bin/echo", new[] { "line1\nline2" })]
    [InlineData("/bin/echo", new[] { "bad\0arg" })]
    public void Unsafe_custom_executables_with_empty_or_control_chars_are_refused(string command, string[] args)
    {
        var store = OpenBound();
        var err = Assert.Throws<CallFailed>(() => store.Add(
            "bad-custom", "Bad", "custom", command, args, null, null, 2, null));
        Assert.Equal("provider_command_unsafe", err.Reason);
    }

    [Fact]
    public void Custom_add_update_remove_enforce_lock_CAS_and_preserve_unknown_sibling_JSON_fields()
    {
        var store = OpenBound();
        var added = store.Add(
            "my-acp", "My ACP", "custom", "/usr/bin/env", ["my-acp", "--stdio"],
            new Dictionary<string, string> { ["CUSTOM_FLAG"] = "1" }, "/usr/local/bin/my-acp", 1, null);
        Assert.Equal("my-acp", added.Provider);
        Assert.Equal("custom", added.Origin);
        Assert.Equal(1, added.AcpVersion);

        // Inject an unknown sibling field on the custom entry on disk, reload, then update.
        var doc = JsonNode.Parse(File.ReadAllText(FilePath))!.AsArray();
        var customNode = doc.OfType<JsonObject>().Single(n => n["id"]!.GetValue<string>() == "my-acp");
        customNode["futureExtension"] = "keep-me";
        File.WriteAllText(FilePath, doc.ToJsonString());
        var reloadedRev = store.Reload();

        // Stale CAS revision is refused without mutating the file.
        var conflict = Assert.Throws<CallFailed>(() => store.Update(
            "my-acp", added.Revision, "Stale Name", null, null, null, null, null, null));
        Assert.Equal("runtime_settings_conflict", conflict.Reason);

        // Competing OS .lock sidecar causes runtime_settings_busy.
        using (new FileStream(store.LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var busy = Assert.Throws<CallFailed>(() => store.Update(
                "my-acp", reloadedRev, "Locked", null, null, null, null, null, null));
            Assert.Equal("runtime_settings_busy", busy.Reason);
        }

        // Valid CAS update preserves unknown sibling fields on BOTH custom and built-in entries.
        var updated = store.Update(
            "my-acp", reloadedRev, "My ACP Renamed", "/usr/bin/env", ["my-acp", "--v2"],
            new Dictionary<string, string> { ["CUSTOM_FLAG"] = "2" }, null, 2, null);
        Assert.Equal("My ACP Renamed", updated.Name);
        Assert.Equal(2, updated.AcpVersion);

        var afterDoc = JsonNode.Parse(File.ReadAllText(FilePath))!.AsArray();
        Assert.Equal(42, afterDoc[0]!["customSibling"]!["keep"]!.GetValue<int>());
        var afterCustom = afterDoc.OfType<JsonObject>().Single(n => n["id"]!.GetValue<string>() == "my-acp");
        Assert.Equal("keep-me", afterCustom["futureExtension"]!.GetValue<string>());

        // Stale revision on remove refuses; current revision removes cleanly.
        var removeConflict = Assert.Throws<CallFailed>(() => store.Remove("my-acp", reloadedRev));
        Assert.Equal("runtime_settings_conflict", removeConflict.Reason);
        var removed = store.Remove("my-acp", updated.Revision);
        Assert.False(removed.WasOpenAi);
        Assert.DoesNotContain(store, a => a.Id == "my-acp");
    }

    [Fact]
    public void OpenAi_key_revision_and_api_changes_change_ConfigTargetIdentity_without_storing_keys()
    {
        var store = OpenBound();
        var added = store.Add(
            "openrouter", "OpenRouter", "openai", null, null, null, null, 2,
            new OpenAiCompatibleConfig("https://openrouter.ai/api/v1/v1/", ["openai/gpt-4o-mini"], "openai/gpt-4o-mini", "openrouter", true),
            keyRevision: "rev-1");
        Assert.Equal("https://openrouter.ai/api/v1", added.Api!.BaseUrl);
        Assert.True(added.HasKey);

        var beforeTarget = added.ConfigurationTargetId;
        var nextRev = store.SetKeyRevision("openrouter", "rev-2");
        var afterRotate = store.Read("openrouter");
        Assert.Equal(nextRev, afterRotate.Revision);
        Assert.NotEqual(beforeTarget, afterRotate.ConfigurationTargetId);

        _ = store.SetKeyRevision("openrouter", null);
        var afterClear = store.Read("openrouter");
        Assert.False(afterClear.HasKey);
        Assert.NotEqual(afterRotate.ConfigurationTargetId, afterClear.ConfigurationTargetId);
    }

    public void Dispose() => Directory.Delete(_home, recursive: true);
}
