using System.Globalization;
using System.Net;
using Microsoft.Extensions.Configuration;

namespace Coverage.Dispatcher.Infrastructure;

public sealed class OutboundUrlPolicy(IConfiguration configuration)
{
    private static readonly char[] HostSeparators = [',', ';', ' ', '\t', '\r', '\n'];

    public bool AllowInsecureLoopbackHttp => ReadBool(configuration["COVERAGE_ALLOW_INSECURE_LOOPBACK_HTTP"]);

    public Uri GetGitHubBaseUri() => GetGitBaseUri(
        "GITHUB_API_BASE",
        "https://api.github.com",
        "GITHUB_API_ALLOWED_HOSTS",
        "api.github.com");

    public Uri GetGitLabBaseUri() => GetGitBaseUri(
        "GITLAB_API_BASE",
        "https://gitlab.com/api/v4",
        "GITLAB_API_ALLOWED_HOSTS",
        "gitlab.com");

    public Uri GetWebhookUri(string configurationKey, string defaultAllowedHost) =>
        GetConfiguredUri(
            configurationKey,
            required: true,
            allowQuery: true,
            "COVERAGE_NOTIFY_ALLOWED_HOSTS",
            [defaultAllowedHost]);

    public static Uri BuildGitHubCompareUri(Uri baseUri, string repository, string target, string source)
    {
        var (owner, repo) = SplitGitHubRepository(repository);
        var prefix = BasePrefix(baseUri);
        var candidate =
            $"{prefix}/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/compare/" +
            $"{Uri.EscapeDataString(target)}...{Uri.EscapeDataString(source)}";
        return ValidateDerivedUri(baseUri, candidate);
    }

    public static Uri BuildGitHubCommitUri(Uri baseUri, string repository, string reference)
    {
        var (owner, repo) = SplitGitHubRepository(repository);
        var prefix = BasePrefix(baseUri);
        var candidate =
            $"{prefix}/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/commits/" +
            Uri.EscapeDataString(reference);
        return ValidateDerivedUri(baseUri, candidate);
    }

    public static Uri BuildGitHubPullRequestUri(Uri baseUri, string repository, int number)
    {
        if (number <= 0)
        {
            throw new InvalidOperationException("GitHub pull request number must be positive.");
        }

        var (owner, repo) = SplitGitHubRepository(repository);
        var prefix = BasePrefix(baseUri);
        var candidate =
            $"{prefix}/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/pulls/" +
            number.ToString(CultureInfo.InvariantCulture);
        return ValidateDerivedUri(baseUri, candidate);
    }

    public static Uri BuildGitLabCompareUri(Uri baseUri, string repository, string target, string source)
    {
        var prefix = BasePrefix(baseUri);
        var encodedProject = Uri.EscapeDataString(repository);
        var candidate =
            $"{prefix}/projects/{encodedProject}/repository/compare" +
            $"?from={Uri.EscapeDataString(target)}&to={Uri.EscapeDataString(source)}";
        return ValidateDerivedUri(baseUri, candidate);
    }

    public static Uri BuildGitLabCommitUri(Uri baseUri, string repository, string reference)
    {
        var prefix = BasePrefix(baseUri);
        var encodedProject = Uri.EscapeDataString(repository);
        var candidate =
            $"{prefix}/projects/{encodedProject}/repository/commits/{Uri.EscapeDataString(reference)}";
        return ValidateDerivedUri(baseUri, candidate);
    }

    public static bool TryValidateRepository(string provider, string repository, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(repository) || repository.Length > 512)
        {
            error = "repository is required and must be 512 characters or fewer.";
            return false;
        }

        if (repository[0] == '/' || repository[^1] == '/' ||
            repository.Contains('\\', StringComparison.Ordinal) ||
            repository.Contains('?', StringComparison.Ordinal) ||
            repository.Contains('#', StringComparison.Ordinal) ||
            repository.Any(char.IsControl))
        {
            error = "repository must be a repo-relative owner/project path, not a URL or filesystem path.";
            return false;
        }

        var segments = repository.Split('/');
        var normalizedProvider = provider.Trim().ToLowerInvariant();
        if (normalizedProvider == "github" && segments.Length != 2)
        {
            error = "GitHub repository must use the owner/repository format.";
            return false;
        }

        if (normalizedProvider == "gitlab" && (segments.Length < 2 || segments.Length > 20))
        {
            error = "GitLab repository must use the group[/subgroup]/project format.";
            return false;
        }

        if (normalizedProvider is not ("github" or "gitlab"))
        {
            error = "provider must be github or gitlab.";
            return false;
        }

        foreach (var segment in segments)
        {
            if (segment.Length is 0 or > 100 || segment is "." or ".." ||
                !segment.All(IsRepositorySegmentCharacter))
            {
                error = "repository contains an invalid path segment.";
                return false;
            }
        }

