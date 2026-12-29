namespace Coverage.Dispatcher.Application;

public interface IPullRequestResolver
{
    Task<GitPullRequest> ResolveAsync(
        string repository, int number, string buildSha, string? token, CancellationToken cancellationToken);
}

public sealed record GitPullRequest(
    int Number,
    string HeadRef,
    string BaseRef,
    string HeadSha,
    string BaseSha,
    bool Merged,
    string? MergeCommitSha,
    string SourceSha,
    string TargetSha);
