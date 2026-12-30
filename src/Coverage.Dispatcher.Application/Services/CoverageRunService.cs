using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Xml;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Coverage.Dispatcher.Application;

public sealed class CoverageRunService(
    IArtifactStore artifactStore,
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
    private readonly ConcurrentDictionary<string, byte> activeReports = new(StringComparer.OrdinalIgnoreCase);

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

        var serviceUk = ReadField(form, "serviceUk", 512);
        var env = ReadField(form, "env", 128);
        var issueKey = ReadField(form, "issueKey", 512);
        var name = ReportName.Create(serviceUk, env, issueKey);
        var buildSha = ReadField(form, "buildSha", 128);
        if (buildSha.Length > 0 && !InputValidation.TryNormalizeCommitSha(buildSha, out _))
            throw new IngestValidationException("buildSha must be a full Git commit SHA.");

        // Do not supersede a valid snapshot with a truncated or non-XML upload.
        await ValidateSnapshotAsync(file, cancellationToken);

        if (!activeReports.TryAdd(name, 0))
            throw new RunComparisonConflictException();

        try
        {
            _ = await ReadReportAsync(name, cancellationToken, forReplacement: true);

            var fileName = $"{name}.xml";
            var xmlReplaced = false;
            try
            {
                await using (var stream = file.OpenReadStream())
                {
                    await artifactStore.WriteAsync(fileName, stream, cancellationToken);
                    xmlReplaced = true;
                }

                var report = new ReportResponse
                {
                    FileName = fileName,
                    Status = ReportStatuses.Received,
                    ServiceUk = serviceUk,
                    Env = env,
                    IssueKey = issueKey,
                    BuildSha = buildSha,
                    ReceivedAt = DateTimeOffset.UtcNow
                };
                await WriteReportAsync(name, report, cancellationToken);
            }
            catch
            {
                if (xmlReplaced)
                {
                    await InvalidateReportJsonAsync(name);
                }

                throw;
            }

            await artifactStore.DeleteAsync($"{name}.html", cancellationToken);

            logger.LogInformation("Stored coverage report {FileName}.", fileName);
            return new IngestResponse(fileName, ReportStatuses.Received);
        }
        finally
        {
            activeReports.TryRemove(name, out _);
        }
    }

    private async Task InvalidateReportJsonAsync(string name)
    {
        var fileName = $"{name}.json";
        try
        {
            await artifactStore.DeleteAsync(fileName, CancellationToken.None);
            logger.LogWarning(
                "Invalidated report metadata {FileName} after an upload replacement failure.",
                fileName);
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Failed to invalidate report metadata {FileName} after an upload replacement failure.",
                fileName);
            throw;
        }
    }

    public Task<ReportResponse?> GetReportAsync(string name, CancellationToken cancellationToken) =>
        ReadReportAsync(name, cancellationToken);

    public async Task<ReportResponse?> CompareAsync(CompareRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateComparisonRequest(request);

        var serviceUk = request.ServiceUk?.Trim() ?? "";
        var env = request.Env?.Trim() ?? "";
        var issueKey = request.IssueKey?.Trim() ?? "";
        var name = ReportName.Create(serviceUk, env, issueKey);
        var requestedBuildSha = request.BuildSha?.Trim() ?? "";

        if (!activeReports.TryAdd(name, 0))
            throw new RunComparisonConflictException();

        try
        {
            var report = await ReadReportAsync(name, cancellationToken);
            if (report is null)
            {
                return null;
            }

            var storedBuildSha = report.BuildSha.Trim();
            if (requestedBuildSha.Length > 0 &&
                storedBuildSha.Length > 0 &&
                !string.Equals(storedBuildSha, requestedBuildSha, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var effectiveBuildSha = storedBuildSha.Length > 0 ? storedBuildSha : requestedBuildSha;
            var input = BuildComparisonInput(request, effectiveBuildSha);
            report = report with { BuildSha = effectiveBuildSha };

            return await CompareStoredAsync(name, report, input, cancellationToken);
        }
        finally
        {
            activeReports.TryRemove(name, out _);
        }
    }

    public async Task<Stream?> OpenReportAsync(string name, CancellationToken cancellationToken)
    {
        var report = await ReadReportAsync(name, cancellationToken);
        if (report?.Result is null)
        {
            return null;
        }

        return await artifactStore.OpenReadAsync($"{name}.html", cancellationToken);
    }

    public async Task<Stream?> OpenCoverageAsync(string name, CancellationToken cancellationToken)
    {
        if (await ReadReportAsync(name, cancellationToken) is null)
        {
            return null;
        }

        return await artifactStore.OpenReadAsync($"{name}.xml", cancellationToken);
    }

    private async Task<ReportResponse> CompareStoredAsync(
        string name,
        ReportResponse report,
        ComparisonInput input,
        CancellationToken cancellationToken)
    {
        report = report with { Status = ReportStatuses.Comparing, Result = null, ReportUrl = null };
        await WriteReportAsync(name, report, cancellationToken);

        try
        {
            var result = await ExecuteComparisonAsync(name, input, cancellationToken);
            var updated = ApplyResult(name, report, result);
            await reportBuilder.BuildAndSaveAsync(name, updated, cancellationToken);

            var notificationErrors = await SendNotificationsAsync(name, updated, cancellationToken);
            if (notificationErrors.Count > 0)
            {
                result = result with
                {
                    Errors = result.Errors.Concat(notificationErrors).ToArray(),
                    GeneratedAt = DateTimeOffset.UtcNow
                };
                updated = updated with { Result = result };
                await reportBuilder.BuildAndSaveAsync(name, updated, CancellationToken.None);
            }

            logger.LogInformation(
                "Coverage comparison finished for report {FileName} with status {Status}.",
                updated.FileName,
                result.Status);
            return updated;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var result = CreateFailureResult(input, "Comparison was canceled before it completed.");
            var updated = ApplyResult(name, report, result);
            await reportBuilder.BuildAndSaveAsync(name, updated, CancellationToken.None);
            return updated;
        }
        catch (Exception exception)
        {
            var configuredToken = GetConfiguredToken(input.Provider);
            var safeMessage = SensitiveRedaction.Redact(exception.Message, input.RepositoryToken, configuredToken);
            if (string.IsNullOrWhiteSpace(safeMessage))
            {
                safeMessage = exception.GetType().Name;
            }

            logger.LogError(
                "Coverage comparison failed for report {FileName} ({ExceptionType}): {SafeMessage}",
                report.FileName,
                exception.GetType().Name,
                safeMessage);
            var result = CreateFailureResult(input, $"Comparison failed: {safeMessage}");
            var updated = ApplyResult(name, report, result);
            await reportBuilder.BuildAndSaveAsync(name, updated, CancellationToken.None);
            return updated;
        }
    }

    private async Task<ReportResponse?> ReadReportAsync(
        string name, CancellationToken cancellationToken, bool forReplacement = false)
    {
        if (!ReportName.IsValid(name))
            return null;

        var text = await artifactStore.ReadTextAsync($"{name}.json", cancellationToken);
        if (text is null)
            return null;

        ReportResponse? report;
        try
        {
            report = JsonSerializer.Deserialize<ReportResponse>(text, DispatcherJson.Options);
        }
        catch (JsonException)
        {
            report = null;
        }

        // A case-insensitive file system may have resolved a different report.
        if (report is not null && report.FileName == $"{name}.xml" &&
            $"{report.ServiceUk}~{report.Env}~{report.IssueKey}" == name)
            return report;

        if (forReplacement)
            throw new IngestValidationException("Existing report metadata is invalid or belongs to another report.");

        return null;
    }

    private Task WriteReportAsync(
        string name,
        ReportResponse report,
        CancellationToken cancellationToken) =>
        artifactStore.WriteTextAsync(
            $"{name}.json",
            JsonSerializer.Serialize(report, DispatcherJson.Options),
            cancellationToken);

    private static ReportResponse ApplyResult(
        string name,
        ReportResponse report,
        CoverageComparisonResult result) =>
        report with
        {
            Status = result.Status,
            ReportUrl = RelativeReportUrl(name),
            Result = result
        };

    private async Task<CoverageComparisonResult> ExecuteComparisonAsync(
        string name,
        ComparisonInput input,
        CancellationToken cancellationToken)
    {
        var providerName = input.Provider.Trim().ToLowerInvariant();
        var provider = gitProviders.FirstOrDefault(
            candidate => candidate.Name.Equals(providerName, StringComparison.OrdinalIgnoreCase));
        var configuredToken = GetConfiguredToken(providerName);
        var tokenForRequest = !string.IsNullOrWhiteSpace(input.RepositoryToken)
            ? input.RepositoryToken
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
            AddError($"Unsupported provider '{input.Provider}'. Supported providers: github and gitlab.");
            metadataValid = false;
        }

        if (!InputValidation.TryValidateRepository(providerName, input.Repository, out var repositoryError))
        {
            AddError($"repository: {repositoryError}");
            metadataValid = false;
        }

        if (input.PullRequestNumber is null &&
            !InputValidation.TryValidateRef(input.Target, "target", out var targetError))
        {
            AddError($"target: {targetError}");
            metadataValid = false;
        }

        if (input.PullRequestNumber is null &&
            !InputValidation.TryValidateRef(input.Source, "source", out var sourceError))
        {
            AddError($"source: {sourceError}");
            metadataValid = false;
        }

        if (!InputValidation.TryNormalizeCommitSha(input.BuildSha, out var buildSha))
        {
            AddError("buildSha is missing or invalid; a full 40- or 64-character Git commit SHA is required.");
            metadataValid = false;
        }

        GitPullRequest? pullRequest = null;
        if (metadataValid && input.PullRequestNumber is int number)
        {
            if (provider is not IPullRequestResolver resolver)
            {
                AddError("The provider does not support pull request comparison.");
                metadataValid = false;
            }
            else
            {
                try
                {
                    pullRequest = await resolver.ResolveAsync(
                        input.Repository, number, buildSha, tokenForRequest, cancellationToken);
                }
                catch (InvalidOperationException exception)
                {
                    AddError($"GitHub PR #{number}: {exception.Message}");
                    metadataValid = false;
                }
            }
        }

        var source = pullRequest?.SourceSha ?? input.Source;
        var target = pullRequest?.TargetSha ?? input.Target;
        GitCompareResult? compareResult = null;
        if (metadataValid && provider is not null)
        {
            try
            {
                compareResult = await provider.CompareAsync(
                    new GitCompareRequest(
                        input.Repository,
                        target,
                        source,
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

        var sourceSha = NormalizeShaOrNull(compareResult?.SourceSha, "source", AddError, compareResult is not null);
        var targetSha = NormalizeShaOrNull(compareResult?.TargetSha, "target", AddError, compareResult is not null);
        var baselineSha = NormalizeShaOrNull(compareResult?.BaselineSha, "comparison baseline", AddError, compareResult is not null);
        var mergeBaseSha = NormalizeShaOrNull(compareResult?.MergeBaseSha, "merge-base", AddError, required: false);

        if (sourceSha is not null &&
            InputValidation.TryNormalizeCommitSha(input.BuildSha, out var normalizedBuildSha) &&
            !string.Equals(normalizedBuildSha, sourceSha, StringComparison.Ordinal))
        {
            AddError(
                $"Build commit '{normalizedBuildSha}' does not match the resolved source SHA '{sourceSha}'.");
        }

        if (pullRequest is not null &&
            (sourceSha != pullRequest.SourceSha || targetSha != pullRequest.TargetSha ||
             (sourceSha == pullRequest.MergeCommitSha && baselineSha != targetSha)))
        {
            AddError("GitHub comparison does not match the pinned PR commits or merge parent.");
            metadataValid = false;
        }

        var buildProvenanceVerified = false;
        if (metadataValid &&
            sourceSha is not null &&
            InputValidation.TryNormalizeCommitSha(input.BuildSha, out var provenancedBuildSha))
        {
            try
            {
                var provenance = await buildProvenanceVerifier.VerifyAsync(
                    new BuildProvenanceContext(
                        $"{name}.xml",
                        provenancedBuildSha,
                        sourceSha,
                        providerName,
                        input.Repository,
                        input.Source,
                        input.Target,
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

        var coverageResult = compareResult is null
            ? new ChangeCoverageResult()
            : calculator.Calculate(
                compareResult.Files,
                await ParseCoverageAsync(
                    name,
                    input.PathPrefix,
                    input.RepositorySubdirectory,
                    cancellationToken));
        foreach (var calculationError in coverageResult.Errors)
        {
            AddError(calculationError);
        }

        var identityVerified =
            metadataValid &&
            sourceSha is not null &&
            targetSha is not null &&
            baselineSha is not null &&
            InputValidation.TryNormalizeCommitSha(input.BuildSha, out var verifiedBuildSha) &&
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
            .Select(error => SensitiveRedaction.Redact(error, input.RepositoryToken, configuredToken))
            .Where(error => !string.IsNullOrWhiteSpace(error))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return new CoverageComparisonResult
        {
            Status = trusted ? ReportStatuses.Completed : ReportStatuses.Undetermined,
            Trusted = trusted,
            BuildProvenanceVerified = buildProvenanceVerified,
            PullRequest = pullRequest,
            Source = pullRequest?.HeadRef ?? input.Source,
            Target = pullRequest?.BaseRef ?? input.Target,
            Provider = providerName,
            Repository = input.Repository,
            PullRequestNumber = input.PullRequestNumber,
            SourceSha = sourceSha,
            TargetSha = targetSha,
            BaselineSha = baselineSha,
            MergeBaseSha = mergeBaseSha,
            ChangedFiles = coverageResult.ChangedFiles,
            ChangedLines = coverageResult.ChangedLines,
            CoveredChangedLines = coverageResult.CoveredChangedLines,
            UncoveredChangedLines = coverageResult.UncoveredChangedLines,
            ObservedCoverageRate = identityVerified && providerComplete ? coverageResult.CoverageRate : null,
            CoverageRate = trusted ? coverageResult.CoverageRate : null,
            UncoveredFiles = coverageResult.UncoveredFiles,
            UncoveredLines = coverageResult.UncoveredLines,
            UnmappedCoverageFiles = coverageResult.UnmappedCoverageFiles,
            Errors = redactedErrors,
            GeneratedAt = DateTimeOffset.UtcNow
        };
    }

    private async Task<CoberturaParseResult> ParseCoverageAsync(
        string name,
        string pathPrefix,
        string repositorySubdirectory,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(pathPrefix))
        {
            pathPrefix = configuration["COVERAGE_PATH_PREFIX"] ?? "";
        }

        await using var stream = await artifactStore.OpenReadAsync($"{name}.xml", cancellationToken);
        if (stream is null)
        {
            return new CoberturaParseResult
            {
                Errors = ["Stored raw Cobertura XML is missing."]
            };
        }

        return await coberturaParser.ParseAsync(
            stream,
            pathPrefix,
            cancellationToken,
            repositorySubdirectory);
    }

    private async Task<IReadOnlyList<string>> SendNotificationsAsync(
        string name,
        ReportResponse report,
        CancellationToken cancellationToken)
    {
        var result = report.Result;
        if (result is null)
        {
            return Array.Empty<string>();
        }

        var enabledChannels = notificationChannels.Where(channel => channel.IsEnabled).ToArray();
        if (enabledChannels.Length == 0)
        {
            return Array.Empty<string>();
        }

        var message = new NotificationMessage(
            report.FileName,
            result.Status,
            result.Trusted,
            result.Source,
            result.Target,
            result.Provider,
            result.Repository,
            report.IssueKey,
            result.ChangedLines,
            result.CoveredChangedLines,
            result.UncoveredChangedLines,
            result.CoverageRate,
            result.Errors.Count,
            BuildNotificationReportUrl(name));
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
                    "Notification channel {Channel} failed for report {FileName}.",
                    channel.Name,
                    report.FileName);
            }
            catch (Exception exception)
            {
                errors.Add($"Notification ({channel.Name}) failed ({exception.GetType().Name}).");
                logger.LogWarning(
                    "Notification channel {Channel} failed for report {FileName}.",
                    channel.Name,
                    report.FileName);
            }
        }

        return errors;
    }

    private static string RelativeReportUrl(string name) =>
        $"/api/coverage/reports/{name}.html";

    private string? BuildNotificationReportUrl(string name)
    {
        var relativePath = RelativeReportUrl(name);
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

    private ComparisonInput BuildComparisonInput(CompareRequest request, string buildSha)
    {
        var explicitRefs = request.Source is not null || request.Target is not null;
        if (request.PullRequestNumber.HasValue && explicitRefs)
        {
            throw new IngestValidationException(
                "Specify pullRequestNumber or source/target, not both.");
        }

        var pullRequestNumber = explicitRefs ? null : request.PullRequestNumber;
        if (pullRequestNumber is null && !explicitRefs)
        {
            throw new IngestValidationException(
                "Specify a GitHub repository and pullRequestNumber, or provider, repository, source and target.");
        }

        var provider = pullRequestNumber.HasValue
            ? string.IsNullOrWhiteSpace(request.Provider)
                ? "github"
                : request.Provider.Trim().ToLowerInvariant()
            : request.Provider?.Trim().ToLowerInvariant() ?? "";
        var repository = request.Repository?.Trim() ?? "";
        var source = pullRequestNumber.HasValue ? "" : request.Source?.Trim() ?? "";
        var target = pullRequestNumber.HasValue ? "" : request.Target?.Trim() ?? "";
        var repositorySubdirectory = request.RepositorySubdirectory?.Trim() ?? "";
        if (repositorySubdirectory.Length != 0 &&
            !UnifiedDiffParser.TryNormalizeRepositoryPath(
                repositorySubdirectory,
                out repositorySubdirectory,
                out var subdirectoryError))
        {
            throw new IngestValidationException($"repositorySubdirectory: {subdirectoryError}");
        }

        if (pullRequestNumber.HasValue)
        {
            if (pullRequestNumber <= 0 ||
                provider != "github" ||
                !InputValidation.TryValidateRepository("github", repository, out _) ||
                !InputValidation.TryNormalizeCommitSha(buildSha, out _))
            {
                throw new IngestValidationException(
                    "PR comparison requires github, owner/repo, positive pullRequestNumber and buildSha.");
            }
        }
        else if (!InputValidation.TryValidateRepository(provider, repository, out _) ||
                 !InputValidation.TryValidateRef(source, "source", out _) ||
                 !InputValidation.TryValidateRef(target, "target", out _))
        {
            throw new IngestValidationException(
                "Specify a GitHub repository and pullRequestNumber, or provider, repository, source and target.");
        }

        return new ComparisonInput(
            pullRequestNumber,
            provider,
            repository,
            source,
            target,
            buildSha,
            repositorySubdirectory,
            request.PathPrefix?.Trim() ?? "",
            string.IsNullOrWhiteSpace(request.RepositoryToken) ? null : request.RepositoryToken.Trim());
    }

    private static void ValidateComparisonRequest(CompareRequest request)
    {
        ValidateLength(request.ServiceUk, "serviceUk", 512);
        ValidateLength(request.Env, "env", 128);
        ValidateLength(request.IssueKey, "issueKey", 512);
        if (!string.IsNullOrWhiteSpace(request.BuildSha) &&
            !InputValidation.TryNormalizeCommitSha(request.BuildSha, out _))
        {
            throw new IngestValidationException("buildSha must be a full Git commit SHA.");
        }

        ValidateLength(request.Provider, "provider", 64);
        ValidateLength(request.Repository, "repository", 512);
        ValidateLength(request.Source, "source", 255);
        ValidateLength(request.Target, "target", 255);
        ValidateLength(request.RepositorySubdirectory, "repositorySubdirectory", 1024);
        ValidateLength(request.PathPrefix, "pathPrefix", 1024);
        ValidateLength(request.RepositoryToken, "repositoryToken", 8192);
    }

    private static void ValidateLength(string? value, string fieldName, int maxLength)
    {
        if (value is not null && value.Length > maxLength)
        {
            throw new IngestValidationException(
                $"Compare field '{fieldName}' exceeds {maxLength} characters.");
        }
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

    private static CoverageComparisonResult CreateFailureResult(
        ComparisonInput input,
        string error)
    {
        return new CoverageComparisonResult
        {
            PullRequestNumber = input.PullRequestNumber,
            Status = ReportStatuses.Failed,
            Trusted = false,
            Source = input.Source,
            Target = input.Target,
            Provider = input.Provider,
            Repository = input.Repository,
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

    private static async Task ValidateSnapshotAsync(IFormFile file, CancellationToken cancellationToken)
    {
        await using var stream = file.OpenReadStream();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            Async = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        });
        try
        {
            if (await reader.MoveToContentAsync() != XmlNodeType.Element || reader.LocalName != "coverage")
            {
                throw new IngestValidationException("Expected a Cobertura coverage document.");
            }

            while (await reader.ReadAsync())
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        catch (XmlException)
        {
            throw new IngestValidationException("Invalid Cobertura XML.");
        }
    }

    private sealed record ComparisonInput(
        int? PullRequestNumber,
        string Provider,
        string Repository,
        string Source,
        string Target,
        string BuildSha,
        string RepositorySubdirectory,
        string PathPrefix,
        string? RepositoryToken);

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
