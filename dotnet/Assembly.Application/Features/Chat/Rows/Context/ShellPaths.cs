using System.Text;

namespace Assembly.Application.Features.Chat.Rows.Context;

/// <summary>
/// The paths a shell command may have read or written: candidates only, from a fixed list of commands and any
/// redirect target. Pure, with no disk access; <c>rows/files</c> drops candidates that aren't real files. A relative
/// word is resolved against the base folder (the input's <c>cwd</c>, then any <c>cd</c>). With no base it stays relative,
/// to the session's folder. After a <c>cd</c> to a place that can't be known it names nothing. A leading <c>~/</c> stays
/// as written.
/// </summary>
public static class ShellPaths
{
    private static readonly HashSet<string> Readers = ["cat", "head", "tail", "less", "more", "wc", "nl", "bat", "tee", "touch", "cp", "mv", "sed", "awk", "grep", "rg", "ag"];
    private static readonly HashSet<string> Prefixes = ["if", "then", "do", "else", "elif", "!", "{", "sudo", "env", "time"];
    private static readonly HashSet<string> ValueFlags = ["-g", "--glob", "-t", "--type", "-e", "-f"];
    private static readonly HashSet<string> Shells = ["sh", "bash", "zsh"];
    private const int MostPaths = 50;
    /// <summary>The base after a <c>cd</c> to a place that can't be known. A real path can't contain it.</summary>
    private const string Unknown = "\0";
    /// <summary>A redirect that can duplicate a descriptor: <c>&gt;&amp;</c> or <c>&lt;&amp;</c>.</summary>
    private const string Duplicating = "&";

    public static IReadOnlyList<string> Candidates(string command, string? cwd)
    {
        var found = new List<string>();
        Walk(command, cwd, found, depth: 0);
        return found;
    }

    /// <summary>
    /// Directory movements observed in one shell command: <paramref name="TargetFolder"/> is the last explicit working
    /// folder targeted (<c>cd</c>, <c>git -C</c>, <c>git worktree add</c>, including inside subshells);
    /// <paramref name="PersistentCwd"/> is the top-level shell working directory after the command completes.
    /// </summary>
    public sealed record ShellCwdObservation(string? TargetFolder, string? PersistentCwd);

    public static ShellCwdObservation ObserveCwd(string command, string? baseFolder)
    {
        string? observedTarget = null;
        var persistent = WalkCwd(command, baseFolder, ref observedTarget, depth: 0, inSubshell: false);
        if (persistent == Unknown) persistent = null;
        if (observedTarget == Unknown) observedTarget = null;
        return new ShellCwdObservation(observedTarget, persistent);
    }

    private static string? WalkCwd(string script, string? cwd, ref string? observedTarget, int depth, bool inSubshell)
    {
        var current = cwd;
        var segment = new List<Token>();
        var outside = new Stack<string?>();
        foreach (var token in Tokenize(script).Append(new Token(Kind.Separator, ";")))
        {
            if (token.Kind != Kind.Separator)
            {
                segment.Add(token);
                continue;
            }
            var subshell = inSubshell || outside.Count > 0;
            current = CommandCwd(segment, current, ref observedTarget, depth, subshell);
            segment.Clear();
            if (token.Text == "(") outside.Push(current);
            else if (token.Text == ")" && outside.Count > 0) current = outside.Pop();
        }
        return inSubshell ? cwd : current;
    }

