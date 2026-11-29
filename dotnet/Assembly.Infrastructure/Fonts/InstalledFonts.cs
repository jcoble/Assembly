using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Assembly.Application.Common.Agents;
using Assembly.Infrastructure.Common.Processes;

namespace Assembly.Infrastructure.Fonts;

/// <summary>
/// Enumerates installed host font families on macOS (CoreText) and Linux (fontconfig <c>fc-list</c>).
/// Always returns sorted, deduplicated family names with <c>MonospacedFamilies</c> as a subset of <c>Families</c>.
/// </summary>
internal static class InstalledFonts
{
    private const int StdoutLimit = 1024 * 1024;
    private const int StderrLimit = 16 * 1024;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5);

    internal static async Task<InstalledFontsResult> EnumerateAsync(TimeProvider time, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (OperatingSystem.IsMacOS())
        {
            try { return EnumerateMacOs(); }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
            { return new([], []); }
        }
        if (OperatingSystem.IsLinux())
            return await EnumerateLinuxAsync(time, ct);
        return new([], []);
    }

    internal static InstalledFontsResult ParseFcList(string output)
    {
        var all = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var mono = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;
            var tab = line.IndexOf('\t');
            string familyField;
            string spacingField;
            if (tab >= 0)
            {
                familyField = line[..tab];
                spacingField = line[(tab + 1)..].Trim();
            }
            else
            {
                var colon = line.IndexOf(":spacing=", StringComparison.Ordinal);
                if (colon >= 0)
                {
                    familyField = line[..colon];
                    spacingField = line[(colon + ":spacing=".Length)..].Trim();
                }
                else
                {
                    familyField = line;
                    spacingField = "";
                }
            }
            var comma = familyField.IndexOf(',');
            var primary = (comma >= 0 ? familyField[..comma] : familyField)
                .Replace(@"\-", "-", StringComparison.Ordinal)
                .Replace(@"\,", ",", StringComparison.Ordinal)
                .Trim();
            if (string.IsNullOrEmpty(primary) || primary.StartsWith('.')) continue;
            all.TryAdd(primary, primary);
            var isMono = (spacingField is "100" or "110" && !primary.Contains("Emoji", StringComparison.OrdinalIgnoreCase))
                || (spacingField is "" or "90" && LooksMonospaced(primary));
            if (isMono) mono.TryAdd(primary, all[primary]);
        }
        var families = all.Values.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var monospaced = mono.Values.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return new(families, monospaced);
    }

    private static bool LooksMonospaced(string family)
    {
        if (family.Contains("Emoji", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var word in family.Split([' ', '-', '_'], StringSplitOptions.RemoveEmptyEntries))
            if (word.Equals("Mono", StringComparison.OrdinalIgnoreCase) ||
                word.Equals("Monospace", StringComparison.OrdinalIgnoreCase) ||
                word.EndsWith("Mono", StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static async Task<InstalledFontsResult> EnumerateLinuxAsync(TimeProvider time, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(CommandTimeout, time);
        using var overflow = new CancellationTokenSource();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token, overflow.Token);
        var command = ProcessGroup.Leading(new AgentCommand(
            "fc-list",
            ["--format=%{family[0]}\t%{spacing}\n"],
            Environment.CurrentDirectory));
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
        catch (Win32Exception) { return new([], []); }
        if (child is null) return new([], []);
        using var process = child;
        process.StandardInput.Close();
        var stdout = DrainAsync(process.StandardOutput.BaseStream, StdoutLimit, overflow);
        var stderr = DrainAsync(process.StandardError.BaseStream, StderrLimit, overflow);
        try
        {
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
        if (deadline.IsCancellationRequested || overflow.IsCancellationRequested || process.ExitCode != 0)
            return new([], []);
        return ParseFcList(Encoding.UTF8.GetString(await stdout));
    }

    private static async Task<byte[]> DrainAsync(Stream stream, int limit, CancellationTokenSource overflow)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (await stream.ReadAsync(buffer) is var count && count != 0)
        {
            if (output.Length + count > limit) { overflow.Cancel(); return []; }
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    private static InstalledFontsResult EnumerateMacOs()
    {
        const uint kCTFontTraitMonoSpace = 1u << 10;
        var names = CTFontManagerCopyAvailableFontFamilyNames();
        if (names == 0) return new([], []);
        var all = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var mono = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var count = CFArrayGetCount(names);
            for (nint i = 0; i < count; i++)
            {
                var cfName = CFArrayGetValueAtIndex(names, i);
                if (cfName == 0) continue;
                var family = ReadCfString(cfName);
                if (string.IsNullOrWhiteSpace(family) || family.StartsWith('.')) continue;
                var font = CTFontCreateWithName(cfName, 0.0, 0);
                if (font == 0) continue;
                try
                {
                    var actualCf = CTFontCopyFamilyName(font);
                    if (actualCf == 0) continue;
                    string? actual;
                    try { actual = ReadCfString(actualCf); }
                    finally { CFRelease(actualCf); }
                    if (!string.Equals(actual, family, StringComparison.Ordinal)) continue;
                    all.TryAdd(family, family);
                    if ((CTFontGetSymbolicTraits(font) & kCTFontTraitMonoSpace) != 0)
                        mono.TryAdd(family, all[family]);
                }
                finally { CFRelease(font); }
            }
        }
        finally { CFRelease(names); }
        return new(
            all.Values.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            mono.Values.Order(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static string? ReadCfString(nint cfString)
    {
        const uint kCFStringEncodingUTF8 = 0x08000100;
        var length = CFStringGetLength(cfString);
        var maxSize = CFStringGetMaximumSizeForEncoding(length, kCFStringEncodingUTF8) + 1;
        if (maxSize <= 0 || maxSize > 16 * 1024) return null;
        var buffer = new byte[(int)maxSize];
        return CFStringGetCString(cfString, buffer, maxSize, kCFStringEncodingUTF8)
            ? Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0) is var end && end >= 0 ? end : buffer.Length)
            : null;
    }

    private const string CoreText = "/System/Library/Frameworks/CoreText.framework/CoreText";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    [DllImport(CoreText)] private static extern nint CTFontManagerCopyAvailableFontFamilyNames();
    [DllImport(CoreText)] private static extern nint CTFontCreateWithName(nint name, double size, nint matrix);
    [DllImport(CoreText)] private static extern nint CTFontCopyFamilyName(nint font);
    [DllImport(CoreText)] private static extern uint CTFontGetSymbolicTraits(nint font);
    [DllImport(CoreFoundation)] private static extern nint CFArrayGetCount(nint array);
    [DllImport(CoreFoundation)] private static extern nint CFArrayGetValueAtIndex(nint array, nint index);
    [DllImport(CoreFoundation)] private static extern nint CFStringGetLength(nint text);
    [DllImport(CoreFoundation)] private static extern nint CFStringGetMaximumSizeForEncoding(nint length, uint encoding);
    [DllImport(CoreFoundation)][return: MarshalAs(UnmanagedType.I1)] private static extern bool CFStringGetCString(nint text, byte[] buffer, nint bufferSize, uint encoding);
    [DllImport(CoreFoundation)] private static extern void CFRelease(nint value);
}
