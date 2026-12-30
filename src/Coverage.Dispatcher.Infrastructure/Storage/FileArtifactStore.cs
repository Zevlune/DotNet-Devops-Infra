using System.Text;
using Coverage.Dispatcher.Application;
using Microsoft.Extensions.Configuration;

namespace Coverage.Dispatcher.Infrastructure;

public sealed class FileArtifactStore : IArtifactStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private readonly string rootPath;

    public FileArtifactStore(IConfiguration configuration)
    {
        var configuredRoot = configuration["COVERAGE_STORAGE_ROOT"];
        var root = string.IsNullOrWhiteSpace(configuredRoot)
            ? Path.Combine(Directory.GetCurrentDirectory(), "coverage-data")
            : configuredRoot;
        rootPath = Path.GetFullPath(root);
        Directory.CreateDirectory(rootPath);
    }

    public string RootPath => rootPath;

    public Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        File.Delete(ResolvePath(relativePath));
        return Task.CompletedTask;
    }

    public async Task WriteAsync(string relativePath, Stream content, CancellationToken cancellationToken = default)
    {
        var targetPath = ResolvePath(relativePath);
        var directory = Path.GetDirectoryName(targetPath)
            ?? throw new InvalidOperationException("Artifact target has no parent directory.");
        Directory.CreateDirectory(directory);

        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var output = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await content.CopyToAsync(output, cancellationToken);
                await output.FlushAsync(cancellationToken);
            }

            File.Move(temporaryPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }

    public Task WriteTextAsync(string relativePath, string content, CancellationToken cancellationToken = default)
    {
        var bytes = Utf8NoBom.GetBytes(content);
        return WriteAsync(relativePath, new MemoryStream(bytes, writable: false), cancellationToken);
    }

    public async Task<string?> ReadTextAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var path = ResolvePath(relativePath);
        if (!File.Exists(path))
        {
            return null;
        }

        return await File.ReadAllTextAsync(path, Utf8NoBom, cancellationToken);
    }

    public Task<Stream?> OpenReadAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = ResolvePath(relativePath);
        if (!File.Exists(path))
        {
            return Task.FromResult<Stream?>(null);
        }

        Stream stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Task.FromResult<Stream?>(stream);
    }

    private string ResolvePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new ArgumentException("Artifact path is required.", nameof(relativePath));
        }

        var normalized = relativePath.Replace('\\', '/');
        if (normalized.StartsWith('/') || Path.IsPathRooted(normalized))
        {
            throw new ArgumentException("Artifact path must be relative.", nameof(relativePath));
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or ".."))
        {
            throw new ArgumentException("Artifact path contains an invalid segment.", nameof(relativePath));
        }

        var fullPath = Path.GetFullPath(Path.Combine([rootPath, .. segments]));
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var rootPrefix = rootPath.EndsWith(Path.DirectorySeparatorChar)
            ? rootPath
            : rootPath + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(rootPrefix, comparison))
        {
            throw new ArgumentException("Artifact path escapes the configured storage root.", nameof(relativePath));
        }

        return fullPath;
    }
}
