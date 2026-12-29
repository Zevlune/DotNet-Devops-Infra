using System.Diagnostics;
using System.Text.Json;

namespace Coverage.Sidecar;

public sealed class DispatcherUploadClient(
    IHttpClientFactory clients,
    ILogger<DispatcherUploadClient> logger)
{
    public async Task<string?> UploadAsync(
        Uri uri,
        MultipartFormDataContent form,
        CancellationToken cancellationToken)
    {
        var destination = uri.Authority;
        logger.LogInformation("Uploading snapshot. Destination={Destination}", destination);
        var elapsed = Stopwatch.StartNew();
        using var response = await clients.CreateClient("upload").PostAsync(uri, form, cancellationToken);
        logger.LogInformation("Upload response. Destination={Destination} StatusCode={StatusCode} ElapsedMs={ElapsedMs}",
            destination, (int)response.StatusCode, elapsed.ElapsedMilliseconds);
        response.EnsureSuccessStatusCode();
        string? runId = null;
        if (string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                if (json.RootElement.ValueKind == JsonValueKind.Object &&
                    json.RootElement.TryGetProperty("runId", out var value) && value.ValueKind == JsonValueKind.String)
                    runId = value.GetString();
            }
            catch (JsonException) { logger.LogWarning("Upload service returned invalid JSON; runId is unavailable."); }
        }

        // An HTTP 200 from a proxy or login page is not a Dispatcher receipt.
        // Keep legacy, non-Dispatcher upload destinations compatible.
        if (uri.AbsolutePath.TrimEnd('/').EndsWith("/api/coverage/ingest", StringComparison.OrdinalIgnoreCase) &&
            !Guid.TryParseExact(runId, "N", out _))
            throw new InvalidDataException("Dispatcher did not return a valid runId. The snapshot was retained.");

        return runId;
    }
}
