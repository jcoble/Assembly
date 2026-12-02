using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Security;
using Assembly.Infrastructure.Common.Processes;

namespace Assembly.Infrastructure.Security;

/// <summary>
/// Stores secrets via Linux <c>secret-tool</c> (or macOS <c>/usr/bin/security</c> when explicitly used) with an atomic
/// <c>0600</c> per-profile JSON file fallback. Refuses world- or group-readable secret files and zeroes secret buffers.
/// Never logs or echoes secret values.
/// </summary>
internal sealed class PrivateKeyringStore : ISecretStore, IDisposable
{
    private const int KeyringTimeoutSeconds = 5;
    private const int OutputLimit = 16 * 1024;
    private const int MacSecurityNotFound = 44;
    private readonly string _fallbackFile;
    private readonly TimeProvider _time;
    private readonly bool _useOsKeyring;
    private readonly bool _isMacOs;
    private readonly bool _isLinux;
    private readonly Func<string, IReadOnlyList<string>, ReadOnlyMemory<byte>?, CancellationToken, Task<ToolResult>> _runTool;
    private readonly SemaphoreSlim _fileGate = new(1, 1);

    internal PrivateKeyringStore(string fallbackFile, TimeProvider time, bool useOsKeyring = true)
        : this(fallbackFile, time, useOsKeyring, null, null, null) { }

    internal PrivateKeyringStore(
        string fallbackFile,
        TimeProvider time,
        bool useOsKeyring,
        Func<string, IReadOnlyList<string>, ReadOnlyMemory<byte>?, CancellationToken, Task<ToolResult>>? runTool,
        bool? isMacOs = null,
        bool? isLinux = null)
    {
        _fallbackFile = fallbackFile;
        _time = time;
        _useOsKeyring = useOsKeyring;
        _isMacOs = isMacOs ?? OperatingSystem.IsMacOS();
        _isLinux = isLinux ?? OperatingSystem.IsLinux();
        _runTool = runTool ?? RunProcessToolAsync;
    }

    internal static bool ShouldUseOsKeyring(string home) =>
        ShouldUseOsKeyring(
            home,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Path.GetTempPath(),
            Environment.GetEnvironmentVariable,
            OperatingSystem.IsMacOS() || OperatingSystem.IsLinux());

