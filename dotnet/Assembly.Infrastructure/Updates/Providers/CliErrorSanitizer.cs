using System.Text.RegularExpressions;

namespace Assembly.Infrastructure.Updates.Providers;

/// <summary>
/// Condenses raw CLI installer/uninstaller stderr dumps (npm/Node/Python stack traces, ANSI escapes, log path
/// footers) into a single short, human-readable sentence suitable for inline UI display.
/// </summary>
internal static partial class CliErrorSanitizer
{
    private const int MaxLength = 220;

    internal static string StripAnsi(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return AnsiEscapePattern().Replace(text, "");
    }

    internal static string SummarizeProcessFailure(
        string fileName,
        int exitCode,
        IReadOnlyList<string> stderrLines,
        IReadOnlyList<string> stdoutLines)
    {
        var tool = Path.GetFileName(fileName);
        var fallback = $"{tool} failed (exit code {exitCode}).";
        var source = stderrLines.Count > 0 ? stderrLines : stdoutLines;
        return PickBestLine(source, fallback);
    }

    internal static string SummarizeMessage(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var lines = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        return PickBestLine(lines, fallback);
    }

    internal static bool IsStackTraceNoise(string line)
    {
        var trimmed = StripAnsi(line).Trim();
        if (trimmed.Length == 0) return true;
        if (StackFramePattern().IsMatch(trimmed)) return true;
        if (CodeFramePattern().IsMatch(trimmed)) return true;
        if (trimmed.StartsWith("Traceback (most recent call last)", StringComparison.OrdinalIgnoreCase)) return true;
        if (PythonFileFramePattern().IsMatch(trimmed)) return true;
        if (NodeVersionFooterPattern().IsMatch(trimmed)) return true;
        if (trimmed.Contains("A complete log of this run can be found in", StringComparison.OrdinalIgnoreCase)) return true;
        if (trimmed.StartsWith("npm notice", StringComparison.OrdinalIgnoreCase)) return true;
        if (trimmed.All(c => c is '^' or '~' or '-' or '=' or '{' or '}' or ' ')) return true;
        return false;
    }

    private static string PickBestLine(IReadOnlyList<string> rawLines, string fallback)
    {
        var candidates = new List<string>();
        foreach (var raw in rawLines)
        {
            var cleaned = NormalizeLine(raw);
            if (cleaned.Length == 0) continue;
            if (IsStackTraceNoise(cleaned)) continue;
            candidates.Add(cleaned);
        }

        if (candidates.Count == 0)
            return CapLength(NormalizeLine(fallback));

        var highSignal = candidates.FirstOrDefault(IsHighSignalError);
        var chosen = highSignal ?? candidates.FirstOrDefault(l => !l.StartsWith("npm warn", StringComparison.OrdinalIgnoreCase)) ?? candidates[0];
        chosen = StripNoisePrefix(chosen);
        return CapLength(chosen.Length == 0 ? fallback : chosen);
    }

    private static bool IsHighSignalError(string line) =>
        line.Contains("Error:", StringComparison.OrdinalIgnoreCase)
        || line.Contains("ERR!", StringComparison.Ordinal)
        || line.StartsWith("npm error", StringComparison.OrdinalIgnoreCase)
        || line.Contains("EACCES", StringComparison.OrdinalIgnoreCase)
        || line.Contains("EPERM", StringComparison.OrdinalIgnoreCase)
        || line.Contains("ENOENT", StringComparison.OrdinalIgnoreCase)
        || line.Contains("permission denied", StringComparison.OrdinalIgnoreCase)
        || line.Contains("not found", StringComparison.OrdinalIgnoreCase)
        || line.Contains("could not resolve", StringComparison.OrdinalIgnoreCase)
        || line.Contains("failed to connect", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("curl:", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("Error ", StringComparison.Ordinal);

    private static string StripNoisePrefix(string line)
    {
        var result = line;
        foreach (var prefix in new[] { "npm error ", "npm ERR! ", "error: ", "Error: " })
        {
            if (result.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && result.Length > prefix.Length + 4)
            {
                result = result[prefix.Length..].Trim();
                break;
            }
        }
        return result;
    }

    private static string NormalizeLine(string raw)
    {
        var stripped = StripAnsi(raw).Trim();
        return WhitespacePattern().Replace(stripped, " ");
    }

    private static string CapLength(string text) =>
        text.Length <= MaxLength ? text : text[..(MaxLength - 1)].TrimEnd() + "…";

    [GeneratedRegex(@"\x1B(?:\[[0-9;?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\))")]
    private static partial Regex AnsiEscapePattern();

    [GeneratedRegex(@"^at\s+\S+.*(?:\(|:\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex StackFramePattern();

    [GeneratedRegex(@"^(?:>\s*)?\d+\s*\|", RegexOptions.CultureInvariant)]
    private static partial Regex CodeFramePattern();

    [GeneratedRegex(@"^File ""[^""]+"",\s+line\s+\d+", RegexOptions.CultureInvariant)]
    private static partial Regex PythonFileFramePattern();

    [GeneratedRegex(@"^Node\.js\s+v\d+", RegexOptions.CultureInvariant)]
    private static partial Regex NodeVersionFooterPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespacePattern();
}
