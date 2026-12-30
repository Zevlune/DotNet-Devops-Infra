using System.Diagnostics;
using System.Text.Json;

namespace Coverage.Sidecar;

public sealed class DispatcherUploadClient(IHttpClientFactory clients, ILogger<DispatcherUploadClient> logger)
{
    public async Task<string> UploadAsync(Uri uri, MultipartFormDataContent form, string expectedFileName,
        CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        using var client = clients.CreateClient("upload");
        using var response = await client.PostAsync(uri, form, cancellationToken);
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        logger.LogInformation(
            "Upload response. Stage=upload StatusCode={StatusCode} ContentType={ContentType} ElapsedMs={ElapsedMs}",
            (int)response.StatusCode, LogText.SingleLine(mediaType), elapsed.ElapsedMilliseconds);
        // Avoid including an untrusted HTTP reason phrase in the exception.
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Upload returned HTTP {(int)response.StatusCode}.", null,
                response.StatusCode);
        }

        var dispatcher = uri.AbsolutePath.TrimEnd('/').EndsWith("/api/coverage/ingest", StringComparison.OrdinalIgnoreCase);
        if (!dispatcher)
        {
            logger.LogInformation(
                "Upload accepted. Stage=upload FileName={FileName} ElapsedMs={ElapsedMs}",
                LogText.SingleLine(expectedFileName), elapsed.ElapsedMilliseconds);
            return expectedFileName;
        }

        if (!string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Invalid Dispatcher receipt (content-type-not-json).");
        }

        string? status = null;
        string? fileName = null;
        try
        {
            using var json = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            if (json.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("Invalid Dispatcher receipt (invalid-json-object).");
            }
            if (json.RootElement.TryGetProperty("status", out var statusValue) &&
                statusValue.ValueKind == JsonValueKind.String)
            {
                status = statusValue.GetString();
            }
            if (json.RootElement.TryGetProperty("fileName", out var fileNameValue) &&
                fileNameValue.ValueKind == JsonValueKind.String)
            {
                fileName = fileNameValue.GetString();
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                $"Invalid Dispatcher receipt (invalid-json at line {ex.LineNumber}, byte {ex.BytePositionInLine}).", ex);
        }

        if (string.IsNullOrEmpty(status))
            throw new InvalidDataException("Invalid Dispatcher receipt (missing-status).");
        if (!string.Equals(status, "received", StringComparison.Ordinal))
            throw new InvalidDataException("Invalid Dispatcher receipt (unexpected-status).");
        if (string.IsNullOrEmpty(fileName))
            throw new InvalidDataException("Invalid Dispatcher receipt (missing-fileName).");
        if (!string.Equals(fileName, expectedFileName, StringComparison.Ordinal))
            throw new InvalidDataException(
                $"Invalid Dispatcher receipt (fileName-mismatch). Expected '{LogText.SingleLine(expectedFileName)}'.");

        logger.LogInformation("Upload accepted. Stage=upload FileName={FileName} ElapsedMs={ElapsedMs}",
            LogText.SingleLine(fileName), elapsed.ElapsedMilliseconds);
        return fileName;
    }
}
