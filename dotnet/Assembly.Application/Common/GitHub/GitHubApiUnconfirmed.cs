namespace Assembly.Application.Common.GitHub;

/// <summary>A completed GitHub write supplied no usable confirmation; refresh instead of replaying it.</summary>
public sealed class GitHubApiUnconfirmed(string message) : Exception(message);
