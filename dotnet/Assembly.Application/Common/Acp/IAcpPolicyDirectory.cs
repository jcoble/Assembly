namespace Assembly.Application.Common.Acp;

/// <summary>
/// Materializes a dedicated on-disk policy directory with named relative files for ACP adapters that merge
/// configuration from <c>additionalDirectories</c>, keeping filesystem I/O out of the core layer.
/// </summary>
public interface IAcpPolicyDirectory
{
    /// <summary>
    /// Ensures the directory identified by <paramref name="name"/> contains every <c>(relativePath, content)</c>
    /// pair in <paramref name="files"/> and returns its root path, or <see langword="null"/> if it cannot be
    /// materialized in the current environment.
    /// </summary>
    string? Ensure(string name, IReadOnlyDictionary<string, string> files);
}
