namespace Assembly.Infrastructure.SourceIntelligence;

internal sealed record LspServerSpec(
    string ServerName,
    string LanguageId,
    string CanonicalLanguage,
    string Command,
    IReadOnlyList<string> Args)
{
    /// <summary>Distinct server pool bucket so Svelte (`svelteserver`) and TypeScript (`typescript-language-server`) never collide while sharing the `typescript` Settings toggle.</summary>
    internal string ServerBucket => LanguageId == "svelte" ? "svelte" : CanonicalLanguage;
}

internal sealed record ResolvedLspServer(
    LspServerSpec Spec,
    string Command,
    IReadOnlyList<string> Args);

/// <summary>
/// Resolves installed language server binaries (Roslyn C#, TypeScript/JS, Rust, Svelte) across
/// workspace node_modules, PATH, standard toolchain bins, and VS Code extension caches.
/// </summary>
internal static class LspServerDiscovery
{
    private const int MaxPreloadDepth = 4;
    private const int MaxPreloadEntries = 20_000;

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.Ordinal)
    {
        ".git", ".idea", ".svelte-kit", ".vscode", "bin", "build", "coverage",
        "dist", "node_modules", "obj", "output", "target"
    };

    internal static LspServerSpec? SpecForLanguage(string? language) => language?.Trim().ToLowerInvariant() switch
    {
        "csharp" or "c#" or "cs" => new LspServerSpec(
            "Roslyn", "csharp", "csharp", "roslyn-language-server",
            ["--stdio", "--autoLoadProjects", "--telemetryLevel", "off", "--logLevel", "Error"]),
        "typescript" or "ts" or "tsx" => new LspServerSpec(
            "typescript-language-server", "typescript", "typescript", "typescript-language-server", ["--stdio"]),
        "javascript" or "js" or "jsx" => new LspServerSpec(
            "typescript-language-server", "javascript", "typescript", "typescript-language-server", ["--stdio"]),
        "rust" or "rs" => new LspServerSpec(
            "rust-analyzer", "rust", "rust", "rust-analyzer", []),
        "svelte" => new LspServerSpec(
            "svelte-language-server", "svelte", "typescript", "svelteserver", ["--stdio"]),
        _ => null
    };

    internal static string? LanguageForPath(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".cs" => "csharp",
        ".ts" or ".mts" or ".cts" => "typescript",
        ".tsx" => "tsx",
        ".js" or ".mjs" or ".cjs" => "javascript",
        ".jsx" => "jsx",
        ".rs" => "rust",
        ".svelte" => "svelte",
        _ => null
    };

    /// <summary>Derives the exact LSP textDocument/didOpen languageId per document (distinguishing JS/TS/JSX/TSX on shared servers).</summary>
    internal static string LspLanguageIdForDocument(string path, string? previewLanguage, string fallback)
    {
        var fromExt = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".ts" or ".mts" or ".cts" => "typescript",
            ".tsx" => "typescriptreact",
            ".js" or ".mjs" or ".cjs" => "javascript",
            ".jsx" => "javascriptreact",
            ".svelte" => "svelte",
            ".cs" => "csharp",
            ".rs" => "rust",
            ".py" => "python",
            ".go" => "go",
            _ => null
        };
        if (fromExt is not null) return fromExt;

        return previewLanguage?.Trim().ToLowerInvariant() switch
        {
            "tsx" or "typescriptreact" => "typescriptreact",
            "jsx" or "javascriptreact" => "javascriptreact",
            "ts" or "typescript" => "typescript",
            "js" or "javascript" => "javascript",
            "svelte" => "svelte",
            "cs" or "c#" or "csharp" => "csharp",
            "rs" or "rust" => "rust",
            "py" or "python" => "python",
            "go" => "go",
            _ => fallback
        };
    }

    internal static ResolvedLspServer? Resolve(string? language, string? workspaceRoot = null)
    {
        var spec = SpecForLanguage(language);
        if (spec is null) return null;

        if (spec.CanonicalLanguage == "csharp")
            return ResolveCsharp(spec);

        var searchPaths = SearchPaths(workspaceRoot);
        var command = ResolveExecutable(spec.Command, searchPaths);
        if (command is null && spec.CanonicalLanguage == "rust")
            command = ResolveVsCodeExtensionBinary("rust-lang.rust-analyzer-*", Path.Combine("server", "rust-analyzer"));
        return command is null ? null : new ResolvedLspServer(spec, command, spec.Args);
    }

    internal static string? NormalizeRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root) || root.Contains('\0')) return null;
        try
        {
            var full = Path.GetFullPath(root.Trim());
            if (!Directory.Exists(full)) return null;
            return ResolveRealPath(full);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static string KeyRoot(string root) =>
        NormalizeRoot(root) ?? (root.Trim().Length > 1 ? root.Trim().TrimEnd('/', '\\') : root.Trim());

    /// <summary>
    /// Resolves <paramref name="path"/> (absolute or relative to <paramref name="root"/>), follows
    /// symlinks across all path components, and returns the canonical path only if it stays within
    /// the canonical <paramref name="root"/>; otherwise returns <see langword="null"/>.
    /// </summary>
    internal static string? ResolvePathWithin(string? path, string? root)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root) || path.Contains('\0') || root.Contains('\0'))
            return null;
        try
        {
            var canonicalRoot = ResolveRealPath(Path.GetFullPath(root.Trim()));
            if (canonicalRoot is null) return null;
            var candidate = Path.IsPathFullyQualified(path.Trim())
                ? Path.GetFullPath(path.Trim())
                : Path.GetFullPath(path.Trim(), canonicalRoot);
            if (!IsLexicalPathWithin(candidate, canonicalRoot))
                return null;
            var realTarget = ResolveRealPath(candidate);
            if (realTarget is null || !IsLexicalPathWithin(realTarget, canonicalRoot))
                return null;
            return realTarget;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static bool IsPathWithin(string path, string root) => ResolvePathWithin(path, root) is not null;

    private static bool IsLexicalPathWithin(string path, string root)
    {
        var normPath = path.Length > 1 ? path.TrimEnd('/', '\\') : path;
        var normRoot = root.Length > 1 ? root.TrimEnd('/', '\\') : root;
        if (string.Equals(normPath, normRoot, StringComparison.Ordinal)) return true;
        return normPath.StartsWith(normRoot + "/", StringComparison.Ordinal) ||
            normPath.StartsWith(normRoot + "\\", StringComparison.Ordinal);
    }

    private static string? ResolveRealPath(string fullPath, int depth = 0)
    {
        if (depth > 32) return null;
        var normalized = Path.GetFullPath(fullPath);
        var pathRoot = Path.GetPathRoot(normalized);
        if (string.IsNullOrEmpty(pathRoot)) return null;
        var parts = normalized[pathRoot.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        var current = pathRoot;
        for (var i = 0; i < parts.Length; i++)
        {
            var next = Path.Combine(current, parts[i]);
            FileSystemInfo? info = Directory.Exists(next)
                ? new DirectoryInfo(next)
                : File.Exists(next) ? new FileInfo(next) : null;
            if (info is null)
            {
                // Refuse broken symlinks (target missing) rather than letting them bypass containment.
                if (new FileInfo(next).LinkTarget is not null)
                    return null;
                for (var j = i; j < parts.Length; j++)
                    current = Path.Combine(current, parts[j]);
                var unresolved = Path.GetFullPath(current);
                return unresolved.Length > 1 ? unresolved.TrimEnd('/', '\\') : unresolved;
            }
            if (info.LinkTarget is not null)
            {
                var resolvedTarget = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                if (resolvedTarget is null) return null;
                var combined = i + 1 < parts.Length
                    ? Path.Combine(resolvedTarget, Path.Combine(parts[(i + 1)..]))
                    : resolvedTarget;
                return ResolveRealPath(combined, depth + 1);
            }
            current = next;
        }
        return current.Length > 1 ? current.TrimEnd('/', '\\') : current;
    }

    internal static bool WorkspaceHasCsharpProjectMarker(string root)
    {
        var normalized = NormalizeRoot(root);
        if (normalized is null) return false;
        var pending = new Queue<(string Dir, int Depth)>();
        pending.Enqueue((normalized, 0));
        var visited = 0;

        while (pending.Count > 0)
        {
            var (dir, depth) = pending.Dequeue();
            IEnumerable<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }

            foreach (var entry in entries)
            {
                if (++visited > MaxPreloadEntries) return false;
                if (entry is FileInfo file)
                {
                    var ext = file.Extension;
                    if (ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                else if (entry is DirectoryInfo sub && depth < MaxPreloadDepth && !SkippedDirectories.Contains(sub.Name))
                {
                    pending.Enqueue((sub.FullName, depth + 1));
                }
            }
        }
        return false;
    }

    internal static IReadOnlyList<string> DetectWorkspaceLanguages(string root)
    {
        var normalized = NormalizeRoot(root);
        if (normalized is null) return [];
        var found = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<(string Dir, int Depth)>();
        pending.Enqueue((normalized, 0));
        var visited = 0;

        while (pending.Count > 0 && found.Count < 3)
        {
            var (dir, depth) = pending.Dequeue();
            IEnumerable<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }

            foreach (var entry in entries)
            {
                if (++visited > MaxPreloadEntries) return [.. found];
                if (entry is FileInfo file)
                {
                    var name = file.Name;
                    var ext = file.Extension;
                    if (ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
                        found.Add("csharp");
                    else if (name.Equals("Cargo.toml", StringComparison.Ordinal))
                        found.Add("rust");
                    else if (name.Equals("tsconfig.json", StringComparison.Ordinal) ||
                        name.Equals("package.json", StringComparison.Ordinal))
                        found.Add("typescript");
                }
                else if (entry is DirectoryInfo sub && depth < MaxPreloadDepth && !SkippedDirectories.Contains(sub.Name))
                {
                    pending.Enqueue((sub.FullName, depth + 1));
                }
            }
        }
        return [.. found];
    }

    internal static string BuildChildPathEnv(string? workspaceRoot = null) =>
        string.Join(Path.PathSeparator, SearchPaths(workspaceRoot));

    private static ResolvedLspServer? ResolveCsharp(LspServerSpec spec)
    {
        var searchPaths = SearchPaths(null);
        if (ResolveExecutable("roslyn-language-server", searchPaths) is { } roslynCli)
            return new ResolvedLspServer(spec, roslynCli, spec.Args);

        if (ResolveExecutable("Microsoft.CodeAnalysis.LanguageServer", searchPaths) is { } roslynBin)
            return new ResolvedLspServer(spec, roslynBin, spec.Args);

        if (ResolveVsCodeExtensionBinary("ms-dotnettools.csharp-*", Path.Combine(".roslyn", "Microsoft.CodeAnalysis.LanguageServer")) is { } vsCodeRoslyn)
            return new ResolvedLspServer(spec, vsCodeRoslyn, spec.Args);

        if (ResolveExecutable("csharp-ls", searchPaths) is { } csharpLs)
            return new ResolvedLspServer(spec with { ServerName = "csharp-ls", Command = "csharp-ls", Args = [] }, csharpLs, []);

        return null;
    }

    private static List<string> SearchPaths(string? workspaceRoot)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            if (seen.Add(dir) && Directory.Exists(dir)) list.Add(dir);
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            Add(Path.Combine(workspaceRoot, "node_modules", ".bin"));
            Add(Path.Combine(workspaceRoot, "web", "node_modules", ".bin"));
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var part in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                Add(part.Trim());
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            Add(Path.Combine(home, ".cargo", "bin"));
            Add(Path.Combine(home, ".dotnet", "tools"));
            Add(Path.Combine(home, ".local", "bin"));
            Add(Path.Combine(home, ".local", "share", "pnpm"));
            var nvmDir = Path.Combine(home, ".nvm", "versions", "node");
            if (Directory.Exists(nvmDir))
            {
                try
                {
                    foreach (var version in Directory.EnumerateDirectories(nvmDir).OrderDescending())
                        Add(Path.Combine(version, "bin"));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }

        Add("/opt/homebrew/bin");
        Add("/usr/local/bin");
        Add("/usr/bin");
        Add("/bin");
        return list;
    }

    private static string? ResolveExecutable(string command, IReadOnlyList<string> searchPaths)
    {
        if (command.Contains('/') || command.Contains('\\'))
            return IsExecutableFile(command) ? command : null;

        foreach (var dir in searchPaths)
        {
            var candidate = Path.Combine(dir, command);
            if (IsExecutableFile(candidate)) return candidate;
        }
        return null;
    }

    private static string? ResolveVsCodeExtensionBinary(string extensionPattern, string relativeBinaryPath)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home)) return null;

        string[] roots =
        [
            Path.Combine(home, ".vscode-server", "extensions"),
            Path.Combine(home, ".vscode", "extensions"),
            Path.Combine(home, ".cursor-server", "extensions"),
            Path.Combine(home, ".cursor", "extensions")
        ];

        foreach (var extRoot in roots)
        {
            if (!Directory.Exists(extRoot)) continue;
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(extRoot, extensionPattern).OrderDescending())
                {
                    var candidate = Path.Combine(dir, relativeBinaryPath);
                    if (IsExecutableFile(candidate)) return candidate;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    private static bool IsExecutableFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            if (OperatingSystem.IsWindows()) return true;
            var mode = File.GetUnixFileMode(path);
            return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
