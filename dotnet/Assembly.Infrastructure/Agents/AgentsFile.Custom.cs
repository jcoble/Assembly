using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Features.Agents;
using Assembly.Infrastructure.Agents.OpenAi;

namespace Assembly.Infrastructure.Agents;

public sealed partial class AgentsFile
{
    internal const string OpenAiCommandSentinel = "openai-compatible";

    internal sealed record RemovedCustomProvider(string Revision, bool WasOpenAi);

    internal static bool IsValidSlug(string? id) =>
        !string.IsNullOrEmpty(id) && SlugPattern().IsMatch(id);

    internal void ValidateAdd(
        string id,
        string name,
        string origin,
        string? command,
        IReadOnlyList<string>? args,
        IReadOnlyDictionary<string, string>? env,
        OpenAiCompatibleConfig? api)
    {
        RequireOwner();
        var normalizedId = ValidateNewId(id);
        _ = ValidateName(name);
        var normalizedOrigin = ValidateOrigin(origin);
        ValidateEnvironment(env);
        if (normalizedOrigin == "openai")
            _ = ValidateAndNormalizeApi(api);
        else
            _ = ValidateCustomCommand(command, args);

        using var held = TakeLock();
        var (_, current) = ReadCurrent();
        if (current.Agents.Any(existing => string.Equals(existing.Id, normalizedId, StringComparison.OrdinalIgnoreCase)))
            throw new CallFailed($"A provider with ID '{normalizedId}' already exists.", "provider_exists");
    }

    internal AgentDescriptor ValidateUpdate(
        string provider,
        string expectedRevision,
        string? name,
        string? command,
        IReadOnlyList<string>? args,
        IReadOnlyDictionary<string, string>? env,
        OpenAiCompatibleConfig? api)
    {
        RequireOwner();
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(expectedRevision))
            throw Refusal("bad_args");
        if (env is not null) ValidateEnvironment(env);
        if (name is not null) _ = ValidateName(name);

