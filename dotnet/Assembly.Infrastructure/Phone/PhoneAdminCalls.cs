using System.Text.Json;
using System.Text.Json.Serialization;
using Assembly.Application.Common.Calls;

namespace Assembly.Infrastructure.Phone;

/// <summary>
/// Owner-only WebSocket RPCs (<c>phone/pairing</c>, <c>phone/devices</c>, <c>phone/revoke</c>) for pairing and
/// revoking mobile devices locally or on a connected remote machine.
/// </summary>
internal sealed class PhoneAdminCalls(
    PhoneDevices devices,
    PhonePairing pairing,
    Func<string?> publicUrl,
    string localEngineMachine,
    Func<string, string, JsonElement, CancellationToken, Task<JsonElement>>? forward = null) : IFeature
{
    public const string Feature = "phone";

    public void Register(ICallRegistry calls)
    {
        calls.Write(Feature, "pairing", PhoneAdminJson.Default.PhonePairingArgs, PhoneAdminJson.Default.PhonePairingResult,
            async (args, call) =>
            {
                RequireOwner(call);
                if (IsRemote(args.Machine))
                {
                    var forwarded = JsonSerializer.SerializeToElement(
                        args with { Machine = null }, PhoneAdminJson.Default.PhonePairingArgs);
                    var reply = await ForwardAsync(args.Machine!, "pairing", forwarded, call.Cancellation);
                    var result = reply.Deserialize(PhoneAdminJson.Default.PhonePairingResult)
                        ?? throw new CallFailed("Remote machine returned an invalid pairing response.");
                    return _ => result;
                }
                var url = publicUrl();
                if (string.IsNullOrWhiteSpace(url)) throw new CallFailed(PhoneConfig.NotSetUpError);
                var name = args.MachineName?.Trim();
                if (string.IsNullOrEmpty(name)) throw new CallBadArguments("phone/pairing needs a machineName");
                var named = devices.NameMachine(name);
                var (code, expiresAt) = pairing.Issue();
                var issued = new PhonePairingResult(url.TrimEnd('/'), named.Name, code, expiresAt);
                return _ => issued;
            });

        calls.Read(Feature, "devices", PhoneAdminJson.Default.PhoneDevicesArgs, PhoneAdminJson.Default.PhoneDevicesResult,
            async (args, call) =>
            {
                RequireOwner(call);
                if (IsRemote(args.Machine))
                {
                    var forwarded = JsonSerializer.SerializeToElement(
                        new PhoneDevicesArgs(null), PhoneAdminJson.Default.PhoneDevicesArgs);
                    var reply = await ForwardAsync(args.Machine!, "devices", forwarded, call.Cancellation);
                    return reply.Deserialize(PhoneAdminJson.Default.PhoneDevicesResult)
                        ?? throw new CallFailed("Remote machine returned an invalid devices response.");
                }
                var list = devices.All()
                    .Select(device => new PhoneDeviceDto(device.Id, device.Name, device.CreatedMs, device.LastSeenMs))
                    .ToArray();
                return new PhoneDevicesResult(list);
            });

        calls.Write(Feature, "revoke", PhoneAdminJson.Default.PhoneRevokeArgs, PhoneAdminJson.Default.PhoneRevokeResult,
            async (args, call) =>
            {
                RequireOwner(call);
                if (string.IsNullOrWhiteSpace(args.DeviceId)) throw new CallBadArguments("phone/revoke needs a deviceId");
                if (IsRemote(args.Machine))
                {
                    var forwarded = JsonSerializer.SerializeToElement(
                        args with { Machine = null }, PhoneAdminJson.Default.PhoneRevokeArgs);
                    var reply = await ForwardAsync(args.Machine!, "revoke", forwarded, call.Cancellation);
                    var result = reply.Deserialize(PhoneAdminJson.Default.PhoneRevokeResult)
                        ?? throw new CallFailed("Remote machine returned an invalid revoke response.");
                    return _ => result;
                }
                var revoked = devices.Revoke(args.DeviceId);
                return _ => new PhoneRevokeResult(revoked);
            });
    }

    private static void RequireOwner(CallContext call)
    {
        if (call.Peer is not OwnerPeer) throw new CallFailed("Only the authenticated owner can manage paired phones.", "forbidden");
    }

    private bool IsRemote(string? machine) =>
        !string.IsNullOrWhiteSpace(machine) &&
        !string.Equals(machine, "local", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(machine, localEngineMachine, StringComparison.Ordinal);

    private Task<JsonElement> ForwardAsync(string machine, string method, JsonElement args, CancellationToken ct) =>
        forward is not null
            ? forward(machine, method, args, ct)
            : throw new KeyNotFoundException($"Unknown remote machine {machine}");
}

internal sealed record PhonePairingArgs(string? MachineName = null, string? Machine = null);
internal sealed record PhonePairingResult(string Url, string MachineName, string Code, long ExpiresAt);
internal sealed record PhoneDevicesArgs(string? Machine = null);
internal sealed record PhoneDeviceDto(string Id, string Name, long CreatedAt, long? LastSeenAt);
internal sealed record PhoneDevicesResult(IReadOnlyList<PhoneDeviceDto> Devices);
internal sealed record PhoneRevokeArgs([property: JsonRequired] string DeviceId, string? Machine = null);
internal sealed record PhoneRevokeResult(bool Revoked);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PhonePairingArgs))]
[JsonSerializable(typeof(PhonePairingResult))]
[JsonSerializable(typeof(PhoneDevicesArgs))]
[JsonSerializable(typeof(PhoneDeviceDto))]
[JsonSerializable(typeof(PhoneDevicesResult))]
[JsonSerializable(typeof(PhoneRevokeArgs))]
[JsonSerializable(typeof(PhoneRevokeResult))]
internal sealed partial class PhoneAdminJson : JsonSerializerContext;
