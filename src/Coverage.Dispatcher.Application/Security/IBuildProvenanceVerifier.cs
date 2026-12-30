namespace Coverage.Dispatcher.Application;

public sealed record BuildProvenanceContext(
    string FileName,
    string BuildSha,
    string SourceSha,
    string Provider,
    string Repository,
    string Source,
    string Target,
    string? TargetSha);

public sealed record BuildProvenanceVerification(
    bool Verified,
    string? Error);

public interface IBuildProvenanceVerifier
{
    Task<BuildProvenanceVerification> VerifyAsync(
        BuildProvenanceContext context,
        CancellationToken cancellationToken);
}

public sealed class UnconfiguredBuildProvenanceVerifier : IBuildProvenanceVerifier
{
    public Task<BuildProvenanceVerification> VerifyAsync(
        BuildProvenanceContext context,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(new BuildProvenanceVerification(
            Verified: false,
            Error:
                "Independent trusted build provenance is not configured. " +
                "Comparing buildSha with the resolved source SHA only validates declared metadata " +
                "and cannot prove the content of the running image."));
    }
}
