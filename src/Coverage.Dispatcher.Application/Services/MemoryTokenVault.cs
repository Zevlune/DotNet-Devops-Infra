using System.Collections.Concurrent;

namespace Coverage.Dispatcher.Application;

public sealed class MemoryTokenVault
{
    private readonly ConcurrentDictionary<string, string> tokens = new(StringComparer.Ordinal);

    public void Store(string runId, string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            tokens.TryRemove(runId, out _);
        }
        else
        {
            tokens[runId] = token.Trim();
        }
    }

    public string? Get(string runId) =>
        tokens.TryGetValue(runId, out var token) ? token : null;
}
