using System.Security.Cryptography;
using System.Text;
using Assembly.Application.Common.Calls;

namespace Assembly.Application.Common.Agents;

/// <summary>Which provider user-level configuration format supplies an effective auto-compact context limit.</summary>
public enum ContextLimitSource
{
    None,
    /// <summary>User <c>settings.json</c> with <c>autoCompactWindow</c> and non-widening effective window.</summary>
    JsonAutoCompactWindow,
    /// <summary>User <c>config.toml</c> top-level <c>model_auto_compact_token_limit</c>.</summary>
    TomlAutoCompactLimit,
}

/// <summary>How a provider CLI resumes a native session from a terminal command.</summary>
public enum CliResumeStyle
{
    None,
    FlagResume,
    SubcommandResume,
    FlagConversation,
}

public static class AccountContext
{
    private const string Prefix = "acct-v1:";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static string? ConfigHomeVariable(string? vendorFamily) => vendorFamily switch
    {
        "codex" => "CODEX_HOME",
        "claude" => "CLAUDE_CONFIG_DIR",
        _ => null
    };

    /// <summary>
    /// Reserved built-in provider identifiers that custom providers may not overwrite or delete.
    /// Kept in <see cref="AccountContext"/> so provider-ID matching stays inside the single allowed boundary.
    /// </summary>
    public static bool IsBuiltInProviderId(string? id)
    {
        var value = id?.Trim();
        return string.Equals(value, "claude", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "codex", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "antigravity", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "muse", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Validates a user-supplied custom ACP executable and arguments: rejects empty commands
    /// and NUL/CR/LF control-character injection.
    /// </summary>
    public static bool IsSafeCustomExecutable(string? command, IReadOnlyList<string>? args)
    {
        if (string.IsNullOrWhiteSpace(command) || HasUnsafeControlChar(command)) return false;
        var list = args ?? [];
        foreach (var arg in list)
            if (arg is null || HasUnsafeControlChar(arg)) return false;
        return true;
    }

    private static bool HasUnsafeControlChar(string value) =>
        value.IndexOfAny(['\0', '\r', '\n']) >= 0;
    /// <summary>Settings files that a read-only composer probe does not rewrite.</summary>
    public static (string Profile, string[] Project) CatalogueFiles(string vendorFamily) => vendorFamily switch
    {
        "claude" => ("settings.json", [".claude/settings.json", ".claude/settings.local.json"]),
        "codex" => ("config.toml", [".codex/config.toml"]),
        _ => ("", [])
    };

    public static ContextLimitSource ContextLimitKind(string? vendorFamily) => vendorFamily switch
    {
        "claude" => ContextLimitSource.JsonAutoCompactWindow,
        "codex" => ContextLimitSource.TomlAutoCompactLimit,
        _ => ContextLimitSource.None,
    };

    public static CliResumeStyle ResumeCommandStyle(string? vendorFamily) => vendorFamily switch
    {
        "claude" => CliResumeStyle.FlagResume,
        "codex" => CliResumeStyle.SubcommandResume,
        "muse" => CliResumeStyle.SubcommandResume,
        "antigravity" => CliResumeStyle.FlagConversation,
        _ => CliResumeStyle.None,
    };

    public static string? DefaultCliExecutable(string? vendorFamily) => vendorFamily switch
    {
        "antigravity" => "agy",
        "muse" => "muse",
        _ => null,
    };

    /// <summary>True when this built-in provider executes its ACP server directly from the CLI binary.</summary>
    public static bool UsesDirectCliCommand(string? vendorFamily) => DefaultCliExecutable(vendorFamily) is not null;

    /// <summary>True when runtime settings allow overriding the CLI executable path for this built-in provider family.</summary>
    public static bool SupportsBinaryOverride(string? vendorFamily) =>
        ExecutableVariable(vendorFamily) is not null || UsesDirectCliCommand(vendorFamily);

    public static string? ConfigHome(string? vendorFamily, IReadOnlyDictionary<string, string> environment)
    {
        var variable = ConfigHomeVariable(vendorFamily);
        if (variable is null) return null;
        var home = environment.GetValueOrDefault(variable);
        if (string.IsNullOrEmpty(home))
        {
            var user = environment.GetValueOrDefault(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME");
            if (string.IsNullOrEmpty(user) || !Path.IsPathFullyQualified(user)) return null;
            home = Path.Combine(user, DefaultHomeFolder(vendorFamily));
        }
        return Path.IsPathFullyQualified(home) ? Path.GetFullPath(home) : null;
    }

    public static string? ExecutableVariable(string? vendorFamily) => vendorFamily switch
    {
        "codex" => "CODEX_PATH",
        "claude" => "CLAUDE_CODE_EXECUTABLE",
        _ => null
    };

    /// <summary>The folder under the user's home each provider uses when no config home is set.</summary>
    public static string DefaultHomeFolder(string? vendorFamily) => "." + vendorFamily;

    public static string Of(AgentDescriptor agent, Func<string, string?> inheritedEnvironment)
    {
        var variable = ConfigHomeVariable(agent.VendorFamily);
        if (variable is null) return "";
        var raw = agent.Env?.TryGetValue(variable, out var explicitValue) == true
            ? explicitValue : inheritedEnvironment(variable) ?? "";
        if (string.IsNullOrEmpty(raw)) return "";
        byte[] bytes;
        try { bytes = Utf8.GetBytes(raw); }
        catch (EncoderFallbackException) { throw new CallFailed("invalid account context", "invalid_account_context"); }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("Assembly.AccountContext/v1\0"u8);
        hash.AppendData(bytes);
        return Prefix + Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Checks identity syntax only; persisted identity provenance remains owned by Engine initialization.</summary>
    public static bool IsValid(string? value)
    {
        if (value is null) return false;
        if (value.Length == 0) return true;
        if (value.Length != Prefix.Length + 64 || !value.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        foreach (var character in value.AsSpan(Prefix.Length))
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }
}