        return true;
    }

    public static bool TryValidateRef(string? reference, string fieldName, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(reference) || reference.Length > 255)
        {
            error = $"{fieldName} is required and must be 255 characters or fewer.";
            return false;
        }

        if (reference == "@" ||
            reference.StartsWith('/') ||
            reference.EndsWith('/') ||
            reference.StartsWith('.') ||
            reference.EndsWith('.') ||
            reference.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
            reference.Contains("..", StringComparison.Ordinal) ||
            reference.Contains("//", StringComparison.Ordinal) ||
            reference.Contains("@{", StringComparison.Ordinal) ||
            reference.Contains('\\', StringComparison.Ordinal) ||
            reference.Any(character =>
                char.IsControl(character) ||
                char.IsWhiteSpace(character) ||
                character is '~' or '^' or ':' or '?' or '*' or '['))
        {
            error = $"{fieldName} is not a valid Git reference.";
            return false;
        }

        foreach (var segment in reference.Split('/'))
        {
            if (segment.Length == 0 ||
                segment.StartsWith('.') ||
                segment.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
            {
                error = $"{fieldName} is not a valid Git reference.";
                return false;
            }
        }

        return true;
    }

    public static bool TryNormalizeCommitSha(string? sha, out string normalizedSha)
    {
        normalizedSha = "";
        if (string.IsNullOrWhiteSpace(sha))
        {
            return false;
        }

        var candidate = sha.Trim();
        if (candidate.Length is not (40 or 64) || !candidate.All(Uri.IsHexDigit))
        {
            return false;
        }

        normalizedSha = candidate.ToLowerInvariant();
        return true;
    }

    public static bool ValidateTokenForHeader(string? token, out string error)
    {
        error = "";
        if (string.IsNullOrEmpty(token))
        {
            return true;
        }

        if (token.Any(character => character is '\r' or '\n' || char.IsControl(character)))
        {
            error = "Repository token contains invalid control characters.";
            return false;
        }

        return true;
    }

    private Uri GetGitBaseUri(
        string baseKey,
        string defaultBase,
        string allowedHostsKey,
        string defaultAllowedHost)
    {
        var configured = configuration[baseKey];
        var raw = string.IsNullOrWhiteSpace(configured) ? defaultBase : configured;
        return GetConfiguredUri(baseKey, required: true, allowQuery: false, allowedHostsKey, [defaultAllowedHost], raw);
    }

    private Uri GetConfiguredUri(
        string configurationKey,
        bool required,
        bool allowQuery,
        string allowedHostsKey,
        string[] defaultAllowedHosts,
        string? rawOverride = null)
    {
        var raw = rawOverride ?? configuration[configurationKey];
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (!required)
            {
                throw new InvalidOperationException($"{configurationKey} is required.");
            }

            throw new InvalidOperationException($"{configurationKey} is required.");
        }

        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new InvalidOperationException($"{configurationKey} must be an absolute HTTP(S) URL.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo) ||
            uri.Fragment.Length > 0 ||
            (!allowQuery && uri.Query.Length > 0))
        {
            throw new InvalidOperationException($"{configurationKey} contains unsupported URL components.");
        }

        var isLoopback = IsLoopbackHost(uri);
        if (uri.Scheme == Uri.UriSchemeHttp && (!isLoopback || !AllowInsecureLoopbackHttp))
        {
            throw new InvalidOperationException(
                $"{configurationKey} must use HTTPS. HTTP is permitted only for loopback with COVERAGE_ALLOW_INSECURE_LOOPBACK_HTTP=true.");
        }

        var allowedHosts = new HashSet<string>(defaultAllowedHosts, StringComparer.OrdinalIgnoreCase);
        var configuredAllowedHosts = configuration[allowedHostsKey];
        if (!string.IsNullOrWhiteSpace(configuredAllowedHosts))
        {
            foreach (var host in configuredAllowedHosts.Split(HostSeparators, StringSplitOptions.RemoveEmptyEntries))
            {
                allowedHosts.Add(host.Trim().Trim('[', ']'));
            }
        }

        var normalizedHost = uri.DnsSafeHost.Trim('[', ']');
        var isExplicitLoopback = isLoopback && AllowInsecureLoopbackHttp;
        if (!allowedHosts.Contains(normalizedHost) && !isExplicitLoopback)
        {
            throw new InvalidOperationException(
                $"{configurationKey} host '{normalizedHost}' is not allowlisted in {allowedHostsKey}.");
        }

        return uri;
    }

    private static (string Owner, string Repository) SplitGitHubRepository(string repository)
    {
        var segments = repository.Split('/');
        if (segments.Length != 2)
        {
            throw new InvalidOperationException("GitHub repository must use the owner/repository format.");
        }

        return (segments[0], segments[1]);
    }

    private static string BasePrefix(Uri baseUri) =>
        baseUri.GetLeftPart(UriPartial.Path).TrimEnd('/');

    private static Uri ValidateDerivedUri(Uri baseUri, string candidate)
    {
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
            uri.Scheme != baseUri.Scheme ||
            !string.Equals(uri.DnsSafeHost, baseUri.DnsSafeHost, StringComparison.OrdinalIgnoreCase) ||
            uri.Port != baseUri.Port ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidOperationException("Constructed Git provider URL escaped the configured API origin.");
        }

        var basePath = baseUri.AbsolutePath.TrimEnd('/');
        if (basePath.Length > 0 &&
            !uri.AbsolutePath.StartsWith(basePath + "/", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Constructed Git provider URL escaped the configured API path.");
        }

        return uri;
    }

    private static bool IsLoopbackHost(Uri uri)
    {
        var host = uri.DnsSafeHost.Trim('[', ']');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
    }

    private static bool IsRepositorySegmentCharacter(char character) =>
        char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-';

    private static bool ReadBool(string? value) =>
        value is not null &&
        (value.Equals("1", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("on", StringComparison.OrdinalIgnoreCase));
}

public static class SensitiveData
{
    public static string Redact(string? text, params string?[] secrets)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var result = text;
        foreach (var secret in secrets)
        {
            if (!string.IsNullOrEmpty(secret) && secret.Length >= 4)
            {
                result = result.Replace(secret, "***", StringComparison.Ordinal);
            }
        }

        return result;
    }
}
