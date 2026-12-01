using System.Text.Json.Serialization;
using Assembly.Application.Common.Engine;

namespace Assembly.Infrastructure.Browser;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(BrowserMarkupFeature.MarkupBeginArgs))]
[JsonSerializable(typeof(BrowserMarkupFeature.MarkupBegun))]
[JsonSerializable(typeof(BrowserMarkupFeature.MarkupChunkArgs))]
[JsonSerializable(typeof(BrowserMarkupFeature.MarkupReceived))]
[JsonSerializable(typeof(BrowserMarkupFeature.MarkupCommitArgs))]
[JsonSerializable(typeof(BrowserMarkupFeature.MarkupSaved))]
[JsonSerializable(typeof(BrowserMarkupFeature.MarkupDropArgs))]
[JsonSerializable(typeof(BrowserMarkupFeature.MarkupDropped))]
[JsonSerializable(typeof(BrowserMarkupFeature.SendMarkupArgs))]
[JsonSerializable(typeof(OwnerPromptAccepted))]
internal sealed partial class BrowserMarkupJson : JsonSerializerContext;
