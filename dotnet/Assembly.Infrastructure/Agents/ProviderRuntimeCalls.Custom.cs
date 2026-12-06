using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Features.Agents;
using Assembly.Infrastructure.Agents.OpenAi;

namespace Assembly.Infrastructure.Agents;

internal sealed partial class ProviderRuntimeCalls
{
    private void RegisterCustomCalls(ICallRegistry calls)
    {
        var json = ProviderRuntimeJson.Default;
        calls.Read("providers", "probe", json.ProviderProbeArgs, json.ProviderProbeReply, ProbeAsync);
        calls.Read("providers", "discoverModels", json.ProviderDiscoverModelsArgs, json.ProviderDiscoverModelsReply, DiscoverModelsAsync);
        calls.Write("providers", "add", json.ProviderAddArgs, json.ProviderRuntimeReply,
            async (args, call) =>
            {
                var reply = await AddAsync(args, call);
                return _ => reply;
            }, order: args => $"providers/custom/{args?.Machine?.Length ?? 0}:{args?.Machine}");
        calls.Write("providers", "update", json.ProviderUpdateArgs, json.ProviderRuntimeReply,
            async (args, call) =>
            {
                var reply = await UpdateAsync(args, call);
                return _ => reply;
            }, order: args => $"providers/custom/{args?.Machine?.Length ?? 0}:{args?.Machine}/{args?.Provider}");
        calls.Write("providers", "remove", json.ProviderRemoveArgs, json.ProviderRemoveReply,
            async (args, call) =>
            {
                var reply = await RemoveAsync(args, call);
                return _ => reply;
            }, order: args => $"providers/custom/{args?.Machine?.Length ?? 0}:{args?.Machine}/{args?.Provider}");
        calls.Write("providers", "setKey", json.ProviderSetKeyArgs, json.ProviderSetKeyReply,
            async (args, call) =>
            {
                var reply = await SetKeyAsync(args, call);
                return _ => reply;
            }, order: args => $"providers/custom/{args?.Machine?.Length ?? 0}:{args?.Machine}/{args?.Provider}");
    }

    internal async Task<ProviderProbeReply> ProbeAsync(ProviderProbeArgs args, CallContext call)
    {
        RequireCaller(call);
        if (args is null || string.IsNullOrEmpty(args.Machine) || string.IsNullOrWhiteSpace(args.Command))
            throw Refusal("bad_args");
        if (args.Machine == localMachine)
        {
            var folder = probeFolder ?? Path.Combine(Path.GetTempPath(), "assembly-provider-probe");
            return await ProviderProbeRunner.ProbeAsync(
                args.Command, args.Args, args.Env, folder, time ?? TimeProvider.System, call.Cancellation);
        }
        if (forward is null) throw Refusal("wrong_machine");
        var value = await forward.CallAsync(args.Machine, "providers", "probe",
            JsonSerializer.SerializeToElement(args, ProviderRuntimeJson.Default.ProviderProbeArgs), false, call.Cancellation);
        return DeserializeOrRefuse(value, ProviderRuntimeJson.Default.ProviderProbeReply);
    }

