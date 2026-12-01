using System.Diagnostics;

namespace Assembly.Infrastructure.SourceIntelligence;

/// <summary>
/// Fast, bounded, <see cref="CancellationToken"/>-aware token-boundary reference counter across a
/// workspace root. Powers <c>sourceIntelligence/referenceCounts</c> even when language servers are off.
/// </summary>
internal static class SourceReferenceCounter
{
    private const int DefaultDeadlineMs = 1_500;
    private const int MaxDeadlineMs = 5_000;
    private const int MaxFiles = 4_000;
    private const long MaxFileBytes = 1024 * 1024;
    private const int MaxSymbols = 150;

    private static readonly HashSet<string> SkippedDirs = new(StringComparer.Ordinal)
    {
        ".git", ".hg", ".svn", ".idea", ".vscode", ".svelte-kit", ".next", ".nuxt",
        "node_modules", "bin", "obj", "target", "dist", "build", "coverage", "out", "vendor", ".cache"
    };

    private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".rs", ".svelte",
        ".py", ".go", ".java", ".kt", ".c", ".cc", ".cpp", ".h", ".hpp",
        ".rb", ".php", ".swift", ".scala", ".vue", ".astro", ".sql"
    };

    internal static async Task<SourceReferenceCountResultDto> CountAsync(
        string root,
        IReadOnlyList<string>? symbolNames,
        int? deadlineMs,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var normalizedRoot = LspServerDiscovery.NormalizeRoot(root);
        if (normalizedRoot is null)
            return new SourceReferenceCountResultDto([], false, 0, sw.ElapsedMilliseconds);

        var names = NormalizeSymbols(symbolNames);
        if (names.Count == 0)
            return new SourceReferenceCountResultDto([], false, 0, sw.ElapsedMilliseconds);

        var budgetMs = Math.Clamp(deadlineMs ?? DefaultDeadlineMs, 50, MaxDeadlineMs);
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budgetCts.CancelAfter(budgetMs);
        var token = budgetCts.Token;

        var counts = new int[names.Count];
        var scannedFiles = 0;
        var approximate = false;
        var queue = new Queue<string>();
        queue.Enqueue(normalizedRoot);

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (token.IsCancellationRequested)
            {
                approximate = true;
                break;
            }
            var dir = queue.Dequeue();
            IEnumerable<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                approximate = true;
                continue;
            }

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (token.IsCancellationRequested)
                {
                    approximate = true;
                    break;
                }
                if (entry is DirectoryInfo sub)
                {
                    if (sub.LinkTarget is null && !SkippedDirs.Contains(sub.Name))
                        queue.Enqueue(sub.FullName);
                    continue;
                }
                if (entry is not FileInfo file || file.LinkTarget is not null) continue;
                if (!SourceExtensions.Contains(file.Extension)) continue;
                if (scannedFiles >= MaxFiles)
                {
                    approximate = true;
                    break;
                }
                if (file.Length > MaxFileBytes)
                {
                    approximate = true;
                    continue;
                }

                string content;
                try { content = await File.ReadAllTextAsync(file.FullName, token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    approximate = true;
                    break;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    approximate = true;
                    continue;
                }

                scannedFiles++;
                CountTokensInContent(content, names, counts);
            }
            if (scannedFiles >= MaxFiles) break;
        }

        var map = new Dictionary<string, int>(names.Count, StringComparer.Ordinal);
        for (var i = 0; i < names.Count; i++)
            map[names[i]] = counts[i];

        return new SourceReferenceCountResultDto(map, approximate, scannedFiles, sw.ElapsedMilliseconds);
    }

    private static List<string> NormalizeSymbols(IReadOnlyList<string>? symbolNames)
    {
        if (symbolNames is not { Count: > 0 }) return [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>(Math.Min(symbolNames.Count, MaxSymbols));
        foreach (var raw in symbolNames)
        {
            var trimmed = raw?.Trim();
            if (string.IsNullOrEmpty(trimmed) || !seen.Add(trimmed)) continue;
            result.Add(trimmed);
            if (result.Count >= MaxSymbols) break;
        }
        return result;
    }

    private static void CountTokensInContent(string content, List<string> names, int[] counts)
    {
        var span = content.AsSpan();
        var lineStart = 0;
        while (lineStart < span.Length)
        {
            var relNl = span[lineStart..].IndexOf('\n');
            var line = relNl >= 0 ? span.Slice(lineStart, relNl) : span[lineStart..];
            lineStart = relNl >= 0 ? lineStart + relNl + 1 : span.Length;
            if (line.IsEmpty) continue;

            for (var i = 0; i < names.Count; i++)
            {
                if (ContainsToken(line, names[i].AsSpan()))
                    counts[i]++;
            }
        }
    }

    private static bool ContainsToken(ReadOnlySpan<char> line, ReadOnlySpan<char> token)
    {
        var pos = 0;
        while (pos <= line.Length - token.Length)
        {
            var hit = line[pos..].IndexOf(token, StringComparison.Ordinal);
            if (hit < 0) return false;
            var idx = pos + hit;
            var end = idx + token.Length;
            var leftOk = idx == 0 || !IsIdentChar(line[idx - 1]);
            var rightOk = end == line.Length || !IsIdentChar(line[end]);
            if (leftOk && rightOk) return true;
            pos = idx + 1;
        }
        return false;
    }

    private static bool IsIdentChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';
}
