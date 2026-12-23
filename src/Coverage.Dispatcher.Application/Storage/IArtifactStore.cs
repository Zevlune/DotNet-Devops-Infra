namespace Coverage.Dispatcher.Application;

public interface IArtifactStore
{
    Task WriteAsync(string relativePath, Stream content, CancellationToken cancellationToken = default);
    Task WriteTextAsync(string relativePath, string content, CancellationToken cancellationToken = default);
    Task<string?> ReadTextAsync(string relativePath, CancellationToken cancellationToken = default);
    Task<Stream?> OpenReadAsync(string relativePath, CancellationToken cancellationToken = default);
}
