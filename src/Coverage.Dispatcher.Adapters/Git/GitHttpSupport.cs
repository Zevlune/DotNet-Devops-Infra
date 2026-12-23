using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Coverage.Dispatcher.Adapters;

internal sealed record JsonHttpResult(
    JsonDocument? Document,
    bool HasNextPage,
    string? Error);

internal static class GitHttpSupport
{
    public static HttpRequestMessage CreateRequest(Uri uri, string? token, bool isGitHub)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("Coverage.Dispatcher/1.0");
        if (isGitHub)
        {
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
            if (!string.IsNullOrEmpty(token))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
        }
        else if (!string.IsNullOrEmpty(token))
        {
            if (!request.Headers.TryAddWithoutValidation("PRIVATE-TOKEN", token))
            {
                throw new InvalidOperationException("Repository token could not be added to the GitLab request header.");
            }
        }

        return request;
    }

    public static async Task<JsonHttpResult> GetJsonAsync(
        HttpClient client,
        Uri uri,
        string? token,
        bool isGitHub,
        long maxResponseBytes,
        string providerDisplayName,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = CreateRequest(uri, token, isGitHub);
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            var hasNextPage = HasPagination(response);
            if (!response.IsSuccessStatusCode)
            {
                return new JsonHttpResult(
                    null,
                    hasNextPage,
                    $"{providerDisplayName} API returned HTTP {(int)response.StatusCode}.");
            }

            if (response.Content.Headers.ContentLength is long length && length > maxResponseBytes)
            {
                return new JsonHttpResult(
                    null,
                    hasNextPage,
                    $"{providerDisplayName} API response exceeded the {maxResponseBytes} byte limit.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, cancellationToken);
                if (read == 0)
                {
                    break;
                }

                if (buffer.Length + read > maxResponseBytes)
                {
                    return new JsonHttpResult(
                        null,
                        hasNextPage,
                        $"{providerDisplayName} API response exceeded the {maxResponseBytes} byte limit.");
                }

                buffer.Write(chunk, 0, read);
            }

            try
            {
                var document = JsonDocument.Parse(buffer.ToArray());
                return new JsonHttpResult(document, hasNextPage, null);
            }
            catch (JsonException)
            {
                return new JsonHttpResult(
                    null,
                    hasNextPage,
                    $"{providerDisplayName} API returned malformed JSON.");
            }
        }
        catch (HttpRequestException exception)
        {
            var status = exception.StatusCode is HttpStatusCode code
                ? $" (HTTP {(int)code})"
                : "";
            return new JsonHttpResult(
                null,
                false,
                $"{providerDisplayName} API request failed{status}.");
        }
    }

    public static string? GetString(JsonElement parent, string propertyName)
    {
        if (parent.ValueKind == JsonValueKind.Object &&
            parent.TryGetProperty(propertyName, out var property) &&
            property.ValueKind == JsonValueKind.String)
        {
            return property.GetString();
        }

        return null;
    }

    public static bool? GetBoolean(JsonElement parent, string propertyName)
    {
        if (parent.ValueKind == JsonValueKind.Object &&
            parent.TryGetProperty(propertyName, out var property) &&
            property.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return property.GetBoolean();
        }

        return null;
    }

    public static bool HasPagination(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("Link", out var linkValues) &&
            linkValues.Any(value => value.Contains("rel=\"next\"", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (response.Headers.TryGetValues("X-Next-Page", out var nextPageValues) &&
            nextPageValues.Any(value => !string.IsNullOrWhiteSpace(value)))
        {
            return true;
        }

        if (response.Headers.TryGetValues("X-Total-Pages", out var totalPagesValues) &&
            totalPagesValues.Any(value => int.TryParse(value, out var pages) && pages > 1))
        {
            return true;
        }

        return false;
    }
}
