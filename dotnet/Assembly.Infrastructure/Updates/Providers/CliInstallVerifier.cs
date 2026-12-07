using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Agents;

namespace Assembly.Infrastructure.Updates.Providers;

/// <summary>
/// Captures pre-install binary locations/timestamps before running a provider CLI installer and verifies
/// which binary was actually written so reinstalling never falsely claims ownership of an unchanged
/// pre-existing binary earlier on PATH.
/// </summary>
internal static class CliInstallVerifier
{
    internal sealed record Snapshot(
        string? PreExistingPath,
        DateTime? PreExistingMtimeUtc,
        Dictionary<string, DateTime?> DestMtimesUtc);

    internal static Snapshot Capture(BuiltinProviderRecipe recipe, string owningHome, string? preExistingPath)
    {
        var dests = new Dictionary<string, DateTime?>(ConfigTargetIdentity.EnvironmentComparer);
        foreach (var template in recipe.SafeUninstallBinaries)
        {
            var expanded = BuiltinProviderCatalog.ExpandUserPath(template, owningHome);
            if (Path.GetFileName(expanded) == recipe.CliBinaryName)
                dests[expanded] = ReadStamp(expanded);
        }
        return new Snapshot(preExistingPath, preExistingPath is not null ? ReadStamp(preExistingPath) : null, dests);
    }

    internal static string? FindNewlyWrittenDestination(Snapshot before)
    {
        foreach (var (path, oldStamp) in before.DestMtimesUtc)
        {
            var nowStamp = ReadStamp(path);
            if (nowStamp is not null && (oldStamp is null || nowStamp != oldStamp))
                return path;
        }
        return null;
    }

    internal static bool VerifyInstalledOwnership(
        Snapshot before,
        bool previouslyOwned,
        string? resolvedPath,
        string? resolvedManager)
    {
        if (string.IsNullOrEmpty(resolvedPath) || string.Equals(resolvedManager, "homebrew", StringComparison.Ordinal))
            return false;
        if (before.DestMtimesUtc.TryGetValue(resolvedPath, out var oldDest))
        {
            var nowDest = ReadStamp(resolvedPath);
            if (nowDest is not null && (oldDest is null || nowDest != oldDest))
                return true;
        }
        if (string.IsNullOrEmpty(before.PreExistingPath))
            return true;
        if (!PathsEqual(before.PreExistingPath, resolvedPath))
            return true;
        if (previouslyOwned)
            return true;
        var nowPre = ReadStamp(resolvedPath);
        return nowPre is not null && before.PreExistingMtimeUtc is not null && nowPre != before.PreExistingMtimeUtc;
    }

    private static DateTime? ReadStamp(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var target = AgentsFile.CanonicalPath(path);
            return File.Exists(target) ? File.GetLastWriteTimeUtc(target) : File.GetLastWriteTimeUtc(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CallFailed) { return null; }
    }

    private static bool PathsEqual(string left, string right)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), cmp)) return true;
        try
        {
            if (File.Exists(left) && File.Exists(right))
                return string.Equals(AgentsFile.CanonicalPath(left), AgentsFile.CanonicalPath(right), cmp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CallFailed) { }
        return false;
    }
}
