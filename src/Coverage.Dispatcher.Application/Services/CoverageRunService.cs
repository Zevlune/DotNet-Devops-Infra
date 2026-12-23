using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Coverage.Dispatcher.Application;

public sealed class CoverageRunService(
    IArtifactStore artifactStore,
    MemoryTokenVault tokenVault,
    IEnumerable<IGitProvider> gitProviders,
    CoberturaParser coberturaParser,
    ChangeCoverageCalculator calculator,
    FinalReportBuilder reportBuilder,
    IBuildProvenanceVerifier buildProvenanceVerifier,
    IEnumerable<INotificationChannel> notificationChannels,
    IConfiguration configuration,
    ILogger<CoverageRunService> logger)
{
    private const long DefaultMaxUploadBytes = 50L * 1024 * 1024;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> runGates = new(StringComparer.Ordinal);

    public async Task<IngestResponse> IngestAsync(IFormCollection form, CancellationToken cancellationToken)
    {
        var file = form.Files.GetFile("file")
            ?? throw new IngestValidationException("multipart field 'file' is required.");

        var maxUploadBytes = GetPositiveLong(configuration["COVERAGE_MAX_UPLOAD_BYTES"], DefaultMaxUploadBytes);
        if (file.Length > maxUploadBytes)
        {
            throw new IngestTooLargeException(
                $"Coverage file exceeds COVERAGE_MAX_UPLOAD_BYTES ({maxUploadBytes} bytes).");
        }

        var runId = Guid.NewGuid().ToString("N");
        var metadata = new RunMetadata
        {
            RunId = runId,
            ReceivedAt = DateTimeOffset.UtcNow,
            ServiceUk = ReadField(form, "serviceUk", 512),
            ReportType = ReadField(form, "reportType", 128),
            Env = ReadField(form, "env", 128),
            InstanceId = ReadField(form, "instanceId", 512),
            FileName = ReadField(form, "fileName", 512),
            Source = ReadField(form, "source", 255),
            Target = ReadField(form, "target", 255),
            Provider = ReadField(form, "provider", 64).ToLowerInvariant(),
            Repository = ReadField(form, "repository", 512),
            IssueKey = ReadField(form, "issueKey", 512),
            BuildSha = ReadField(form, "buildSha", 128),
            PathPrefix = ReadField(form, "pathPrefix", 1024)
        };
        var repositoryToken = ReadField(form, "repositoryToken", 8192);

        await using (var stream = file.OpenReadStream())
        {
            await artifactStore.WriteAsync(RunKey(runId, "coverage.xml"), stream, cancellationToken);
        }

        await WriteMetadataAsync(metadata, cancellationToken);
        await WriteStateAsync(runId, RunStatuses.Received, cancellationToken);
        tokenVault.Store(runId, repositoryToken);

        logger.LogInformation("Stored coverage run {RunId}.", runId);
        return new IngestResponse(runId, RunStatuses.Received);
    }

    public async Task<RunQueryResponse?> GetRunAsync(string runId, CancellationToken cancellationToken)
    {
        if (!TryNormalizeRunId(runId, out var normalizedRunId))
        {
            return null;
        }

        var metadata = await ReadMetadataAsync(normalizedRunId, cancellationToken);
        if (metadata is null)
        {
            return null;
        }

        return await BuildRunResponseAsync(normalizedRunId, metadata, cancellationToken);
    }

    public async Task<RunQueryResponse?> CompareAsync(string runId, CancellationToken cancellationToken)
    {
        if (!TryNormalizeRunId(runId, out var normalizedRunId))
        {
            return null;
        }

        var metadata = await ReadMetadataAsync(normalizedRunId, cancellationToken);
        if (metadata is null)
        {
            return null;
        }

        var gate = runGates.GetOrAdd(normalizedRunId, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, cancellationToken))
        {
            throw new RunComparisonConflictException();
        }

        try
        {
            await WriteStateAsync(normalizedRunId, RunStatuses.Comparing, cancellationToken);
            var result = await ExecuteComparisonAsync(normalizedRunId, metadata, cancellationToken);
            await reportBuilder.BuildAndSaveAsync(result, cancellationToken);

            var notificationErrors = await SendNotificationsAsync(result, cancellationToken);
            if (notificationErrors.Count > 0)
            {
                result = result with
                {
                    Errors = result.Errors.Concat(notificationErrors).ToArray(),
                    GeneratedAt = DateTimeOffset.UtcNow
                };
                await reportBuilder.BuildAndSaveAsync(result, CancellationToken.None);
            }

            await WriteStateAsync(normalizedRunId, result.Status, CancellationToken.None);
            logger.LogInformation(
                "Coverage comparison finished for run {RunId} with status {Status}.",
                normalizedRunId,
                result.Status);
            return await BuildRunResponseAsync(normalizedRunId, metadata, CancellationToken.None);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var result = CreateFailureResult(
                metadata,
                "Comparison was canceled before it completed.");
            await reportBuilder.BuildAndSaveAsync(result, CancellationToken.None);
            await WriteStateAsync(normalizedRunId, result.Status, CancellationToken.None);
            return await BuildRunResponseAsync(normalizedRunId, metadata, CancellationToken.None);
        }
        catch (Exception exception)
        {
            var repositoryToken = tokenVault.Get(normalizedRunId);
            var configuredToken = GetConfiguredToken(metadata.Provider);
            var safeMessage = SensitiveRedaction.Redact(exception.Message, repositoryToken, configuredToken);
            if (string.IsNullOrWhiteSpace(safeMessage))
            {
                safeMessage = exception.GetType().Name;
            }

            logger.LogError(
                "Coverage comparison failed for run {RunId} ({ExceptionType}): {SafeMessage}",
                normalizedRunId,
                exception.GetType().Name,
                safeMessage);
            var result = CreateFailureResult(
                metadata,
                $"Comparison failed: {safeMessage}");
            await reportBuilder.BuildAndSaveAsync(result, CancellationToken.None);
            await WriteStateAsync(normalizedRunId, result.Status, CancellationToken.None);
            return await BuildRunResponseAsync(normalizedRunId, metadata, CancellationToken.None);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<Stream?> OpenReportAsync(string runId, CancellationToken cancellationToken)
    {
        if (!TryNormalizeRunId(runId, out var normalizedRunId))
        {
            return null;
        }

        return await artifactStore.OpenReadAsync(
            RunKey(normalizedRunId, "report.html"),
            cancellationToken);
    }

    private async Task<CoverageComparisonResult> ExecuteComparisonAsync(
        string runId,
        RunMetadata metadata,
        CancellationToken cancellationToken)
    {
        var providerName = metadata.Provider.Trim().ToLowerInvariant();
        var provider = gitProviders.FirstOrDefault(
            candidate => candidate.Name.Equals(providerName, StringComparison.OrdinalIgnoreCase));
        var repositoryToken = tokenVault.Get(runId);
        var configuredToken = GetConfiguredToken(providerName);
        var tokenForRequest = !string.IsNullOrWhiteSpace(repositoryToken)
            ? repositoryToken
            : configuredToken;

        var errors = new List<string>();
        var errorSet = new HashSet<string>(StringComparer.Ordinal);
        void AddError(string message)
        {
            if (errorSet.Add(message))
            {
                errors.Add(message);
            }
        }

        var metadataValid = true;
        if (provider is null)
        {
            AddError($"Unsupported provider '{metadata.Provider}'. Supported providers: github and gitlab.");
            metadataValid = false;
        }

        if (!InputValidation.TryValidateRepository(providerName, metadata.Repository, out var repositoryError))
        {
            AddError($"repository: {repositoryError}");
            metadataValid = false;
        }

        if (!InputValidation.TryValidateRef(metadata.Target, "target", out var targetError))
        {
            AddError($"target: {targetError}");
            metadataValid = false;
        }

        if (!InputValidation.TryValidateRef(metadata.Source, "source", out var sourceError))
        {
            AddError($"source: {sourceError}");
            metadataValid = false;
        }

        if (!InputValidation.TryNormalizeCommitSha(metadata.BuildSha, out var buildSha))
        {
            AddError("buildSha is missing or invalid; a full 40- or 64-character Git commit SHA is required.");
            metadataValid = false;
        }

        var coverage = await ParseCoverageAsync(metadata, cancellationToken);
        GitCompareResult? compareResult = null;
        if (metadataValid && provider is not null)
        {
            try
            {
                compareResult = await provider.CompareAsync(
                    new GitCompareRequest(
                        metadata.Repository,
                        metadata.Target,
                        metadata.Source,
                        tokenForRequest),
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                AddError($"Git provider comparison failed ({exception.GetType().Name}).");
            }
        }

        if (compareResult is not null)
        {
            foreach (var providerError in compareResult.Errors)
            {
                AddError(providerError);
            }
        }

        var sourceSha = NormalizeShaOrNull(compareResult?.SourceSha, "source", AddError);
        var targetSha = NormalizeShaOrNull(compareResult?.TargetSha, "target", AddError);
        var baselineSha = NormalizeShaOrNull(compareResult?.BaselineSha, "comparison baseline", AddError);
        var mergeBaseSha = NormalizeShaOrNull(compareResult?.MergeBaseSha, "merge-base", AddError, required: false);

        if (sourceSha is not null &&
            InputValidation.TryNormalizeCommitSha(metadata.BuildSha, out var normalizedBuildSha) &&
            !string.Equals(normalizedBuildSha, sourceSha, StringComparison.Ordinal))
        {
            AddError(
                $"Build commit '{normalizedBuildSha}' does not match the resolved source SHA '{sourceSha}'.");
        }

        var buildProvenanceVerified = false;
        if (metadataValid &&
            sourceSha is not null &&
            InputValidation.TryNormalizeCommitSha(metadata.BuildSha, out var provenancedBuildSha))
        {
            try
            {
                var provenance = await buildProvenanceVerifier.VerifyAsync(
                    new BuildProvenanceContext(
                        runId,
                        provenancedBuildSha,
                        sourceSha,
                        providerName,
                        metadata.Repository,
                        metadata.Source,
                        metadata.Target,
                        targetSha),
                    cancellationToken);
                buildProvenanceVerified = provenance.Verified;
                if (!provenance.Verified)
                {
                    AddError(
                        string.IsNullOrWhiteSpace(provenance.Error)
                            ? "Independent trusted build provenance was not verified."
                            : provenance.Error);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                AddError($"Build provenance verification failed ({exception.GetType().Name}).");
            }
        }

        var coverageResult = calculator.Calculate(
            compareResult?.Files ?? Array.Empty<DiffFile>(),
            coverage);
        foreach (var calculationError in coverageResult.Errors)
        {
            AddError(calculationError);
        }

        var identityVerified =
            metadataValid &&
            sourceSha is not null &&
            targetSha is not null &&
            baselineSha is not null &&
            InputValidation.TryNormalizeCommitSha(metadata.BuildSha, out var verifiedBuildSha) &&
            string.Equals(verifiedBuildSha, sourceSha, StringComparison.Ordinal);
        var providerComplete =
            compareResult is { IsComplete: true } &&
            compareResult.Errors.Count == 0;
        var trusted =
            identityVerified &&
            buildProvenanceVerified &&
            providerComplete &&
            coverageResult.CoverageRate.HasValue &&
            coverageResult.Errors.Count == 0 &&
            errors.Count == 0;

        if (!trusted && errors.Count == 0)
        {
            AddError("Comparison result could not be verified as trusted.");
        }

        var redactedErrors = errors
            .Select(error => SensitiveRedaction.Redact(error, repositoryToken, configuredToken))
            .Where(error => !string.IsNullOrWhiteSpace(error))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return new CoverageComparisonResult
        {
            RunId = runId,
            Status = trusted ? RunStatuses.Completed : RunStatuses.Undetermined,
            Trusted = trusted,
            BuildProvenanceVerified = buildProvenanceVerified,
            Source = metadata.Source,
            Target = metadata.Target,
            Provider = providerName,
            Repository = metadata.Repository,
            IssueKey = metadata.IssueKey,
            BuildSha = string.IsNullOrWhiteSpace(metadata.BuildSha) ? null : metadata.BuildSha.Trim(),
            SourceSha = sourceSha,
            TargetSha = targetSha,
            BaselineSha = baselineSha,
            MergeBaseSha = mergeBaseSha,
            ChangedFiles = coverageResult.ChangedFiles,
            ChangedLines = coverageResult.ChangedLines,
            CoveredChangedLines = coverageResult.CoveredChangedLines,
            UncoveredChangedLines = coverageResult.UncoveredChangedLines,
            CoverageRate = trusted ? coverageResult.CoverageRate : null,
            UncoveredFiles = coverageResult.UncoveredFiles,
            UncoveredLines = coverageResult.UncoveredLines,
            UnmappedCoverageFiles = coverageResult.UnmappedCoverageFiles,
            Errors = redactedErrors,
            GeneratedAt = DateTimeOffset.UtcNow
        };
    }

    private async Task<CoberturaParseResult> ParseCoverageAsync(
        RunMetadata metadata,
        CancellationToken cancellationToken)
    {
        var pathPrefix = string.IsNullOrWhiteSpace(metadata.PathPrefix)
            ? configuration["COVERAGE_PATH_PREFIX"]
            : metadata.PathPrefix;
        await using var stream = await artifactStore.OpenReadAsync(
            RunKey(metadata.RunId, "coverage.xml"),
            cancellationToken);
        if (stream is null)
        {
            return new CoberturaParseResult
            {
                Errors = ["Stored raw Cobertura XML is missing."]
            };
        }

        return await coberturaParser.ParseAsync(stream, pathPrefix, cancellationToken);
    }

    private async Task<IReadOnlyList<string>> SendNotificationsAsync(
        CoverageComparisonResult result,
        CancellationToken cancellationToken)
    {
        var enabledChannels = notificationChannels.Where(channel => channel.IsEnabled).ToArray();
        if (enabledChannels.Length == 0)
        {
            return Array.Empty<string>();
        }

        var message = new NotificationMessage(
            result.RunId,
            result.Status,
            result.Trusted,
            result.Source,
            result.Target,
            result.Provider,
            result.Repository,
            result.IssueKey,
            result.ChangedLines,
            result.CoveredChangedLines,
            result.UncoveredChangedLines,
            result.CoverageRate,
            result.Errors.Count,
            BuildReportUrl(result.RunId));
        var errors = new List<string>();

        foreach (var channel in enabledChannels)
        {
            try
            {
                await channel.SendAsync(message, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (NotificationException exception)
            {
                errors.Add($"Notification ({channel.Name}) failed: {exception.Message}");
                logger.LogWarning(
                    "Notification channel {Channel} failed for run {RunId}.",
                    channel.Name,
                    result.RunId);
            }
            catch (Exception exception)
            {
                errors.Add($"Notification ({channel.Name}) failed ({exception.GetType().Name}).");
                logger.LogWarning(
                    "Notification channel {Channel} failed for run {RunId}.",
                    channel.Name,
                    result.RunId);
            }
        }

        return errors;
    }

    private string? BuildReportUrl(string runId)
    {
        var relativePath = $"/api/coverage/runs/{runId}/report.html";
        var configuredBase = configuration["COVERAGE_PUBLIC_BASE_URL"]?.Trim();
        if (!string.IsNullOrWhiteSpace(configuredBase) &&
            Uri.TryCreate(configuredBase, UriKind.Absolute, out var baseUri) &&
            (baseUri.Scheme == Uri.UriSchemeHttps || baseUri.Scheme == Uri.UriSchemeHttp) &&
            string.IsNullOrEmpty(baseUri.UserInfo) &&
            baseUri.Query.Length == 0 &&
            baseUri.Fragment.Length == 0 &&
            !configuredBase.Any(char.IsControl))
        {
            return configuredBase.TrimEnd('/') + relativePath;
        }

        return relativePath;
    }

    private async Task<RunQueryResponse> BuildRunResponseAsync(
        string runId,
        RunMetadata metadata,
        CancellationToken cancellationToken)
    {
        var state = await ReadStateAsync(runId, cancellationToken)
            ?? new RunState(runId, RunStatuses.Received, metadata.ReceivedAt);
        var resultText = await artifactStore.ReadTextAsync(
            RunKey(runId, "result.json"),
            cancellationToken);
        CoverageComparisonResult? result = null;
        if (!string.IsNullOrWhiteSpace(resultText))
        {
            result = JsonSerializer.Deserialize<CoverageComparisonResult>(
                resultText,
                DispatcherJson.Options);
        }

        return new RunQueryResponse(
            metadata.RunId,
            state.Status,
            metadata.ReceivedAt,
            state.UpdatedAt,
            metadata.ServiceUk,
            metadata.ReportType,
            metadata.Env,
            metadata.InstanceId,
            metadata.FileName,
            metadata.Source,
            metadata.Target,
            metadata.Provider,
            metadata.Repository,
            metadata.IssueKey,
            metadata.BuildSha,
            metadata.PathPrefix,
            result is null ? null : $"/api/coverage/runs/{runId}/report.html",
            result);
    }

    private async Task<RunMetadata?> ReadMetadataAsync(
        string runId,
        CancellationToken cancellationToken)
    {
        var text = await artifactStore.ReadTextAsync(
            RunKey(runId, "metadata.json"),
            cancellationToken);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return JsonSerializer.Deserialize<RunMetadata>(text, DispatcherJson.Options);
    }

    private async Task<RunState?> ReadStateAsync(
        string runId,
        CancellationToken cancellationToken)
    {
        var text = await artifactStore.ReadTextAsync(
            RunKey(runId, "state.json"),
            cancellationToken);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return JsonSerializer.Deserialize<RunState>(text, DispatcherJson.Options);
    }

    private Task WriteMetadataAsync(RunMetadata metadata, CancellationToken cancellationToken) =>
        artifactStore.WriteTextAsync(
            RunKey(metadata.RunId, "metadata.json"),
            JsonSerializer.Serialize(metadata, DispatcherJson.Options),
            cancellationToken);

    private Task WriteStateAsync(string runId, string status, CancellationToken cancellationToken)
    {
        var state = new RunState(runId, status, DateTimeOffset.UtcNow);
        return artifactStore.WriteTextAsync(
            RunKey(runId, "state.json"),
            JsonSerializer.Serialize(state, DispatcherJson.Options),
            cancellationToken);
    }

    private string? GetConfiguredToken(string providerName)
    {
        return providerName.ToLowerInvariant() switch
        {
            "github" => configuration["GITHUB_TOKEN"],
            "gitlab" => configuration["GITLAB_TOKEN"],
            _ => null
        };
    }

    private CoverageComparisonResult CreateFailureResult(RunMetadata metadata, string error)
    {
        return new CoverageComparisonResult
        {
            RunId = metadata.RunId,
            Status = RunStatuses.Failed,
            Trusted = false,
            Source = metadata.Source,
            Target = metadata.Target,
            Provider = metadata.Provider,
            Repository = metadata.Repository,
            IssueKey = metadata.IssueKey,
            BuildSha = string.IsNullOrWhiteSpace(metadata.BuildSha) ? null : metadata.BuildSha.Trim(),
            CoverageRate = null,
            Errors = [error],
            GeneratedAt = DateTimeOffset.UtcNow
        };
    }

    private static string? NormalizeShaOrNull(
        string? sha,
        string label,
        Action<string> addError,
        bool required = true)
    {
        if (string.IsNullOrWhiteSpace(sha))
        {
            if (required)
            {
                addError($"Resolved {label} SHA is missing; the comparison cannot be verified.");
            }

            return null;
        }

        if (!InputValidation.TryNormalizeCommitSha(sha, out var normalized))
        {
            addError($"Resolved {label} SHA is not a valid full Git commit SHA.");
            return null;
        }

        return normalized;
    }

    private string ReadField(IFormCollection form, string name, int maxLength)
    {
        var value = form[name].ToString().Trim();
        if (value.Length > maxLength)
        {
            throw new IngestValidationException(
                $"multipart field '{name}' exceeds {maxLength} characters.");
        }

        return value;
    }

    private static string RunKey(string runId, string fileName) =>
        $"runs/{runId}/{fileName}";

    private static bool TryNormalizeRunId(string? runId, out string normalizedRunId)
    {
        normalizedRunId = "";
        if (string.IsNullOrWhiteSpace(runId) ||
            runId.Length != 32 ||
            !runId.All(Uri.IsHexDigit))
        {
            return false;
        }

        normalizedRunId = runId.ToLowerInvariant();
        return true;
    }

    private static long GetPositiveLong(string? value, long fallback)
    {
        return long.TryParse(
            value,
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var parsed) && parsed > 0
            ? parsed
            : fallback;
    }

    private static class InputValidation
    {
        public static bool TryValidateRepository(string provider, string repository, out string error)
        {
            error = "";
            if (string.IsNullOrWhiteSpace(repository) || repository.Length > 512)
            {
                error = "repository is required and must be 512 characters or fewer.";
                return false;
            }

            if (repository[0] == '/' || repository[^1] == '/' ||
                repository.Contains('\\', StringComparison.Ordinal) ||
                repository.Contains('?', StringComparison.Ordinal) ||
                repository.Contains('#', StringComparison.Ordinal) ||
                repository.Any(char.IsControl))
            {
                error = "repository must be a repo-relative owner/project path, not a URL or filesystem path.";
                return false;
            }

            var segments = repository.Split('/');
            var normalizedProvider = provider.Trim().ToLowerInvariant();
            if (normalizedProvider == "github" && segments.Length != 2)
            {
                error = "GitHub repository must use the owner/repository format.";
                return false;
            }

            if (normalizedProvider == "gitlab" && (segments.Length < 2 || segments.Length > 20))
            {
                error = "GitLab repository must use the group[/subgroup]/project format.";
                return false;
            }

            if (normalizedProvider is not ("github" or "gitlab"))
            {
                error = "provider must be github or gitlab.";
                return false;
            }

            foreach (var segment in segments)
            {
                if (segment.Length is 0 or > 100 || segment is "." or ".." ||
                    !segment.All(IsRepositorySegmentCharacter))
                {
                    error = "repository contains an invalid path segment.";
                    return false;
                }
            }

            return true;
        }

        public static bool TryValidateRef(string? reference, string fieldName, out string error)
        {
            error = "";
            if (string.IsNullOrWhiteSpace(reference) || reference.Length > 255)
            {
                error = $"{fieldName} is required and must be 255 characters or fewer.";
                return false;
            }

            if (reference == "@" ||
                reference.StartsWith('/') ||
                reference.EndsWith('/') ||
                reference.StartsWith('.') ||
                reference.EndsWith('.') ||
                reference.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
                reference.Contains("..", StringComparison.Ordinal) ||
                reference.Contains("//", StringComparison.Ordinal) ||
                reference.Contains("@{", StringComparison.Ordinal) ||
                reference.Contains('\\', StringComparison.Ordinal) ||
                reference.Any(character =>
                    char.IsControl(character) ||
                    char.IsWhiteSpace(character) ||
                    character is '~' or '^' or ':' or '?' or '*' or '['))
            {
                error = $"{fieldName} is not a valid Git reference.";
                return false;
            }

            foreach (var segment in reference.Split('/'))
            {
                if (segment.Length == 0 ||
                    segment.StartsWith('.') ||
                    segment.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                {
                    error = $"{fieldName} is not a valid Git reference.";
                    return false;
                }
            }

            return true;
        }

        public static bool TryNormalizeCommitSha(string? sha, out string normalizedSha)
        {
            normalizedSha = "";
            if (string.IsNullOrWhiteSpace(sha))
            {
                return false;
            }

            var candidate = sha.Trim();
            if (candidate.Length is not (40 or 64) || !candidate.All(Uri.IsHexDigit))
            {
                return false;
            }

            normalizedSha = candidate.ToLowerInvariant();
            return true;
        }

        private static bool IsRepositorySegmentCharacter(char character) =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-';
    }

    private static class SensitiveRedaction
    {
        public static string Redact(string? text, params string?[] secrets)
        {
            if (string.IsNullOrEmpty(text))
            {
                return "";
            }

            var result = text;
            foreach (var secret in secrets)
            {
                if (!string.IsNullOrEmpty(secret) && secret.Length >= 4)
                {
                    result = result.Replace(secret, "***", StringComparison.Ordinal);
                }
            }

            return result;
        }
    }
}
