using System.Text.Json.Serialization;

namespace Coverage.Sidecar;

[JsonConverter(typeof(JsonStringEnumConverter<SnapshotReportType>))]
public enum SnapshotReportType
{
    Full,
    Incremental,
    Auto
}

public sealed record SnapshotRequest(
    string? UploadUrl,
    string ServiceUk,
    string Env,
    SnapshotReportType ReportType = SnapshotReportType.Full,
    int? TimeoutSeconds = null,
    string? IssueKey = null,
    string? BuildSha = null);

public sealed record SnapshotResponse(bool Success, string FileName, string SessionId, string? RunId);

public sealed class SnapshotBusyException : Exception;
