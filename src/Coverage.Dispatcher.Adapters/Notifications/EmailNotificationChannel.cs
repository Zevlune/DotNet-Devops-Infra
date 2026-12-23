using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Text;
using Coverage.Dispatcher.Application;
using Microsoft.Extensions.Configuration;

namespace Coverage.Dispatcher.Adapters;

public sealed class EmailNotificationChannel(IConfiguration configuration) : INotificationChannel
{
    public string Name => "email";
    public bool IsEnabled => NotificationConfiguration.IsEnabled(configuration["COVERAGE_NOTIFY_EMAIL_ENABLED"]);

    public async Task SendAsync(NotificationMessage message, CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            return;
        }

        var host = configuration["COVERAGE_NOTIFY_EMAIL_HOST"]?.Trim();
        var fromValue = configuration["COVERAGE_NOTIFY_EMAIL_FROM"]?.Trim();
        var toValue = configuration["COVERAGE_NOTIFY_EMAIL_TO"]?.Trim();
        if (string.IsNullOrWhiteSpace(host) ||
            host.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(fromValue) ||
            string.IsNullOrWhiteSpace(toValue) ||
            !MailAddress.TryCreate(fromValue, out var fromAddress))
        {
            throw new NotificationException(
                "Email notification is enabled but COVERAGE_NOTIFY_EMAIL_HOST, FROM, or TO is missing or invalid.");
        }

        var recipients = toValue
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => MailAddress.TryCreate(value, out var address) ? address : null)
            .Where(address => address is not null)
            .Cast<MailAddress>()
            .ToArray();
        if (recipients.Length == 0)
        {
            throw new NotificationException("COVERAGE_NOTIFY_EMAIL_TO does not contain a valid email address.");
        }

        var port = 25;
        if (!string.IsNullOrWhiteSpace(configuration["COVERAGE_NOTIFY_EMAIL_PORT"]) &&
            (!int.TryParse(
                 configuration["COVERAGE_NOTIFY_EMAIL_PORT"],
                 NumberStyles.Integer,
                 CultureInfo.InvariantCulture,
                 out port) ||
             port is < 1 or > 65535))
        {
            throw new NotificationException("COVERAGE_NOTIFY_EMAIL_PORT must be between 1 and 65535.");
        }

        var coverage = message.CoverageRate.HasValue
            ? (message.CoverageRate.Value * 100).ToString("0.00", CultureInfo.InvariantCulture) + "%"
            : "not determinable";
        var subjectParts = new List<string>
        {
            "[Coverage]",
            NotificationText.ToSingleLine(message.Status, 40),
            coverage,
            NotificationText.ToSingleLine(message.Repository, 120)
        };
        var issue = NotificationText.ToSingleLine(message.IssueKey, 80);
        if (issue.Length > 0)
        {
            subjectParts.Add(issue);
        }

        using var mail = new MailMessage
        {
            From = fromAddress!,
            Subject = NotificationText.ToSingleLine(string.Join(" | ", subjectParts), 300),
            SubjectEncoding = Encoding.UTF8,
            Body = NotificationText.BuildPlainText(message),
            BodyEncoding = Encoding.UTF8,
            IsBodyHtml = false
        };
        foreach (var recipient in recipients)
        {
            mail.To.Add(recipient);
        }

        using var client = new SmtpClient(host, port)
        {
            DeliveryMethod = SmtpDeliveryMethod.Network,
            Timeout = Math.Max(1, NotificationConfiguration.GetTimeoutSeconds(configuration)) * 1000,
            EnableSsl = NotificationConfiguration.IsEnabled(configuration["COVERAGE_NOTIFY_EMAIL_ENABLE_SSL"])
        };

        var userName = configuration["COVERAGE_NOTIFY_EMAIL_USERNAME"];
        if (!string.IsNullOrWhiteSpace(userName))
        {
            client.UseDefaultCredentials = false;
            client.Credentials = new NetworkCredential(
                userName,
                configuration["COVERAGE_NOTIFY_EMAIL_PASSWORD"] ?? "");
        }

        try
        {
            await client.SendMailAsync(mail, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SmtpException exception)
        {
            throw new NotificationException($"Email delivery failed with SMTP status {exception.StatusCode}.");
        }
        catch (Exception exception)
        {
            throw new NotificationException($"Email delivery failed ({exception.GetType().Name}).");
        }
    }
}
