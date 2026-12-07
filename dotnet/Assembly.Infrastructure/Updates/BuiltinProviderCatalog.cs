using System.Collections.ObjectModel;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Agents;

namespace Assembly.Infrastructure.Updates;

internal enum CliAuthStatusMode
{
    None,
    JsonLoggedIn,
    ExitAndText,
}

internal sealed record BuiltinProviderRecipe(
    string Id,
    string Name,
    string Icon,
    int SortOrder,
    bool HasExternalAdapter,
    string AdapterKind,
    string? AdapterName,
    string CliBinaryName,
    string? NpmPackage,
    string? HomebrewCask,
    bool SupportsHomebrew,
    bool UpdatesItself,
    bool SupportsProxy,
    string InstallScriptUrl,
    string InstallShell,
    string VersionPrefix,
    string VersionSuffix,
    bool TrailingParentheticalVersion,
    double EstimatedDownloadMb,
    double EstimatedAdapterDownloadMb,
    string InstallSummary,
    string KeptConfigNote,
    IReadOnlyList<string> LaunchArgs,
    IReadOnlyList<string> StandalonePathMarkers,
    string NativeManagerName,
    IReadOnlyList<string> SafeUninstallBinaries,
    IReadOnlyList<string> SafeUninstallDirs,
    IReadOnlyList<string> SafeOptionalWipeFiles,
    string? ProbeDisableEnvVar = null,
    IReadOnlyDictionary<string, string>? StaticEnv = null,
    IReadOnlyDictionary<string, string>? ProbeEnv = null,
    IReadOnlyList<string>? UpdateArgs = null,
    IReadOnlyDictionary<string, string>? UpdateEnv = null,
    IReadOnlyList<string>? FallbackUpdateArgs = null,
    IReadOnlyDictionary<string, string>? FallbackUpdateEnv = null,
    string? VersionShellPrefix = null,
    string? SelfUpdateShellCommand = null,
    IReadOnlyDictionary<string, string>? RemoteSignInExtraEnv = null,
    IReadOnlyList<string>? AuthEnvKeysToStrip = null,
    IReadOnlyList<string>? CliLogoutArgs = null,
    IReadOnlyList<string>? CliAuthStatusArgs = null,
    CliAuthStatusMode AuthStatusMode = CliAuthStatusMode.None)
{
    internal string? ShortAdapterName => AdapterName is null ? null : AdapterName.Split('/')[^1];
    internal string? PackageRelativeEntrypoint =>
        HasExternalAdapter && AdapterName is not null
            ? $"node_modules/{AdapterName}/dist/index.js"
            : null;
}

/// <summary>
/// Declarative data-driven registry for built-in AI providers. No provider-ID conditional branches exist in engine or UI.
/// Supports extension registration without modifying callers.
/// </summary>
internal static class BuiltinProviderCatalog
{
    private static readonly Lock Gate = new();
    private static Dictionary<string, BuiltinProviderRecipe> _recipes = CreateDefaults();

    internal static IReadOnlyDictionary<string, BuiltinProviderRecipe> All
    {
        get { lock (Gate) return new ReadOnlyDictionary<string, BuiltinProviderRecipe>(_recipes); }
    }

    internal static IReadOnlyList<BuiltinProviderRecipe> Ordered
    {
        get { lock (Gate) return [.. _recipes.Values.OrderBy(r => r.SortOrder).ThenBy(r => r.Id, StringComparer.Ordinal)]; }
    }

    internal static bool TryGet(string? id, out BuiltinProviderRecipe recipe)
    {
        if (string.IsNullOrEmpty(id))
        {
            recipe = null!;
            return false;
        }
        lock (Gate) return _recipes.TryGetValue(id, out recipe!);
    }

    internal static BuiltinProviderRecipe? FindRecipe(AgentDescriptor descriptor) =>
        TryGet(descriptor.VendorFamily, out var familyRecipe) ? familyRecipe
        : TryGet(descriptor.Id, out var idRecipe) ? idRecipe
        : null;