        using var held = TakeLock();
        var (_, current) = ReadCurrent();
        if (expectedRevision != current.Revision) throw Refusal("runtime_settings_conflict");
        var agent = Selected(current, provider);
        if (!agent.IsCustom || AccountContext.IsBuiltInProviderId(agent.Id))
            throw new CallFailed("Built-in providers cannot be modified with custom provider update.", "provider_builtin_protected");
        if (agent.IsOpenAi)
        {
            if (api is not null) _ = ValidateAndNormalizeApi(api);
        }
        else
        {
            _ = ValidateCustomCommand(command ?? agent.Command, args ?? agent.Args);
        }
        return agent;
    }

    internal ProviderRuntimeReply Add(
        string id,
        string name,
        string origin,
        string? command,
        IReadOnlyList<string>? args,
        IReadOnlyDictionary<string, string>? env,
        string? cli,
        int? protocolVersion,
        OpenAiCompatibleConfig? api,
        string? keyRevision = null,
        CancellationToken ct = default)
    {
        RequireOwner();
        ct.ThrowIfCancellationRequested();
        var normalizedId = ValidateNewId(id);
        var normalizedName = ValidateName(name);
        var normalizedOrigin = ValidateOrigin(origin);
        ValidateEnvironment(env);

        ProviderRuntimeReply reply;
        string revision;
        bool changed;
        using (TakeLock())
        {
            var (document, current) = ReadCurrent();
            if (current.Agents.Any(existing => string.Equals(existing.Id, normalizedId, StringComparison.OrdinalIgnoreCase)))
                throw new CallFailed($"A provider with ID '{normalizedId}' already exists.", "provider_exists");

            var entry = new JsonObject
            {
                ["id"] = normalizedId,
                ["name"] = normalizedName,
                ["origin"] = normalizedOrigin
            };

            if (normalizedOrigin == "openai")
            {
                var cleanApi = ValidateAndNormalizeApi(api);
                entry["command"] = OpenAiCommandSentinel;
                entry["args"] = new JsonArray();
                entry["api"] = BuildApiNode(cleanApi);
                entry["protocolVersion"] = 2;
                if (!string.IsNullOrEmpty(keyRevision)) entry["keyRevision"] = keyRevision;
            }
            else
            {
                var cleanArgs = ValidateCustomCommand(command, args);
                entry["command"] = command!.Trim();
                entry["args"] = BuildStringArray(cleanArgs);
                if (!string.IsNullOrWhiteSpace(cli)) entry["cli"] = cli.Trim();
                if (protocolVersion is 1 or 2) entry["protocolVersion"] = protocolVersion.Value;
            }

            if (env is { Count: > 0 }) entry["env"] = BuildEnvNode(env);

            document.Add((JsonNode)entry);
            var bytes = Encoding.UTF8.GetBytes(document.ToJsonString());
            var replacement = Parse(bytes);
            reply = Reply(Selected(replacement, normalizedId), replacement.Revision);
            ct.ThrowIfCancellationRequested();
            Publish(bytes, ct);
            changed = SetSnapshot(replacement);
            revision = replacement.Revision;
        }
        if (changed) NotifyReloaded(revision);
        return reply;
    }

    internal ProviderRuntimeReply Update(
        string provider,
        string expectedRevision,
        string? name,
        string? command,
        IReadOnlyList<string>? args,
        IReadOnlyDictionary<string, string>? env,
        string? cli,
        int? protocolVersion,
        OpenAiCompatibleConfig? api,
        string? newKeyRevision = null,
        bool clearKeyRevision = false,
        CancellationToken ct = default)
    {
        RequireOwner();
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(expectedRevision))
            throw Refusal("bad_args");
        if (env is not null) ValidateEnvironment(env);

        ProviderRuntimeReply reply;
        string revision;
        bool changed;
        using (TakeLock())
        {
            var (document, current) = ReadCurrent();
            if (expectedRevision != current.Revision) throw Refusal("runtime_settings_conflict");
            var agent = Selected(current, provider);
            if (!agent.IsCustom || AccountContext.IsBuiltInProviderId(agent.Id))
                throw new CallFailed("Built-in providers cannot be modified with custom provider update.", "provider_builtin_protected");

            var entry = document.OfType<JsonObject>().Single(node => node["id"]?.GetValue<string>() == provider);
            if (name is not null) entry["name"] = ValidateName(name);

            if (agent.IsOpenAi)
            {
                if (api is not null)
                    entry["api"] = BuildApiNode(ValidateAndNormalizeApi(api));
                entry["command"] = OpenAiCommandSentinel;
                if (entry["args"] is not JsonArray) entry["args"] = new JsonArray();
                entry["protocolVersion"] = 2;
                if (clearKeyRevision) entry.Remove("keyRevision");
                else if (!string.IsNullOrEmpty(newKeyRevision)) entry["keyRevision"] = newKeyRevision;
            }
            else
            {
                var nextCommand = command ?? agent.Command;
                var nextArgs = args ?? agent.Args;
                var cleanArgs = ValidateCustomCommand(nextCommand, nextArgs);
                if (command is not null) entry["command"] = nextCommand.Trim();
                if (args is not null) entry["args"] = BuildStringArray(cleanArgs);
                if (cli is not null)
                {
                    if (string.IsNullOrWhiteSpace(cli)) entry.Remove("cli");
                    else entry["cli"] = cli.Trim();
                }
                if (protocolVersion is 1 or 2) entry["protocolVersion"] = protocolVersion.Value;
            }

            if (env is not null)
            {
                if (env.Count == 0) entry.Remove("env");
                else entry["env"] = BuildEnvNode(env);
            }

            var bytes = Encoding.UTF8.GetBytes(document.ToJsonString());
            var replacement = Parse(bytes);
            reply = Reply(Selected(replacement, provider), replacement.Revision);
            ct.ThrowIfCancellationRequested();
            Publish(bytes, ct);
            changed = SetSnapshot(replacement);
            revision = replacement.Revision;
        }
        if (changed) NotifyReloaded(revision);
        return reply;
    }

    internal RemovedCustomProvider Remove(string provider, string expectedRevision, CancellationToken ct = default)
    {
        RequireOwner();
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(expectedRevision))
            throw Refusal("bad_args");

        string revision;
        bool wasOpenAi;
        bool changed;
        using (TakeLock())
        {
            var (document, current) = ReadCurrent();
            if (expectedRevision != current.Revision) throw Refusal("runtime_settings_conflict");
            var agent = Selected(current, provider);
            if (!agent.IsCustom || AccountContext.IsBuiltInProviderId(agent.Id))
                throw new CallFailed("Built-in providers cannot be removed.", "provider_builtin_protected");

            var index = -1;
            for (var i = 0; i < document.Count; i++)
            {
                if (document[i] is JsonObject obj && obj["id"]?.GetValue<string>() == provider)
                {
                    index = i;
                    break;
                }
            }
            if (index < 0) throw Refusal("not_found");
            document.RemoveAt(index);

            var bytes = Encoding.UTF8.GetBytes(document.ToJsonString());
            var replacement = Parse(bytes);
            ct.ThrowIfCancellationRequested();
            Publish(bytes, ct);
            changed = SetSnapshot(replacement);
            revision = replacement.Revision;
            wasOpenAi = agent.IsOpenAi;
        }
        if (changed) NotifyReloaded(revision);
        return new RemovedCustomProvider(revision, wasOpenAi);
    }

    internal string SetKeyRevision(string provider, string? keyRevision, CancellationToken ct = default)
    {
        RequireOwner();
        ct.ThrowIfCancellationRequested();
        string revision;
        bool changed;
        using (TakeLock())
        {
            var (document, current) = ReadCurrent();
            var agent = Selected(current, provider);
            if (!agent.IsOpenAi)
                throw new CallFailed("API keys are only supported for OpenAI-compatible providers.", "provider_not_api_key");
            var entry = document.OfType<JsonObject>().Single(node => node["id"]?.GetValue<string>() == provider);
            if (string.IsNullOrEmpty(keyRevision)) entry.Remove("keyRevision");
            else entry["keyRevision"] = keyRevision;

            var bytes = Encoding.UTF8.GetBytes(document.ToJsonString());
            var replacement = Parse(bytes);
            ct.ThrowIfCancellationRequested();
            Publish(bytes, ct);
            changed = SetSnapshot(replacement);
            revision = replacement.Revision;
        }
        if (changed) NotifyReloaded(revision);
        return revision;
    }

    internal AgentDescriptor RequireDescriptor(string provider)
    {
        RequireOwner();
        var snapshot = Volatile.Read(ref _snapshot);
        return Selected(snapshot, provider);
    }

    private static string ValidateNewId(string? id)
    {
        var trimmed = id?.Trim();
        if (!IsValidSlug(trimmed))
            throw new CallFailed("Provider ID must use lowercase letters, digits, hyphens, or underscores (1-64 chars).", "provider_id_invalid");
        if (AccountContext.IsBuiltInProviderId(trimmed))
            throw new CallFailed("Built-in provider IDs are reserved.", "provider_builtin_protected");
        return trimmed!;
    }

    private static string ValidateName(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 100 || trimmed.IndexOfAny(['\0', '\r', '\n']) >= 0)
            throw new CallFailed("Provider display name is invalid.", "bad_args");
        return trimmed;
    }

    private static string ValidateOrigin(string? origin) => origin?.Trim() switch
    {
        "custom" => "custom",
        "openai" => "openai",
        _ => throw new CallFailed("Provider origin must be 'custom' or 'openai'.", "bad_args")
    };

    private static IReadOnlyList<string> ValidateCustomCommand(string? command, IReadOnlyList<string>? args)
    {
        var list = args ?? [];
        if (!AccountContext.IsSafeCustomExecutable(command, list))
            throw new CallFailed("The custom ACP command or arguments are not allowed.", "provider_command_unsafe");
        return list;
    }

    private static void ValidateEnvironment(IReadOnlyDictionary<string, string>? env)
    {
        if (env is null) return;
        foreach (var (key, value) in env)
        {
            if (string.IsNullOrWhiteSpace(key) || value is null
                || key.IndexOfAny(['\0', '\r', '\n', '=']) >= 0
                || value.IndexOfAny(['\0', '\r', '\n']) >= 0)
                throw new CallFailed("Environment variable names and values must be valid single-line strings.", "bad_args");
        }
    }

    private static OpenAiCompatibleConfig ValidateAndNormalizeApi(OpenAiCompatibleConfig? api)
    {
        if (api is null)
            throw new CallFailed("OpenAI-compatible API configuration is required.", "bad_args");
        var normalizedUrl = OpenAiEndpointClient.NormalizeBaseUrl(api.BaseUrl);
        var models = (api.Models ?? [])
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var defaultModel = string.IsNullOrWhiteSpace(api.DefaultModel) ? models.FirstOrDefault() : api.DefaultModel.Trim();
        var preset = string.IsNullOrWhiteSpace(api.Preset) ? null : api.Preset.Trim();
        return new OpenAiCompatibleConfig(normalizedUrl, models, defaultModel, preset, api.RequiresKey);
    }

    private static JsonObject BuildApiNode(OpenAiCompatibleConfig api)
    {
        var node = new JsonObject
        {
            ["baseUrl"] = api.BaseUrl,
            ["models"] = BuildStringArray(api.Models),
            ["requiresKey"] = api.RequiresKey
        };
        if (!string.IsNullOrEmpty(api.DefaultModel)) node["defaultModel"] = api.DefaultModel;
        if (!string.IsNullOrEmpty(api.Preset)) node["preset"] = api.Preset;
        return node;
    }

    private static JsonArray BuildStringArray(IReadOnlyList<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values) array.Add((JsonNode?)JsonValue.Create(value));
        return array;
    }

    private static JsonObject BuildEnvNode(IReadOnlyDictionary<string, string> env)
    {
        var node = new JsonObject();
        foreach (var (key, value) in env) node[key] = value;
        return node;
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,63}$")]
    private static partial Regex SlugPattern();
}
