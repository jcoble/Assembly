using System.Collections;
using System.Security.Cryptography;
using System.Text;
using Assembly.Application.Common.Calls;

namespace Assembly.Application.Common.Agents;

public sealed record ConfigTarget(string Id, string Name, string? TargetId = null,
    string? AccountContext = null, string? ProviderTargetId = null, string? Icon = null,
    string? Origin = null, bool? IsApiKey = null, bool? HasKey = null, int? AcpVersion = null,
    OpenAiCompatibleConfig? Api = null);

/// <summary>
/// Opaque identity of the exact descriptor and the launch values of the variables it declares. Inherited variables
/// (SSH_AUTH_SOCK, TERM_SESSION_ID…) change between logins and terminals, so they aren't part of it.
/// </summary>
public static class ConfigTargetIdentity
{
    private static volatile Func<IReadOnlyDictionary<string, string>>? _ambientOverlay;

    public static void BindAmbientEnvironment(Func<IReadOnlyDictionary<string, string>>? overlay) =>
        _ambientOverlay = overlay;

    public static StringComparer EnvironmentComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static IReadOnlyDictionary<string, string> EnvironmentOf(AgentDescriptor descriptor)
    {
        var values = new Dictionary<string, string>(EnvironmentComparer);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            values[(string)entry.Key] = (string)entry.Value!;
        if (_ambientOverlay?.Invoke() is { Count: > 0 } overlay)
        {
            foreach (var (key, value) in overlay)
            {
                if (string.Equals(key, "PATH", StringComparison.OrdinalIgnoreCase))
                {
                    var current = values.TryGetValue(key, out var existing) ? existing : "";
                    values[key] = MergePath(value, current);
                }
                else if (!values.ContainsKey(key) && value is not null)
                {
                    values[key] = value;
                }
            }
        }
        foreach (var (key, value) in descriptor.Env ?? new Dictionary<string, string>()) values[key] = value;
        return values;
    }

    private static string MergePath(string preferred, string ambient)
    {
        var seen = new HashSet<string>(EnvironmentComparer);
        var parts = new List<string>();
        foreach (var raw in (preferred + Path.PathSeparator + ambient).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = raw.Trim();
            if (trimmed.Length > 0 && seen.Add(trimmed))
                parts.Add(trimmed);
        }
        return string.Join(Path.PathSeparator, parts);
    }

