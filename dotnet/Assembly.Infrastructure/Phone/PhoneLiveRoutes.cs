using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace Assembly.Infrastructure.Phone;

/// <summary>Registers the phone WebSocket endpoints (<c>/phone/v1/live</c> and <c>/phone/v1/terminals/{id}/stream</c>).</summary>
internal static class PhoneLiveRoutes
{
    public static void Register(IEndpointRouteBuilder endpoints, PhoneLiveSocket live, PhoneTerminalHandlers terminals)
    {
        endpoints.MapGet("/phone/v1/live", live.HandleAsync);
        endpoints.MapGet("/phone/v1/terminals/{id}/stream", terminals.StreamAsync);
    }
}
