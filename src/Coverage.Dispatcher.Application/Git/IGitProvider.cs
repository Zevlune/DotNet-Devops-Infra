namespace Coverage.Dispatcher.Application;

public sealed record GitCompareRequest(
    string Repository,
    string Target,
    string Source,
    string? Token);

public sealed record DiffFile(
    string Path,
    IReadOnlyList<int> AddedOrModifiedLines);

public interface IGitProvider
{
    string Name { get; }

    Task<GitCompareResult> CompareAsync(GitCompareRequest request, CancellationToken cancellationToken);
}

public sealed class GitCompareResult
{
    public string? SourceSha { get; init; }
    public string? TargetSha { get; init; }
    public string? BaselineSha { get; init; }
    public string? MergeBaseSha { get; init; }
    public IReadOnlyList<DiffFile> Files { get; init; } = Array.Empty<DiffFile>();
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
    public bool IsComplete { get; init; }
}

public sealed class ParsedFilePatch
{
    public string Path { get; init; } = "";
    public IReadOnlyList<int> AddedOrModifiedLines { get; init; } = Array.Empty<int>();
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}

public sealed class UnifiedDiffParseResult
{
    public IReadOnlyList<DiffFile> Files { get; init; } = Array.Empty<DiffFile>();
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}
