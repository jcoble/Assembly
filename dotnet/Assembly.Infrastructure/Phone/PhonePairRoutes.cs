using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Assembly.Infrastructure.Phone;

/// <summary>Unauthenticated pairing exchange and hash-only Bearer admission middleware for <c>/phone/v1/*</c>.</summary>
internal static class PhonePairRoutes
{
    internal const string RemovedError = "This phone was removed — pair again";
    internal const int MaxBodyBytes = 64 * 1024;
    private const string DeviceKey = "__phone_device";
    private const string PeerKey = "__phone_peer";

    public static void Register(IEndpointRouteBuilder endpoints, PhoneDevices devices, PhonePairing pairing) =>
        endpoints.MapPost("/phone/v1/pair", context => PairAsync(context, devices, pairing));

    /// <summary>
    /// Rejects any unauthenticated, revoked, owner, or MCP bearer token BEFORE reading the request body.
    /// Only <c>POST /phone/v1/pair</c> bypasses Bearer admission.
    /// </summary>
    public static async Task RequireDeviceAsync(HttpContext context, RequestDelegate next, PhoneDevices devices)
    {
        if (HttpMethods.IsPost(context.Request.Method) &&
            string.Equals(context.Request.Path.Value, "/phone/v1/pair", StringComparison.Ordinal))
        {
            await next(context);
            return;
        }
        var token = ExtractBearer(context.Request.Headers.Authorization);
        var device = token is null ? null : devices.Authenticate(token);
        if (device is null)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status401Unauthorized, RemovedError);
            return;
        }
        context.Items[DeviceKey] = device;
        context.Items[PeerKey] = new PhonePeer(device.Id);
        await next(context);
    }

    public static PhonePeer? PeerOf(HttpContext context) =>
        context.Items.TryGetValue(PeerKey, out var value) ? value as PhonePeer : null;

    public static PhoneDevice? DeviceOf(HttpContext context) =>
        context.Items.TryGetValue(DeviceKey, out var value) ? value as PhoneDevice : null;

    private static async Task PairAsync(HttpContext context, PhoneDevices devices, PhonePairing pairing)
    {
        var (body, tooLarge) = await ReadBoundedJsonAsync(context, MaxBodyBytes);
        if (tooLarge)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "The request body is over 64 KiB");
            return;
        }
        if (body is null)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "The request body is not valid");
            return;
        }
        var code = JsonReply.String(body.Value, "code");
        var deviceName = JsonReply.String(body.Value, "deviceName")?.Trim();
        // Checked before the code is spent, so a bad device name does not burn the pairing code.
        if (string.IsNullOrEmpty(deviceName) || deviceName.EnumerateRunes().Count() > 100)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "The device name must be 1 to 100 characters");
            return;
        }
        if (string.IsNullOrWhiteSpace(code) || !pairing.Redeem(code))
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status401Unauthorized,
                "This pairing code is wrong or has expired; show a new one on the desktop");
            return;
        }
        var machine = devices.Machine();
        if (machine is null)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status500InternalServerError, "Server error");
            return;
        }
        var (device, token) = devices.Add(deviceName);
        await JsonReply.WriteAsync(context, StatusCodes.Status200OK, json =>
        {
            json.WriteStartObject();
            json.WriteString("deviceId", device.Id);
            json.WriteString("deviceToken", token);
            json.WriteStartObject("machine");
            json.WriteString("id", machine.Id);
            json.WriteString("name", machine.Name);
            json.WriteEndObject();
            json.WriteEndObject();
        });
    }

    internal static async Task<(JsonElement? Body, bool TooLarge)> ReadBoundedJsonAsync(HttpContext context, int maxBytes)
    {
        if (context.Request.ContentLength > maxBytes) return (null, true);
        var bytes = new byte[maxBytes + 1];
        var count = 0;
        while (count < bytes.Length)
        {
            var read = await context.Request.Body.ReadAsync(bytes.AsMemory(count), context.RequestAborted);
            if (read == 0) break;
            count += read;
        }
        if (count > maxBytes) return (null, true);
        try
        {
            using var doc = JsonDocument.Parse(bytes.AsMemory(0, count));
            return doc.RootElement.ValueKind == JsonValueKind.Object ? (doc.RootElement.Clone(), false) : (null, false);
        }
        catch (JsonException)
        {
            return (null, false);
        }
    }

    private static string? ExtractBearer(string? header) =>
        header is not null && header.StartsWith("Bearer ", StringComparison.Ordinal) && header.Length > 7
            ? header[7..]
            : null;
}
