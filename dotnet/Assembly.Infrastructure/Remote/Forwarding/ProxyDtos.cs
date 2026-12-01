using System.Text.Json;
using System.Text.Json.Serialization;

namespace Assembly.Infrastructure.Remote.Forwarding;

public sealed record ProxyStatusArgs(string Machine, string Provider);

public sealed record ProxySaveArgs(string Machine, string Provider, string Mode);

public sealed record ProxyStatusReply(
    string Machine,
    string Provider,
    string Mode,
    string ActiveTransport,
    bool Active,
    bool IsRemote,
    bool TailscaleInstalled,
    bool TailscaleRunning,
    string? TailscaleIp,
    string? TailscaleExitNode,
    string? LastError,
    string? LastErrorCode);

public sealed record SetProxyLeaseArgs(string Provider, string ProxyUrl, string Mode, bool ProbeReachability = true);

public sealed record ClearProxyLeaseArgs(string Provider);

public sealed record ProxyLeaseReply(string Provider, bool Active, string Mode, bool Reachable, string? Error = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ProxyStatusArgs))]
[JsonSerializable(typeof(ProxySaveArgs))]
[JsonSerializable(typeof(ProxyStatusReply))]
[JsonSerializable(typeof(SetProxyLeaseArgs))]
[JsonSerializable(typeof(ClearProxyLeaseArgs))]
[JsonSerializable(typeof(ProxyLeaseReply))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, Dictionary<string, string>>))]
[JsonSerializable(typeof(Dictionary<string, Dictionary<string, Dictionary<string, string>>>))]
internal sealed partial class ProxyJsonContext : JsonSerializerContext;
