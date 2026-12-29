using System.Globalization;
using System.Text.Json;
using Coverage.Dispatcher.Application;
using Coverage.Dispatcher.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace Coverage.Dispatcher.Adapters;

public sealed partial class GitHubGitProvider(
    IHttpClientFactory httpClientFactory,
    OutboundUrlPolicy outboundUrlPolicy,
    UnifiedDiffParser diffParser,
    IConfiguration configuration) : IGitProvider, IPullRequestResolver
{
    public const string HttpClientName = "github";
    public string Name => "github";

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
            baseUri = outboundUrlPolicy.GetGitHubBaseUri();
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
            compareUri = OutboundUrlPolicy.BuildGitHubCompareUri(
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
            errors.Add(compareHttp.Error ?? "GitHub compare request returned no response body.");
            return new GitCompareResult { Errors = errors, IsComplete = false };
        }

        using var compareDocument = compareHttp.Document;
        if (compareHttp.HasNextPage)
        {
            errors.Add("GitHub compare response is paginated; pagination is not supported.");
        }

        var root = compareDocument.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            errors.Add("GitHub compare response root is not a JSON object.");
            return new GitCompareResult { Errors = errors, IsComplete = false };
        }

        AddBooleanFlagError(root, "truncated", "GitHub compare response reports that it was truncated.", errors);
        AddBooleanFlagError(root, "incomplete", "GitHub compare response reports incomplete data.", errors);
        AddBooleanFlagError(root, "is_truncated", "GitHub compare response reports that it was truncated.", errors);
        AddBooleanFlagError(root, "overflow", "GitHub compare response reports that its file list overflowed.", errors);

        var baseCommitSha = GetNestedString(root, "base_commit", "sha");
        if (!OutboundUrlPolicy.TryNormalizeCommitSha(baseCommitSha, out var normalizedBaseCommit))
        {
            errors.Add("GitHub compare response is missing a valid base_commit.sha for the fixed target SHA.");
        }
        else if (!string.Equals(normalizedBaseCommit, targetSha, StringComparison.Ordinal))
        {
            errors.Add("GitHub compare response base_commit.sha does not match the fixed target SHA.");
        }

        var sourceVerified = false;
        var headCommitSha = GetNestedString(root, "head_commit", "sha");
        if (!string.IsNullOrWhiteSpace(headCommitSha))
        {
            if (!OutboundUrlPolicy.TryNormalizeCommitSha(headCommitSha, out var normalizedHeadCommit))
            {
                errors.Add("GitHub compare response contains an invalid head_commit.sha.");
            }
            else if (string.Equals(sourceSha, normalizedHeadCommit, StringComparison.Ordinal))
            {
                sourceVerified = true;
            }
            else
            {
                errors.Add("GitHub compare response head_commit.sha does not match the fixed source SHA.");
            }
        }

        if (root.TryGetProperty("commits", out var commitsElement) &&
            commitsElement.ValueKind == JsonValueKind.Array)
        {
            var commitCount = commitsElement.GetArrayLength();
            var totalCommits = GetInt64(root, "total_commits");
            if (totalCommits.HasValue && totalCommits.Value > commitCount)
            {
                errors.Add("GitHub compare response has fewer commits than total_commits; truncated diffs are not supported.");
            }

            foreach (var commitElement in commitsElement.EnumerateArray())
            {
                var commitSha = GitHttpSupport.GetString(commitElement, "sha");
                if (OutboundUrlPolicy.TryNormalizeCommitSha(commitSha, out var normalizedCommitSha) &&
                    string.Equals(sourceSha, normalizedCommitSha, StringComparison.Ordinal))
                {
                    sourceVerified = true;
                }
            }
        }
        else
        {
            errors.Add("GitHub compare response does not include a commits array for source SHA verification.");
        }

        if (!sourceVerified)
        {
            errors.Add("GitHub compare response does not identify the fixed source SHA; the diff cannot be paired with the resolved source.");
        }

        var mergeBaseSha = GetNestedString(root, "merge_base_commit", "sha");
        if (string.IsNullOrWhiteSpace(mergeBaseSha))
        {
            errors.Add("GitHub compare response did not include merge_base_commit.sha; the comparison baseline cannot be verified.");
        }
        else if (!OutboundUrlPolicy.TryNormalizeCommitSha(mergeBaseSha, out mergeBaseSha))
        {
            errors.Add("GitHub compare response contains an invalid merge_base_commit.sha.");
            mergeBaseSha = null;
        }

        var changedLinesByPath = new Dictionary<string, SortedSet<int>>(StringComparer.Ordinal);
        if (!root.TryGetProperty("files", out var filesElement) ||
            filesElement.ValueKind != JsonValueKind.Array)
        {
            errors.Add("GitHub compare response does not include a files array.");
        }
        else
        {
            if (filesElement.GetArrayLength() >= 300)
            {
                errors.Add("GitHub compare response reached the 300-file response limit and may be truncated; truncated diffs are not supported.");
            }

            foreach (var fileElement in filesElement.EnumerateArray())
            {
                if (fileElement.ValueKind != JsonValueKind.Object)
                {
                    errors.Add("GitHub compare response contains an invalid file entry.");
                    continue;
                }

                var fileName = GitHttpSupport.GetString(fileElement, "filename");
                var status = GitHttpSupport.GetString(fileElement, "status") ?? "";
                if (status.Equals("removed", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!UnifiedDiffParser.TryNormalizeRepositoryPath(fileName, out var normalizedPath, out var pathError))
                {
                    errors.Add(pathError);
                    continue;
                }

                var patch = GitHttpSupport.GetString(fileElement, "patch");
                if (string.IsNullOrWhiteSpace(patch))
                {
                    errors.Add($"GitHub file '{normalizedPath}' has no patch data; binary, renamed-without-patch, or truncated diffs are not supported.");
                    continue;
                }

                var parsed = diffParser.ParseFilePatch(normalizedPath, patch);
                if (parsed.Errors.Count > 0)
                {
                    errors.AddRange(parsed.Errors);
                    continue;
                }

                if (GetInt64(fileElement, "additions") is long additions && additions != parsed.AddedOrModifiedLines.Count)
                {
                    errors.Add($"GitHub file '{normalizedPath}' patch does not match its reported additions.");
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
            BaselineSha = mergeBaseSha,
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
            commitUri = OutboundUrlPolicy.BuildGitHubCommitUri(baseUri, repository, reference);
        }
        catch (InvalidOperationException exception)
        {
            errors.Add(exception.Message);
            return null;
        }

        var httpResult = await SendWithTimeoutAsync(client, commitUri, token, maxBytes, cancellationToken);
        if (httpResult.Error is not null || httpResult.Document is null)
        {
            errors.Add($"Could not resolve GitHub {refLabel} reference to a commit SHA: {httpResult.Error}");
            return null;
        }

        using var document = httpResult.Document;
        if (httpResult.HasNextPage)
        {
            errors.Add($"GitHub {refLabel} commit resolution returned an unexpected paginated response.");
        }

        var sha = GitHttpSupport.GetString(document.RootElement, "sha");
        if (!OutboundUrlPolicy.TryNormalizeCommitSha(sha, out var normalized))
        {
            errors.Add($"GitHub {refLabel} reference did not resolve to a valid full commit SHA.");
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
                isGitHub: true,
                maxBytes,
                "GitHub",
                timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new JsonHttpResult(null, false, "GitHub API request timed out.");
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

    private static long? GetInt64(JsonElement parent, string propertyName)
    {
        if (parent.ValueKind == JsonValueKind.Object &&
            parent.TryGetProperty(propertyName, out var property) &&
            property.ValueKind == JsonValueKind.Number &&
            property.TryGetInt64(out var value))
        {
            return value;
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
