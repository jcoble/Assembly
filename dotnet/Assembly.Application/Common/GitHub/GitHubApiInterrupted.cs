namespace Assembly.Application.Common.GitHub;

/// <summary>A GitHub write started, but its completion could not be established. Writes must never be replayed.</summary>
public sealed class GitHubApiInterrupted(string message, Exception inner, CancellationToken cancellationToken)
    : OperationCanceledException(message, inner, cancellationToken);
