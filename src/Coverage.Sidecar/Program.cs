using System.Diagnostics;
using Coverage.Sidecar;
using Luck.Logging.Serilog;
using Serilog.Debugging;

const int sidecarPort = 6200;

// The business process runs in /app. Load the Sidecar's own published settings.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
var logPath = builder.Configuration["COVERAGE_SIDECAR_LOG_PATH"];
if (string.IsNullOrWhiteSpace(logPath))
    logPath = builder.Configuration["LuckLogging:FilePath"] ?? "logs/coverage-sidecar-.log";

SelfLog.Enable(Console.Error);
try
{
    logPath = Path.GetFullPath(logPath, builder.Environment.ContentRootPath);
    builder.Configuration["LuckLogging:FilePath"] = logPath;
    builder.AddLuckSerilog();
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
{
    Console.Error.WriteLine($"Sidecar cannot open file log '{logPath}'. Using console logging. {ex.Message}");
    logPath = "(console only)";
    builder.Logging.AddSimpleConsole(options => options.IncludeScopes = true);
    builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
}

try
{
    // The parent container's port variables belong to the business application.
    builder.WebHost.UseSetting(WebHostDefaults.HttpPortsKey, "");
    builder.WebHost.UseSetting(WebHostDefaults.HttpsPortsKey, "");
    builder.WebHost.ConfigureKestrel(options => options.ListenAnyIP(sidecarPort));
    builder.Services.AddHttpClient("upload", client => client.Timeout = Timeout.InfiniteTimeSpan)
        .RemoveAllLoggers() // The URL may contain a signed query. Log only the destination host ourselves.
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    builder.Services.AddSingleton<DispatcherUploadClient>();
    builder.Services.AddSingleton<SnapshotService>();

    var app = builder.Build();
    app.UseWhen(ctx => ctx.Request.Path.StartsWithSegments("/coverage"), branch =>
    {
        branch.UseLuckRequestLogContext();
        branch.Use(async (context, next) =>
        {
            context.Response.Headers["X-Trace-Id"] = Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier;
            await next();
        });
    });
    app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
    app.MapPost("/coverage", CreateSnapshot);
    app.Lifetime.ApplicationStarted.Register(() =>
        app.Logger.LogInformation("Coverage.Sidecar listening on port {Port}. Log file pattern={LogPath} UploadUrlConfigured={Configured}",
            sidecarPort, logPath, !string.IsNullOrWhiteSpace(app.Configuration["COVERAGE_UPLOAD_URL"])));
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
        return Results.Conflict(new { success = false, message = "A snapshot is already in progress." });
    }
    catch (ArgumentException ex)
    {
        logger.LogWarning("Snapshot request rejected: {Reason}", ex.Message);
        return Results.BadRequest(new { success = false, message = ex.Message });
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        logger.LogWarning("Snapshot request canceled by the caller");
        return Results.StatusCode(499);
    }
    catch (Exception)
    {
        // SnapshotService logs the failure with the exact stage and retained file path.
        return Results.Problem("Coverage snapshot or upload failed. Check the sidecar logs.", statusCode: 502);
    }
}
