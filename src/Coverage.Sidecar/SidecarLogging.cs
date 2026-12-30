using System.Globalization;
using Luck.Logging.Serilog;
using Serilog;
using Serilog.Debugging;

namespace Coverage.Sidecar;

internal static class SidecarLogging
{
    public static void Configure(WebApplicationBuilder builder)
    {
        var root = builder.Environment.ContentRootPath;
        var options = LuckLoggingOptions.FromConfiguration(builder.Configuration, root);
        var path = builder.Configuration["COVERAGE_SIDECAR_LOG_PATH"];
        if (string.IsNullOrWhiteSpace(path))
        {
            path = options.FilePath;
        }

        // Keep sink errors (including later rotation failures) visible in container logs.
        SelfLog.Enable(message => Console.Error.WriteLine($"[Coverage.Sidecar] Serilog: {message}"));
        try
        {
            path = Path.GetFullPath(path, root);
            var directory = Path.GetDirectoryName(path);
            if (directory is null || string.IsNullOrEmpty(Path.GetFileName(path)))
                throw new ArgumentException("Expected a log file pattern with a file name.");

            Directory.CreateDirectory(directory);
            // Serilog may report open failures only through SelfLog. Test the daily file
            // with the container's actual user, including when a bind mount already exists.
            var date = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var dailyFile = Path.Combine(directory, Path.GetFileNameWithoutExtension(path) + date + Path.GetExtension(path));
            using (File.Open(dailyFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { }

            builder.Configuration["LuckLogging:FilePath"] = path;
            builder.AddLuckSerilog();
            Log.Information("Coverage.Sidecar FileLogging=enabled User={User} LogPath={LogPath} DailyFile={DailyFile} MinimumLevel={MinimumLevel}",
                Environment.UserName, path, dailyFile, options.MinimumLevel);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Preserve Luck's request trace and scope fields even on read-only volumes.
            var console = new LoggerConfiguration()
                .MinimumLevel.Is(options.MinimumLevel)
                .Enrich.FromLogContext()
                .Enrich.WithProperty("Module", options.Module)
                .WriteTo.Console(outputTemplate: LuckLogTemplates.Output);
            foreach (var item in options.MinimumLevelOverrides)
            {
                console.MinimumLevel.Override(item.Key, item.Value);
            }
            Log.Logger = console.CreateLogger();
            builder.Services.AddSerilog(Log.Logger);
            Console.Error.WriteLine($"[Coverage.Sidecar] FileLogging=disabled User={Environment.UserName} LogPath={LogText.SingleLine(path)} Error={ex.GetType().Name} Reason={LogText.SingleLine(ex.Message)}. Check mount permissions. Continuing with console logging.");
        }
    }
}