    internal static bool ShouldUseOsKeyring(
        string home,
        string userHome,
        string tempPath,
        Func<string, string?> getEnv,
        bool supportedOs)
    {
        if (!supportedOs) return false;
        if (getEnv("ASSEMBLY_DISABLE_OS_KEYRING") == "1") return false;
        if (!string.IsNullOrEmpty(getEnv("ASSEMBLY_DEV_CHECKOUT"))) return false;
        if (!string.IsNullOrEmpty(getEnv("ASSEMBLY_LANE"))) return false;
        if (!string.IsNullOrEmpty(getEnv("ASSEMBLY_UI_CHECK_PROFILE"))) return false;
        var fullHome = NormalizePath(home);
        var fullTemp = NormalizePath(tempPath);
        if (fullHome.Equals(fullTemp, StringComparison.Ordinal) ||
            fullHome.StartsWith(fullTemp + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return false;
        if (string.IsNullOrWhiteSpace(userHome)) return false;
        var defaultHome = NormalizePath(Path.Combine(userHome, "assembly-dotnet", "mac"));
        var macAppSupport = NormalizePath(Path.Combine(userHome, "Library", "Application Support", "Assembly"));
        var linuxLocalShare = NormalizePath(Path.Combine(userHome, ".local", "share", "assembly"));
        return string.Equals(fullHome, defaultHome, StringComparison.Ordinal)
            || string.Equals(fullHome, macAppSupport, StringComparison.Ordinal)
            || string.Equals(fullHome, linuxLocalShare, StringComparison.Ordinal);
    }

    private static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    public async Task<byte[]?> GetAsync(string service, string account, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ValidateKey(service, account);
        if (_useOsKeyring)
        {
            var os = await TryGetOsAsync(service, account, ct);
            if (os.Handled) return os.Value;
        }
        return await GetFallbackAsync(service, account, ct);
    }

    public async Task PutAsync(string service, string account, ReadOnlyMemory<byte> value, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ValidateKey(service, account);
        if (_useOsKeyring && await TryPutOsAsync(service, account, value, ct))
        {
            await DeleteFallbackAsync(service, account, ct);
            return;
        }
        await PutFallbackAsync(service, account, value, ct);
    }

    public async Task DeleteAsync(string service, string account, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ValidateKey(service, account);
        var osStatus = _useOsKeyring ? await TryDeleteOsAsync(service, account, ct) : OsDeleteStatus.NotAvailable;
        await DeleteFallbackAsync(service, account, ct);
        if (osStatus == OsDeleteStatus.Failed)
            throw new CallFailed("The stored key could not be removed from the keyring.", "secret_delete_failed");
    }

    private async Task<(bool Handled, byte[]? Value)> TryGetOsAsync(string service, string account, CancellationToken ct)
    {
        if (_isMacOs)
        {
            var res = await _runTool("/usr/bin/security", ["find-generic-password", "-s", service, "-a", account, "-w"], null, ct);
            if (res.Kind != ToolRunKind.Completed) return (false, null);
            if (res.ExitCode == MacSecurityNotFound) return (true, null);
            if (res.ExitCode != 0) return (false, null);
            var trimmed = Encoding.UTF8.GetString(res.Stdout).Trim();
            CryptographicOperations.ZeroMemory(res.Stdout);
            return (true, string.IsNullOrEmpty(trimmed) ? null : Encoding.UTF8.GetBytes(trimmed));
        }
        if (_isLinux)
        {
            var res = await _runTool("secret-tool", ["lookup", "service", service, "account", account], null, ct);
            if (res.Kind != ToolRunKind.Completed) return (false, null);
            if (res.ExitCode == 0)
            {
                var trimmed = Encoding.UTF8.GetString(res.Stdout).Trim();
                CryptographicOperations.ZeroMemory(res.Stdout);
                return (true, string.IsNullOrEmpty(trimmed) ? null : Encoding.UTF8.GetBytes(trimmed));
            }
            // secret-tool exits 1 with empty stderr when item is absent, non-empty stderr when daemon/keyring is unavailable.
            if (res.ExitCode == 1 && res.Stderr.Length == 0) return (true, null);
            return (false, null);
        }
        return (false, null);
    }

    private async Task<bool> TryPutOsAsync(string service, string account, ReadOnlyMemory<byte> value, CancellationToken ct)
    {
        if (_isMacOs)
        {
            var text = Encoding.UTF8.GetString(value.Span);
            var res = await _runTool("/usr/bin/security", ["add-generic-password", "-U", "-s", service, "-a", account, "-w", text], null, ct);
            return res.Kind == ToolRunKind.Completed && res.ExitCode == 0;
        }
        if (_isLinux)
        {
            var res = await _runTool("secret-tool", ["store", $"--label={service} ({account})", "service", service, "account", account], value, ct);
            return res.Kind == ToolRunKind.Completed && res.ExitCode == 0;
        }
        return false;
    }

    private async Task<OsDeleteStatus> TryDeleteOsAsync(string service, string account, CancellationToken ct)
    {
        if (_isMacOs)
        {
            var res = await _runTool("/usr/bin/security", ["delete-generic-password", "-s", service, "-a", account], null, ct);
            if (res.Kind == ToolRunKind.Missing) return OsDeleteStatus.NotAvailable;
            if (res.Kind != ToolRunKind.Completed) return OsDeleteStatus.Failed;
            return res.ExitCode is 0 or MacSecurityNotFound ? OsDeleteStatus.Deleted : OsDeleteStatus.Failed;
        }
        if (_isLinux)
        {
            var res = await _runTool("secret-tool", ["clear", "service", service, "account", account], null, ct);
            if (res.Kind == ToolRunKind.Missing) return OsDeleteStatus.NotAvailable;
            if (res.Kind != ToolRunKind.Completed) return OsDeleteStatus.Failed;
            return res.ExitCode == 0 || (res.ExitCode == 1 && res.Stderr.Length == 0)
                ? OsDeleteStatus.Deleted
                : OsDeleteStatus.Failed;
        }
        return OsDeleteStatus.NotAvailable;
    }

    private async Task<ToolResult> RunProcessToolAsync(string fileName, IReadOnlyList<string> args, ReadOnlyMemory<byte>? stdin, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(KeyringTimeoutSeconds), _time);
        using var overflow = new CancellationTokenSource();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token, overflow.Token);
        var command = ProcessGroup.Leading(new AgentCommand(fileName, args, Environment.CurrentDirectory));
        var start = new ProcessStartInfo(command.FileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = command.WorkingDirectory
        };
        foreach (var arg in command.Arguments) start.ArgumentList.Add(arg);
        Process? child;
        try { child = Process.Start(start); }
        catch (Win32Exception) { return new(ToolRunKind.Missing, -1, [], []); }
        if (child is null) return new(ToolRunKind.Missing, -1, [], []);
        using var process = child;
        var stdout = DrainAsync(process.StandardOutput.BaseStream, OutputLimit, overflow);
        var stderr = DrainAsync(process.StandardError.BaseStream, OutputLimit, overflow);
        try
        {
            if (stdin is { } input)
            {
                await process.StandardInput.BaseStream.WriteAsync(input, stop.Token);
                await process.StandardInput.BaseStream.FlushAsync(stop.Token);
            }
            process.StandardInput.Close();
            await process.WaitForExitAsync(stop.Token);
            await Task.WhenAll(stdout, stderr).WaitAsync(stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            if (!process.HasExited)
            {
                ProcessGroup.Kill(process.Id);
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }
            await Task.WhenAll(stdout, stderr);
        }
        ct.ThrowIfCancellationRequested();
        if (deadline.IsCancellationRequested || overflow.IsCancellationRequested)
            return new(ToolRunKind.TimedOut, -1, [], []);
        return new(ToolRunKind.Completed, process.ExitCode, await stdout, await stderr);
    }

    internal async Task<byte[]?> GetFallbackAsync(string service, string account, CancellationToken ct)
    {
        await _fileGate.WaitAsync(ct);
        try
        {
            var map = await ReadFallbackMapAsync(ct);
            return map.TryGetValue(MapKey(service, account), out var secret) && !string.IsNullOrEmpty(secret)
                ? Encoding.UTF8.GetBytes(secret)
                : null;
        }
        finally { _fileGate.Release(); }
    }

    internal async Task PutFallbackAsync(string service, string account, ReadOnlyMemory<byte> value, CancellationToken ct)
    {
        await _fileGate.WaitAsync(ct);
        try
        {
            var map = await ReadFallbackMapAsync(ct);
            map[MapKey(service, account)] = Encoding.UTF8.GetString(value.Span);
            await WriteFallbackMapAsync(map, ct);
        }
        finally { _fileGate.Release(); }
    }

    internal async Task DeleteFallbackAsync(string service, string account, CancellationToken ct)
    {
        await _fileGate.WaitAsync(ct);
        try
        {
            if (!File.Exists(_fallbackFile)) return;
            var map = await ReadFallbackMapAsync(ct);
            if (!map.Remove(MapKey(service, account))) return;
            if (map.Count == 0) File.Delete(_fallbackFile);
            else await WriteFallbackMapAsync(map, ct);
        }
        finally { _fileGate.Release(); }
    }

    private async Task<Dictionary<string, string>> ReadFallbackMapAsync(CancellationToken ct)
    {
        if (!File.Exists(_fallbackFile)) return new(StringComparer.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(_fallbackFile);
            if ((mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                         UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
                throw new CallFailed("The local secret store permissions are unsafe.", "secret_store_unsafe");
        }
        var bytes = await File.ReadAllBytesAsync(_fallbackFile, ct);
        try
        {
            var parsed = JsonSerializer.Deserialize(bytes, SecurityJson.Default.SecretsFile);
            return parsed?.Keys is { } keys ? new(keys, StringComparer.Ordinal) : new(StringComparer.Ordinal);
        }
        catch (JsonException) { throw new CallFailed("The local secret store could not be read.", "secret_store_corrupt"); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private async Task WriteFallbackMapAsync(Dictionary<string, string> map, CancellationToken ct)
    {
        var folder = Path.GetDirectoryName(_fallbackFile)
            ?? throw new CallFailed("The local secret store path is invalid.", "secret_store_unavailable");
        Directory.CreateDirectory(folder);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new SecretsFile(map), SecurityJson.Default.SecretsFile);
        var temporary = _fallbackFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(temporary, options))
            {
                await stream.WriteAsync(bytes, ct);
                await stream.FlushAsync(ct);
                stream.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, _fallbackFile, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static string MapKey(string service, string account) => $"{service}\0{account}";

    internal static void ValidateKey(string service, string account)
    {
        if (string.IsNullOrWhiteSpace(service) || string.IsNullOrWhiteSpace(account))
            throw new CallBadArguments("A service and account are required.");
    }

    private static async Task<byte[]> DrainAsync(Stream stream, int limit, CancellationTokenSource overflow)
    {
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        while (await stream.ReadAsync(buffer) is var count && count != 0)
        {
            if (output.Length + count > limit) { overflow.Cancel(); return []; }
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    public void Dispose() => _fileGate.Dispose();
    internal enum ToolRunKind { Completed, Missing, TimedOut }
    internal enum OsDeleteStatus { NotAvailable, Deleted, Failed }
    internal sealed record ToolResult(ToolRunKind Kind, int ExitCode, byte[] Stdout, byte[] Stderr);
}