    /// <summary>
    /// Applies declarative sign-in environment rules (stripped ambient/SSH vars and remote-only additions)
    /// without branching on provider names.
    /// </summary>
    internal static void ApplySignInEnvironment(AgentDescriptor descriptor, IDictionary<string, string?> environment, bool isRemote)
    {
        if (FindRecipe(descriptor) is not { } recipe) return;
        if (recipe.AuthEnvKeysToStrip is { Count: > 0 } stripKeys)
        {
            foreach (var key in stripKeys)
                environment.Remove(key);
        }
        if (isRemote && recipe.RemoteSignInExtraEnv is { Count: > 0 } remoteExtra)
        {
            foreach (var (key, value) in remoteExtra)
                environment[key] = value;
        }
    }

    internal static bool Contains(string? id) => !string.IsNullOrEmpty(id) && TryGet(id, out _);

    /// <summary>Allows catalog extensions (e.g. feature branches adding a provider recipe) without altering branches.</summary>
    internal static void RegisterExtension(BuiltinProviderRecipe recipe)
    {
        lock (Gate)
        {
            var next = new Dictionary<string, BuiltinProviderRecipe>(_recipes, StringComparer.Ordinal)
            {
                [recipe.Id] = recipe
            };
            _recipes = next;
        }
    }

    internal static string ExpandUserPath(string template, string homeDirectory) =>
        template.StartsWith("~/", StringComparison.Ordinal)
            ? Path.Combine(homeDirectory, template[2..])
            : template;

    internal static IReadOnlyDictionary<string, string> DefaultInstallerEnv(BuiltinProviderRecipe recipe, string homeDirectory, IReadOnlyDictionary<string, string>? inherited = null)
    {
        var env = new Dictionary<string, string>(ConfigTargetIdentity.EnvironmentComparer);
        if (recipe.StaticEnv is { } entries)
        {
            foreach (var (key, val) in entries)
                env[key] = val;
        }
        if (recipe.NpmPackage == "@openai/codex")
        {
            var codexHome = inherited is not null && inherited.TryGetValue("CODEX_HOME", out var explicitHome) && !string.IsNullOrEmpty(explicitHome)
                ? explicitHome
                : Path.Combine(homeDirectory, ".codex");
            env["CODEX_CONFIG"] = BuildDefaultCodexConfigJson(codexHome);
        }
        return env;
    }

