using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;

namespace Coverage.Sidecar;

public sealed class SnapshotService(
    DispatcherUploadClient uploadClient,
    IConfiguration configuration,
    ILogger<SnapshotService> logger)
{
    public const string SnapshotDirectory = "/coverage/snapshots";
    private const string BuildShaConfigurationKey = "COVERAGE_BUILD_SHA";
    private const int MaxArtifactNameUtf8Bytes = 200;
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task<SnapshotResponse> CreateAndUploadAsync(SnapshotRequest request,
        CancellationToken cancellationToken)
    {
        var uri = ResolveUploadUrl(request.UploadUrl);
        var serviceUk = RequireIdentityPart(request.ServiceUk, "serviceUk");
        var environment = RequireIdentityPart(request.Env, "env");
        var issueKey = RequireIdentityPart(request.IssueKey, "issueKey");
        var expectedFileName = BuildArtifactName(serviceUk, environment, issueKey) + ".xml";
        var timeoutSeconds = request.TimeoutSeconds ?? 120;
        var buildSha = ResolveBuildSha(request.BuildSha, configuration[BuildShaConfigurationKey]);

        if (timeoutSeconds <= 0 || timeoutSeconds > (uint.MaxValue - 1) / 1000)
        {
            throw new ArgumentException("timeoutSeconds must be between 1 and 4294967.");
        }

        if (!await gate.WaitAsync(0, cancellationToken))
        {
            throw new SnapshotBusyException();
        }

        string? path = null;
        var elapsed = Stopwatch.StartNew();
        var stageElapsed = Stopwatch.StartNew();
        var stage = "prepare";
        var destination = LogText.UploadUrl(uri);
        var session = LogText.SingleLine(serviceUk);
        int? snapshotPid = null;
        int? snapshotExitCode = null;
        try
        {
            var fileName = $"coverage-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.xml";
            path = Path.Combine(SnapshotDirectory, fileName);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            logger.LogInformation(
                "Snapshot requested. Stage=prepare SessionId={SessionId} Env={Env} IssueKey={IssueKey} BuildSha={BuildSha} TimeoutSeconds={TimeoutSeconds} Path={Path} uploadUrl={UploadUrl}",
                session, LogText.SingleLine(environment), LogText.SingleLine(issueKey), buildSha, timeoutSeconds,
                path, destination);
            Directory.CreateDirectory(SnapshotDirectory);

            stage = "snapshot";
            stageElapsed.Restart();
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
            using var process = Process.Start(start);
            if (process is null)
            {
                throw new InvalidOperationException("Could not start dotnet-coverage.");
            }

            snapshotPid = process.Id;
            logger.LogInformation(
                "Starting dotnet-coverage snapshot. Stage={Stage} SessionId={SessionId} PID={PID} Path={Path} TimeoutSeconds={TimeoutSeconds} ElapsedMs={ElapsedMs}",
                stage,
                LogText.SingleLine(serviceUk), snapshotPid, path, timeoutSeconds, elapsed.ElapsedMilliseconds);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                await Task.WhenAll(stdout, stderr).WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                snapshotExitCode = process.ExitCode;
                await LogProcessOutputAsync(stdout, stderr);
                throw;
            }

            snapshotExitCode = process.ExitCode;
            if (snapshotExitCode != 0)
            {
                await LogProcessOutputAsync(stdout, stderr);
                throw new InvalidOperationException($"dotnet-coverage exited with {snapshotExitCode}.");
            }

            logger.LogInformation(
                "dotnet-coverage snapshot completed. Stage={Stage} SessionId={SessionId} PID={PID} ExitCode={ExitCode} Path={Path} ElapsedMs={ElapsedMs} StageElapsedMs={StageElapsedMs}",
                stage,
                LogText.SingleLine(serviceUk), snapshotPid, snapshotExitCode, path,
                elapsed.ElapsedMilliseconds, stageElapsed.ElapsedMilliseconds);

            stage = "validate-xml";
            stageElapsed.Restart();
            var file = new FileInfo(path);
            if (!file.Exists || file.Length == 0)
            {
                throw new InvalidDataException("dotnet-coverage did not produce a non-empty snapshot.");
            }

            using (var xml = XmlReader.Create(path,
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
            {
                if (xml.MoveToContent() != XmlNodeType.Element || xml.LocalName != "coverage")
                    throw new InvalidDataException("Expected Cobertura XML. Set DOTNET_COVERAGE_FORMAT=cobertura.");
            }

            logger.LogInformation(
                "Cobertura snapshot ready. Stage={Stage} SessionId={SessionId} PID={PID} ExitCode={ExitCode} Path={Path} Bytes={Bytes} ElapsedMs={ElapsedMs} StageElapsedMs={StageElapsedMs}",
                stage,
                LogText.SingleLine(serviceUk), snapshotPid, snapshotExitCode, path, file.Length,
                elapsed.ElapsedMilliseconds, stageElapsed.ElapsedMilliseconds);

            stage = "upload";
            stageElapsed.Restart();
            using var form = new MultipartFormDataContent();
            await using var stream = File.OpenRead(path);
            using var content = new StreamContent(stream);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/xml");
            form.Add(content, "file", fileName);
            form.Add(new StringContent(serviceUk), "serviceUk");
            form.Add(new StringContent(environment), "env");
            form.Add(new StringContent(issueKey), "issueKey");

            if (!string.IsNullOrEmpty(buildSha))
            {
                form.Add(new StringContent(buildSha), "buildSha");
            }

            logger.LogInformation(
                "POST multipart/form-data. Stage=upload uploadUrl={UploadUrl} serviceUk={ServiceUk} env={Env} fileName={FileName} issueKey={IssueKey} buildSha={BuildSha} file={File} ContentType={ContentType} Bytes={Bytes} timeoutSeconds={TimeoutSeconds} ElapsedMs={ElapsedMs}",
                destination, session, LogText.SingleLine(environment), fileName, LogText.SingleLine(issueKey),
                buildSha ?? "(omitted)", fileName, content.Headers.ContentType.MediaType, stream.Length,
                timeoutSeconds, elapsed.ElapsedMilliseconds);
            var uploadedFileName = await uploadClient.UploadAsync(uri, form, expectedFileName, timeout.Token);

            stage = "cleanup";
            stageElapsed.Restart();
            stream.Close();
            try
            {
                File.Delete(path);
                logger.LogInformation(
                    "Removed uploaded snapshot. Stage={Stage} SessionId={SessionId} Path={Path} ElapsedMs={ElapsedMs} StageElapsedMs={StageElapsedMs}",
                    stage,
                    LogText.SingleLine(serviceUk), path, elapsed.ElapsedMilliseconds,
                    stageElapsed.ElapsedMilliseconds);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not remove uploaded snapshot. Stage=cleanup SessionId={SessionId} RetainedPath={Path} FileName={FileName}\n",
                    session, path, LogText.SingleLine(uploadedFileName));
            }

            logger.LogInformation("Snapshot completed. FileName={FileName} ElapsedMs={ElapsedMs}",
                LogText.SingleLine(uploadedFileName), elapsed.ElapsedMilliseconds);
            return new SnapshotResponse(true, uploadedFileName);
        }
        catch (Exception ex)
        {
            var canceled = ex is OperationCanceledException && cancellationToken.IsCancellationRequested;
            var retained = path is not null && File.Exists(path);
            var status = (int?)(ex as HttpRequestException)?.StatusCode;
            var (code, detail) = DescribeFailure(stage, ex, canceled, timeoutSeconds);
            var failure = new SnapshotFailureException(stage, code, detail, elapsed.ElapsedMilliseconds, status, retained, ex);
            logger.Log(canceled ? LogLevel.Warning : LogLevel.Error, ex,
                "Snapshot failed. Stage={Stage} Reason={Reason} Detail={Detail} ExceptionType={ExceptionType} SessionId={SessionId} PID={PID} ExitCode={ExitCode} uploadUrl={UploadUrl} UpstreamStatusCode={UpstreamStatusCode} TimeoutSeconds={TimeoutSeconds} ElapsedMs={ElapsedMs} StageElapsedMs={StageElapsedMs} RetainedPath={RetainedPath}\n",
                stage, code, detail, ex.GetType().Name, session, snapshotPid, snapshotExitCode, destination,
                status, timeoutSeconds, failure.ElapsedMs, stageElapsed.ElapsedMilliseconds, retained ? path : "(none)");
            if (canceled) throw;
            throw failure;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task LogProcessOutputAsync(Task<string> stdout, Task<string> stderr)
    {
        try
        {
            await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(1));
            logger.LogWarning("dotnet-coverage diagnostics. Stage=snapshot StdErr={StdErr} StdOut={StdOut}",
                LogText.SingleLine(await stderr, 2048), LogText.SingleLine(await stdout, 2048));
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            logger.LogWarning(ex, "Could not read dotnet-coverage diagnostics. Stage=snapshot\n");
        }
    }

    private static (string Code, string Detail) DescribeFailure(string stage, Exception error, bool canceled, int seconds)
    {
        const string sessionHint = "Check that dotnet-coverage collect --session-id matches serviceUk.";
        return error switch
        {
            OperationCanceledException when canceled => ("canceled", "Caller canceled the request."),
            OperationCanceledException => ("timeout", $"The {seconds}s request timeout expired during {stage}. " +
                (stage == "snapshot" ? sessionHint : "Check the upload endpoint and network.")),
            HttpRequestException { StatusCode: { } status } => ("upstream-http", $"Upload returned HTTP {(int)status}."),
            HttpRequestException http => ("http-request-error", $"Upload failed ({http.HttpRequestError}). Check the upload URL and container network."),
            HttpIOException http => ("http-response-error", $"Could not read the upload response ({http.HttpRequestError})."),
            InvalidDataException when stage == "upload" => ("invalid-receipt", error.Message),
            InvalidDataException when stage == "validate-xml" => ("invalid-snapshot", error.Message),
            XmlException => ("invalid-xml", "The generated snapshot is not valid XML."),
            UnauthorizedAccessException => ("access-denied", "Check the container user's file and directory permissions."),
            _ when stage == "snapshot" => ("snapshot-failed", $"dotnet-coverage snapshot failed. {sessionHint}"),
            _ => ("failed", $"Failure during {stage} ({error.GetType().Name}). Check the Sidecar logs using traceId.")
        };
    }

    private static Uri ResolveUploadUrl(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
            throw new ArgumentException("uploadUrl is required.");
        if (!Uri.TryCreate(requested.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 ||
            uri.UserInfo.Length != 0 || uri.OriginalString.Contains('#'))
            throw new ArgumentException("uploadUrl must be an absolute HTTP(S) URL without user info or fragment.");
        return uri;
    }

    private static string RequireIdentityPart(string? value, string fieldName)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrEmpty(normalized))
            throw new ArgumentException($"{fieldName} is required.");
        if (normalized is "." or "..")
            throw new ArgumentException($"{fieldName} must not be '.' or '..'.");

        foreach (var rune in normalized.EnumerateRunes())
        {
            if (!Rune.IsLetterOrDigit(rune) &&
                rune.Value != '.' && rune.Value != '_' && rune.Value != '-')
                throw new ArgumentException(
                    $"{fieldName} may contain only Unicode letters or digits, '.', '_' or '-'.");
        }

        return normalized;
    }

    private static string BuildArtifactName(string serviceUk, string environment, string issueKey)
    {
        var name = $"{serviceUk}~{environment}~{issueKey}";
        if (Encoding.UTF8.GetByteCount(name) > MaxArtifactNameUtf8Bytes)
            throw new ArgumentException(
                $"Combined serviceUk, env and issueKey must be at most {MaxArtifactNameUtf8Bytes} UTF-8 bytes.");
        return name;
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