    internal async Task<ProviderRuntimeReply> AddAsync(ProviderAddArgs args, CallContext call)
    {
        RequireCaller(call);
        if (args is null || string.IsNullOrEmpty(args.Machine) || string.IsNullOrWhiteSpace(args.Id)
            || string.IsNullOrWhiteSpace(args.Name) || string.IsNullOrWhiteSpace(args.Origin))
            throw Refusal("bad_args");
        if (args.Machine == localMachine)
        {
            var localStore = LocalStore();
            var normalizedId = args.Id.Trim();
            var isOpenAi = string.Equals(args.Origin.Trim(), "openai", StringComparison.Ordinal);
            var hasInitialKey = isOpenAi && !string.IsNullOrWhiteSpace(args.ApiKey);
            string? keyRevision = null;
            byte[]? priorSecret = null;
            var wroteSecret = false;
            try
            {
                if (hasInitialKey)
                {
                    localStore.ValidateAdd(args.Id, args.Name, args.Origin, args.Command, args.Args, args.Env, args.Api);
                    if (secrets is null)
                        throw new CallFailed("Secret store is unavailable.", "secret_store_unavailable");
                    priorSecret = await secrets.GetAsync(OpenAiAcpLink.SecretService, normalizedId, call.Cancellation);
                    await StoreSecretAsync(normalizedId, args.ApiKey!.Trim(), call.Cancellation);
                    wroteSecret = true;
                    keyRevision = Guid.NewGuid().ToString("N");
                }
                ProviderRuntimeReply reply;
                try
                {
                    reply = localStore.Add(
                        args.Id, args.Name, args.Origin, args.Command, args.Args, args.Env,
                        args.Cli, args.ProtocolVersion, args.Api, keyRevision, call.Cancellation);
                }
                catch (Exception error)
                {
                    if (wroteSecret && secrets is not null)
                    {
                        try
                        {
                            if (priorSecret is not null)
                                await secrets.PutAsync(OpenAiAcpLink.SecretService, normalizedId, priorSecret, CancellationToken.None);
                            else if (error is not CallFailed { Reason: "provider_exists" })
                                await secrets.DeleteAsync(OpenAiAcpLink.SecretService, normalizedId, CancellationToken.None);
                        }
                        catch (Exception) { }
                    }
                    throw;
                }
                if (adapters is not null)
                    await adapters.InvalidateAndStopAsync(reply.Provider, CancellationToken.None);
                return reply;
            }
            finally
            {
                if (priorSecret is not null) CryptographicOperations.ZeroMemory(priorSecret);
            }
        }
        if (forward is null) throw Refusal("wrong_machine");
        var value = await forward.CallAsync(args.Machine, "providers", "add",
            JsonSerializer.SerializeToElement(args, ProviderRuntimeJson.Default.ProviderAddArgs), false, call.Cancellation);
        return Reply(value, args.Machine, args.Id.Trim());
    }

    internal async Task<ProviderRuntimeReply> UpdateAsync(ProviderUpdateArgs args, CallContext call)
    {
        RequireCaller(call);
        if (args is null || string.IsNullOrEmpty(args.Machine) || string.IsNullOrEmpty(args.Provider)
            || string.IsNullOrEmpty(args.ExpectedRevision))
            throw Refusal("bad_args");
        if (args.Machine == localMachine)
        {
            var localStore = LocalStore();
            var existing = localStore.ValidateUpdate(
                args.Provider, args.ExpectedRevision, args.Name, args.Command, args.Args, args.Env, args.Api);

            string? nextKeyRev = null;
            var settingNewKey = existing.IsOpenAi && !args.ClearKey && !string.IsNullOrWhiteSpace(args.ApiKey);
            byte[]? priorSecret = null;
            var wroteSecret = false;
            try
            {
                if (settingNewKey)
                {
                    if (secrets is null)
                        throw new CallFailed("Secret store is unavailable.", "secret_store_unavailable");
                    priorSecret = await secrets.GetAsync(OpenAiAcpLink.SecretService, args.Provider, call.Cancellation);
                    await StoreSecretAsync(args.Provider, args.ApiKey!.Trim(), call.Cancellation);
                    wroteSecret = true;
                    nextKeyRev = Guid.NewGuid().ToString("N");
                }

                ProviderRuntimeReply reply;
                try
                {
                    reply = localStore.Update(
                        args.Provider, args.ExpectedRevision, args.Name, args.Command, args.Args, args.Env,
                        args.Cli, args.ProtocolVersion, args.Api, nextKeyRev, args.ClearKey && existing.IsOpenAi, call.Cancellation);
                }
                catch
                {
                    if (wroteSecret && secrets is not null)
                    {
                        try
                        {
                            if (priorSecret is not null)
                                await secrets.PutAsync(OpenAiAcpLink.SecretService, args.Provider, priorSecret, CancellationToken.None);
                            else
                                await secrets.DeleteAsync(OpenAiAcpLink.SecretService, args.Provider, CancellationToken.None);
                        }
                        catch (Exception) { }
                    }
                    throw;
                }

                if (args.ClearKey && existing.IsOpenAi && secrets is not null)
                    await secrets.DeleteAsync(OpenAiAcpLink.SecretService, args.Provider, CancellationToken.None);
                if (adapters is not null)
                    await adapters.InvalidateAndStopAsync(args.Provider, CancellationToken.None);
                if (reply.IsApiKey == true && secrets is not null)
                    reply = reply with { HasKey = await HasStoredSecretAsync(args.Provider, call.Cancellation) };
                return reply;
            }
            finally
            {
                if (priorSecret is not null) CryptographicOperations.ZeroMemory(priorSecret);
            }
        }
        if (forward is null) throw Refusal("wrong_machine");
        var value = await forward.CallAsync(args.Machine, "providers", "update",
            JsonSerializer.SerializeToElement(args, ProviderRuntimeJson.Default.ProviderUpdateArgs), false, call.Cancellation);
        return Reply(value, args.Machine, args.Provider);
    }

