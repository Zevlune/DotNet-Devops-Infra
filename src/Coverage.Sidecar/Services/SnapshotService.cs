using System.Diagnostics;
using System.Net.Http.Headers;
using System.Xml;

namespace Coverage.Sidecar;

public sealed class SnapshotService(
    DispatcherUploadClient uploadClient,
    ILogger<SnapshotService> logger)
{
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task<SnapshotResponse> CreateAndUploadAsync(SnapshotRequest request,
        CancellationToken cancellationToken)
    {
        var snapshotUrl = request.UploadUrl?.Trim();
        var serviceUk = request.ServiceUk?.Trim();
        var environment = request.Env?.Trim();
        var reportType = request.ReportType;
        var timeoutSeconds = request.TimeoutSeconds ?? 120;

        if (string.IsNullOrWhiteSpace(snapshotUrl))
        {
            throw new ArgumentException("uploadUrl is required.");
        }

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

        if (!Uri.TryCreate(snapshotUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("uploadUrl must be an absolute HTTP or HTTPS URL.");
        }

        if (!await gate.WaitAsync(0, cancellationToken))
        {
            throw new SnapshotBusyException();
        }

        string? path = null;
        try
        {
            var dir = "/coverage/snapshots";
            Directory.CreateDirectory(dir);
            var fileName = $"coverage-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.xml";
            path = Path.Combine(dir, fileName);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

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
            var stdout = await process.StandardOutput.ReadToEndAsync();
            var stderr = await process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                throw;
            }

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"dotnet-coverage exited with {process.ExitCode}: {stderr} {stdout}");
            }

            if (!File.Exists(path) || new FileInfo(path).Length == 0)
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

            using var form = new MultipartFormDataContent();
            await using var stream = File.OpenRead(path);
            using var content = new StreamContent(stream);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/xml");
            form.Add(content, "file", fileName);
            form.Add(new StringContent(serviceUk), "serviceUk");
            form.Add(new StringContent(reportType.ToString()), "reportType");
            form.Add(new StringContent(environment), "env");
            form.Add(new StringContent(fileName), "fileName");
            var runId = await uploadClient.UploadAsync(uri, form, timeout.Token);
            stream.Close();
            try
            {
                File.Delete(path);
            }
            catch (IOException ex)
            {
                logger.LogWarning(ex, "Could not remove uploaded snapshot {Path}", path);
            }
            catch (UnauthorizedAccessException ex)
            {
                logger.LogWarning(ex, "Could not remove uploaded snapshot {Path}", path);
            }

            return new SnapshotResponse(true, fileName, serviceUk, runId);
        }
        catch
        {
            if (path is not null && File.Exists(path)) logger.LogWarning("Snapshot retained at {Path}", path);
            throw;
        }
        finally
        {
            gate.Release();
        }
    }
}