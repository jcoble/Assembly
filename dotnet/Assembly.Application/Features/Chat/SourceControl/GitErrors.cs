using System.Text.RegularExpressions;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Git;

namespace Assembly.Application.Features.Chat.SourceControl;

/// <summary>Bounded runner failures with the existing English Git messages retained as details.</summary>
public static partial class GitErrors
{
    private const string GitHubAuthMessage = "GitHub authentication failed. Sign in or reconnect GitHub in Settings → GitHub (no gh CLI needed).";
    private const string GenericAuthMessage = "Git couldn't sign in to the remote from this machine.";

    [GeneratedRegex(@"https://(?:[^\s/@]+@)?github\.com(?:[:/'""\s]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GitHubHttpsReference();

    public static CallFailed From(string verb, GitRun run, bool gitHubHttps = false)
    {
        return From(verb, string.IsNullOrWhiteSpace(run.Error) ? run.Output : run.Error, gitHubHttps);
    }
    public static CallFailed From(string verb, string details, bool gitHubHttps = false)
    {
        var text = details.Trim();
        var (sentence, reason) = text switch
        {
            _ when text.Contains("not a git repository", StringComparison.Ordinal) => ("This folder isn't a git repository yet.", (string?)null),
            _ when Has(text, "has no upstream branch", "no tracking information") => ("This branch has no upstream. Publish it first.", null),
            _ when text.Contains("[rejected]", StringComparison.Ordinal) && Has(text, "fetch first", "non-fast-forward") => ("The remote has commits you don't have. Pull first.", null),
            _ when Has(text, "Not possible to fast-forward", "diverging") => ("Your branch and the remote have both moved. Merge or rebase in a terminal.", null),
            _ when text.Contains("CONFLICT", StringComparison.Ordinal) => ("Git stopped on a conflict. Resolve the files marked ! and commit.", null),
            _ when text.Contains("index.lock", StringComparison.Ordinal) => ("Another git command is running in this folder. Try again when it finishes.", null),
            _ when IsAuthFailure(text) => IsGitHubHttpAuth(text, gitHubHttps)
                ? (GitHubAuthMessage, "github_auth_failed")
                : (GenericAuthMessage, "git_auth_failed"),
            _ when Has(text, "is already checked out at", "is already used by worktree at") => ("That branch is checked out in another worktree: " + text[(text.IndexOf(" at ", StringComparison.Ordinal) + 4)..].Trim().Trim('\'', '\"') + ".", null),
            _ when text.Contains("nothing to commit", StringComparison.Ordinal) => ("There's nothing staged to commit.", null),
            _ when text.Contains("No local changes to save", StringComparison.Ordinal) => ("Nothing to stash; the folder is clean.", null),
            _ => ($"git {verb} failed.", null)
        };
        return new(sentence + "\n\n" + text, reason);
    }

    private static bool IsAuthFailure(string text) => Has(text,
        "Authentication failed",
        "could not read Username",
        "could not read Password",
        "Permission denied (publickey)",
        "returned error: 403",
        "Permission to ");

    private static bool IsGitHubHttpAuth(string text, bool gitHubHttps)
    {
        if (text.Contains("Permission denied (publickey)", StringComparison.Ordinal)) return false;
        return gitHubHttps || GitHubHttpsReference().IsMatch(text);
    }

    private static bool Has(string text, params string[] values) => values.Any(value => text.Contains(value, StringComparison.Ordinal));
}
