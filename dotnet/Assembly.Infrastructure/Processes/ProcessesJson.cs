using System.Text.Json.Serialization;
using Assembly.Application.Common.Calls;
using Assembly.Application.Features.Chat.Sessions;

namespace Assembly.Infrastructure.Processes;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record RuntimeContextProject(
    [property: JsonRequired] string Id,
    [property: JsonRequired] string Name,
    [property: JsonRequired] string Path);

internal sealed record RuntimeContext(
    int Pid,
    string Command,
    int Port,
    string Cwd,
    [property: JsonPropertyName("projectID")] string? ProjectId,
    string ProjectName,
    string RootLabel);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ListRuntimeContextsArgs(
    IReadOnlyList<RuntimeContextProject>? Projects = null,
    string? Machine = null,
    string? Session = null,
    ExpectedSource? ExpectedSource = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record KillProcessArgs(
    [property: JsonRequired] int Pid,
    string? ExpectedCommand = null,
    string? Machine = null,
    string? Session = null,
    ExpectedSource? ExpectedSource = null);

internal sealed record ProcessKillResult(bool Ok, string Message);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CreateRunSessionArgs(
    string? StackId = null,
    [property: JsonRequired] string Cwd = "",
    string? Script = null,
    string? Title = null,
    string? Machine = null,
    string? Session = null,
    string? ProjectId = null,
    ExpectedSource? ExpectedSource = null);

internal sealed record CreateRunSessionResult(
    string SessionId,
    string? Machine,
    string Folder,
    string Title,
    string? StackId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProjectId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SessionsFeature.CreatedSessionFacts? Facts = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RuntimeContextProject))]
[JsonSerializable(typeof(RuntimeContext))]
[JsonSerializable(typeof(IReadOnlyList<RuntimeContext>))]
[JsonSerializable(typeof(ListRuntimeContextsArgs))]
[JsonSerializable(typeof(KillProcessArgs))]
[JsonSerializable(typeof(ProcessKillResult))]
[JsonSerializable(typeof(CreateRunSessionArgs))]
[JsonSerializable(typeof(CreateRunSessionResult))]
[JsonSerializable(typeof(ExpectedSource))]
[JsonSerializable(typeof(SessionsFeature.CreatedSessionFacts))]
internal sealed partial class ProcessesJson : JsonSerializerContext;
