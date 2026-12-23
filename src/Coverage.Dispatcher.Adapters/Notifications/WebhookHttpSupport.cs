using System.Net;
using System.Text;
using System.Text.Json;
using Coverage.Dispatcher.Application;

namespace Coverage.Dispatcher.Adapters;

public static class WebhookHttpSupport
{
    public const string HttpClientName = "notifications";

    public static async Task SendAsync(
        IHttpClientFactory httpClientFactory,
        Uri webhookUri,
        string json,
        string displayName,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, webhookUri)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token);

            if (!response.IsSuccessStatusCode)
            {
                throw new NotificationException(
                    $"{displayName} webhook returned HTTP {(int)response.StatusCode}.");
            }

            await ValidateWebhookResponseAsync(response.Content, displayName, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new NotificationException($"{displayName} webhook request timed out.");
        }
        catch (HttpRequestException exception)
        {
            var status = exception.StatusCode is HttpStatusCode code
                ? $" (HTTP {(int)code})"
                : "";
            throw new NotificationException($"{displayName} webhook request failed{status}.");
        }
    }

    private static async Task ValidateWebhookResponseAsync(
        HttpContent content,
        string displayName,
        CancellationToken cancellationToken)
    {
        const long maxBytes = 64 * 1024;
        if (content.Headers.ContentLength is > maxBytes)
        {
            return;
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > maxBytes)
            {
                return;
            }

            buffer.Write(chunk, 0, read);
        }

        if (buffer.Length == 0)
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(buffer.ToArray());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var propertyName in new[] { "errcode", "code" })
            {
                if (!root.TryGetProperty(propertyName, out var codeElement))
                {
                    continue;
                }

                if (codeElement.ValueKind == JsonValueKind.Number &&
                    codeElement.TryGetInt64(out var numericCode) &&
                    numericCode != 0)
                {
                    throw new NotificationException(
                        $"{displayName} webhook returned {propertyName} {numericCode}.");
                }

                if (codeElement.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(codeElement.GetString()) &&
                    codeElement.GetString() != "0")
                {
                    throw new NotificationException(
                        $"{displayName} webhook returned a non-zero {propertyName}.");
                }
            }
        }
        catch (JsonException)
        {
        }
    }
}
