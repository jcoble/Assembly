using System.Text;
using System.Text.Json.Nodes;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;

namespace Assembly.Infrastructure.Agents;

public sealed partial class AgentsFile
{
    /// <summary>Ensures an initial valid empty JSON array exists at <paramref name="path"/> without touching an existing file.</summary>
    public static void EnsureEmptyFile(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        var parent = System.IO.Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        var canonicalParent = string.IsNullOrEmpty(parent) ? "" : CanonicalPath(parent);
        var canonical = string.IsNullOrEmpty(canonicalParent)
            ? full
            : System.IO.Path.Combine(canonicalParent, System.IO.Path.GetFileName(full));
        if (File.Exists(canonical)) return;
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var held = new FileStream(canonical + ".lock", options);
        if (!File.Exists(canonical)) File.WriteAllText(canonical, "[]\n", new UTF8Encoding(false));
    }

    /// <summary>
    /// Atomically upserts one built-in provider descriptor under <c>agents.json.lock</c>, preserving user <c>cli</c>
    /// (unless supplied), user non-installer <c>env</c> keys, and all <c>custom</c>/<c>openai</c> entries.
    /// </summary>
    public string UpsertBuiltin(AgentDescriptor descriptor, IReadOnlySet<string>? installerEnvKeys = null, bool preserveExistingCli = true, CancellationToken ct = default)
    {
        RequireOwner();
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(descriptor.Id) || !AccountContext.IsBuiltInProviderId(descriptor.Id))
            throw Refusal("bad_args");
        string revision;
        bool changed;
        using (TakeLock())
        {
            var (document, current) = File.Exists(Path) ? ReadCurrent() : (new JsonArray(), new Snapshot("", []));
            var existing = current.Agents.FirstOrDefault(agent => agent.Id == descriptor.Id);
            var mergedEnv = new JsonObject();
            if (existing?.Env is not null)
            {
                foreach (var (key, value) in existing.Env)
                {
                    if (installerEnvKeys is null || !installerEnvKeys.Contains(key))
                        mergedEnv[key] = value;
                }
            }
            if (descriptor.Env is not null)
            {
                foreach (var (key, value) in descriptor.Env)
                    mergedEnv[key] = value;
            }

            var node = new JsonObject
            {
                ["id"] = descriptor.Id,
                ["vendorFamily"] = descriptor.VendorFamily ?? descriptor.Id,
                ["name"] = descriptor.Name,
                ["command"] = descriptor.Command,
                ["args"] = BuildStringArray(descriptor.Args),
                ["env"] = mergedEnv
            };
            var cli = preserveExistingCli && !string.IsNullOrEmpty(existing?.Cli) ? existing.Cli : descriptor.Cli;
            if (!string.IsNullOrWhiteSpace(cli)) node["cli"] = cli;
            if (existing?.CliArgs is { Count: > 0 }) node["cliArgs"] = BuildStringArray(existing.CliArgs);
            if (existing?.ShadowHome is not null) node["shadowHome"] = existing.ShadowHome;

            var replaced = false;
            for (var i = 0; i < document.Count; i++)
            {
                if (document[i] is JsonObject obj && obj["id"]?.GetValue<string>() == descriptor.Id)
                {
                    document[i] = node;
                    replaced = true;
                    break;
                }
            }
            if (!replaced) document.Add((JsonNode)node);

            var bytes = Encoding.UTF8.GetBytes(document.ToJsonString() + "\n");
            var replacement = Parse(bytes);
            ct.ThrowIfCancellationRequested();
            Publish(bytes, ct);
            changed = SetSnapshot(replacement);
            revision = replacement.Revision;
        }
        if (changed) NotifyReloaded(revision);
        return revision;
    }

    /// <summary>
    /// Atomically removes one built-in provider entry from <c>agents.json</c> (preserving all other built-ins and
    /// <c>custom</c>/<c>openai</c> entries). Returns the updated revision.
    /// </summary>
    public string RemoveBuiltin(string providerId, CancellationToken ct = default)
    {
        RequireOwner();
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(providerId) || !AccountContext.IsBuiltInProviderId(providerId))
            throw Refusal("bad_args");
        string revision;
        bool changed;
        using (TakeLock())
        {
            if (!File.Exists(Path)) return Revision;
            var (document, current) = ReadCurrent();
            var removed = false;
            for (var i = document.Count - 1; i >= 0; i--)
            {
                if (document[i] is JsonObject obj && obj["id"]?.GetValue<string>() == providerId)
                {
                    var match = current.Agents.FirstOrDefault(a => a.Id == providerId);
                    if (match?.IsCustom == true) throw Refusal("provider_builtin_protected");
                    document.RemoveAt(i);
                    removed = true;
                }
            }
            if (!removed) return current.Revision;

            var bytes = Encoding.UTF8.GetBytes(document.ToJsonString() + "\n");
            var replacement = Parse(bytes);
            ct.ThrowIfCancellationRequested();
            Publish(bytes, ct);
            changed = SetSnapshot(replacement);
            revision = replacement.Revision;
        }
        if (changed) NotifyReloaded(revision);
        return revision;
    }

    /// <summary>Updates or clears the explicit <c>cli</c> field (and <c>command</c> for direct-CLI built-ins) atomically.</summary>
    public string SetBuiltinCli(string providerId, string? cliPath, CancellationToken ct = default)
    {
        RequireOwner();
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(providerId) || !AccountContext.IsBuiltInProviderId(providerId))
            throw Refusal("bad_args");
        string revision;
        bool changed;
        using (TakeLock())
        {
            if (!File.Exists(Path)) return Revision;
            var (document, current) = ReadCurrent();
            var obj = document.OfType<JsonObject>().FirstOrDefault(node => node["id"]?.GetValue<string>() == providerId);
            if (obj is null) return current.Revision;
            var descriptor = current.Agents.FirstOrDefault(agent => agent.Id == providerId);
            var vendorFamily = descriptor?.VendorFamily ?? obj["vendorFamily"]?.GetValue<string>() ?? providerId;
            var usesDirectCommand = AccountContext.UsesDirectCliCommand(vendorFamily);
            var normalizedCli = string.IsNullOrWhiteSpace(cliPath) ? null : cliPath;
            var existingCli = obj["cli"]?.GetValue<string>();
            var existingCommand = obj["command"]?.GetValue<string>();
            var targetCommand = usesDirectCommand
                ? normalizedCli ?? ResolveDefaultDirectCliCommand(descriptor, vendorFamily)
                : existingCommand;
            if (string.Equals(existingCli, normalizedCli, StringComparison.Ordinal) &&
                (!usesDirectCommand || string.Equals(existingCommand, targetCommand, StringComparison.Ordinal)))
                return current.Revision;
            if (normalizedCli is null) obj.Remove("cli");
            else obj["cli"] = normalizedCli;
            if (usesDirectCommand && !string.IsNullOrEmpty(targetCommand))
                obj["command"] = targetCommand;

            var bytes = Encoding.UTF8.GetBytes(document.ToJsonString() + "\n");
            var replacement = Parse(bytes);
            ct.ThrowIfCancellationRequested();
            Publish(bytes, ct);
            changed = SetSnapshot(replacement);
            revision = replacement.Revision;
        }
        if (changed) NotifyReloaded(revision);
        return revision;
    }

    private static string ResolveDefaultDirectCliCommand(AgentDescriptor? descriptor, string? vendorFamily)
    {
        var fallback = AccountContext.DefaultCliExecutable(vendorFamily) ?? descriptor?.Command ?? "";
        if (string.IsNullOrEmpty(fallback)) return "";
        var probe = descriptor ?? new AgentDescriptor(vendorFamily ?? "", vendorFamily ?? "", fallback, ["acp"], null, VendorFamily: vendorFamily);
        var env = ConfigTargetIdentity.EnvironmentOf(probe);
        if (Updates.CliCommand.Resolve(fallback, fallback, env) is { } resolved)
            return resolved;
        if (env.TryGetValue(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME", out var userHome) &&
            !string.IsNullOrWhiteSpace(userHome) && System.IO.Path.IsPathFullyQualified(userHome))
        {
            var localCandidate = System.IO.Path.Combine(userHome, ".local", "bin", fallback);
            if (Updates.CliCommand.Resolve(localCandidate, fallback, env) is { } resolvedLocal)
                return resolvedLocal;
        }
        return fallback;
    }
}
