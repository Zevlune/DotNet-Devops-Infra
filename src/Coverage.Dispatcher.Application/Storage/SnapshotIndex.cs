using System.Security.Cryptography;
using System.Text.Json;

namespace Coverage.Dispatcher.Application;

// Store only run pointers. No enumeration of directories or S3 objects is needed.
internal sealed class SnapshotIndex(IArtifactStore store)
{
    private readonly SemaphoreSlim writer = new(1, 1);
    private sealed record Entry(string RunId, DateTimeOffset ReceivedAt);

    private static string Key(string issue, string service, string env, string sha)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new[] { issue, service, env, sha.ToLowerInvariant() });
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return $"index/snapshots/{hash[..2]}/{hash}.json";
    }

    public async Task<string?> FindAsync(string issue, string service, string env, string sha, CancellationToken ct) =>
        (await ReadAsync(Key(issue, service, env, sha), ct))?.RunId;

    private async Task<Entry?> ReadAsync(string key, CancellationToken ct)
    {
        var text = await store.ReadTextAsync(key, ct);
        return text is null ? null : JsonSerializer.Deserialize<Entry>(text, DispatcherJson.Options);
    }

    public async Task RegisterAsync(RunMetadata run, CancellationToken ct)
    {
        if (run.IssueKey.Length == 0 || run.ServiceUk.Length == 0 || run.Env.Length == 0 || run.BuildSha.Length == 0)
            return;

        var exact = Key(run.IssueKey, run.ServiceUk, run.Env, run.BuildSha);
        var latest = Key(run.IssueKey, run.ServiceUk, run.Env, "");
        await writer.WaitAsync(ct);
        try
        {
            // Large earlier uploads may finish after newer snapshots.
            var entry = JsonSerializer.Serialize(new Entry(run.RunId, run.ReceivedAt), DispatcherJson.Options);
            foreach (var key in new[] { exact, latest })
            {
                var current = await ReadAsync(key, ct);
                if (current is null || current.ReceivedAt < run.ReceivedAt)
                    await store.WriteTextAsync(key, entry, ct);
            }
        }
        finally
        {
            writer.Release();
        }
    }
}