    private static string? CommandCwd(List<Token> tokens, string? baseFolder, ref string? observedTarget, int depth, bool inSubshell)
    {
        var words = new List<string>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind is Kind.Redirect or Kind.HereString)
            {
                if (i + 1 < tokens.Count && tokens[i + 1].Kind == Kind.Word) i++;
                continue;
            }
            words.Add(token.Text);
        }

        var start = 0;
        while (start < words.Count && (Prefixes.Contains(words[start]) || IsAssignment(words[start])))
            start++;
        if (start == words.Count) return baseFolder;
        var name = words[start];
        name = name[(name.LastIndexOf('/') + 1)..];
        var args = words.Skip(start + 1).ToList();

        if (name is "cd" or "pushd")
        {
            string? target = null;
            var endOfOptions = false;
            foreach (var arg in args)
            {
                if (!endOfOptions && arg == "--") { endOfOptions = true; continue; }
                if (!endOfOptions && arg.StartsWith('-') && arg.Length > 1) continue;
                target = arg;
                break;
            }
            if (target is null or "-" || Skipped(target) || Resolve(target, baseFolder) is not { } place)
                return Unknown;
            var resolved = place.Length == 0 ? baseFolder : place;
            if (!string.IsNullOrEmpty(resolved))
                observedTarget = resolved;
            return resolved;
        }

        if (name == "git")
        {
            var gitDir = baseFolder;
            var idx = 0;
            while (idx < args.Count)
            {
                var arg = args[idx];
                if (arg == "-C" && idx + 1 < args.Count)
                {
                    var dirArg = args[idx + 1];
                    if (!Skipped(dirArg) && Resolve(dirArg, gitDir) is { Length: > 0 } resolvedDir)
                    {
                        gitDir = resolvedDir;
                        observedTarget = resolvedDir;
                    }
                    idx += 2;
                    continue;
                }
                if (arg.StartsWith("-C", StringComparison.Ordinal) && arg.Length > 2)
                {
                    var dirArg = arg[2..];
                    if (!Skipped(dirArg) && Resolve(dirArg, gitDir) is { Length: > 0 } resolvedDir)
                    {
                        gitDir = resolvedDir;
                        observedTarget = resolvedDir;
                    }
                    idx++;
                    continue;
                }
                if (arg is "-c" or "--git-dir" or "--work-tree" or "--namespace" or "--super-prefix" or "--config-env")
                {
                    idx += 2;
                    continue;
                }
                if (arg.StartsWith('-')) { idx++; continue; }
                break;
            }

            if (idx + 1 < args.Count && args[idx] == "worktree" && args[idx + 1] == "add")
            {
                var wtIdx = idx + 2;
                var endOfOptions = false;
                while (wtIdx < args.Count)
                {
                    var arg = args[wtIdx];
                    if (!endOfOptions && arg == "--") { endOfOptions = true; wtIdx++; continue; }
                    if (!endOfOptions && arg is "-b" or "-B" or "--reason") { wtIdx += 2; continue; }
                    if (!endOfOptions && arg.StartsWith('-')) { wtIdx++; continue; }
                    if (!Skipped(arg) && Resolve(arg, gitDir) is { Length: > 0 } wtPath)
                        observedTarget = wtPath;
                    break;
                }
            }
            return baseFolder;
        }

        if (Shells.Contains(name))
        {
            var flag = args.FindIndex(arg => arg.StartsWith('-') && !arg.StartsWith("--") && arg.Contains('c'));
            if (flag >= 0 && flag + 1 < args.Count && depth < 4)
                WalkCwd(args[flag + 1], baseFolder, ref observedTarget, depth + 1, inSubshell: true);
            return baseFolder;
        }

        return baseFolder;
    }

    private enum Kind { Word, Separator, Redirect, HereString }

    private sealed record Token(Kind Kind, string Text);

    private static void Walk(string script, string? cwd, List<string> found, int depth)
    {
        var baseFolder = cwd;
        var segment = new List<Token>();
        var outside = new Stack<string?>();
        foreach (var token in Tokenize(script).Append(new Token(Kind.Separator, ";")))
        {
            if (token.Kind != Kind.Separator)
            {
                segment.Add(token);
                continue;
            }
            baseFolder = Command(segment, baseFolder, found, depth);
            segment.Clear();
            if (found.Count >= MostPaths)
                return;
            // A cd inside parentheses stays inside them.
            if (token.Text == "(") outside.Push(baseFolder);
            else if (token.Text == ")" && outside.Count > 0) baseFolder = outside.Pop();
        }
    }

    /// <summary>Adds one simple command's candidates and returns the base folder after it.</summary>
    private static string? Command(List<Token> tokens, string? baseFolder, List<string> found, int depth)
    {
        var words = new List<string>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind is Kind.Redirect or Kind.HereString)
            {
                if (i + 1 < tokens.Count && tokens[i + 1].Kind == Kind.Word)
                {
                    var target = tokens[i + 1].Text;
                    if (token.Kind == Kind.Redirect && !(token.Text == Duplicating && target.All(char.IsDigit)))
                        Add(target, baseFolder, found);
                    i++;
                }
                continue;
            }
            words.Add(token.Text);
        }

        var start = 0;
        while (start < words.Count && (Prefixes.Contains(words[start]) || IsAssignment(words[start])))
            start++;
        if (start == words.Count)
            return baseFolder;
        var name = words[start];
        name = name[(name.LastIndexOf('/') + 1)..];
        var args = words.Skip(start + 1).ToList();

        if (name == "cd")
        {
            var target = args.FirstOrDefault(arg => !arg.StartsWith('-'));
            if (target is null || Skipped(target) || Resolve(target, baseFolder) is not { } place)
                return Unknown;
            // Back at the start with no cwd: that's the session's folder, so no base at all.
            return place.Length == 0 ? null : place;
        }

        if (Shells.Contains(name))
        {
            var flag = args.FindIndex(arg => arg.StartsWith('-') && !arg.StartsWith("--") && arg.Contains('c'));
            if (flag >= 0 && flag + 1 < args.Count && depth < 4)
                Walk(args[flag + 1], baseFolder, found, depth + 1);
            return baseFolder;
        }

        if (!Readers.Contains(name) || (name == "rg" && args.Contains("--files")))
            return baseFolder;
        var flagsDone = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (!flagsDone && arg == "--") { flagsDone = true; continue; }
            if (!flagsDone && arg.StartsWith('-') && arg.Length > 1)
            {
                if (ValueFlags.Contains(arg)) i++;
                continue;
            }
            Add(arg, baseFolder, found);
        }
        return baseFolder;
    }

    private static bool IsAssignment(string word)
    {
        var equals = word.IndexOf('=');
        return equals > 0 && (char.IsLetter(word[0]) || word[0] == '_') && word[..equals].All(c => char.IsLetterOrDigit(c) || c == '_');
    }

    private static bool Skipped(string word) =>
        word.Length == 0 || word.IndexOfAny(['$', '`', '*', '?']) >= 0;

    private static void Add(string word, string? baseFolder, List<string> found)
    {
        if (word == "-" || Skipped(word) || found.Count >= MostPaths)
            return;
        var path = Resolve(word, baseFolder);
        if (path is null or { Length: 0 } or "/" or "~" || path.StartsWith("/dev/") || found.Contains(path))
            return;
        found.Add(path);
    }

    /// <summary><paramref name="word"/> joined to <paramref name="baseFolder"/> if it has one, with <c>.</c> and <c>..</c> cleaned up; null when it's relative to an unknown place.</summary>
    private static string? Resolve(string word, string? baseFolder)
    {
        if (word == "~" || word.StartsWith("~/") || word.StartsWith('/'))
            return Clean(word);
        if (baseFolder == Unknown)
            return null;
        return Clean(baseFolder is null ? word : $"{baseFolder}/{word}");
    }

    private static string Clean(string path)
    {
        var root = path.StartsWith('/') ? "/" : path == "~" || path.StartsWith("~/") ? "~/" : "";
        var parts = new List<string>();
        foreach (var part in path[(root == "~/" ? 1 : 0)..].Split('/'))
        {
            if (part is "" or ".") continue;
            if (part == ".." && parts.Count > 0 && parts[^1] != "..") { parts.RemoveAt(parts.Count - 1); continue; }
            if (part == ".." && root != "") continue;
            parts.Add(part);
        }
        var joined = string.Join('/', parts);
        return root == "~/" && joined.Length == 0 ? "~" : root + joined;
    }

    /// <summary>
    /// Words with their quotes removed, separators (<c>; &amp;&amp; || | &amp;</c>, newlines and parentheses) and
    /// redirects. A heredoc's body and a comment are skipped; <c>$(...)</c> and backticks stay inside their word.
    /// </summary>
    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var word = new StringBuilder();
        var inWord = false;
        var heredocs = new List<(string Delimiter, bool Tabs)>();
        var i = 0;

        void EndWord()
        {
            if (inWord) tokens.Add(new Token(Kind.Word, word.ToString()));
            word.Clear();
            inWord = false;
        }

        while (i < text.Length)
        {
            var c = text[i];
            if (c == '\'')
            {
                var close = text.IndexOf('\'', i + 1);
                close = close < 0 ? text.Length : close;
                word.Append(text, i + 1, close - i - 1);
                inWord = true;
                i = close + 1;
            }
            else if (c == '"')
            {
                inWord = true;
                i++;
                while (i < text.Length && text[i] != '"')
                {
                    if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] is '"' or '\\' or '$' or '`')
                        i++;
                    word.Append(text[i++]);
                }
                i++;
            }
            else if (c == '\\' && i + 1 < text.Length)
            {
                if (text[i + 1] != '\n') { word.Append(text[i + 1]); inWord = true; }
                i += 2;
            }
            else if (c == '$' && i + 1 < text.Length && text[i + 1] == '(' || c == '`')
            {
                i = Substitution(text, i, word);
                inWord = true;
            }
            else if (c == '\n')
            {
                EndWord();
                tokens.Add(new Token(Kind.Separator, "\n"));
                i++;
                if (heredocs.Count > 0)
                {
                    i = SkipBodies(text, i, heredocs);
                    heredocs.Clear();
                }
            }
            else if (c == '#' && !inWord)
            {
                var end = text.IndexOf('\n', i);
                i = end < 0 ? text.Length : end;
            }
            else if (c is ' ' or '\t' or '\r')
            {
                EndWord();
                i++;
            }
            else if (c is ';' or '|' or '(' or ')')
            {
                EndWord();
                var two = c == '|' && i + 1 < text.Length && text[i + 1] == '|';
                tokens.Add(new Token(Kind.Separator, two ? "||" : c.ToString()));
                i += two ? 2 : 1;
            }
            else if (c == '&')
            {
                EndWord();
                if (i + 1 < text.Length && text[i + 1] == '>')
                {
                    var append = i + 2 < text.Length && text[i + 2] == '>';
                    tokens.Add(new Token(Kind.Redirect, append ? "&>>" : "&>"));
                    i += append ? 3 : 2;
                }
                else
                {
                    var two = i + 1 < text.Length && text[i + 1] == '&';
                    tokens.Add(new Token(Kind.Separator, two ? "&&" : "&"));
                    i += two ? 2 : 1;
                }
            }
            else if (c is '>' or '<')
            {
                // A number right before it is the descriptor being redirected, not a word: "2>&1".
                if (inWord && word.ToString().All(char.IsDigit)) { word.Clear(); inWord = false; }
                EndWord();
                if (c == '<' && text.AsSpan(i).StartsWith("<<<"))
                {
                    tokens.Add(new Token(Kind.HereString, "<<<"));
                    i += 3;
                }
                else if (c == '<' && text.AsSpan(i).StartsWith("<<"))
                {
                    i += 2;
                    var tabs = i < text.Length && text[i] == '-';
                    if (tabs) i++;
                    while (i < text.Length && text[i] is ' ' or '\t') i++;
                    var delimiter = new StringBuilder();
                    while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not (';' or '|' or '&' or '<' or '>' or '(' or ')'))
                    {
                        if (text[i] is not ('\'' or '"' or '\\')) delimiter.Append(text[i]);
                        i++;
                    }
                    if (delimiter.Length > 0) heredocs.Add((delimiter.ToString(), tabs));
                }
                else if (i + 1 < text.Length && text[i + 1] == '&')
                {
                    tokens.Add(new Token(Kind.Redirect, Duplicating));
                    i += 2;
                }
                else
                {
                    // ">|" writes as ">" does, and its bar is no pipe.
                    var two = c == '>' && i + 1 < text.Length && text[i + 1] is '>' or '|';
                    tokens.Add(new Token(Kind.Redirect, c.ToString()));
                    i += two ? 2 : 1;
                }
            }
            else
            {
                word.Append(c);
                inWord = true;
                i++;
            }
        }
        EndWord();
        return tokens;
    }

    /// <summary>Appends a <c>$(...)</c> or backtick substitution starting at <paramref name="start"/> whole, and returns the index after it.</summary>
    private static int Substitution(string text, int start, StringBuilder word)
    {
        if (text[start] == '`')
        {
            var close = text.IndexOf('`', start + 1);
            var end = close < 0 ? text.Length : close + 1;
            word.Append(text, start, end - start);
            return end;
        }
        var depth = 0;
        var i = start + 1;
        for (; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0) { i++; break; }
        }
        word.Append(text, start, i - start);
        return i;
    }

    /// <summary>The index after the heredoc bodies that start at <paramref name="start"/>, each ending at its delimiter line.</summary>
    private static int SkipBodies(string text, int start, List<(string Delimiter, bool Tabs)> heredocs)
    {
        var i = start;
        foreach (var (delimiter, tabs) in heredocs)
        {
            while (i < text.Length)
            {
                var end = text.IndexOf('\n', i);
                var line = text[i..(end < 0 ? text.Length : end)].TrimEnd('\r');
                i = end < 0 ? text.Length : end + 1;
                if ((tabs ? line.TrimStart('\t') : line) == delimiter)
                    break;
            }
        }
        return i;
    }
}