    internal async Task<ProviderRemoveReply> RemoveAsync(ProviderRemoveArgs args, CallContext call)
    {
        RequireCaller(call);
        if (args is null || string.IsNullOrEmpty(args.Machine) || string.IsNullOrEmpty(args.Provider)
            || string.IsNullOrEmpty(args.ExpectedRevision))
            throw Refusal("bad_args");
        if (args.Machine == localMachine)
        {
            var removed = LocalStore().Remove(args.Provider, args.ExpectedRevision, call.Cancellation);
            if (adapters is not null)
                await adapters.InvalidateAndStopAsync(args.Provider, CancellationToken.None);
            if (removed.WasOpenAi)
            {
                if (secrets is not null)
                {
                    try { await secrets.DeleteAsync(OpenAiAcpLink.SecretService, args.Provider, CancellationToken.None); }
                    catch (CallFailed) { }
                }
                openAiSessions?.DeleteForProvider(args.Provider);
            }
            return new ProviderRemoveReply(localMachine, args.Provider, removed.Revision, true);
        }
        if (forward is null) throw Refusal("wrong_machine");
        var value = await forward.CallAsync(args.Machine, "providers", "remove",
            JsonSerializer.SerializeToElement(args, ProviderRuntimeJson.Default.ProviderRemoveArgs), false, call.Cancellation);
        var reply = DeserializeOrRefuse(value, ProviderRuntimeJson.Default.ProviderRemoveReply);
        if (reply.Machine != args.Machine || reply.Provider != args.Provider) throw Refusal("wrong_machine");
        return reply;
    }

    internal async Task<ProviderSetKeyReply> SetKeyAsync(ProviderSetKeyArgs args, CallContext call)
    {
        RequireCaller(call);
        if (args is null || string.IsNullOrEmpty(args.Machine) || string.IsNullOrEmpty(args.Provider))
            throw Refusal("bad_args");
        if (args.Machine == localMachine)
        {
            var localStore = LocalStore();
            var existing = localStore.RequireDescriptor(args.Provider);
            if (!existing.IsOpenAi)
                throw new CallFailed("API keys are only supported for OpenAI-compatible providers.", "provider_not_api_key");
            if (secrets is null)
                throw new CallFailed("Secret store is unavailable.", "secret_store_unavailable");

            var hasKey = !string.IsNullOrWhiteSpace(args.Key);
            string revision;
            if (hasKey)
            {
                byte[]? priorSecret = await secrets.GetAsync(OpenAiAcpLink.SecretService, args.Provider, call.Cancellation);
                try
                {
                    await StoreSecretAsync(args.Provider, args.Key!.Trim(), call.Cancellation);
                    try
                    {
                        revision = localStore.SetKeyRevision(args.Provider, Guid.NewGuid().ToString("N"), call.Cancellation);
                    }
                    catch
                    {
                        try
                        {
                            if (priorSecret is not null)
                                await secrets.PutAsync(OpenAiAcpLink.SecretService, args.Provider, priorSecret, CancellationToken.None);
                            else
                                await secrets.DeleteAsync(OpenAiAcpLink.SecretService, args.Provider, CancellationToken.None);
                        }
                        catch (Exception) { }
                        throw;
                    }
                }
                finally
                {
                    if (priorSecret is not null) CryptographicOperations.ZeroMemory(priorSecret);
                }
            }
            else
            {
                revision = localStore.SetKeyRevision(args.Provider, null, call.Cancellation);
                await secrets.DeleteAsync(OpenAiAcpLink.SecretService, args.Provider, CancellationToken.None);
            }
            if (adapters is not null)
                await adapters.InvalidateAndStopAsync(args.Provider, CancellationToken.None);
            return new ProviderSetKeyReply(localMachine, args.Provider, revision, hasKey);
        }
        if (forward is null) throw Refusal("wrong_machine");
        var value = await forward.CallAsync(args.Machine, "providers", "setKey",
            JsonSerializer.SerializeToElement(args, ProviderRuntimeJson.Default.ProviderSetKeyArgs), false, call.Cancellation);
        var reply = DeserializeOrRefuse(value, ProviderRuntimeJson.Default.ProviderSetKeyReply);
        if (reply.Machine != args.Machine || reply.Provider != args.Provider) throw Refusal("wrong_machine");
        return reply;
    }

