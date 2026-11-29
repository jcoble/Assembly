using Assembly.Application.Common.Calls;

namespace Assembly.Infrastructure.Chat.SourceControl;

/// <summary>The reviewed fixed Git socket surface; network mutations are start actions.</summary>
internal static class GitCallKinds
{
    internal static CallKind? KindOf(string method) => method switch
    {
        "checkouts" or "status" or "inUse" or "diff" or "branchDiff" or "branches" or "stashes" or "history" or "commitFiles" or "commitDiff" or "prs" or "origin" or "project_origin" or "operation_host" or "operation" => CallKind.Read,
        "pr" or "prFile" => CallKind.BulkRead,
        "stage" or "unstage" or "discard" or "commit" or "createBranch" or "switchBranch" or "stash" or "applyStash" or "dropStash" or "addRemote" or "init" or "prepareCreatePr" or "start" or "cancel" or "release" => CallKind.Write,
        _ => null
    };
}
