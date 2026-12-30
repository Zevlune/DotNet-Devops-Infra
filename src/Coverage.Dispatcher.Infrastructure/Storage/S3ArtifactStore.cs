using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Coverage.Dispatcher.Application;
using Microsoft.Extensions.Configuration;

namespace Coverage.Dispatcher.Infrastructure;

public sealed class S3ArtifactStore : IArtifactStore, IDisposable
{
    private const string AddressingStylePath = "path";
    private const string AddressingStyleVirtual = "virtual";
    private const int BufferSize = 81920;
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly string EmptyPayloadSha256 =
        ToLowerHex(SHA256.HashData(ReadOnlySpan<byte>.Empty));

    private readonly string scheme;
    private readonly string endpointHost;
    private readonly int? endpointPort;
    private readonly string[] endpointBasePathSegments;
    private readonly string bucket;
    private readonly string encodedBucket;
    private readonly string region;
    private readonly string accessKeyId;
    private readonly string secretAccessKey;
    private readonly string? sessionToken;
    private readonly string[] prefixSegments;
    private readonly bool useVirtualHost;
    private readonly HttpClient httpClient;
    private int disposed;

    public S3ArtifactStore(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        useVirtualHost = ParseAddressingStyle(configuration);
        var endpoint = ParseEndpoint(configuration, useVirtualHost);
        scheme = endpoint.Scheme;
        endpointHost = endpoint.Host;
        endpointPort = endpoint.Port;
        endpointBasePathSegments = endpoint.BasePathSegments;

        bucket = ParseBucket(configuration, useVirtualHost);
        encodedBucket = EncodePathSegment(bucket);
        region = ReadRegion(configuration);
        accessKeyId = ReadAccessKeyId(configuration);
        secretAccessKey = ReadSecretAccessKey(configuration);
        sessionToken = ReadSessionToken(configuration);
        prefixSegments = ParsePrefix(configuration);
        httpClient = CreateHttpClient();
    }

