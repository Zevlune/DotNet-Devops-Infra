using System.Globalization;
using System.Net;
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

app.MapPost("/api/coverage/compare", Compare);
app.MapPost("/api/coverage/runs/{runId}/compare", Compare);

static async Task<IResult> Compare(
    HttpRequest request,
    CoverageRunService service,
    ILogger<CoverageRunService> logger)
{
    var runId = request.RouteValues["runId"] as string;
    try
    {
        CompareRequest? comparisonRequest = null;
        if (request.HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
        {
            if (!request.HasJsonContentType())
            {
                return Results.BadRequest(new
                {
                    success = false,
                    message = "Compare request body must use application/json."
                });
            }

            comparisonRequest = await request.ReadFromJsonAsync<CompareRequest>(request.HttpContext.RequestAborted);
            if (comparisonRequest is null)
            {
                return Results.BadRequest(new
                {
                    success = false,
                    message = "Compare request body must be a JSON object."
                });
            }
        }

        var response = await service.CompareAsync(
            runId,
            comparisonRequest,
            request.HttpContext.RequestAborted);
        return response is null
            ? Results.NotFound(new { success = false, message = "Coverage run was not found." })
            : Results.Ok(response);
    }
    catch (System.Text.Json.JsonException)
    {
        return Results.BadRequest(new
        {
            success = false,
            message = "Compare request body contains invalid JSON."
        });
    }
    catch (IngestValidationException exception)
    {
        return Results.BadRequest(new { success = false, message = exception.Message });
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
}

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

app.MapGet("/api/coverage/runs/{runId}/coverage.xml", async (
    string runId,
    HttpContext context,
    CoverageRunService service,
    CancellationToken cancellationToken) =>
{
    var stream = await service.OpenCoverageAsync(runId, cancellationToken);
    if (stream is null)
    {
        return Results.NotFound();
    }

    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Cache-Control"] = "no-store";
    return Results.Stream(stream, "application/xml", fileDownloadName: "coverage.xml");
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
