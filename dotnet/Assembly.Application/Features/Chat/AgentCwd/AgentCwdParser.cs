using System.Text.Json;
using Assembly.Application.Features.Chat.Rows.Context;
using Assembly.Domain.Events;

namespace Assembly.Application.Features.Chat.AgentCwd;

/// <summary>
/// Pure, provider-agnostic extractor of working-directory signals from normalized ACP <see cref="TerminalChanged"/>
/// and mutating/execute <see cref="ToolCallChanged"/> events. Never opens files or inspects provider names.
/// </summary>
internal static class AgentCwdParser
{
    internal sealed record ToolCommandState(string Command, string? PriorPersistentCwd, bool MutatedPersistentCwd);

    internal sealed record Extraction(
        string? CandidatePath,
        bool IsFilePath,
        string? NextPersistentCwd = null);

    private static readonly HashSet<string> NonMutatingKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "read",
        "search",
        "think",
        "fetch",
    };

    private static readonly HashSet<string> MutatingFileKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "edit",
        "write",
        "delete",
        "move",
    };

    private static readonly string[] FilePathInputKeys =
    [
        "file_path",
        "filePath",
        "target_file",
        "targetPath",
        "destination",
        "new_path",
        "path",
    ];

    internal static Extraction? Extract(
        AgentEvent agentEvent,
        string sessionFolder,
        string persistentShellCwd,
        Dictionary<string, ToolCommandState> processedTools)
    {
        switch (agentEvent)
        {
            case TerminalChanged terminal:
                if (string.IsNullOrWhiteSpace(terminal.Cwd)) return null;
                return new Extraction(terminal.Cwd.Trim(), IsFilePath: false);

            case ToolCallChanged tool:
                return ExtractTool(tool, sessionFolder, persistentShellCwd, processedTools);

            default:
                return null;
        }
    }

    private static Extraction? ExtractTool(
        ToolCallChanged tool,
        string sessionFolder,
        string persistentShellCwd,
        Dictionary<string, ToolCommandState> processedTools)
    {
        var fields = tool.Fields;
        var kind = fields.Kind?.Trim();

        // Explicitly exclude read-only/non-mutating tool kinds (e.g., reading a reference file elsewhere).
        if (kind is not null && NonMutatingKinds.Contains(kind))
            return null;

        var status = fields.Status?.Trim();
        if (status is "failed" or "cancelled")
        {
            if (processedTools.Remove(tool.ToolCallId, out var prior) && prior.MutatedPersistentCwd && prior.PriorPersistentCwd is not null)
                return new Extraction(prior.PriorPersistentCwd, IsFilePath: false, NextPersistentCwd: prior.PriorPersistentCwd);
            return null;
        }

        var input = fields.Input is { ValueKind: JsonValueKind.Object } obj ? obj : (JsonElement?)null;

        // 1. Per-command explicit cwd / workdir (non-persistent across subsequent shell calls).
        var explicitCwd = ReadString(input, "cwd") ?? ReadString(input, "workdir");
        var command = ReadCommand(input);
        if (explicitCwd is not null)
        {
            var resolvedExplicit = ResolveAgainst(explicitCwd, sessionFolder);
            if (!string.IsNullOrWhiteSpace(command))
            {
                var shell = ShellPaths.ObserveCwd(command, resolvedExplicit);
                if (!string.IsNullOrWhiteSpace(shell.TargetFolder))
                    return new Extraction(shell.TargetFolder, IsFilePath: false);
            }
            return new Extraction(resolvedExplicit, IsFilePath: false);
        }

        // 2. Execute / shell tool without explicit cwd: parse settled command via ShellPaths,
        //    tracking persistent shell CWD across calls while isolating subshells and git -C/worktree add.
        if (string.Equals(kind, "execute", StringComparison.OrdinalIgnoreCase) || command is not null)
        {
            if (string.IsNullOrWhiteSpace(command))
                return null;
            // Wait for settled command (in_progress or completed; ignore partial pending frames without command).
            if (status is "pending" && !tool.Started)
                return null;
            if (processedTools.TryGetValue(tool.ToolCallId, out var seen) && seen.Command == command)
                return null;

            var baseCwd = string.IsNullOrWhiteSpace(persistentShellCwd) ? sessionFolder : persistentShellCwd;
            var shell = ShellPaths.ObserveCwd(command, baseCwd);
            var mutated = !string.IsNullOrWhiteSpace(shell.PersistentCwd)
                && !string.Equals(shell.PersistentCwd, baseCwd, StringComparison.Ordinal);
            processedTools[tool.ToolCallId] = new ToolCommandState(command, baseCwd, mutated);
            if (processedTools.Count > 128)
                processedTools.Clear();

            var nextPersistent = mutated ? shell.PersistentCwd : null;
            var target = !string.IsNullOrWhiteSpace(shell.TargetFolder) ? shell.TargetFolder : nextPersistent;
            return target is null && nextPersistent is null
                ? null
                : new Extraction(target, IsFilePath: false, NextPersistentCwd: nextPersistent);
        }

        // 3. Mutating file tools (edit/write/delete/move) touching files in a sibling worktree.
        if (kind is not null && MutatingFileKinds.Contains(kind))
        {
            var touched = ExtractFilePath(fields, input);
            if (touched is not null)
                return new Extraction(ResolveAgainst(touched, sessionFolder), IsFilePath: true);
        }

        return null;
    }

    private static string? ExtractFilePath(ToolCallFields fields, JsonElement? input)
    {
        if (fields.Diffs is { Count: > 0 } diffs)
        {
            foreach (var diff in diffs)
                foreach (var path in diff.Paths)
                    if (!string.IsNullOrWhiteSpace(path))
                        return path.Trim();
        }
        if (fields.Paths is { Count: > 0 } paths)
        {
            foreach (var path in paths)
                if (!string.IsNullOrWhiteSpace(path))
                    return path.Trim();
        }
        if (input is { } obj)
        {
            foreach (var key in FilePathInputKeys)
                if (ReadString(obj, key) is { } value)
                    return value;
        }
        return null;
    }

    private static string? ReadCommand(JsonElement? input)
    {
        if (input is not { } obj) return null;
        if (ReadString(obj, "command") is { } cmd) return cmd;
        if (ReadString(obj, "cmd") is { } shortCmd) return shortCmd;
        if (obj.TryGetProperty("command", out var arr) && arr.ValueKind == JsonValueKind.Array)
            return JoinCommandArray(arr);
        if (obj.TryGetProperty("cmd", out var shortArr) && shortArr.ValueKind == JsonValueKind.Array)
            return JoinCommandArray(shortArr);
        return null;
    }

    private static string? JoinCommandArray(JsonElement array)
    {
        var parts = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return null;
            var text = item.GetString();
            if (text is null) continue;
            parts.Add(text);
        }
        if (parts.Count == 0) return null;
        // ["bash", "-lc", "cd /wt && cargo test"] -> pass inner script directly when -c/-lc is present.
        if (parts.Count >= 3 && parts[0] is "sh" or "bash" or "zsh" or "/bin/sh" or "/bin/bash" or "/bin/zsh"
            && parts[1].StartsWith('-') && parts[1].Contains('c'))
            return parts[2];
        return string.Join(' ', parts.Select(QuoteIfNeeded));
    }

    private static string QuoteIfNeeded(string arg) =>
        arg.IndexOfAny([' ', '\t', '"', '\'', ';', '&', '|', '(', ')']) >= 0
            ? "'" + arg.Replace("'", "'\\''", StringComparison.Ordinal) + "'"
            : arg;

    private static string? ReadString(JsonElement? input, string name)
    {
        if (input is not { } obj) return null;
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
            return null;
        var text = prop.GetString()?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static string ResolveAgainst(string path, string baseFolder)
    {
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || Path.IsPathFullyQualified(path))
            return path;
        return Path.Combine(baseFolder, path);
    }
}
