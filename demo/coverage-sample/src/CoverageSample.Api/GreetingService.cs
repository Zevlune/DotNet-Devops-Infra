namespace CoverageSample.Api;

public sealed class GreetingService
{
    public string Greet(string? name)
    {
        var normalizedName = NormalizeName(name);
        return $"Hello, {normalizedName}!";
    }

    public string GetHealthStatus(int pendingRequests)
    {
        if (pendingRequests < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pendingRequests));
        }

        return pendingRequests == 0 ? "healthy" : "busy";
    }

    private static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "world";
        }

        return name.Trim();
    }
}
