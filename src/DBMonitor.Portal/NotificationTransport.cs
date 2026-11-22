using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace DBMonitor.Portal;

public sealed class NotificationTransport : INotificationTransport, IDisposable
{
    readonly HttpClient http;
    readonly MailTransports mail = new();
    public NotificationTransport(HttpMessageHandler? handler = null) => http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
    public async Task<DeliveryResult> Send(ChannelSettings channel, string recipient, AlertMessage message, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation); timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var phase = "connect";
        try
        {
            channel.Validate(true);
            if (channel.IsEmail) return await mail.Send(channel, recipient, message, timeout.Token);
            using var request = new HttpRequestMessage(HttpMethod.Post, channel.GatewayUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", channel.Secret);
            request.Headers.Add("Idempotency-Key", message.DeliveryId);
            request.Content = new StringContent(AlertJson.Write(new { id = message.DeliveryId, recipient, template = channel.Template, parameters = new { target = message.Target, rule = message.Rule, status = Status(message.Transition), severity = message.Severity, time = message.Time, detail = message.Detail } }), Encoding.UTF8, "application/json");
            phase = "send";
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) return new("retry", "gateway_rate_limited");
            if (!response.IsSuccessStatusCode) return new((int)response.StatusCode >= 500 ? "unknown" : "failed", "gateway_http_" + (int)response.StatusCode);
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token); using var reader = new StreamReader(stream);
            var buffer = new char[8193]; var length = await reader.ReadBlockAsync(buffer.AsMemory(), timeout.Token);
            if (length > 8192) return new("unknown", "gateway_response_too_large");
            using var body = JsonDocument.Parse(new string(buffer, 0, length));
            if (!body.RootElement.TryGetProperty("accepted", out var accepted) || accepted.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return new("unknown", "gateway_response_invalid");
            if (!accepted.GetBoolean()) return new("failed", "gateway_rejected");
            var id = body.RootElement.TryGetProperty("messageId", out var messageId) && messageId.ValueKind == JsonValueKind.String ? messageId.GetString() : null;
            if (string.IsNullOrEmpty(id) || id.Length > 128 || id.Any(char.IsControl)) return new("unknown", "gateway_missing_message_id");
            return new("submitted", "gateway_accepted", id);
        }
        catch (MailKit.Security.AuthenticationException) { return new("failed", "smtp_authentication_failed"); }
        catch (SmtpCommandException ex) { return new((int)ex.StatusCode is >= 400 and < 500 ? "retry" : "failed", "smtp_" + (int)ex.StatusCode); }
        catch (SslHandshakeException) { return new("failed", "tls_validation_failed"); }
        catch (ArgumentException) { return new("failed", "configuration_invalid"); }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or JsonException or InvalidOperationException)
        { return new(phase == "send" ? "unknown" : "failed", phase == "send" ? "send_result_unknown" : "connection_failed"); }
    }
    static string Status(string value) => value == "firing" ? "告警触发" : value == "resolved" ? "告警恢复" : "通道测试";
    public Task<MailProbeReport> Probe(ChannelSettings channel, CancellationToken cancel) => mail.Probe(channel,cancel);
    public void Dispose() { http.Dispose();mail.Dispose(); }
}
public sealed class NotificationDispatcher(AlertStore store, INotificationTransport transport)
{
    public async Task<bool> Once(CancellationToken cancellation)
    {
        var work = store.ClaimDelivery(); if (work is null) return false;
        DeliveryResult result;
        try
        {
            var channel = store.Channels(true).SingleOrDefault(c => c.Id == work.ChannelId);
            if(channel is null){store.CompleteDelivery(work,new("skipped","channel_deleted"));return true;}
            if (!channel.Recipients.Contains(work.Recipient, StringComparer.OrdinalIgnoreCase)) result = new("skipped", "recipient_removed");
            else if (channel.Version != work.Message.ChannelVersion) result = new("skipped", "channel_configuration_changed");
            else if (!channel.Enabled && work.Message.Transition != "test") result = new("skipped", "channel_disabled");
            else if (DateTimeOffset.UtcNow - work.Message.Time > TimeSpan.FromMinutes(channel.ExpiryMinutes)) result = new("skipped", "notification_expired");
            else if(store.DeferForMailRate(work,channel)) return true;
            else result = await transport.Send(channel, work.Recipient, work.Message, cancellation);
        }
        catch (Exception) { result = new("unknown", "dispatch_result_unknown"); }
        store.CompleteDelivery(work, result); return true;
    }
}
public sealed class NotificationWorker(AlertStore store, NotificationDispatcher dispatcher, ILogger<NotificationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        store.RecoverInterruptedDeliveries();
        while (!stoppingToken.IsCancellationRequested)
        {
            try { if (await dispatcher.Once(stoppingToken)) continue; }
            catch (Exception ex) { logger.LogWarning("Notification dispatch unavailable: {Type}", ex.GetType().Name); }
            await Task.Delay(2000, stoppingToken);
        }
    }
}
