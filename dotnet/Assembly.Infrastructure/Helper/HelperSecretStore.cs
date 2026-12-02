using Assembly.Application.Common.Security;
using Assembly.Infrastructure.Security;

namespace Assembly.Infrastructure.Helper;

/// <summary>
/// Thin helper-scoped wrapper over <see cref="PrivateKeyringStore"/> preserving the existing helper test hooks.
/// </summary>
internal sealed class HelperSecretStore : ISecretStore, IDisposable
{
    private readonly PrivateKeyringStore _inner;

    internal HelperSecretStore(string fallbackFile, TimeProvider time, bool useOsKeyring = true)
        : this(fallbackFile, time, useOsKeyring, null, null, null) { }

    internal HelperSecretStore(
        string fallbackFile,
        TimeProvider time,
        bool useOsKeyring,
        Func<string, IReadOnlyList<string>, ReadOnlyMemory<byte>?, CancellationToken, Task<ToolResult>>? runTool,
        bool? isMacOs = null,
        bool? isLinux = null)
    {
        Func<string, IReadOnlyList<string>, ReadOnlyMemory<byte>?, CancellationToken, Task<PrivateKeyringStore.ToolResult>>? adapted =
            runTool is null
                ? null
                : async (fileName, args, stdin, ct) =>
                {
                    var result = await runTool(fileName, args, stdin, ct);
                    return new PrivateKeyringStore.ToolResult(
                        (PrivateKeyringStore.ToolRunKind)(int)result.Kind,
                        result.ExitCode,
                        result.Stdout,
                        result.Stderr);
                };
        _inner = new PrivateKeyringStore(fallbackFile, time, useOsKeyring, adapted, isMacOs, isLinux);
    }

    internal static bool ShouldUseOsKeyring(string home) => PrivateKeyringStore.ShouldUseOsKeyring(home);

    internal static bool ShouldUseOsKeyring(
        string home,
        string userHome,
        string tempPath,
        Func<string, string?> getEnv,
        bool supportedOs) =>
        PrivateKeyringStore.ShouldUseOsKeyring(home, userHome, tempPath, getEnv, supportedOs);

    public Task<byte[]?> GetAsync(string service, string account, CancellationToken ct) =>
        _inner.GetAsync(service, account, ct);

    public Task PutAsync(string service, string account, ReadOnlyMemory<byte> value, CancellationToken ct) =>
        _inner.PutAsync(service, account, value, ct);

    public Task DeleteAsync(string service, string account, CancellationToken ct) =>
        _inner.DeleteAsync(service, account, ct);

    public void Dispose() => _inner.Dispose();
    internal enum ToolRunKind { Completed, Missing, TimedOut }
    internal enum OsDeleteStatus { NotAvailable, Deleted, Failed }
    internal sealed record ToolResult(ToolRunKind Kind, int ExitCode, byte[] Stdout, byte[] Stderr);
}
