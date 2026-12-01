using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Assembly.Infrastructure.Git;

/// <summary>Per-operation AsyncLocal token carrier for forwarded remote GitHub HTTPS Git calls.</summary>
internal static class GitHubGitAuthScope
{
    private static readonly AsyncLocal<string?> Token = new();

    internal static string? Current => Token.Value;

    internal static IDisposable Use(string? token)
    {
        var prior = Token.Value;
        Token.Value = token;
        return new Restore(prior);
    }

    private sealed class Restore(string? prior) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Token.Value = prior;
        }
    }
}

/// <summary>Strict GitHub HTTPS scoping, GIT_CONFIG_COUNT credential injection, and output scrubbing for GitCli.</summary>
internal static class GitHubGitAuth
{
    internal const string RemoteConfigPattern =
        @"^(remote\..*\.(url|pushurl)|submodule\..*\.url|url\..*\.(insteadof|pushinsteadof))$";

    private static readonly HashSet<string> NetworkSubcommands = new(StringComparer.Ordinal)
    {
        "fetch", "pull", "push", "clone", "ls-remote", "submodule"
    };

    private static readonly HashSet<string> GlobalOptionsWithValue = new(StringComparer.Ordinal)
    {
        "--git-dir", "--work-tree", "--namespace", "--config-env"
    };

    private static readonly HashSet<string> CloneOptionsWithValue = new(StringComparer.Ordinal)
    {
        "-o", "--origin", "-b", "--branch", "-u", "--upload-pack", "--template", "--reference",
        "--reference-if-able", "--separate-git-dir", "--depth", "--shallow-since", "--shallow-exclude",
        "--filter", "--bundle-uri", "-c", "--config", "-j", "--jobs", "--server-option"
    };

    private static readonly HashSet<string> SyncOptionsWithValue = new(StringComparer.Ordinal)
    {
        "-o", "--push-option", "--server-option", "--upload-pack", "--receive-pack", "--repo",
        "--depth", "--shallow-since", "--shallow-exclude", "--negotiation-tip", "--refmap",
        "-j", "--jobs", "-s", "--strategy", "-X", "--strategy-option", "--filter", "--sort", "--exec"
    };

    internal sealed record NetworkCommand(string Subcommand, int Index, string EffectiveFolder, IReadOnlyList<string> ConfigPrefix);

