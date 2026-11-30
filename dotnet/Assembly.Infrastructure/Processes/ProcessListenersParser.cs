using System.Globalization;
using System.Text;

namespace Assembly.Infrastructure.Processes;

internal sealed record ProcessListener(int Pid, string Command, int Port);

internal sealed record RuntimeContextProjectMatch(string? ProjectId, string ProjectName, string RootLabel);

/// <summary>
/// Pure parsers and path matchers for listening TCP sockets (<c>ss</c> on Linux, <c>lsof</c> on macOS),
/// process identity (<c>/proc</c> and <c>ps</c>), and project/worktree association matching <c>mac-command-bar</c>.
/// </summary>
internal static class ProcessListenersParser
{
    internal static IReadOnlyList<ProcessListener> ParseSsTcpListeners(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return [];
        var listeners = new List<ProcessListener>();
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            var usersIndex = line.IndexOf("users:(", StringComparison.Ordinal);
            if (usersIndex < 0) continue;

            var prefix = line[..usersIndex].Trim();
            var columns = prefix.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            // `ss -H -ltnp` emits: State Recv-Q Send-Q Local-Address:Port Peer-Address:Port users:(...)
            if (columns.Length < 5 || !string.Equals(columns[0], "LISTEN", StringComparison.OrdinalIgnoreCase))
                continue;
            if (ParseEndpointPort(columns[3]) is not { } port) continue;

            var usersSegment = line[(usersIndex + "users:(".Length)..];
            foreach (var (command, pid) in ParseSsUsers(usersSegment))
                listeners.Add(new ProcessListener(pid, command, port));
        }
        return listeners;
    }

    private static IReadOnlyList<(string Command, int Pid)> ParseSsUsers(string usersSegment)
    {
        var results = new List<(string, int)>();
        var index = 0;
        while (index < usersSegment.Length)
        {
            var entryStart = usersSegment.IndexOf("(\"", index, StringComparison.Ordinal);
            if (entryStart < 0) break;
            var nameStart = entryStart + 2;
            var nameEnd = FindClosingQuote(usersSegment, nameStart);
            if (nameEnd < 0) break;

            var command = usersSegment[nameStart..nameEnd].Replace("\\\"", "\"", StringComparison.Ordinal);
            var entryEnd = usersSegment.IndexOf(')', nameEnd + 1);
            if (entryEnd < 0) break;

            var meta = usersSegment[(nameEnd + 1)..entryEnd];
            var pidMarker = meta.IndexOf("pid=", StringComparison.Ordinal);
            if (pidMarker >= 0)
            {
                var digitsStart = pidMarker + 4;
                var digitsEnd = digitsStart;
                while (digitsEnd < meta.Length && char.IsAsciiDigit(meta[digitsEnd]))
                    digitsEnd++;
                if (digitsEnd > digitsStart &&
                    int.TryParse(meta.AsSpan(digitsStart, digitsEnd - digitsStart), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) &&
                    pid > 0)
                {
                    results.Add((command, pid));
                }
            }
            index = entryEnd + 1;
        }
        return results;
    }

    private static int FindClosingQuote(string text, int start)
    {
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] == '\\')
            {
                i++;
                continue;
            }
            if (text[i] == '"') return i;
        }
        return -1;
    }

    internal static IReadOnlyList<ProcessListener> ParseLsofTcpListeners(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return [];
        var listeners = new List<ProcessListener>();
        int? currentPid = null;
        var currentCommand = "";

        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length < 2) continue;
            var field = line[0];
            var value = line[1..];
            switch (field)
            {
                case 'p':
                    currentPid = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0
                        ? pid
                        : null;
                    currentCommand = "";
                    break;
                case 'c':
                    currentCommand = value;
                    break;
                case 'n':
                    if (currentPid is not { } validPid) continue;
                    if (ParseLsofTcpPort(value) is not { } port) continue;
                    listeners.Add(new ProcessListener(validPid, currentCommand, port));
                    break;
            }
        }
        return listeners;
    }

    internal static int? ParseLsofTcpPort(string name)
    {
        var arrow = name.IndexOf("->", StringComparison.Ordinal);
        var endpoint = (arrow >= 0 ? name[..arrow] : name).Trim();
        return ParseEndpointPort(endpoint);
    }

    internal static int? ParseEndpointPort(string endpoint)
    {
        var colon = endpoint.LastIndexOf(':');
        if (colon < 0 || colon + 1 >= endpoint.Length) return null;
        var portSpan = endpoint.AsSpan(colon + 1).Trim();
        var digitsLength = 0;
        while (digitsLength < portSpan.Length && char.IsAsciiDigit(portSpan[digitsLength]))
            digitsLength++;
        if (digitsLength == 0) return null;
        return int.TryParse(portSpan[..digitsLength], NumberStyles.None, CultureInfo.InvariantCulture, out var port) &&
            port is > 0 and <= 65535
            ? port
            : null;
    }

    internal static string? ParseLsofCwd(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length > 1 && line[0] == 'n')
            {
                var path = line[1..].Trim();
                if (path.Length > 0) return path;
            }
        }
        return null;
    }

    internal static IReadOnlyDictionary<int, string> ParseLsofCwdByPid(string output)
    {
        var map = new Dictionary<int, string>();
        if (string.IsNullOrWhiteSpace(output)) return map;
        int? currentPid = null;
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length < 2) continue;
            if (line[0] == 'p')
            {
                currentPid = int.TryParse(line.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0
                    ? pid
                    : null;
            }
            else if (line[0] == 'n' && currentPid is { } validPid)
            {
                var path = line[1..].Trim();
                if (path.Length > 0 && !map.ContainsKey(validPid))
                    map[validPid] = path;
            }
        }
        return map;
    }

    internal static uint? ParseProcStatusUid(string statusText)
    {
        if (string.IsNullOrWhiteSpace(statusText)) return null;
        foreach (var rawLine in statusText.Split('\n'))
        {
            if (!rawLine.StartsWith("Uid:", StringComparison.Ordinal)) continue;
            var fields = rawLine[4..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            // Status line format: Uid: <real> <effective> <saved> <fs>
            if (fields.Length >= 2 &&
                uint.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var effectiveUid))
                return effectiveUid;
            if (fields.Length >= 1 &&
                uint.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var realUid))
                return realUid;
        }
        return null;
    }

    internal static int? ParseProcStatusParentPid(string statusText)
    {
        if (string.IsNullOrWhiteSpace(statusText)) return null;
        foreach (var rawLine in statusText.Split('\n'))
        {
            if (!rawLine.StartsWith("PPid:", StringComparison.Ordinal)) continue;
            var value = rawLine[5..].Trim();
            return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var ppid) ? ppid : null;
        }
        return null;
    }

    internal static string? ParseProcCmdlineCommand(byte[] rawCmdline)
    {
        if (rawCmdline.Length == 0) return null;
        var nul = Array.IndexOf(rawCmdline, (byte)0);
        var slice = nul >= 0 ? rawCmdline.AsSpan(0, nul) : rawCmdline.AsSpan();
        if (slice.Length == 0) return null;
        var arg0 = Encoding.UTF8.GetString(slice).Trim();
        if (arg0.Length == 0) return null;
        return BaseFileName(arg0);
    }

    internal static (uint Uid, int ParentPid, string Command)? ParsePsIdentity(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        var line = output.Trim();
        var parts = line.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return null;
        if (!uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var uid)) return null;
        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ppid)) return null;
        var command = parts[2].Trim();
        return command.Length == 0 ? null : (uid, ppid, command);
    }

    internal static bool CommandsMatch(string actual, string expected)
    {
        var actualName = BaseFileName(actual);
        var expectedName = BaseFileName(expected);
        if (actualName.Length == 0 || expectedName.Length == 0) return false;
        return actualName.Equals(expectedName, StringComparison.Ordinal)
            || actualName.Contains(expectedName, StringComparison.Ordinal)
            || expectedName.Contains(actualName, StringComparison.Ordinal);
    }

    internal static string BaseFileName(string command)
    {
        var trimmed = command.Trim();
        var slash = trimmed.LastIndexOf('/');
        return slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
    }

    internal static RuntimeContextProjectMatch? MatchProjectForCwd(
        string cwd,
        IReadOnlyList<RuntimeContextProject> projects)
    {
        var normalizedCwd = NormalizePath(cwd);
        if (normalizedCwd.Length == 0) return null;

        foreach (var project in projects)
        {
            var projectPath = NormalizePath(project.Path);
            if (projectPath.Length == 0) continue;
            if (IsPathWithin(normalizedCwd, projectPath))
            {
                return new RuntimeContextProjectMatch(
                    project.Id,
                    project.Name,
                    RootLabel(projectPath));
            }
        }

        if (WorktreeRepoAndSlug(normalizedCwd) is not { } worktree) return null;
        foreach (var project in projects)
        {
            if (string.Equals(project.Name, worktree.Repo, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(PathLastSegment(project.Path), worktree.Repo, StringComparison.OrdinalIgnoreCase))
            {
                return new RuntimeContextProjectMatch(
                    project.Id,
                    project.Name,
                    RootLabel(normalizedCwd));
            }
        }
        return null;
    }

    internal static string RootLabel(string path)
    {
        if (WorktreeRepoAndSlug(path) is { } worktree)
            return $"worktree:{worktree.Slug}";

        var segments = PathSegments(path);
        if (segments.Count >= 2 && string.Equals(segments[^2], "work", StringComparison.Ordinal))
            return "main checkout";

        return PathLastSegment(path) ?? "unknown";
    }

    internal static (string Repo, string Slug)? WorktreeRepoAndSlug(string path)
    {
        var segments = PathSegments(path);
        var worktreesIndex = segments.FindIndex(segment => string.Equals(segment, "worktrees", StringComparison.Ordinal));
        if (worktreesIndex < 0 || worktreesIndex + 2 >= segments.Count) return null;
        return (segments[worktreesIndex + 1], segments[worktreesIndex + 2]);
    }

    internal static bool IsPathWithin(string path, string root)
    {
        var cleanPath = NormalizePath(path);
        var cleanRoot = NormalizePath(root);
        if (cleanPath.Length == 0 || cleanRoot.Length == 0) return false;
        if (cleanRoot == "/") return cleanPath.StartsWith('/');
        return string.Equals(cleanPath, cleanRoot, StringComparison.Ordinal) ||
            (cleanPath.Length > cleanRoot.Length &&
             cleanPath.StartsWith(cleanRoot, StringComparison.Ordinal) &&
             cleanPath[cleanRoot.Length] == '/');
    }

    internal static string NormalizePath(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Length == 0) return "";
        if (trimmed == "/") return "/";
        return trimmed.TrimEnd('/');
    }

    private static List<string> PathSegments(string path)
    {
        var normalized = NormalizePath(path);
        if (normalized.Length == 0 || normalized == "/") return [];
        return normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    private static string? PathLastSegment(string path)
    {
        var segments = PathSegments(path);
        return segments.Count > 0 ? segments[^1] : null;
    }
}