    public async Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        using var request = CreateSignedRequest(HttpMethod.Delete, BuildTarget(relativePath), EmptyPayloadSha256);
        using var response = await SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, "DELETE", cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
        {
            throw CreateStatusException("DELETE", response.StatusCode);
        }
    }

    public async Task WriteAsync(
        string relativePath,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(content);
        cancellationToken.ThrowIfCancellationRequested();

        var target = BuildTarget(relativePath);
        StreamContent? requestContent = null;
        FileStream? temporaryFile = null;
        string? temporaryPath = null;

        try
        {
            string payloadSha256;
            if (content.CanSeek)
            {
                var startPosition = content.Position;
                payloadSha256 = await HashSeekableStreamAsync(
                    content,
                    startPosition,
                    cancellationToken).ConfigureAwait(false);
                requestContent = new StreamContent(new NonDisposingStream(content), BufferSize);
            }
            else
            {
                (temporaryFile, temporaryPath, payloadSha256) = await SpoolAndHashAsync(
                    content,
                    cancellationToken).ConfigureAwait(false);
                requestContent = new StreamContent(temporaryFile, BufferSize);
            }

            using (var request = CreateSignedRequest(HttpMethod.Put, target, payloadSha256))
            {
                request.Content = requestContent;
                requestContent = null;

                using var response = await SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    "PUT",
                    cancellationToken).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    throw CreateStatusException("PUT", response.StatusCode);
                }
            }
        }
        finally
        {
            try
            {
                requestContent?.Dispose();
            }
            finally
            {
                try
                {
                    if (temporaryFile is not null)
                    {
                        await temporaryFile.DisposeAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (temporaryPath is not null)
                    {
                        TryDeleteTemporaryFile(temporaryPath);
                    }
                }
            }
        }
    }

    public async Task WriteTextAsync(
        string relativePath,
        string content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        using var stream = new MemoryStream(Utf8NoBom.GetBytes(content), writable: false);
        await WriteAsync(relativePath, stream, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> ReadTextAsync(
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        var stream = await OpenReadAsync(relativePath, cancellationToken).ConfigureAwait(false);
        if (stream is null)
        {
            return null;
        }

        await using var ownedStream = stream;
        using var reader = new StreamReader(
            stream,
            Utf8NoBom,
            detectEncodingFromByteOrderMarks: true,
            bufferSize: BufferSize,
            leaveOpen: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<Stream?> OpenReadAsync(
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        var target = BuildTarget(relativePath);
        using var request = CreateSignedRequest(HttpMethod.Get, target, EmptyPayloadSha256);
        var response = await SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            "GET",
            cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var statusCode = response.StatusCode;
            response.Dispose();
            throw CreateStatusException("GET", statusCode);
        }

        try
        {
            var contentStream = await response.Content
                .ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            return new ResponseOwnedStream(contentStream, response);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            httpClient.Dispose();
        }
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        HttpCompletionOption completionOption,
        string operation,
        CancellationToken cancellationToken)
    {
        try
        {
            return await httpClient.SendAsync(request, completionOption, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"S3 {operation} request timed out.");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            throw new HttpRequestException($"S3 {operation} request failed due to a transport error.");
        }
    }

    private HttpRequestMessage CreateSignedRequest(
        HttpMethod method,
        RequestTarget target,
        string payloadSha256)
    {
        var amzDate = DateTimeOffset.UtcNow.ToString(
            "yyyyMMdd'T'HHmmss'Z'",
            CultureInfo.InvariantCulture);
        var canonicalHeaders = CreateSignedHeaderValues(
            target.HostHeader,
            payloadSha256,
            amzDate);
        var authorization = CreateAuthorizationHeader(
            method.Method,
            target.CanonicalUri,
            payloadSha256,
            amzDate,
            region,
            accessKeyId,
            secretAccessKey,
            canonicalHeaders);

        var request = new HttpRequestMessage(method, target.Uri);
        try
        {
            request.Headers.Host = target.HostHeader;
            if (!request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadSha256) ||
                !request.Headers.TryAddWithoutValidation("x-amz-date", amzDate))
            {
                throw new InvalidOperationException(
                    "S3 request signing headers could not be applied.");
            }

            if (sessionToken is not null &&
                !request.Headers.TryAddWithoutValidation("x-amz-security-token", sessionToken))
            {
                throw new InvalidOperationException(
                    "The S3 session token header could not be applied.");
            }

            if (!request.Headers.TryAddWithoutValidation("Authorization", authorization))
            {
                throw new InvalidOperationException(
                    "The S3 authorization header could not be applied.");
            }

            return request;
        }
        catch
        {
            request.Dispose();
            throw;
        }
    }

    private Dictionary<string, string> CreateSignedHeaderValues(
        string hostHeader,
        string payloadSha256,
        string amzDate)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = hostHeader,
            ["x-amz-content-sha256"] = payloadSha256,
            ["x-amz-date"] = amzDate
        };

        if (sessionToken is not null)
        {
            headers["x-amz-security-token"] = sessionToken;
        }

        return headers;
    }

    private static string CreateAuthorizationHeader(
        string httpMethod,
        string canonicalUri,
        string payloadSha256,
        string amzDate,
        string region,
        string accessKeyId,
        string secretAccessKey,
        IReadOnlyDictionary<string, string> headers)
    {
        var orderedHeaders = headers
            .OrderBy(static header => header.Key, StringComparer.Ordinal)
            .ToArray();

        var canonicalHeaders = new StringBuilder();
        var signedHeaderNames = new string[orderedHeaders.Length];
        for (var index = 0; index < orderedHeaders.Length; index++)
        {
            var header = orderedHeaders[index];
            canonicalHeaders.Append(header.Key);
            canonicalHeaders.Append(':');
            canonicalHeaders.Append(NormalizeHeaderValue(header.Value));
            canonicalHeaders.Append('\n');
            signedHeaderNames[index] = header.Key;
        }

        var signedHeaders = string.Join(';', signedHeaderNames);
        var canonicalRequest =
            $"{httpMethod.ToUpperInvariant()}\n" +
            $"{canonicalUri}\n" +
            "\n" +
            $"{canonicalHeaders}\n" +
            $"{signedHeaders}\n" +
            payloadSha256;
        var canonicalRequestHash = ToLowerHex(
            SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest)));

        var dateStamp = amzDate[..8];
        var credentialScope = $"{dateStamp}/{region}/s3/aws4_request";
        var stringToSign =
            "AWS4-HMAC-SHA256\n" +
            $"{amzDate}\n" +
            $"{credentialScope}\n" +
            canonicalRequestHash;

        var signingKey = DeriveSigningKey(secretAccessKey, dateStamp, region);
        var signature = ToLowerHex(
            HMACSHA256.HashData(signingKey, Encoding.UTF8.GetBytes(stringToSign)));

        return "AWS4-HMAC-SHA256 " +
            $"Credential={accessKeyId}/{credentialScope}, " +
            $"SignedHeaders={signedHeaders}, " +
            $"Signature={signature}";
    }

    private static byte[] DeriveSigningKey(string secretAccessKey, string dateStamp, string region)
    {
        var initialKey = Encoding.UTF8.GetBytes("AWS4" + secretAccessKey);
        var dateKey = HMACSHA256.HashData(
            initialKey,
            Encoding.UTF8.GetBytes(dateStamp));
        var regionKey = HMACSHA256.HashData(
            dateKey,
            Encoding.UTF8.GetBytes(region));
        var serviceKey = HMACSHA256.HashData(
            regionKey,
            Encoding.UTF8.GetBytes("s3"));
        return HMACSHA256.HashData(
            serviceKey,
            Encoding.UTF8.GetBytes("aws4_request"));
    }

    private static string NormalizeHeaderValue(string value)
    {
        var builder = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var character in value.Trim())
        {
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(character);
        }

        return builder.ToString();
    }

    private RequestTarget BuildTarget(string relativePath)
    {
        var objectSegments = ParseObjectPath(relativePath);
        var host = useVirtualHost ? $"{bucket}.{endpointHost}" : endpointHost;
        var hostHeader = endpointPort is int port
            ? $"{host}:{port.ToString(CultureInfo.InvariantCulture)}"
            : host;

        var segmentCount =
            endpointBasePathSegments.Length +
            (useVirtualHost ? 0 : 1) +
            prefixSegments.Length +
            objectSegments.Length;
        var segments = new List<string>(segmentCount);
        segments.AddRange(endpointBasePathSegments);
        if (!useVirtualHost)
        {
            segments.Add(encodedBucket);
        }

        segments.AddRange(prefixSegments);
        segments.AddRange(objectSegments);

        var canonicalUri = "/" + string.Join('/', segments);
        var uriText = $"{scheme}://{hostHeader}{canonicalUri}";
        var uri = new Uri(
            uriText,
            new UriCreationOptions
            {
                DangerousDisablePathAndQueryCanonicalization = true
            });
        return new RequestTarget(uri, canonicalUri, hostHeader);
    }

    private static string[] ParseObjectPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new ArgumentException("Artifact path is required.", nameof(relativePath));
        }

        if (relativePath.Contains('\\'))
        {
            throw new ArgumentException(
                "Artifact path must use forward slashes.",
                nameof(relativePath));
        }

        if (relativePath[0] == '/')
        {
            throw new ArgumentException(
                "Artifact path must be relative.",
                nameof(relativePath));
        }

        var rawSegments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length == 0 || rawSegments.Any(static segment => segment is "." or ".."))
        {
            throw new ArgumentException(
                "Artifact path contains an invalid segment.",
                nameof(relativePath));
        }

        return rawSegments.Select(EncodePathSegment).ToArray();
    }

    private static string[] ParsePrefix(IConfiguration configuration)
    {
        var configured = configuration["COVERAGE_S3_PREFIX"];
        if (string.IsNullOrWhiteSpace(configured))
        {
            return [];
        }

        var trimmed = configured.Trim().Trim('/');
        if (trimmed.Length == 0)
        {
            return [];
        }

        if (trimmed.Contains('\\'))
        {
            throw new InvalidOperationException(
                "COVERAGE_S3_PREFIX must use forward slashes.");
        }

        var rawSegments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Any(static segment => segment is "." or ".."))
        {
            throw new InvalidOperationException(
                "COVERAGE_S3_PREFIX contains an invalid path segment.");
        }

        return rawSegments.Select(EncodePathSegment).ToArray();
    }

    private static bool ParseAddressingStyle(IConfiguration configuration)
    {
        var configured = configuration["COVERAGE_S3_ADDRESSING_STYLE"];
        var value = string.IsNullOrWhiteSpace(configured)
            ? AddressingStylePath
            : configured.Trim().ToLowerInvariant();

        return value switch
        {
            AddressingStylePath => false,
            AddressingStyleVirtual => true,
            _ => throw new InvalidOperationException(
                "COVERAGE_S3_ADDRESSING_STYLE must be 'path' or 'virtual'.")
        };
    }

    private static EndpointParts ParseEndpoint(IConfiguration configuration, bool useVirtualHost)
    {
        var rawValue = configuration["COVERAGE_S3_ENDPOINT"];
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            throw new InvalidOperationException("COVERAGE_S3_ENDPOINT is required.");
        }

        var raw = rawValue.Trim();
        if (raw.Any(static character => char.IsControl(character) || char.IsWhiteSpace(character)) ||
            raw.Contains('\\') ||
            raw.Contains('?') ||
            raw.Contains('#'))
        {
            throw new InvalidOperationException(
                "COVERAGE_S3_ENDPOINT must be a fixed absolute HTTP(S) URL without query, fragment, or user info.");
        }

        var schemeSeparator = raw.IndexOf("://", StringComparison.Ordinal);
        if (schemeSeparator < 0 ||
            !Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new InvalidOperationException(
                "COVERAGE_S3_ENDPOINT must be a fixed absolute HTTP(S) URL.");
        }

        var authorityStart = schemeSeparator + 3;
        var pathStart = raw.IndexOf('/', authorityStart);
        var authorityEnd = pathStart >= 0 ? pathStart : raw.Length;
        if (!string.IsNullOrEmpty(uri.UserInfo) ||
            raw.AsSpan(authorityStart, authorityEnd - authorityStart).Contains('@') ||
            uri.Query.Length > 0 ||
            uri.Fragment.Length > 0)
        {
            throw new InvalidOperationException(
                "COVERAGE_S3_ENDPOINT must not contain user info, query, or fragment components.");
        }

        var dnsSafeHost = uri.DnsSafeHost;
        var bareHost = dnsSafeHost.Trim('[', ']');
        string normalizedHost;
        var isIpAddress = IPAddress.TryParse(bareHost, out var address);
        if (isIpAddress)
        {
            normalizedHost = address!.AddressFamily == AddressFamily.InterNetworkV6
                ? $"[{address}]"
                : address.ToString();
        }
        else
        {
            normalizedHost = uri.IdnHost.ToLowerInvariant();
        }

        if (useVirtualHost && isIpAddress)
        {
            throw new InvalidOperationException(
                "COVERAGE_S3_ADDRESSING_STYLE=virtual requires a DNS hostname in COVERAGE_S3_ENDPOINT.");
        }

        var isLoopback =
            bareHost.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            (isIpAddress && IPAddress.IsLoopback(address!));
        if (uri.Scheme == Uri.UriSchemeHttp &&
            (!isLoopback || !ReadInsecureLoopbackHttpAllowed(configuration)))
        {
            throw new InvalidOperationException(
                "COVERAGE_S3_ENDPOINT must use HTTPS. HTTP is permitted only for loopback " +
                "when COVERAGE_S3_ALLOW_INSECURE_LOOPBACK_HTTP=true.");
        }

        var rawPath = pathStart >= 0 ? raw[pathStart..] : "/";
        var basePathSegments = ParseEndpointBasePath(rawPath);
        var port = uri.IsDefaultPort ? (int?)null : uri.Port;
        return new EndpointParts(
            uri.Scheme,
            normalizedHost,
            port,
            basePathSegments);
    }

    private static string[] ParseEndpointBasePath(string rawPath)
    {
        if (rawPath == "/")
        {
            return [];
        }

        if (!rawPath.StartsWith('/'))
        {
            throw new InvalidOperationException(
                "COVERAGE_S3_ENDPOINT contains an invalid path.");
        }

        var rawSegments = rawPath[1..].Split('/');
        var segmentCount = rawSegments.Length;
        if (segmentCount > 0 && rawSegments[^1].Length == 0)
        {
            segmentCount--;
        }

        var segments = new string[segmentCount];
        for (var index = 0; index < segmentCount; index++)
        {
            var rawSegment = rawSegments[index];
            if (rawSegment.Length == 0 || !HasValidPercentEncoding(rawSegment))
            {
                throw new InvalidOperationException(
                    "COVERAGE_S3_ENDPOINT contains an invalid path segment.");
            }

            string decodedSegment;
            try
            {
                decodedSegment = Uri.UnescapeDataString(rawSegment);
            }
            catch (UriFormatException)
            {
                throw new InvalidOperationException(
                    "COVERAGE_S3_ENDPOINT contains invalid percent encoding.");
            }

            if (decodedSegment is "." or ".." ||
                decodedSegment.Contains('/') ||
                decodedSegment.Contains('\\') ||
                decodedSegment.Any(static character => char.IsControl(character)))
            {
                throw new InvalidOperationException(
                    "COVERAGE_S3_ENDPOINT contains an unsafe path segment.");
            }

            segments[index] = EncodePathSegment(decodedSegment);
        }

        return segments;
    }

    private static bool HasValidPercentEncoding(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] != '%')
            {
                continue;
            }

            if (index + 2 >= value.Length ||
                !Uri.IsHexDigit(value[index + 1]) ||
                !Uri.IsHexDigit(value[index + 2]))
            {
                return false;
            }

            index += 2;
        }

        return true;
    }

    private static string ParseBucket(IConfiguration configuration, bool useVirtualHost)
    {
        var raw = configuration["COVERAGE_S3_BUCKET"];
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new InvalidOperationException("COVERAGE_S3_BUCKET is required.");
        }

        var value = raw.Trim();
        if (value.Length > 255 ||
            value is "." or ".." ||
            value.Any(static character =>
                !char.IsAsciiLetterOrDigit(character) &&
                character is not ('.' or '-' or '_')))
        {
            throw new InvalidOperationException(
                "COVERAGE_S3_BUCKET contains unsupported characters.");
        }

        if (useVirtualHost)
        {
            ValidateVirtualBucket(value);
        }

        return value;
    }

    private static void ValidateVirtualBucket(string value)
    {
        if (value.Length > 253 ||
            value[0] is '.' or '-' ||
            value[^1] is '.' or '-' ||
            value.Any(static character =>
                !((character >= 'a' && character <= 'z') ||
                  char.IsAsciiDigit(character) ||
                  character is '.' or '-')))
        {
            throw new InvalidOperationException(
                "COVERAGE_S3_BUCKET must be a valid lowercase DNS bucket name for virtual addressing.");
        }

        foreach (var label in value.Split('.'))
        {
            if (label.Length is 0 or > 63 ||
                label[0] == '-' ||
                label[^1] == '-')
            {
                throw new InvalidOperationException(
                    "COVERAGE_S3_BUCKET must be a valid lowercase DNS bucket name for virtual addressing.");
            }
        }
    }

    private static string ReadRegion(IConfiguration configuration)
    {
        var raw = configuration["COVERAGE_S3_REGION"];
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new InvalidOperationException("COVERAGE_S3_REGION is required.");
        }

        var value = raw.Trim();
        if (value.Length > 128 ||
            value.Any(static character =>
                !char.IsAsciiLetterOrDigit(character) &&
                character is not ('-' or '_')))
        {
            throw new InvalidOperationException(
                "COVERAGE_S3_REGION contains unsupported characters.");
        }

        return value;
    }

    private static string ReadAccessKeyId(IConfiguration configuration)
    {
        var raw = configuration["COVERAGE_S3_ACCESS_KEY_ID"];
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new InvalidOperationException("COVERAGE_S3_ACCESS_KEY_ID is required.");
        }

        var value = raw.Trim();
        if (value.Length > 2048 ||
            value.Any(static character =>
                character <= ' ' ||
                character > '~' ||
                character is ',' or '/' or '\\'))
        {
            throw new InvalidOperationException(
                "COVERAGE_S3_ACCESS_KEY_ID contains unsupported characters.");
        }

        return value;
    }

    private static string ReadSecretAccessKey(IConfiguration configuration)
    {
        var value = configuration["COVERAGE_S3_SECRET_ACCESS_KEY"];
        if (string.IsNullOrWhiteSpace(value) ||
            value.Any(static character => char.IsControl(character)))
        {
            throw new InvalidOperationException(
                "COVERAGE_S3_SECRET_ACCESS_KEY is required and must not contain control characters.");
        }

        return value;
    }

    private static string? ReadSessionToken(IConfiguration configuration)
    {
        var raw = configuration["COVERAGE_S3_SESSION_TOKEN"];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var value = raw.Trim();
        if (value.Any(static character =>
            character <= ' ' ||
            character >= 0x7F))
        {
            throw new InvalidOperationException(
                "COVERAGE_S3_SESSION_TOKEN contains unsupported characters.");
        }

        return value;
    }

    private static bool ReadInsecureLoopbackHttpAllowed(IConfiguration configuration)
    {
        var value = configuration["COVERAGE_S3_ALLOW_INSECURE_LOOPBACK_HTTP"]?.Trim();
        return value is not null &&
            (value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
             value == "1" ||
             value.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
             value.Equals("on", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<string> HashSeekableStreamAsync(
        Stream source,
        long startPosition,
        CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (true)
            {
                var read = await source.ReadAsync(
                    buffer.AsMemory(0, BufferSize),
                    cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                hash.AppendData(buffer, 0, read);
            }

            var payloadSha256 = ToLowerHex(hash.GetHashAndReset());
            source.Position = startPosition;
            return payloadSha256;
        }
        catch
        {
            TryRestorePosition(source, startPosition);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<(FileStream File, string Path, string Sha256)> SpoolAndHashAsync(
        Stream source,
        CancellationToken cancellationToken)
    {
        var temporaryPath = Path.Combine(
            Path.GetTempPath(),
            $"coverage-s3-{Guid.NewGuid():N}.tmp");
        FileStream? temporaryFile = null;
        try
        {
            var fileOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                BufferSize = BufferSize,
                Options =
                    FileOptions.Asynchronous |
                    FileOptions.SequentialScan |
                    FileOptions.DeleteOnClose
            };
            if (!OperatingSystem.IsWindows())
            {
                fileOptions.UnixCreateMode =
                    UnixFileMode.UserRead |
                    UnixFileMode.UserWrite;
            }

            temporaryFile = new FileStream(temporaryPath, fileOptions);

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                while (true)
                {
                    var read = await source.ReadAsync(
                        buffer.AsMemory(0, BufferSize),
                        cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    hash.AppendData(buffer, 0, read);
                    await temporaryFile.WriteAsync(
                        buffer.AsMemory(0, read),
                        cancellationToken).ConfigureAwait(false);
                }

                await temporaryFile.FlushAsync(cancellationToken).ConfigureAwait(false);
                var payloadSha256 = ToLowerHex(hash.GetHashAndReset());
                temporaryFile.Position = 0;
                return (temporaryFile, temporaryPath, payloadSha256);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch
        {
            try
            {
                if (temporaryFile is not null)
                {
                    await temporaryFile.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                TryDeleteTemporaryFile(temporaryPath);
            }

            throw;
        }
    }

    private static void TryRestorePosition(Stream source, long position)
    {
        try
        {
            source.Position = position;
        }
        catch (Exception exception) when (
            exception is IOException or NotSupportedException or ObjectDisposedException)
        {
        }
    }

    private static void TryDeleteTemporaryFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string EncodePathSegment(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var builder = new StringBuilder(bytes.Length * 3);
        const string hex = "0123456789ABCDEF";
        foreach (var valueByte in bytes)
        {
            if ((valueByte >= (byte)'A' && valueByte <= (byte)'Z') ||
                (valueByte >= (byte)'a' && valueByte <= (byte)'z') ||
                (valueByte >= (byte)'0' && valueByte <= (byte)'9') ||
                valueByte is (byte)'-' or (byte)'.' or (byte)'_' or (byte)'~')
            {
                builder.Append((char)valueByte);
                continue;
            }

            builder.Append('%');
            builder.Append(hex[valueByte >> 4]);
            builder.Append(hex[valueByte & 0x0F]);
        }

        return builder.ToString();
    }

    private static string ToLowerHex(byte[] bytes) =>
        Convert.ToHexString(bytes).ToLowerInvariant();

    private static HttpRequestException CreateStatusException(
        string operation,
        HttpStatusCode statusCode) =>
        new(
            $"S3 {operation} failed with HTTP {(int)statusCode}.",
            inner: null,
            statusCode: statusCode);

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(S3ArtifactStore));
        }
    }

    private sealed record EndpointParts(
        string Scheme,
        string Host,
        int? Port,
        string[] BasePathSegments);

    private sealed record RequestTarget(
        Uri Uri,
        string CanonicalUri,
        string HostHeader);

    private sealed class NonDisposingStream(Stream inner) : Stream
    {
        private readonly Stream inner = inner;
        private bool disposed;

        public override bool CanRead => !disposed && inner.CanRead;
        public override bool CanSeek => !disposed && inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => GetInner().Length;

        public override long Position
        {
            get => GetInner().Position;
            set => GetInner().Position = value;
        }

        public override void Flush() => GetInner().Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            GetInner().FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) =>
            GetInner().Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) =>
            GetInner().Read(buffer);

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            GetInner().ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            GetInner().ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) =>
            GetInner().Seek(offset, origin);

        public override void SetLength(long value) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override void Write(ReadOnlySpan<byte> buffer) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            disposed = true;
            base.Dispose(disposing);
        }

        private Stream GetInner() =>
            disposed
                ? throw new ObjectDisposedException(nameof(NonDisposingStream))
                : inner;
    }

    private sealed class ResponseOwnedStream : Stream
    {
        private Stream? inner;
        private HttpResponseMessage? response;

        public ResponseOwnedStream(Stream inner, HttpResponseMessage response)
        {
            this.inner = inner;
            this.response = response;
        }

        public override bool CanRead => inner?.CanRead ?? false;
        public override bool CanSeek => inner?.CanSeek ?? false;
        public override bool CanWrite => false;
        public override long Length => GetInner().Length;

        public override long Position
        {
            get => GetInner().Position;
            set => GetInner().Position = value;
        }

        public override void Flush() => GetInner().Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            GetInner().FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) =>
            GetInner().Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) =>
            GetInner().Read(buffer);

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            GetInner().ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            GetInner().ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) =>
            GetInner().Seek(offset, origin);

        public override void SetLength(long value) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override void Write(ReadOnlySpan<byte> buffer) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeOwnedResources();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            var ownedStream = Interlocked.Exchange(ref inner, null);
            var ownedResponse = Interlocked.Exchange(ref response, null);
            try
            {
                if (ownedStream is not null)
                {
                    await ownedStream.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                ownedResponse?.Dispose();
            }

            GC.SuppressFinalize(this);
        }

        private void DisposeOwnedResources()
        {
            var ownedStream = Interlocked.Exchange(ref inner, null);
            var ownedResponse = Interlocked.Exchange(ref response, null);
            try
            {
                ownedStream?.Dispose();
            }
            finally
            {
                ownedResponse?.Dispose();
            }
        }

        private Stream GetInner() =>
            inner ?? throw new ObjectDisposedException(nameof(ResponseOwnedStream));
    }
}
