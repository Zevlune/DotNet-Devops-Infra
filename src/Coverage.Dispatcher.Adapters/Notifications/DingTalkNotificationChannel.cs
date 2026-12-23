using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Coverage.Dispatcher.Application;
using Coverage.Dispatcher.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace Coverage.Dispatcher.Adapters;

public sealed class DingTalkNotificationChannel(
    IConfiguration configuration,
    OutboundUrlPolicy outboundUrlPolicy,
    IHttpClientFactory httpClientFactory) : INotificationChannel
{
    public string Name => "dingtalk";
    public bool IsEnabled => NotificationConfiguration.IsEnabled(configuration["COVERAGE_NOTIFY_DINGTALK_ENABLED"]);

    public async Task SendAsync(NotificationMessage message, CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            return;
        }

        Uri webhookUri;
        try
        {
            webhookUri = outboundUrlPolicy.GetWebhookUri(
                "COVERAGE_NOTIFY_DINGTALK_WEBHOOK",
                "oapi.dingtalk.com");
        }
        catch (InvalidOperationException exception)
        {
            throw new NotificationException($"DingTalk webhook configuration is invalid: {exception.Message}");
        }

        var secret = configuration["COVERAGE_NOTIFY_DINGTALK_SECRET"];
        if (!string.IsNullOrWhiteSpace(secret))
        {
            webhookUri = AddSignature(webhookUri, secret);
        }

        var content = NotificationText.BuildPlainText(message, maxUtf8Bytes: 18000);
        var payload = JsonSerializer.Serialize(new
        {
            msgtype = "text",
            text = new { content }
        });
        await WebhookHttpSupport.SendAsync(
            httpClientFactory,
            webhookUri,
            payload,
            "DingTalk",
            NotificationConfiguration.GetTimeoutSeconds(configuration),
            cancellationToken);
    }

    private static Uri AddSignature(Uri webhookUri, string secret)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var stringToSign = $"{timestamp}\n{secret}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var signature = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(stringToSign)));
        var existingQuery = webhookUri.Query.TrimStart('?');
        var signatureQuery =
            $"timestamp={Uri.EscapeDataString(timestamp)}&sign={Uri.EscapeDataString(signature)}";
        var query = existingQuery.Length > 0
            ? $"{existingQuery}&{signatureQuery}"
            : signatureQuery;
        return new UriBuilder(webhookUri) { Query = query }.Uri;
    }
}
