using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace Assembly.Infrastructure.Phone;

/// <summary>Registers all Bearer-authenticated HTTP <c>/phone/v1/*</c> device routes.</summary>
internal static class PhoneDeviceRoutes
{
    public static void Register(
        IEndpointRouteBuilder endpoints,
        PhoneReadHandlers reads,
        PhoneFilesGitHandlers filesGit,
        PhoneTerminalHandlers terminals,
        PhoneRunsHandlers runs)
    {
        endpoints.MapGet("/phone/v1/me", reads.MeAsync);
        endpoints.MapDelete("/phone/v1/me", reads.ForgetMeAsync);
        endpoints.MapPost("/phone/v1/push-token", reads.PushTokenAsync);

        endpoints.MapGet("/phone/v1/sessions", reads.SessionsAsync);
        endpoints.MapGet("/phone/v1/sessions/{id}/chat", reads.ChatAsync);
        endpoints.MapPost("/phone/v1/sessions/{id}/attachments", reads.UploadAttachmentAsync);
        endpoints.MapGet("/phone/v1/sessions/{id}/items/{item}", reads.ToolItemAsync);
        endpoints.MapGet("/phone/v1/sessions/{id}/changes", reads.ChangesAsync);
        endpoints.MapGet("/phone/v1/sessions/{id}/config", reads.GetConfigAsync);
        endpoints.MapPost("/phone/v1/sessions/{id}/config", reads.SetConfigAsync);

        endpoints.MapGet("/phone/v1/sessions/{id}/files", filesGit.ListFilesAsync);
        endpoints.MapGet("/phone/v1/sessions/{id}/file", filesGit.ReadFileAsync);
        endpoints.MapPut("/phone/v1/sessions/{id}/file", filesGit.SaveFileAsync);

        endpoints.MapGet("/phone/v1/sessions/{id}/git", filesGit.GitStatusAsync);
        endpoints.MapGet("/phone/v1/sessions/{id}/git/diff", filesGit.GitDiffAsync);
        endpoints.MapPost("/phone/v1/sessions/{id}/git/stage-all", filesGit.GitStageAllAsync);
        endpoints.MapPost("/phone/v1/sessions/{id}/git/commit", filesGit.GitCommitAsync);
        endpoints.MapPost("/phone/v1/sessions/{id}/git/sync", filesGit.GitSyncAsync);
        endpoints.MapGet("/phone/v1/sessions/{id}/git/branches", filesGit.GitBranchesAsync);
        endpoints.MapPost("/phone/v1/sessions/{id}/git/switch", filesGit.GitSwitchAsync);
        endpoints.MapGet("/phone/v1/sessions/{id}/git/prs", filesGit.GitPrsAsync);

        endpoints.MapPost("/phone/v1/sessions/{id}/terminal", terminals.StartAsync);
        endpoints.MapDelete("/phone/v1/terminals/{id}", terminals.CloseAsync);

        endpoints.MapGet("/phone/v1/runs", runs.ListAsync);
        endpoints.MapGet("/phone/v1/runs/{id}", runs.DetailAsync);
        endpoints.MapPost("/phone/v1/runs/{id}/{action}", runs.ControlAsync);
        endpoints.MapPost("/phone/v1/runs/{id}/steps/{step}/retry", runs.RetryStepAsync);
    }
}
