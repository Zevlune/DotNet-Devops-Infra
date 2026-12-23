using System.Text.Json;

namespace Coverage.Sidecar;

public sealed class DispatcherUploadClient(IHttpClientFactory clients, ILogger<DispatcherUploadClient> logger)
{
    public async Task<string?> UploadAsync(
        Uri uri,
        MultipartFormDataContent form,
        CancellationToken cancellationToken)
    {
        using var upload = new HttpRequestMessage(HttpMethod.Post, uri) { Content = form };
        using var response = await clients.CreateClient("upload").SendAsync(upload, cancellationToken);
        response.EnsureSuccessStatusCode();
        string? runId = null;
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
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

        return runId;
    }
}
