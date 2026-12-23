using Coverage.Sidecar;

const int sidecarPort = 6200;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.ListenAnyIP(sidecarPort));
builder.Services.AddHttpClient("upload", client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        AllowAutoRedirect = false
    });
builder.Services.AddSingleton<DispatcherUploadClient>();
builder.Services.AddSingleton<SnapshotService>();

var app = builder.Build();
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapPost("/coverage", async (SnapshotRequest request, SnapshotService service, HttpContext context) =>
{
    try
    {
        var result = await service.CreateAndUploadAsync(request, context.RequestAborted);
        return Results.Ok(result);
    }
    catch (SnapshotBusyException)
    {
        return Results.Conflict(new { success = false, message = "A snapshot is already in progress." });
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { success = false, message = ex.Message });
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        throw;
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Coverage snapshot or upload failed");
        return Results.Problem("Coverage snapshot or upload failed. Check the sidecar logs.", statusCode: 502);
    }
});
app.Run();
