using System.Text;
using Assembly.Application.Common.Acp;

namespace Assembly.Infrastructure.Agents;

/// <summary>
/// Materializes dedicated per-policy directories under <c>&lt;XDG_DATA_HOME|LocalApplicationData&gt;/assembly/acp/</c>
/// with owner-only permissions and atomic idempotent file writes.
/// </summary>
public sealed class LocalAcpPolicyDirectory(string? baseDirOverride = null) : IAcpPolicyDirectory
{
    public static LocalAcpPolicyDirectory Shared { get; } = new();

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly Lock Gate = new();

    public string? Ensure(string name, IReadOnlyDictionary<string, string> files)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains("..", StringComparison.Ordinal)
            || name.IndexOfAny(['/', '\\']) >= 0)
            return null;

        try
        {
            var baseDir = !string.IsNullOrWhiteSpace(baseDirOverride)
                ? baseDirOverride
                : Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } xdg
                    ? xdg
                    : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } localAppData
                        ? localAppData
                        : Path.GetTempPath();

            var policyDir = Path.GetFullPath(Path.Combine(baseDir, "assembly", "acp", name));
            var rootPrefix = policyDir.EndsWith(Path.DirectorySeparatorChar)
                ? policyDir
                : policyDir + Path.DirectorySeparatorChar;
            var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

            lock (Gate)
            {
                EnsureDirectory(policyDir);
                foreach (var (relativePath, content) in files)
                {
                    var segments = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
                    if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
                        continue;
                    var fullPath = Path.GetFullPath(Path.Combine([policyDir, .. segments]));
                    if (!fullPath.StartsWith(rootPrefix, pathComparison))
                        continue;
                    if (Path.GetDirectoryName(fullPath) is { Length: > 0 } dir)
                        EnsureDirectory(dir);
                    WriteFileIfChanged(fullPath, content);
                }
            }

            return policyDir;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static void EnsureDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void WriteFileIfChanged(string path, string content)
    {
        if (File.Exists(path) && string.Equals(File.ReadAllText(path, Utf8NoBom), content, StringComparison.Ordinal))
        {
            if (!OperatingSystem.IsWindows())
            {
                const UnixFileMode ownerFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                if (File.GetUnixFileMode(path) != ownerFile)
                    File.SetUnixFileMode(path, ownerFile);
            }
            return;
        }

        var tmpPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmpPath, content, Utf8NoBom);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(tmpPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tmpPath, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }
}
