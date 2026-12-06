using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Security;
using Assembly.Application.Features.Notion;

namespace Assembly.Infrastructure.Security;

/// <summary>
/// Shared OS-backed secret store: uses <see cref="MacKeychain"/> P/Invoke on macOS when the home profile permits
/// OS keyring access (zero argv exposure), Linux <c>secret-tool</c> via <see cref="PrivateKeyringStore"/>, and an
/// atomic <c>0600</c> per-profile fallback file everywhere else (lanes, worktrees, headless remotes).
/// </summary>
internal sealed class OsSecretStore : ISecretStore, IDisposable
{
    private readonly bool _useMacKeychain;
    private readonly ISecretStore _macKeychain;
    private readonly PrivateKeyringStore _fallback;

    internal OsSecretStore(string fallbackFile, TimeProvider time, bool useOsKeyring)
        : this(fallbackFile, time, useOsKeyring, null, null) { }

    internal OsSecretStore(
        string fallbackFile,
        TimeProvider time,
        bool useOsKeyring,
        ISecretStore? macKeychain,
        bool? isMacOs = null)
    {
        var mac = isMacOs ?? OperatingSystem.IsMacOS();
        _useMacKeychain = mac && useOsKeyring;
        _macKeychain = macKeychain ?? new MacKeychain();
        _fallback = new PrivateKeyringStore(fallbackFile, time, useOsKeyring: !mac && useOsKeyring);
    }

    internal static bool ShouldUseOsKeyring(string home) => PrivateKeyringStore.ShouldUseOsKeyring(home);

    public async Task<byte[]?> GetAsync(string service, string account, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        PrivateKeyringStore.ValidateKey(service, account);
        if (_useMacKeychain)
        {
            try { return await _macKeychain.GetAsync(service, account, ct); }
            catch (NotionException) { throw Unavailable(); }
        }
        return await _fallback.GetAsync(service, account, ct);
    }

    public async Task PutAsync(string service, string account, ReadOnlyMemory<byte> value, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        PrivateKeyringStore.ValidateKey(service, account);
        if (_useMacKeychain)
        {
            try { await _macKeychain.PutAsync(service, account, value, ct); }
            catch (NotionException) { throw Unavailable(); }
            await _fallback.DeleteFallbackAsync(service, account, ct);
            return;
        }
        await _fallback.PutAsync(service, account, value, ct);
    }

    public async Task DeleteAsync(string service, string account, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        PrivateKeyringStore.ValidateKey(service, account);
        if (_useMacKeychain)
        {
            try { await _macKeychain.DeleteAsync(service, account, ct); }
            catch (NotionException) { throw Unavailable(); }
            await _fallback.DeleteFallbackAsync(service, account, ct);
            return;
        }
        await _fallback.DeleteAsync(service, account, ct);
    }

    private static CallFailed Unavailable() => new("Secret store is unavailable.", "secret_store_unavailable");

    public void Dispose() => _fallback.Dispose();
}