    private static string BuildDefaultCodexConfigJson(string codexHome)
    {
        // Match agents-file.sh default: disable user-level MCP servers unless opted in.
        var configToml = Path.Combine(codexHome, "config.toml");
        var mcpServers = new List<string>();
        if (File.Exists(configToml))
        {
            try
            {
                foreach (var line in File.ReadLines(configToml))
                {
                    var trimmed = line.Trim();
                    if (trimmed.StartsWith("[mcp_servers.", StringComparison.Ordinal) && trimmed.EndsWith(']'))
                    {
                        var section = trimmed["[mcp_servers.".Length..^1].Trim().Trim('"');
                        if (!string.IsNullOrEmpty(section) && !section.Contains('.', StringComparison.Ordinal))
                            mcpServers.Add(section);
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        var serversJson = string.Join(",", mcpServers.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(name => $"\"{name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\":{{\"enabled\":false}}"));
        return $"{{\"model\":\"gpt-5.6-luna\",\"tools\":{{\"update_plan\":{{\"enabled\":true}}}},\"mcp_servers\":{{{serversJson}}}}}";
    }

    private static Dictionary<string, BuiltinProviderRecipe> CreateDefaults()
    {
        BuiltinProviderRecipe[] recipes =
        [
            new(
                Id: "claude",
                Name: "Claude Code",
                Icon: ProviderGlyph.Of("claude"),
                SortOrder: 1,
                HasExternalAdapter: true,
                AdapterKind: "node_bundle_acp",
                AdapterName: UpdateSources.ExternalAdapterPackage("claude"),
                CliBinaryName: "claude",
                NpmPackage: "@anthropic-ai/claude-code",
                HomebrewCask: "claude-code",
                SupportsHomebrew: true,
                UpdatesItself: true,
                SupportsProxy: false,
                InstallScriptUrl: "https://claude.ai/install.sh",
                InstallShell: "bash",
                VersionPrefix: "",
                VersionSuffix: " (Claude Code)",
                TrailingParentheticalVersion: false,
                EstimatedDownloadMb: 400,
                EstimatedAdapterDownloadMb: 18,
                InstallSummary: "Installs Claude Code CLI and Assembly adapter",
                KeptConfigNote: "CLAUDE.md, MCP servers, hooks & chat history",
                LaunchArgs: [],
                StandalonePathMarkers: ["/.local/share/claude/"],
                NativeManagerName: "native",
                SafeUninstallBinaries: ["~/.local/bin/claude"],
                SafeUninstallDirs: ["~/.local/share/claude", "~/.local/state/claude"],
                SafeOptionalWipeFiles: ["~/.claude/.credentials.json"],
                StaticEnv: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["CLAUDE_CODE_ENABLE_TODO_TOOLS"] = "1",
                    ["CLAUDE_CODE_ENTRYPOINT"] = "assembly",
                    ["ENABLE_CLAUDEAI_MCP_SERVERS"] = "false"
                },
                AuthEnvKeysToStrip: ["NO_BROWSER", "SSH_CONNECTION", "SSH_CLIENT", "SSH_TTY", "CLAUDE_CODE_REMOTE"],
                CliLogoutArgs: ["auth", "logout"],
                CliAuthStatusArgs: ["auth", "status", "--json"],
                AuthStatusMode: CliAuthStatusMode.JsonLoggedIn),
            new(
                Id: "codex",
                Name: "Codex",
                Icon: ProviderGlyph.Of("codex"),
                SortOrder: 2,
                HasExternalAdapter: true,
                AdapterKind: "node_bundle_acp",
                AdapterName: UpdateSources.ExternalAdapterPackage("codex"),
                CliBinaryName: "codex",
                NpmPackage: "@openai/codex",
                HomebrewCask: "codex",
                SupportsHomebrew: true,
                UpdatesItself: true,
                SupportsProxy: false,
                InstallScriptUrl: "https://chatgpt.com/codex/install.sh",
                InstallShell: "sh",
                VersionPrefix: "codex-cli ",
                VersionSuffix: "",
                TrailingParentheticalVersion: false,
                EstimatedDownloadMb: 450,
                EstimatedAdapterDownloadMb: 16,
                InstallSummary: "Installs Codex CLI and Assembly adapter",
                KeptConfigNote: "AGENTS.md, ~/.codex sessions & chat history",
                LaunchArgs: [],
                StandalonePathMarkers: ["/.codex/packages/standalone/"],
                NativeManagerName: "standalone",
                SafeUninstallBinaries: ["~/.local/bin/codex", "~/.local/bin/codex-code-mode-host", "~/.local/bin/codex-exec-server"],
                SafeUninstallDirs: ["~/.codex/packages/standalone"],
                SafeOptionalWipeFiles: ["~/.codex/auth.json"],
                RemoteSignInExtraEnv: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["NO_BROWSER"] = "1"
                },
                CliLogoutArgs: ["logout"],
                CliAuthStatusArgs: ["login", "status"],
                AuthStatusMode: CliAuthStatusMode.ExitAndText),
            new(
                Id: "antigravity",
                Name: "Antigravity",
                Icon: ProviderGlyph.Of("antigravity"),
                SortOrder: 3,
                HasExternalAdapter: false,
                AdapterKind: "builtin_cli",
                AdapterName: null,
                CliBinaryName: "agy",
                NpmPackage: null,
                HomebrewCask: "antigravity-cli",
                SupportsHomebrew: true,
                UpdatesItself: true,
                SupportsProxy: false,
                InstallScriptUrl: "https://antigravity.google/cli/install.sh",
                InstallShell: "bash",
                VersionPrefix: "",
                VersionSuffix: "",
                TrailingParentheticalVersion: false,
                EstimatedDownloadMb: 270,
                EstimatedAdapterDownloadMb: 0,
                InstallSummary: "Installs Antigravity CLI with built-in ACP server",
                KeptConfigNote: "~/.gemini settings & chat history",
                LaunchArgs: ["acp"],
                StandalonePathMarkers: ["/.local/share/antigravity/", "/.local/bin/agy", "/usr/local/bin/agy", "/.antigravity/"],
                NativeManagerName: "standalone",
                SafeUninstallBinaries: ["~/.local/bin/agy"],
                // NEVER include ~/.gemini root or credential-bearing directories (~/.antigravity, ~/.gemini/antigravity-cli);
                // only remove runtime/tool dirs unconditionally and leave credential files strictly to SafeOptionalWipeFiles.
                SafeUninstallDirs: ["~/.antigravity_tools", "~/.local/share/antigravity"],
                SafeOptionalWipeFiles:
                [
                    "~/.gemini/antigravity-cli/antigravity-oauth-token",
                    "~/.gemini/jetski-standalone-oauth-token",
                    "~/.gemini/antigravity-acp/acp_token.json",
                    "~/.gemini/antigravity-cli/credentials.json",
                    "~/.gemini/antigravity-cli/oauth_creds.json",
                    "~/.antigravity/auth.json"
                ],
                ProbeDisableEnvVar: "AGY_CLI_DISABLE_AUTO_UPDATE"),
            new(
                Id: "muse",
                Name: "Muse",
                Icon: ProviderGlyph.Of("muse"),
                SortOrder: 4,
                HasExternalAdapter: false,
                AdapterKind: "builtin_cli",
                AdapterName: null,
                CliBinaryName: "muse",
                NpmPackage: null,
                HomebrewCask: null,
                SupportsHomebrew: false,
                UpdatesItself: true,
                SupportsProxy: true,
                InstallScriptUrl: "https://dev.meta.ai/install.sh",
                InstallShell: "bash",
                VersionPrefix: "Muse Code ",
                VersionSuffix: "",
                TrailingParentheticalVersion: true,
                EstimatedDownloadMb: 450,
                EstimatedAdapterDownloadMb: 0,
                InstallSummary: "Installs Muse CLI with built-in ACP server",
                KeptConfigNote: "~/.config/muse & ~/.local/share/muse chat history",
                LaunchArgs: ["acp"],
                StandalonePathMarkers: ["/.local/bin/muse", "/.local/share/muse/"],
                NativeManagerName: "standalone",
                SafeUninstallBinaries: ["~/.local/bin/muse"],
                SafeUninstallDirs: ["~/.local/share/muse/runtime"],
                SafeOptionalWipeFiles: ["~/.config/muse/auth.json"],
                ProbeEnv: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["MUSE_NO_AUTO_UPDATE"] = "1"
                },
                UpdateArgs: ["--version"],
                UpdateEnv: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["MUSE_SYNC_UPDATE"] = "1",
                    ["MUSE_NO_AUTO_UPDATE"] = "0"
                },
                FallbackUpdateArgs: [],
                FallbackUpdateEnv: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["MUSE_LAUNCHER_INSTALL"] = "1",
                    ["MUSE_NO_AUTO_UPDATE"] = "0"
                },
                VersionShellPrefix: "MUSE_NO_AUTO_UPDATE=1 ",
                SelfUpdateShellCommand: "MUSE_SYNC_UPDATE=1 MUSE_NO_AUTO_UPDATE=0 \"$cli\" --version >&2 || MUSE_LAUNCHER_INSTALL=1 MUSE_NO_AUTO_UPDATE=0 \"$cli\" >&2")
        ];
        return recipes.ToDictionary(r => r.Id, StringComparer.Ordinal);
    }
}