    public static string Of(AgentDescriptor descriptor, IReadOnlyDictionary<string, string> effectiveEnvironment)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write("assembly-composer-target-v1");
        writer.Write(descriptor.Id);
        writer.Write(descriptor.Command);
        writer.Write(descriptor.Args.Count);
        foreach (var arg in descriptor.Args) writer.Write(arg);
        writer.Write(descriptor.Air?.Count ?? 0);
        foreach (var air in descriptor.Air ?? []) writer.Write(air);
        var declared = descriptor.DeclaredEnv ?? new Dictionary<string, string>();
        var canonical = new Dictionary<string, string>(EnvironmentComparer);
        foreach (var (key, value) in effectiveEnvironment)
            if (declared.ContainsKey(key)) canonical[key] = value;
        writer.Write(canonical.Count);
        foreach (var (key, value) in canonical.OrderBy(x => x.Key, EnvironmentComparer))
        {
            writer.Write(OperatingSystem.IsWindows() ? key.ToUpperInvariant() : key);
            writer.Write(value);
        }
        // Preserve the frozen C3 target-id vector for built-in descriptors that set none of these fields.
        if (descriptor.Origin is not null || descriptor.ProtocolVersion is not null
            || descriptor.KeyRevision is not null || descriptor.Api is not null)
        {
            writer.Write("assembly-composer-target-custom-v1");
            writer.Write(descriptor.Origin ?? "");
            writer.Write(descriptor.ProtocolVersion ?? 0);
            writer.Write(descriptor.KeyRevision ?? "");
            if (descriptor.Api is { } api)
            {
                writer.Write(true);
                writer.Write(api.Preset ?? "");
                writer.Write(api.BaseUrl);
                writer.Write(api.DefaultModel ?? "");
                writer.Write(api.RequiresKey);
                writer.Write(api.Models.Count);
                foreach (var model in api.Models) writer.Write(model);
            }
            else
            {
                writer.Write(false);
            }
        }
        writer.Flush();
        return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray()));
    }

    /// <summary>Validates the current explicit configuration against an already-captured environment.</summary>
    public static void Validate(IAgentLauncher launcher, AgentDescriptor descriptor,
        IReadOnlyDictionary<string, string> effectiveEnvironment)
    {
        var current = RequireSameConfiguration(launcher, descriptor, effectiveEnvironment);
        if (current.Invalid() is not null)
            throw new CallFailed("The selected agent configuration changed. Select it again.");
    }

    /// <summary>Checks exact captured configuration identity without treating observation as permission to launch.</summary>
    public static AgentDescriptor RequireSameConfiguration(IAgentLauncher launcher, AgentDescriptor descriptor,
        IReadOnlyDictionary<string, string> effectiveEnvironment)
    {
        var current = launcher.Agents.FirstOrDefault(agent => agent.Id == descriptor.Id);
        if (current is null || current.Cli != descriptor.Cli
            || current.VendorFamily != descriptor.VendorFamily
            || current.Origin != descriptor.Origin
            || current.ProtocolVersion != descriptor.ProtocolVersion
            || current.KeyRevision != descriptor.KeyRevision
            || !SameApi(current.Api, descriptor.Api)
            // A configured descriptor declares its Env, as Capture and SameDeclaredEnvironment read it.
            || Of(current with { DeclaredEnv = current.Env }, effectiveEnvironment) != Of(descriptor, effectiveEnvironment)
            || !SameDeclaredEnvironment(current.Env, descriptor.DeclaredEnv))
            throw new CallFailed("The selected agent configuration changed. Select it again.");
        return current;
    }

    private static bool SameApi(OpenAiCompatibleConfig? current, OpenAiCompatibleConfig? captured)
    {
        if (current is null && captured is null) return true;
        if (current is null || captured is null) return false;
        return current.BaseUrl == captured.BaseUrl
            && current.DefaultModel == captured.DefaultModel
            && current.Preset == captured.Preset
            && current.RequiresKey == captured.RequiresKey
            && current.Models.SequenceEqual(captured.Models, StringComparer.Ordinal);
    }

    private static bool SameDeclaredEnvironment(IReadOnlyDictionary<string, string>? current,
        IReadOnlyDictionary<string, string>? captured)
    {
        if ((current?.Count ?? 0) != (captured?.Count ?? 0)) return false;
        var expected = (captured ?? new Dictionary<string, string>()).ToDictionary(
            pair => pair.Key, pair => pair.Value, EnvironmentComparer);
        return current is null || current.All(pair => expected.TryGetValue(pair.Key, out var value) && value == pair.Value);
    }

    public static (AgentDescriptor Descriptor, IReadOnlyDictionary<string, string> Environment, string TargetId) Capture(IAgentLauncher launcher, string agent, string? expected = null)
    {
        var descriptor = launcher.Agents.FirstOrDefault(x => x.Id == agent) ?? throw new CallFailed("This machine no longer has the selected agent.");
        // Freeze descriptor collections too: a captured launch must not observe a caller mutating a list later.
        descriptor = descriptor with
        {
            Args = descriptor.Args.ToArray(),
            Air = descriptor.Air?.ToArray(),
            CliArgs = descriptor.CliArgs?.ToArray(),
            Api = descriptor.Api is null ? null : descriptor.Api with { Models = descriptor.Api.Models.ToArray() },
            DeclaredEnv = descriptor.Env,
            Env = descriptor.Env?.ToDictionary(x => x.Key, x => x.Value, EnvironmentComparer)
        };
        var environment = EnvironmentOf(descriptor);
        var target = Of(descriptor, environment);
        if (expected is not null && expected != target) throw new CallFailed("The selected agent configuration changed. Select it again.");
        return (descriptor, environment, target);
    }
}
