using System.Text.Json;
using Coverage.Dispatcher.Application;
using Coverage.Dispatcher.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace Coverage.Dispatcher.Adapters;

public sealed class WeComNotificationChannel(
    IConfiguration configuration,
    OutboundUrlPolicy outboundUrlPolicy,
    IHttpClientFactory httpClientFactory) : INotificationChannel
{
    public string Name => "wecom";
    public bool IsEnabled => NotificationConfiguration.IsEnabled(configuration["COVERAGE_NOTIFY_WECOM_ENABLED"]);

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
                "COVERAGE_NOTIFY_WECOM_WEBHOOK",
                "qyapi.weixin.qq.com");
        }
        catch (InvalidOperationException exception)
        {
            throw new NotificationException($"WeCom webhook configuration is invalid: {exception.Message}");
        }

        var content = NotificationText.BuildPlainText(message, maxUtf8Bytes: 1800);
        var payload = JsonSerializer.Serialize(new
        {
            msgtype = "text",
            text = new { content }
        });
        await WebhookHttpSupport.SendAsync(
            httpClientFactory,
            webhookUri,
            payload,
            "WeCom",
            NotificationConfiguration.GetTimeoutSeconds(configuration),
            cancellationToken);
    }
}
