using System.Globalization;
using System.Text.Json;
using Coverage.Dispatcher.Application;
using Coverage.Dispatcher.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace Coverage.Dispatcher.Adapters;

public sealed class GitLabGitProvider(
    IHttpClientFactory httpClientFactory,
    OutboundUrlPolicy outboundUrlPolicy,
    UnifiedDiffParser diffParser,
    IConfiguration configuration) : IGitProvider
{
    public const string HttpClientName = "gitlab";
    public string Name => "gitlab";

    public async Task<GitCompareResult> CompareAsync(
        GitCompareRequest request,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        if (!OutboundUrlPolicy.TryValidateRepository(Name, request.Repository, out var repositoryError))
        {
            errors.Add(repositoryError);
        }

        if (!OutboundUrlPolicy.TryValidateRef(request.Target, "target", out var targetError))
        {
            errors.Add(targetError);
        }

        if (!OutboundUrlPolicy.TryValidateRef(request.Source, "source", out var sourceError))
        {
            errors.Add(sourceError);
        }

        if (!OutboundUrlPolicy.ValidateTokenForHeader(request.Token, out var tokenError))
        {
            errors.Add(tokenError);
        }

        if (errors.Count > 0)
        {
            return new GitCompareResult { Errors = errors, IsComplete = false };
        }

        Uri baseUri;
        try
        {
            baseUri = outboundUrlPolicy.GetGitLabBaseUri();
        }
        catch (InvalidOperationException exception)
        {
            errors.Add(exception.Message);
            return new GitCompareResult { Errors = errors, IsComplete = false };
        }

        using var client = httpClientFactory.CreateClient(HttpClientName);
        var maxBytes = GetMaxResponseBytes();

        // Resolve both refs first, then request compare with immutable commit SHAs so a
        // branch move between calls cannot mismatch the diff with the recorded commits.
        var sourceSha = await ResolveCommitAsync(
            client,
            baseUri,
            request.Repository,
            request.Source,
            "source",
            request.Token,
            maxBytes,
            errors,
            cancellationToken);
        var targetSha = await ResolveCommitAsync(
            client,
            baseUri,
            request.Repository,
            request.Target,
            "target",
            request.Token,
            maxBytes,
            errors,
            cancellationToken);
        if (sourceSha is null || targetSha is null)
        {
            return new GitCompareResult
            {
                SourceSha = sourceSha,
                TargetSha = targetSha,
                Errors = errors,
                IsComplete = false
            };
        }

        Uri compareUri;
        try
        {
            compareUri = OutboundUrlPolicy.BuildGitLabCompareUri(
                baseUri,
                request.Repository,
                targetSha,
                sourceSha);
        }
        catch (InvalidOperationException exception)
        {
            errors.Add(exception.Message);
            return new GitCompareResult
            {
                SourceSha = sourceSha,
                TargetSha = targetSha,
                Errors = errors,
                IsComplete = false
            };
        }

        var compareHttp = await SendWithTimeoutAsync(
            client,
            compareUri,
            request.Token,
            maxBytes,
            cancellationToken);
        if (compareHttp.Error is not null || compareHttp.Document is null)
        {
            errors.Add(compareHttp.Error ?? "GitLab compare request returned no response body.");
            return new GitCompareResult { Errors = errors, IsComplete = false };
        }

        using var compareDocument = compareHttp.Document;
        if (compareHttp.HasNextPage)
        {
            errors.Add("GitLab compare response is paginated; pagination is not supported.");
        }

        var root = compareDocument.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            errors.Add("GitLab compare response root is not a JSON object.");
            return new GitCompareResult { Errors = errors, IsComplete = false };
        }

        AddBooleanFlagError(root, "compare_timeout", "GitLab compare timed out and did not return a complete diff.", errors);
        AddBooleanFlagError(root, "overflow", "GitLab compare response reports that its diff overflowed.", errors);
        AddBooleanFlagError(root, "truncated", "GitLab compare response reports that it was truncated.", errors);
        AddBooleanFlagError(root, "incomplete", "GitLab compare response reports incomplete data.", errors);

        var compareCommitId = GetNestedString(root, "commit", "id");
        if (!OutboundUrlPolicy.TryNormalizeCommitSha(compareCommitId, out var normalizedCompareCommit))
        {
            errors.Add("GitLab compare response is missing a valid commit.id for the fixed source SHA.");
        }
        else if (!string.Equals(sourceSha, normalizedCompareCommit, StringComparison.Ordinal))
        {
            errors.Add("GitLab compare response commit.id does not match the fixed source SHA. The diff cannot be paired with the resolved source.");
        }

        var responseBaseCommitId = GetNestedString(root, "base_commit", "id");
        if (!string.IsNullOrWhiteSpace(responseBaseCommitId))
        {
            if (!OutboundUrlPolicy.TryNormalizeCommitSha(responseBaseCommitId, out var normalizedResponseBase))
            {
                errors.Add("GitLab compare response contains an invalid base_commit.id.");
            }
            else if (!string.Equals(targetSha, normalizedResponseBase, StringComparison.Ordinal))
            {
                errors.Add("GitLab compare response base_commit.id does not match the fixed target SHA.");
            }
        }

        var mergeBaseSha = GetNestedString(root, "merge_base_commit", "id")
            ?? GetNestedString(root, "base_commit", "id");
        if (!string.IsNullOrWhiteSpace(mergeBaseSha) &&
            !OutboundUrlPolicy.TryNormalizeCommitSha(mergeBaseSha, out mergeBaseSha))
        {
            errors.Add("GitLab compare response contains an invalid baseline commit ID.");
            mergeBaseSha = null;
        }

        var changedLinesByPath = new Dictionary<string, SortedSet<int>>(StringComparer.Ordinal);
        if (!root.TryGetProperty("diffs", out var diffsElement) ||
            diffsElement.ValueKind != JsonValueKind.Array)
        {
            errors.Add("GitLab compare response does not include a diffs array.");
        }
        else
        {
            foreach (var diffElement in diffsElement.EnumerateArray())
            {
                if (diffElement.ValueKind != JsonValueKind.Object)
                {
                    errors.Add("GitLab compare response contains an invalid diff entry.");
                    continue;
                }

                if (GitHttpSupport.GetBoolean(diffElement, "deleted_file") == true)
                {
                    continue;
                }

                var newPath = GitHttpSupport.GetString(diffElement, "new_path")
                    ?? GitHttpSupport.GetString(diffElement, "old_path");
                if (!UnifiedDiffParser.TryNormalizeRepositoryPath(newPath, out var normalizedPath, out var pathError))
                {
                    errors.Add(pathError);
                    continue;
                }

                if (GitHttpSupport.GetBoolean(diffElement, "too_large") == true ||
                    GitHttpSupport.GetBoolean(diffElement, "collapsed") == true)
                {
                    errors.Add($"GitLab file '{normalizedPath}' is too large or collapsed; missing diff data is not supported.");
                    continue;
                }

                var patch = GitHttpSupport.GetString(diffElement, "diff");
                if (string.IsNullOrWhiteSpace(patch))
                {
                    errors.Add($"GitLab file '{normalizedPath}' has no diff data; binary, empty, or truncated diffs are not supported.");
                    continue;
                }

                var parsed = diffParser.ParseFilePatch(normalizedPath, patch);
                if (parsed.Errors.Count > 0)
                {
                    errors.AddRange(parsed.Errors);
                    continue;
                }

                if (parsed.AddedOrModifiedLines.Count == 0)
                {
                    continue;
                }

                if (!changedLinesByPath.TryGetValue(parsed.Path, out var lines))
                {
                    lines = new SortedSet<int>();
                    changedLinesByPath[parsed.Path] = lines;
                }

                foreach (var line in parsed.AddedOrModifiedLines)
                {
                    lines.Add(line);
                }
            }
        }

        var files = changedLinesByPath
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new DiffFile(pair.Key, pair.Value.ToArray()))
            .ToArray();

        return new GitCompareResult
        {
            SourceSha = sourceSha,
            TargetSha = targetSha,
            BaselineSha = targetSha,
            MergeBaseSha = mergeBaseSha,
            Files = files,
            Errors = errors,
            IsComplete = errors.Count == 0
        };
    }

    private async Task<string?> ResolveCommitAsync(
        HttpClient client,
        Uri baseUri,
        string repository,
        string reference,
        string refLabel,
        string? token,
        long maxBytes,
        List<string> errors,
        CancellationToken cancellationToken)
    {
        Uri commitUri;
        try
        {
            commitUri = OutboundUrlPolicy.BuildGitLabCommitUri(baseUri, repository, reference);
        }
        catch (InvalidOperationException exception)
        {
            errors.Add(exception.Message);
            return null;
        }

        var httpResult = await SendWithTimeoutAsync(client, commitUri, token, maxBytes, cancellationToken);
        if (httpResult.Error is not null || httpResult.Document is null)
        {
            errors.Add($"Could not resolve GitLab {refLabel} reference to a commit SHA: {httpResult.Error}");
            return null;
        }

        using var document = httpResult.Document;
        if (httpResult.HasNextPage)
        {
            errors.Add($"GitLab {refLabel} commit resolution returned an unexpected paginated response.");
        }

        var sha = GitHttpSupport.GetString(document.RootElement, "id");
        if (!OutboundUrlPolicy.TryNormalizeCommitSha(sha, out var normalized))
        {
            errors.Add($"GitLab {refLabel} reference did not resolve to a valid full commit SHA.");
            return null;
        }

        return normalized;
    }

    private async Task<JsonHttpResult> SendWithTimeoutAsync(
        HttpClient client,
        Uri uri,
        string? token,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(GetTimeout());
        try
        {
            return await GitHttpSupport.GetJsonAsync(
                client,
                uri,
                token,
                isGitHub: false,
                maxBytes,
                "GitLab",
                timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new JsonHttpResult(null, false, "GitLab API request timed out.");
        }
    }

    private TimeSpan GetTimeout()
    {
        return int.TryParse(
            configuration["COVERAGE_GIT_TIMEOUT_SECONDS"],
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(Math.Min(seconds, 300))
            : TimeSpan.FromSeconds(30);
    }

    private long GetMaxResponseBytes()
    {
        return long.TryParse(
            configuration["COVERAGE_MAX_GIT_RESPONSE_BYTES"],
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var configured) && configured > 0
            ? configured
            : 50L * 1024 * 1024;
    }

    private static string? GetNestedString(JsonElement parent, string propertyName, string nestedPropertyName)
    {
        if (parent.ValueKind == JsonValueKind.Object &&
            parent.TryGetProperty(propertyName, out var child))
        {
            return GitHttpSupport.GetString(child, nestedPropertyName);
        }

        return null;
    }

    private static void AddBooleanFlagError(
        JsonElement root,
        string propertyName,
        string message,
        List<string> errors)
    {
        if (GitHttpSupport.GetBoolean(root, propertyName) == true)
        {
            errors.Add(message);
        }
    }
}
