using System.Text.Json;

namespace Coverage.Dispatcher.Application;

public static class DispatcherJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };
}

public static class RunStatuses
{
    public const string Received = "received";
    public const string Comparing = "comparing";
    public const string Completed = "completed";
    public const string Undetermined = "undetermined";
    public const string Failed = "failed";
}

public sealed record IngestResponse(string RunId, string Status);

public sealed class CompareRequest
{
    public string? ServiceUk { get; init; }
    public string? Env { get; init; }
    public int? PullRequestNumber { get; init; }
    public string? Provider { get; init; }
    public string? Repository { get; init; }
    public string? Source { get; init; }
    public string? Target { get; init; }
    public string? BuildSha { get; init; }
    public string? IssueKey { get; init; }
    public string? RepositorySubdirectory { get; init; }
    public string? PathPrefix { get; init; }
    public string? RepositoryToken { get; init; }
}

public sealed record RunMetadata
{
    public int? PullRequestNumber { get; init; }
    public string RunId { get; init; } = "";
    public DateTimeOffset ReceivedAt { get; init; }
    public string ServiceUk { get; init; } = "";
    public string ReportType { get; init; } = "";
    public string Env { get; init; } = "";
    public string InstanceId { get; init; } = "";
    public string FileName { get; init; } = "";
    public string Source { get; init; } = "";
    public string Target { get; init; } = "";
    public string Provider { get; init; } = "";
    public string Repository { get; init; } = "";
    public string IssueKey { get; init; } = "";
    public string BuildSha { get; init; } = "";
    public string RepositorySubdirectory { get; init; } = "";
    public string PathPrefix { get; init; } = "";
}

public sealed record RunState(string RunId, string Status, DateTimeOffset UpdatedAt);

public sealed record RunQueryResponse(
    string RunId,
    string Status,
    DateTimeOffset ReceivedAt,
    DateTimeOffset UpdatedAt,
    string ServiceUk,
    string ReportType,
    string Env,
    string InstanceId,
    string FileName,
    string Source,
    string Target,
    string Provider,
    string Repository,
    string IssueKey,
    string BuildSha,
    string PathPrefix,
    string RepositorySubdirectory,
    int? PullRequestNumber,
    string? ReportUrl,
    CoverageComparisonResult? Result);

public sealed record UncoveredLine(string File, int Line, long Hits);

public sealed record CoverageComparisonResult
{
    public string ServiceUk { get; init; } = "";
    public string Env { get; init; } = "";
    public int? PullRequestNumber { get; init; }
    public GitPullRequest? PullRequest { get; init; }
    public double? ObservedCoverageRate { get; init; }
    public string RunId { get; init; } = "";
    public string Status { get; init; } = RunStatuses.Undetermined;
    public bool Trusted { get; init; }
    public bool BuildProvenanceVerified { get; init; }
    public string Source { get; init; } = "";
    public string Target { get; init; } = "";
    public string Provider { get; init; } = "";
    public string Repository { get; init; } = "";
    public string IssueKey { get; init; } = "";
    public string? BuildSha { get; init; }
    public string? SourceSha { get; init; }
    public string? TargetSha { get; init; }
    public string? BaselineSha { get; init; }
    public string? MergeBaseSha { get; init; }
    public IReadOnlyList<string> ChangedFiles { get; init; } = Array.Empty<string>();
    public int ChangedLines { get; init; }
    public int CoveredChangedLines { get; init; }
    public int UncoveredChangedLines { get; init; }
    public double? CoverageRate { get; init; }
    public string CoverageRateUnit { get; init; } = "ratio";
    public IReadOnlyList<string> UncoveredFiles { get; init; } = Array.Empty<string>();
    public IReadOnlyList<UncoveredLine> UncoveredLines { get; init; } = Array.Empty<UncoveredLine>();
    public IReadOnlyList<string> UnmappedCoverageFiles { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
    public DateTimeOffset GeneratedAt { get; init; }
}

public sealed class IngestValidationException(string message) : Exception(message);

public sealed class IngestTooLargeException(string message) : Exception(message);

public sealed class RunComparisonConflictException() : Exception("A comparison is already running for this run.");
