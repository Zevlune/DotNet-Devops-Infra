using System.Diagnostics;
using System.Net.Http.Headers;
using System.Xml;

namespace Coverage.Sidecar;

public sealed class SnapshotService(
    DispatcherUploadClient uploadClient,
    IConfiguration configuration,
    ILogger<SnapshotService> logger)
{
    private const string BuildShaConfigurationKey = "COVERAGE_BUILD_SHA";
    private const int MaxIssueKeyLength = 512;
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task<SnapshotResponse> CreateAndUploadAsync(SnapshotRequest request,
        CancellationToken cancellationToken)
    {
        var uri = ResolveUploadUrl(request.UploadUrl, configuration["COVERAGE_UPLOAD_URL"]);
        var serviceUk = request.ServiceUk?.Trim();
        var environment = request.Env?.Trim();
        var reportType = request.ReportType;
        var timeoutSeconds = request.TimeoutSeconds ?? 120;
        var issueKey = request.IssueKey?.Trim();
        var buildSha = ResolveBuildSha(request.BuildSha, configuration[BuildShaConfigurationKey]);

        if (string.IsNullOrWhiteSpace(serviceUk))
        {
            throw new ArgumentException("serviceUk is required.");
        }

        if (string.IsNullOrWhiteSpace(environment))
        {
            throw new ArgumentException("env is required.");
        }

        if (timeoutSeconds <= 0)
        {
            throw new ArgumentException("timeoutSeconds must be greater than 0.");
        }

        if (!string.IsNullOrEmpty(issueKey) && issueKey.Length > MaxIssueKeyLength)
        {
            throw new ArgumentException($"issueKey must be {MaxIssueKeyLength} characters or fewer.");
        }

        if (!await gate.WaitAsync(0, cancellationToken))
        {
            throw new SnapshotBusyException();
        }

        string? path = null;
        var elapsed = Stopwatch.StartNew();
        var stage = "prepare";
        try
        {
            logger.LogInformation(
                "Snapshot requested. ServiceUk={ServiceUk} Env={Env} IssueKey={IssueKey} ReportType={ReportType} BuildSha={BuildSha} TimeoutSeconds={TimeoutSeconds}",
                LogText.SingleLine(serviceUk), LogText.SingleLine(environment), LogText.SingleLine(issueKey),
                reportType, buildSha, timeoutSeconds);
            var dir = "/coverage/snapshots";
            Directory.CreateDirectory(dir);
            var fileName = $"coverage-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.xml";
            path = Path.Combine(dir, fileName);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            stage = "snapshot";
            logger.LogInformation("Starting dotnet-coverage snapshot. SessionId={SessionId} Path={Path}",
                LogText.SingleLine(serviceUk), path);
            var start = new ProcessStartInfo("dotnet-coverage")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add("snapshot");
            start.ArgumentList.Add("--output");
            start.ArgumentList.Add(path);
            start.ArgumentList.Add(serviceUk);
            using var process = Process.Start(start) ??
                                throw new InvalidOperationException("Could not start dotnet-coverage.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                await Task.WhenAll(stdout, stderr);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                throw;
            }

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"dotnet-coverage exited with {process.ExitCode}: {LogText.SingleLine(await stderr, 2048)} {LogText.SingleLine(await stdout, 2048)}");
            }

            stage = "validate-xml";
            var file = new FileInfo(path);
            if (!file.Exists || file.Length == 0)
            {
                throw new InvalidOperationException("dotnet-coverage did not produce a snapshot.");
            }

            using (var xml = XmlReader.Create(path,
                       new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
            {
                if (xml.MoveToContent() != XmlNodeType.Element || xml.LocalName != "coverage")
                {
                    throw new InvalidOperationException(
                        "Snapshot is not a Cobertura XML document. Set DOTNET_COVERAGE_FORMAT=cobertura in the application.");
                }
            }

            logger.LogInformation("Cobertura snapshot ready. Path={Path} Bytes={Bytes} ElapsedMs={ElapsedMs}",
                path, file.Length, elapsed.ElapsedMilliseconds);
            stage = "upload";
            using var form = new MultipartFormDataContent();
            await using var stream = File.OpenRead(path);
            using var content = new StreamContent(stream);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/xml");
            form.Add(content, "file", fileName);
            form.Add(new StringContent(serviceUk), "serviceUk");
            form.Add(new StringContent(reportType.ToString()), "reportType");
            form.Add(new StringContent(environment), "env");
            form.Add(new StringContent(fileName), "fileName");
            if (!string.IsNullOrEmpty(issueKey))
            {
                form.Add(new StringContent(issueKey), "issueKey");
            }

            if (!string.IsNullOrEmpty(buildSha))
            {
                form.Add(new StringContent(buildSha), "buildSha");
            }

            var runId = await uploadClient.UploadAsync(uri, form, timeout.Token);
            stage = "cleanup";
            stream.Close();
            try
            {
                File.Delete(path);
                logger.LogInformation("Removed uploaded snapshot. Path={Path}", path);
            }
            catch (IOException ex)
            {
                logger.LogWarning(ex, "Could not remove uploaded snapshot {Path}", path);
            }
            catch (UnauthorizedAccessException ex)
            {
                logger.LogWarning(ex, "Could not remove uploaded snapshot {Path}", path);
            }

            logger.LogInformation("Snapshot completed. RunId={RunId} ElapsedMs={ElapsedMs}",
                LogText.SingleLine(runId), elapsed.ElapsedMilliseconds);
            return new SnapshotResponse(true, fileName, serviceUk, runId);
        }
        catch (Exception ex)
        {
            var canceled = ex is OperationCanceledException && cancellationToken.IsCancellationRequested;
            var reason = canceled ? "canceled" : ex is OperationCanceledException ? "timed out" : "failed";
            logger.Log(canceled ? LogLevel.Warning : LogLevel.Error, canceled ? null : ex,
                "Snapshot {Reason}. Stage={Stage} ElapsedMs={ElapsedMs} RetainedPath={RetainedPath} ",
                reason, stage, elapsed.ElapsedMilliseconds, File.Exists(path) ? path : "(none)");
            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    private static Uri ResolveUploadUrl(string? requested, string? configured)
    {
        static Uri Parse(string? value)
        {
            if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 ||
                uri.UserInfo.Length != 0 || uri.OriginalString.Contains('#'))
                throw new ArgumentException("Provide an HTTP(S) uploadUrl or configure COVERAGE_UPLOAD_URL.");
            return uri;
        }

        if (string.IsNullOrWhiteSpace(configured))
            return Parse(requested);

        var destination = Parse(configured);
        if (!string.IsNullOrWhiteSpace(requested) && Parse(requested).AbsoluteUri != destination.AbsoluteUri)
            throw new ArgumentException("uploadUrl must match COVERAGE_UPLOAD_URL.");
        return destination;
    }

    private static string? ResolveBuildSha(string? requestBuildSha, string? configuredBuildSha)
    {
        var requested = requestBuildSha?.Trim();
        var configured = configuredBuildSha?.Trim();

        if (!string.IsNullOrEmpty(configured) && !string.IsNullOrEmpty(requested) &&
            !string.Equals(configured, requested, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"buildSha conflicts with {BuildShaConfigurationKey}.");

        var sha = string.IsNullOrEmpty(configured) ? requested : configured;
        if (string.IsNullOrEmpty(sha))
            return null;
        if (sha.Length is not (40 or 64) || !sha.All(char.IsAsciiHexDigit))
            throw new ArgumentException("buildSha must be a full Git commit SHA.");
        return sha;
    }
}
