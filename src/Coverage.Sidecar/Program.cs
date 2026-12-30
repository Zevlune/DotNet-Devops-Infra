using System.Diagnostics;
using Coverage.Sidecar;
using Luck.Logging.Serilog;

const int sidecarPort = 6200;

// The business process runs in /app. Load the Sidecar's own published settings.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
SidecarLogging.Configure(builder);

try
{
    // The parent container's port variables belong to the business application.
    builder.WebHost.UseSetting(WebHostDefaults.HttpPortsKey, "");
    builder.WebHost.UseSetting(WebHostDefaults.HttpsPortsKey, "");
    builder.WebHost.ConfigureKestrel(options => options.ListenAnyIP(sidecarPort));
    builder.Services.AddHttpClient("upload", client => client.Timeout = Timeout.InfiniteTimeSpan)
        .RemoveAllLoggers() // The URL may contain a signed query. Log the redacted URL ourselves.
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    builder.Services.AddSingleton<DispatcherUploadClient>();
    builder.Services.AddSingleton<SnapshotService>();

    var app = builder.Build();
    app.UseWhen(ctx => ctx.Request.Path.StartsWithSegments("/coverage"), branch =>
    {
        branch.UseLuckRequestLogContext();
        branch.Use(async (context, next) =>
        {
            var activity = Activity.Current;
            context.Response.Headers["X-Trace-Id"] = activity is not null && activity.TraceId != default
                ? activity.TraceId.ToString() : context.TraceIdentifier;
            app.Logger.LogInformation("Request started. Method={Method} Path={Path} ContentLength={ContentLength}",
                context.Request.Method, context.Request.Path, context.Request.ContentLength);
            await next();
        });
    });
    app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
    app.MapPost("/coverage", CreateSnapshot);
    app.Lifetime.ApplicationStarted.Register(() =>
        app.Logger.LogInformation("Coverage.Sidecar listening on port {Port}. PID={ProcessId} SnapshotDirectory={Directory} UploadUrlSource=request",
            sidecarPort, Environment.ProcessId, SnapshotService.SnapshotDirectory));
    app.Lifetime.ApplicationStopping.Register(() => app.Logger.LogInformation("Coverage.Sidecar stopping"));
    app.Run();
}
catch (Exception ex)
{
    LoggingExtensions.LogStartupFailure(ex);
    throw;
}
finally
{
    LoggingExtensions.CloseAndFlush();
}

static async Task<IResult> CreateSnapshot(
    SnapshotRequest request, SnapshotService service, HttpContext context, ILogger<SnapshotService> logger)
{
    var traceId = context.Response.Headers["X-Trace-Id"].ToString();
    using var scope = logger.BeginLuckLogScope(module: "Coverage.Sidecar", category: "Snapshot",
        filter1: LogText.SingleLine(request.ServiceUk), filter2: LogText.SingleLine(request.Env));
    try
    {
        var result = await service.CreateAndUploadAsync(request, context.RequestAborted);
        return Results.Ok(result);
    }
    catch (SnapshotBusyException)
    {
        logger.LogWarning("Snapshot rejected because another snapshot is in progress");
        return Results.Conflict(new { success = false, traceId, message = "A snapshot is already in progress." });
    }
    catch (ArgumentException ex)
    {
        logger.LogWarning("Snapshot request rejected: {Reason}", ex.Message);
        return Results.BadRequest(new { success = false, traceId, message = ex.Message });
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        logger.LogWarning("Snapshot request canceled by the caller");
        return Results.StatusCode(499);
    }
    catch (SnapshotFailureException ex)
    {
        return Results.Problem(detail: ex.Message, statusCode: 502, title: "Coverage snapshot or upload failed",
            extensions: new Dictionary<string, object?>
            {
                ["traceId"] = traceId,
                ["stage"] = ex.Stage,
                ["errorCode"] = ex.ErrorCode,
                ["elapsedMs"] = ex.ElapsedMs,
                ["upstreamStatusCode"] = ex.UpstreamStatusCode,
                ["snapshotRetained"] = ex.SnapshotRetained
            });
    }
}
