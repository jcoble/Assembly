namespace Assembly.Application.Common.Acp;

/// <summary>The ACP v2 method names this client uses.</summary>
public static class AcpMethods
{
    public const string AuthLogin = "auth/login";
    public const string AuthLogout = "auth/logout";
    /// <summary>Version 1 sign-in and sign-out; the body is the same as <see cref="AuthLogin"/> and <see cref="AuthLogout"/>.</summary>
    public const string Authenticate = "authenticate";
    public const string Logout = "logout";
    public const string AuthStatusUpdate = "_auth/status_update";
    public const string ElicitationComplete = "elicitation/complete";
    public const string Initialize = "initialize";
    public const string SessionNew = "session/new";
    public const string SessionResume = "session/resume";
    /// <summary>Version 1 history-replaying session attach; version 2 uses <see cref="SessionResume"/> with <c>replayFrom</c>.</summary>
    public const string SessionLoad = "session/load";
    public const string SessionClose = "session/close";
    public const string SessionSetConfigOption = "session/set_config_option";
    /// <summary>Version 1 dedicated session mode setter; version 2 uses <see cref="SessionSetConfigOption"/>.</summary>
    public const string SessionSetMode = "session/set_mode";
    public const string SessionPrompt = "session/prompt";
    public const string SessionCancel = "session/cancel";
    public const string SessionSteering = "_session/steering";
    public const string SessionUpdate = "session/update";
    public const string SessionRequestPermission = "session/request_permission";
    public const string ElicitationCreate = "elicitation/create";
}
