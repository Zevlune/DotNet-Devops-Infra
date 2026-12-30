using System.Globalization;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace Coverage.Dispatcher.Application;

public interface INotificationChannel
{
    string Name { get; }
    bool IsEnabled { get; }
    Task SendAsync(NotificationMessage message, CancellationToken cancellationToken);
}

public sealed record NotificationMessage(
    string FileName,
    string Status,
    bool Trusted,
    string Source,
    string Target,
    string Provider,
    string Repository,
    string IssueKey,
    int ChangedLines,
    int CoveredChangedLines,
    int UncoveredChangedLines,
    double? CoverageRate,
    int ErrorCount,
    string? ReportUrl);

public sealed class NotificationException(string message) : Exception(message);

public static class NotificationText
{
    public static string BuildPlainText(NotificationMessage message, int? maxUtf8Bytes = null)
    {
        var coverage = message.CoverageRate.HasValue
            ? (message.CoverageRate.Value * 100).ToString("0.00", CultureInfo.InvariantCulture) + "%"
            : "not determinable";
        var text = new StringBuilder();
        text.Append("Coverage Dispatcher report ").AppendLine(message.FileName);
        text.Append("Status: ").Append(message.Status)
            .Append(" (trusted=").Append(message.Trusted ? "true" : "false").AppendLine(")");
        text.Append("Provider: ").AppendLine(message.Provider);
        text.Append("Repository: ").AppendLine(message.Repository);
        text.Append("Source: ").AppendLine(message.Source);
        text.Append("Target: ").AppendLine(message.Target);
        if (!string.IsNullOrWhiteSpace(message.IssueKey))
        {
            text.Append("Issue: ").AppendLine(message.IssueKey);
        }

        text.Append("Changed executable lines: ").AppendLine(
            message.ChangedLines.ToString(CultureInfo.InvariantCulture));
        text.Append("Covered / uncovered: ")
            .Append(message.CoveredChangedLines.ToString(CultureInfo.InvariantCulture))
            .Append(" / ")
            .AppendLine(message.UncoveredChangedLines.ToString(CultureInfo.InvariantCulture));
        text.Append("Change line coverage: ").AppendLine(coverage);
        text.Append("Errors: ").AppendLine(message.ErrorCount.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(message.ReportUrl))
        {
            text.Append("Report: ").AppendLine(message.ReportUrl);
        }

        var result = text.ToString();
        return maxUtf8Bytes.HasValue ? TruncateUtf8(result, maxUtf8Bytes.Value) : result;
    }

    public static string ToSingleLine(string? value, int maxLength = 200)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }

        var singleLine = string.Join(
            ' ',
            value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return singleLine.Length <= maxLength ? singleLine : singleLine[..maxLength];
    }

    private static string TruncateUtf8(string value, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes)
        {
            return value;
        }

        const string suffix = "...";
        var budget = Math.Max(0, maxBytes - suffix.Length);
        var builder = new StringBuilder();
        var usedBytes = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (usedBytes + rune.Utf8SequenceLength > budget)
            {
                break;
            }

            builder.Append(rune.ToString());
            usedBytes += rune.Utf8SequenceLength;
        }

        return builder.Append(suffix).ToString();
    }
}

public static class NotificationConfiguration
{
    public static bool IsEnabled(string? value) =>
        value is not null &&
        (value.Equals("1", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("on", StringComparison.OrdinalIgnoreCase));

    public static int GetTimeoutSeconds(IConfiguration configuration)
    {
        return int.TryParse(
            configuration["COVERAGE_NOTIFY_TIMEOUT_SECONDS"],
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var seconds) && seconds > 0
            ? Math.Min(seconds, 300)
            : 10;
    }
}
