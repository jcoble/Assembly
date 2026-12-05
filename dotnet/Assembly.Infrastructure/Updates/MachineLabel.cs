using System.Runtime.InteropServices;

namespace Assembly.Infrastructure.Updates;

/// <summary>Human-readable OS-aware label for the local computer across onboarding, Providers, Connections, and Orb 2.</summary>
internal static class MachineLabel
{
    internal static string Local(OSPlatform? platform = null) =>
        (platform ?? (OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux)) == OSPlatform.OSX
            ? "This Mac"
            : "This computer";
}