    internal static bool IsValidToken(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 65536) return false;
        foreach (var ch in token)
            if (ch is < '\x21' or > '\x7e') return false;
        return true;
    }

    internal static bool IsGitHubHttpsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var trimmed = url.Trim();
        // Exact lowercase "https://" check: System.Uri normalizes scheme case, while Git rejects uppercase HTTPS://.
        if (!trimmed.StartsWith("https://", StringComparison.Ordinal)) return false;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == "https"
            && string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            && uri.IsDefaultPort;
    }

    internal static bool MatchesOrigin(string? url, Uri? testOrigin)
    {
        if (testOrigin is null) return IsGitHubHttpsUrl(url);
        if (string.IsNullOrWhiteSpace(url)) return false;
        var trimmed = url.Trim();
        if (!trimmed.StartsWith("http://", StringComparison.Ordinal)) return false;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == "http"
            && string.Equals(uri.Host, testOrigin.Host, StringComparison.OrdinalIgnoreCase)
            && uri.Port == testOrigin.Port;
    }

    internal static NetworkCommand? FindNetworkCommand(string folder, IReadOnlyList<string> arguments)
    {
        var effectiveFolder = folder;
        List<string>? configPrefix = null;
        for (var i = 0; i < arguments.Count; i++)
        {
            var arg = arguments[i];
            if (arg == "--") return null;
            if (!arg.StartsWith('-'))
                return NetworkSubcommands.Contains(arg)
                    ? new NetworkCommand(arg, i, effectiveFolder, (IReadOnlyList<string>?)configPrefix ?? [])
                    : null;

            if (arg == "-C")
            {
                if (++i >= arguments.Count) return null;
                effectiveFolder = ResolveFolder(effectiveFolder, arguments[i]);
                continue;
            }
            if (arg.StartsWith("-C", StringComparison.Ordinal) && arg.Length > 2)
            {
                effectiveFolder = ResolveFolder(effectiveFolder, arg[2..]);
                continue;
            }
            if (arg == "-c")
            {
                if (++i >= arguments.Count) return null;
                configPrefix ??= [];
                configPrefix.Add("-c");
                configPrefix.Add(arguments[i]);
                continue;
            }
            if (arg.StartsWith("-c", StringComparison.Ordinal) && arg.Length > 2)
            {
                configPrefix ??= [];
                configPrefix.Add(arg);
                continue;
            }
            if (GlobalOptionsWithValue.Contains(arg))
            {
                if (++i >= arguments.Count) return null;
                if (arg != "--namespace")
                {
                    configPrefix ??= [];
                    configPrefix.Add(arg);
                    configPrefix.Add(arguments[i]);
                }
                continue;
            }
            if (arg == "--bare"
                || arg.StartsWith("--git-dir=", StringComparison.Ordinal)
                || arg.StartsWith("--work-tree=", StringComparison.Ordinal)
                || arg.StartsWith("--config-env=", StringComparison.Ordinal))
            {
                configPrefix ??= [];
                configPrefix.Add(arg);
            }
        }
        return null;
    }

    internal static string? ExtractCloneSourceUrl(IReadOnlyList<string> arguments, int subcommandIndex)
    {
        for (var i = subcommandIndex + 1; i < arguments.Count; i++)
        {
            var arg = arguments[i];
            if (arg == "--") return i + 1 < arguments.Count ? arguments[i + 1] : null;
            if (CloneOptionsWithValue.Contains(arg)) { i++; continue; }
            if (arg.StartsWith('-')) continue;
            return arg;
        }
        return null;
    }

    internal static string? ExtractExplicitRemoteTarget(string subcommand, IReadOnlyList<string> arguments, int subcommandIndex)
    {
        if (subcommand == "submodule") return null;
        for (var i = subcommandIndex + 1; i < arguments.Count; i++)
        {
            var arg = arguments[i];
            if (arg == "--") return i + 1 < arguments.Count ? arguments[i + 1] : null;
            if (SyncOptionsWithValue.Contains(arg)) { i++; continue; }
            if (arg.StartsWith('-')) continue;
            return arg;
        }
        return null;
    }

    internal static bool LooksLikeUrlOrPath(string target) =>
        target.Contains("://", StringComparison.Ordinal)
        || target.Contains(':', StringComparison.Ordinal)
        || target.StartsWith('/')
        || target.StartsWith("./", StringComparison.Ordinal)
        || target.StartsWith("../", StringComparison.Ordinal);

    internal static bool HasMatchingRemote(string configOutput, string? explicitUrlTarget, bool includeSubmodules, Uri? testOrigin = null)
    {
        if (string.IsNullOrEmpty(configOutput)) return explicitUrlTarget is not null && MatchesOrigin(explicitUrlTarget, testOrigin);
        List<string> remoteUrls = [];
        List<string> insteadOfPrefixes = [];
        foreach (var entry in configOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var newline = entry.IndexOf('\n');
            if (newline <= 0) continue;
            var key = entry[..newline];
            var value = entry[(newline + 1)..];
            if (string.IsNullOrEmpty(value)) continue;
            if (key.StartsWith("url.", StringComparison.OrdinalIgnoreCase))
            {
                var dot = key.LastIndexOf('.');
                if (dot <= 4) continue;
                var suffix = key[(dot + 1)..];
                if (!suffix.Equals("insteadof", StringComparison.OrdinalIgnoreCase)
                    && !suffix.Equals("pushinsteadof", StringComparison.OrdinalIgnoreCase))
                    continue;
                var baseUrl = key[4..dot];
                if (MatchesOrigin(baseUrl, testOrigin))
                    insteadOfPrefixes.Add(value);
            }
            else if (key.StartsWith("remote.", StringComparison.OrdinalIgnoreCase)
                && (key.EndsWith(".url", StringComparison.OrdinalIgnoreCase) || key.EndsWith(".pushurl", StringComparison.OrdinalIgnoreCase)))
            {
                remoteUrls.Add(value);
            }
            else if (includeSubmodules
                && key.StartsWith("submodule.", StringComparison.OrdinalIgnoreCase)
                && key.EndsWith(".url", StringComparison.OrdinalIgnoreCase))
            {
                remoteUrls.Add(value);
            }
        }

        if (explicitUrlTarget is not null)
            return MatchesTarget(explicitUrlTarget, insteadOfPrefixes, testOrigin);

        foreach (var url in remoteUrls)
            if (MatchesTarget(url, insteadOfPrefixes, testOrigin))
                return true;

        return false;
    }

    internal static void ApplyAuthEnvironment(ProcessStartInfo start, string token, Uri? testOrigin = null)
    {
        var origin = testOrigin is null ? "https://github.com" : testOrigin.GetLeftPart(UriPartial.Authority);
        var existing = 0;
        if (start.Environment.TryGetValue("GIT_CONFIG_COUNT", out var rawCount)
            && int.TryParse(rawCount, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            && parsed >= 0)
        {
            existing = parsed;
        }
        var basic = "AUTHORIZATION: basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + token));
        SetConfigEntry(start.Environment, existing, $"credential.{origin}.helper", "");
        SetConfigEntry(start.Environment, existing + 1, $"http.{origin}/.extraheader", "");
        SetConfigEntry(start.Environment, existing + 2, $"http.{origin}/.extraheader", basic);
        start.Environment["GIT_CONFIG_COUNT"] = (existing + 3).ToString(CultureInfo.InvariantCulture);
    }

    internal static string Scrub(string text, string? token)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(token)) return text;
        var basicBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + token));
        var escaped = Uri.EscapeDataString(token);
        var scrubbed = text.Replace(basicBase64, "[redacted]", StringComparison.Ordinal);
        if (!string.Equals(escaped, token, StringComparison.Ordinal))
            scrubbed = scrubbed.Replace(escaped, "[redacted]", StringComparison.Ordinal);
        return scrubbed.Replace(token, "[redacted]", StringComparison.Ordinal);
    }

    private static bool MatchesTarget(string url, List<string> insteadOfPrefixes, Uri? testOrigin)
    {
        if (MatchesOrigin(url, testOrigin)) return true;
        foreach (var prefix in insteadOfPrefixes)
            if (url.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        return false;
    }

    private static string ResolveFolder(string current, string next) =>
        Path.IsPathFullyQualified(next) ? next : Path.Combine(current, next);

    private static void SetConfigEntry(IDictionary<string, string?> env, int index, string key, string value)
    {
        var suffix = index.ToString(CultureInfo.InvariantCulture);
        env["GIT_CONFIG_KEY_" + suffix] = key;
        env["GIT_CONFIG_VALUE_" + suffix] = value;
    }
}
