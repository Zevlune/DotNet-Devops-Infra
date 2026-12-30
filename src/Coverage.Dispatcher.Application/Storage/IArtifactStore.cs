namespace Coverage.Dispatcher.Application;

public interface IArtifactStore
{
    Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default);
    Task WriteAsync(string relativePath, Stream content, CancellationToken cancellationToken = default);
    Task WriteTextAsync(string relativePath, string content, CancellationToken cancellationToken = default);
    Task<string?> ReadTextAsync(string relativePath, CancellationToken cancellationToken = default);
    Task<Stream?> OpenReadAsync(string relativePath, CancellationToken cancellationToken = default);
}
