namespace Coverage.Sidecar;

public sealed record SnapshotRequest(
    string? UploadUrl,
    string? ServiceUk,
    string? Env,
    string? IssueKey,
    string? BuildSha = null,
    int? TimeoutSeconds = null);

public sealed record SnapshotResponse(bool Success, string FileName);

public sealed class SnapshotBusyException : Exception;

internal sealed class SnapshotFailureException(
    string stage, string errorCode, string detail, long elapsedMs, int? upstreamStatusCode,
    bool snapshotRetained, Exception inner) : Exception(detail, inner)
{
    public string Stage { get; } = stage;
    public string ErrorCode { get; } = errorCode;
    public long ElapsedMs { get; } = elapsedMs;
    public int? UpstreamStatusCode { get; } = upstreamStatusCode;
    public bool SnapshotRetained { get; } = snapshotRetained;
}
