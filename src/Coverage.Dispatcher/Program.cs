using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Coverage.Dispatcher.Adapters;
using Coverage.Dispatcher.Application;
using Coverage.Dispatcher.Infrastructure;
using Microsoft.AspNetCore.Http.Features;

var builder = WebApplication.CreateBuilder(args);
var maxUploadBytes = ReadPositiveLong(builder.Configuration["COVERAGE_MAX_UPLOAD_BYTES"], 50L * 1024 * 1024);

builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = maxUploadBytes;
});
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = maxUploadBytes + 1024 * 1024;
});

builder.Services.AddSingleton<IArtifactStore>(serviceProvider =>
{
    var configuration = serviceProvider.GetRequiredService<IConfiguration>();
    return HasCompleteS3Configuration(configuration)
        ? new S3ArtifactStore(configuration)
        : new FileArtifactStore(configuration);
});
builder.Services.AddSingleton<OutboundUrlPolicy>();
builder.Services.AddSingleton<MemoryTokenVault>();
builder.Services.AddSingleton<UnifiedDiffParser>();
builder.Services.AddSingleton<CoberturaParser>();
builder.Services.AddSingleton<ChangeCoverageCalculator>();
builder.Services.AddSingleton<FinalReportBuilder>();
builder.Services.AddSingleton<IBuildProvenanceVerifier, UnconfiguredBuildProvenanceVerifier>();
builder.Services.AddSingleton<IGitProvider, GitHubGitProvider>();
builder.Services.AddSingleton<IGitProvider, GitLabGitProvider>();
builder.Services.AddSingleton<INotificationChannel, EmailNotificationChannel>();
builder.Services.AddSingleton<INotificationChannel, DingTalkNotificationChannel>();
builder.Services.AddSingleton<INotificationChannel, WeComNotificationChannel>();
builder.Services.AddSingleton<CoverageRunService>();

builder.Services.AddHttpClient(GitHubGitProvider.HttpClientName)
    .ConfigurePrimaryHttpMessageHandler(CreateOutboundHandler);
builder.Services.AddHttpClient(GitLabGitProvider.HttpClientName)
    .ConfigurePrimaryHttpMessageHandler(CreateOutboundHandler);
builder.Services.AddHttpClient(WebhookHttpSupport.HttpClientName)
    .ConfigurePrimaryHttpMessageHandler(CreateOutboundHandler);

var app = builder.Build();

var configuredApiKey = app.Configuration["COVERAGE_DISPATCHER_API_KEY"];
var apiKeyRequired = !string.IsNullOrWhiteSpace(configuredApiKey);
app.Use(async (context, next) =>
{
    if (apiKeyRequired && context.Request.Path.StartsWithSegments("/api/coverage"))
    {
        var suppliedApiKey = context.Request.Headers["X-API-Key"].ToString();
        if (!ApiKeysMatch(configuredApiKey!, suppliedApiKey))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "X-API-Key";
            await context.Response.WriteAsJsonAsync(new
            {
                success = false,
                message = "A valid X-API-Key header is required."
            });
            return;
        }
    }

    await next();
});

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapPost("/api/coverage/ingest", async (
    HttpContext context,
    CoverageRunService service,
    ILogger<CoverageRunService> logger) =>
{
    if (!context.Request.HasFormContentType)
    {
        return Results.BadRequest(new
        {
            success = false,
            message = "Content-Type must be multipart/form-data."
        });
    }

    try
    {
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var response = await service.IngestAsync(form, context.RequestAborted);
        return Results.Ok(response);
    }
    catch (IngestValidationException exception)
    {
        return Results.BadRequest(new { success = false, message = exception.Message });
    }
    catch (IngestTooLargeException exception)
    {
        return Results.Json(
            new { success = false, message = exception.Message },
            statusCode: StatusCodes.Status413PayloadTooLarge);
    }
    catch (BadHttpRequestException exception)
    {
        var statusCode = exception.StatusCode == StatusCodes.Status413PayloadTooLarge
            ? StatusCodes.Status413PayloadTooLarge
            : StatusCodes.Status400BadRequest;
        return Results.Json(
            new
            {
                success = false,
                message = statusCode == StatusCodes.Status413PayloadTooLarge
                    ? "Coverage upload exceeds the configured request size limit."
                    : "Multipart form data is malformed."
            },
            statusCode: statusCode);
    }
    catch (InvalidDataException)
    {
        return Results.BadRequest(new
        {
            success = false,
            message = "Multipart form data is malformed."
        });
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        return Results.StatusCode(499);
    }
    catch (Exception exception)
    {
        logger.LogError(
            "Coverage ingest failed ({ExceptionType}).",
            exception.GetType().Name);
        return Results.Problem(
            "Coverage ingest failed. Check dispatcher logs.",
            statusCode: StatusCodes.Status500InternalServerError);
    }
});

app.MapPost("/api/coverage/runs/{runId}/compare", async (
    string runId,
    CoverageRunService service,
    ILogger<CoverageRunService> logger) =>
{
    try
    {
        var response = await service.CompareAsync(runId, CancellationToken.None);
        return response is null
            ? Results.NotFound(new { success = false, message = "Coverage run was not found." })
            : Results.Ok(response);
    }
    catch (RunComparisonConflictException exception)
    {
        return Results.Conflict(new { success = false, message = exception.Message });
    }
    catch (Exception exception)
    {
        logger.LogError(
            "Coverage compare endpoint failed ({ExceptionType}).",
            exception.GetType().Name);
        return Results.Problem(
            "Coverage comparison failed. Check dispatcher logs.",
            statusCode: StatusCodes.Status500InternalServerError);
    }
});

app.MapGet("/api/coverage/runs/{runId}", async (
    string runId,
    CoverageRunService service,
    CancellationToken cancellationToken) =>
{
    var response = await service.GetRunAsync(runId, cancellationToken);
    return response is null
        ? Results.NotFound(new { success = false, message = "Coverage run was not found." })
        : Results.Ok(response);
});

app.MapGet("/api/coverage/runs/{runId}/report.html", async (
    string runId,
    HttpContext context,
    CoverageRunService service,
    CancellationToken cancellationToken) =>
{
    var stream = await service.OpenReportAsync(runId, cancellationToken);
    if (stream is null)
    {
        return Results.NotFound();
    }

    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Cache-Control"] = "no-store";
    return Results.Stream(stream, "text/html; charset=utf-8");
});

app.Run();

static SocketsHttpHandler CreateOutboundHandler() => new()
{
    AllowAutoRedirect = false,
    UseCookies = false,
    AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
    ConnectTimeout = TimeSpan.FromSeconds(10)
};

static long ReadPositiveLong(string? value, long fallback)
{
    return long.TryParse(
        value,
        NumberStyles.Integer,
        CultureInfo.InvariantCulture,
        out var parsed) && parsed > 0
        ? parsed
        : fallback;
}

static bool ApiKeysMatch(string expected, string supplied)
{
    var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
    var suppliedHash = SHA256.HashData(Encoding.UTF8.GetBytes(supplied));
    return CryptographicOperations.FixedTimeEquals(expectedHash, suppliedHash);
}

static bool HasCompleteS3Configuration(IConfiguration configuration)
{
    string[] requiredKeys =
    [
        "COVERAGE_S3_ENDPOINT",
        "COVERAGE_S3_BUCKET",
        "COVERAGE_S3_REGION",
        "COVERAGE_S3_ACCESS_KEY_ID",
        "COVERAGE_S3_SECRET_ACCESS_KEY"
    ];

    return requiredKeys.All(key => !string.IsNullOrWhiteSpace(configuration[key]));
}
