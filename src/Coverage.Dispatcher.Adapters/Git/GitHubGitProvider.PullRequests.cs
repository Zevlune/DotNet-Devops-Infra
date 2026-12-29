using System.Text.Json;
using Coverage.Dispatcher.Application;
using Coverage.Dispatcher.Infrastructure;

namespace Coverage.Dispatcher.Adapters;

public sealed partial class GitHubGitProvider
{
    public async Task<GitPullRequest> ResolveAsync(
        string repository, int number, string buildSha, string? token, CancellationToken cancellationToken)
    {
        if (!OutboundUrlPolicy.TryValidateRepository(Name, repository, out var repositoryError))
            throw new InvalidOperationException(repositoryError);
        if (!OutboundUrlPolicy.ValidateTokenForHeader(token, out var tokenError))
            throw new InvalidOperationException(tokenError);
        if (!OutboundUrlPolicy.TryNormalizeCommitSha(buildSha, out var build))
            throw new InvalidOperationException("A full build SHA is required.");

        var baseUri = outboundUrlPolicy.GetGitHubBaseUri();
        using var client = httpClientFactory.CreateClient(HttpClientName);

        async Task<JsonDocument> ReadAsync(Uri uri)
        {
            var response = await SendWithTimeoutAsync(client, uri, token, GetMaxResponseBytes(), cancellationToken);
            if (response.Document is null)
                throw new InvalidOperationException(response.Error ?? "GitHub returned no PR or commit data.");
            if (response.HasNextPage || response.Document.RootElement.ValueKind != JsonValueKind.Object)
            {
                response.Document.Dispose();
                throw new InvalidOperationException("Invalid or paginated GitHub PR or commit data.");
            }
            return response.Document;
        }

        using var document = await ReadAsync(OutboundUrlPolicy.BuildGitHubPullRequestUri(baseUri, repository, number));
        var pr = document.RootElement;
        if (GetInt64(pr, "number") != number ||
            !pr.TryGetProperty("head", out var head) || !pr.TryGetProperty("base", out var basis) ||
            !string.Equals(GetNestedString(basis, "repo", "full_name"), repository, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("GitHub PR number or base repository does not match.");

        var headRef = GitHttpSupport.GetString(head, "ref");
        var baseRef = GitHttpSupport.GetString(basis, "ref");
        if (!OutboundUrlPolicy.TryValidateRef(headRef, "head.ref", out _) ||
            !OutboundUrlPolicy.TryValidateRef(baseRef, "base.ref", out _))
            throw new InvalidOperationException("GitHub PR contains invalid branch names.");

        var merged = GitHttpSupport.GetBoolean(pr, "merged");
        var state = GitHttpSupport.GetString(pr, "state");
        if (merged is null || state != (merged.Value ? "closed" : "open"))
            throw new InvalidOperationException("PR is closed without a merge or has an inconsistent state.");

        var headSha = RequireSha(head);
        var baseSha = RequireSha(basis);
        var mergeSha = pr.TryGetProperty("merge_commit_sha", out var merge) && merge.ValueKind != JsonValueKind.Null
            ? RequireSha(pr, "merge_commit_sha") : null;
        if (build != headSha && build != mergeSha)
            throw new InvalidOperationException("Snapshot buildSha does not match the PR head or merge commit.");

        // After merging, base.sha can already contain the change. Compare against the
        // first parent even when the saved XML came from the original feature branch.
        var target = baseSha;
        if (merged.Value || build != headSha)
        {
            if (mergeSha is null)
                throw new InvalidOperationException("Missing merge SHA. Specify explicit source and target.");

            using var commit = await ReadAsync(OutboundUrlPolicy.BuildGitHubCommitUri(baseUri, repository, mergeSha));
            var root = commit.RootElement;
            if (RequireSha(root) != mergeSha || !root.TryGetProperty("parents", out var parents) ||
                parents.ValueKind != JsonValueKind.Array || parents.GetArrayLength() is not (1 or 2))
                throw new InvalidOperationException("GitHub merge commit or parents could not be verified.");

            target = RequireSha(parents[0]);
            if (parents.GetArrayLength() == 2)
            {
                if (RequireSha(parents[1]) != headSha || (!merged.Value && target != baseSha))
                    throw new InvalidOperationException("GitHub merge parents do not match the PR.");
            }
            else if (!merged.Value || build != mergeSha || GetInt64(pr, "commits") != 1)
            {
                // A multi-commit rebase and squash cannot be distinguished from this response.
                throw new InvalidOperationException("Ambiguous single-parent merge. Specify explicit source and target.");
            }
        }

        return new GitPullRequest(number, headRef!, baseRef!, headSha, baseSha, merged.Value, mergeSha, build, target);
    }

    private static string RequireSha(JsonElement element, string field = "sha") =>
        OutboundUrlPolicy.TryNormalizeCommitSha(GitHttpSupport.GetString(element, field), out var sha)
            ? sha
            : throw new InvalidOperationException($"GitHub returned an invalid {field}.");
}