    internal async Task<ProviderDiscoverModelsReply> DiscoverModelsAsync(ProviderDiscoverModelsArgs args, CallContext call)
    {
        RequireCaller(call);
        if (args is null || string.IsNullOrEmpty(args.Machine) || string.IsNullOrWhiteSpace(args.BaseUrl))
            throw Refusal("bad_args");
        if (args.Machine == localMachine)
        {
            var normalized = OpenAiEndpointClient.NormalizeBaseUrl(args.BaseUrl);
            string? key = null;
            if (!string.IsNullOrWhiteSpace(args.ApiKey))
            {
                key = args.ApiKey.Trim();
            }
            else if (!string.IsNullOrWhiteSpace(args.ExistingProvider) && secrets is not null)
            {
                var bytes = await secrets.GetAsync(OpenAiAcpLink.SecretService, args.ExistingProvider.Trim(), call.Cancellation);
                if (bytes is not null)
                {
                    try { key = Encoding.UTF8.GetString(bytes).Trim(); }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                }
            }

            var client = new OpenAiEndpointClient(openAiHttp);
            try
            {
                var models = await client.DiscoverModelsAsync(normalized, key, time ?? TimeProvider.System, call.Cancellation);
                return new ProviderDiscoverModelsReply(models, normalized);
            }
            catch (OpenAiEndpointException error)
            {
                throw new CallFailed(error.Message, error.AuthRequired ? "auth_required" : "discover_failed");
            }
            finally
            {
                client.DisposeIfOwned();
            }
        }
        if (forward is null) throw Refusal("wrong_machine");
        var value = await forward.CallAsync(args.Machine, "providers", "discoverModels",
            JsonSerializer.SerializeToElement(args, ProviderRuntimeJson.Default.ProviderDiscoverModelsArgs), false, call.Cancellation);
        return DeserializeOrRefuse(value, ProviderRuntimeJson.Default.ProviderDiscoverModelsReply);
    }

    private async Task StoreSecretAsync(string provider, string key, CancellationToken ct)
    {
        if (secrets is null)
            throw new CallFailed("Secret store is unavailable.", "secret_store_unavailable");
        var bytes = Encoding.UTF8.GetBytes(key);
        try { await secrets.PutAsync(OpenAiAcpLink.SecretService, provider, bytes, ct); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private async Task<bool> HasStoredSecretAsync(string provider, CancellationToken ct)
    {
        if (secrets is null) return false;
        var bytes = await secrets.GetAsync(OpenAiAcpLink.SecretService, provider, ct);
        if (bytes is null) return false;
        try { return bytes.Length > 0 && !string.IsNullOrWhiteSpace(Encoding.UTF8.GetString(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static T DeserializeOrRefuse<T>(JsonElement value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        try
        {
            return value.Deserialize(typeInfo) ?? throw Refusal("configuration_unavailable");
        }
        catch (JsonException)
        {
            throw Refusal("configuration_unavailable");
        }
    }
}
