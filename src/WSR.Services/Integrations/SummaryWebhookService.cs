using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using WSR.Core.Models;
using WSR.Core.Storage;

namespace WSR.Services.Integrations;

public sealed record WebhookDeliveryResult(bool Success, string Message);

/// <summary>
/// Opt-in JSON webhook publisher for pushing finished meeting summaries and
/// action items to n8n, Zapier, Make, Notion, or Slack workflows. Respects
/// Local-Only Mode (allowing only loopback URLs when air-gapped).
/// </summary>
public sealed class SummaryWebhookService
{
    private readonly HttpClient httpClient;
    private readonly Func<bool> isLocalOnlyMode;

    public SummaryWebhookService(HttpClient? httpClient = null, Func<bool>? isLocalOnlyMode = null)
    {
        this.httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        this.isLocalOnlyMode = isLocalOnlyMode ?? (() => false);
    }

    public Task<WebhookDeliveryResult> SendRecordingSummaryAsync(
        string? webhookUrl,
        string? secretHeaderValue,
        RecordingItem recording,
        string summaryMarkdown,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recording);
        var payload = BuildSummaryPayload(recording, summaryMarkdown);
        return PostJsonAsync(webhookUrl, secretHeaderValue, payload, cancellationToken);
    }

    public Task<WebhookDeliveryResult> SendTestAsync(
        string? webhookUrl,
        string? secretHeaderValue,
        CancellationToken cancellationToken = default)
    {
        var payload = new
        {
            @event = "wsr.webhook.test",
            sentAt = DateTimeOffset.UtcNow,
            source = "WSR Windows Sound Recorder",
            message = "Test webhook delivery from WSR succeeded."
        };
        return PostJsonAsync(webhookUrl, secretHeaderValue, payload, cancellationToken);
    }

    public static object BuildSummaryPayload(RecordingItem recording, string summaryMarkdown)
    {
        var actionItems = ActionItemsTracker.ParseFromSummary(recording, summaryMarkdown)
            .Select(item => new { item.Text, item.IsCompleted })
            .ToList();

        return new
        {
            @event = "wsr.summary.completed",
            sentAt = DateTimeOffset.UtcNow,
            recordingId = recording.Id,
            title = recording.DisplayName,
            startedAt = recording.StartedAt,
            durationSeconds = Math.Round(recording.DurationSeconds, 1),
            source = recording.Source.ToDisplayName(),
            tags = recording.Metadata.Tags ?? [],
            manualNotes = recording.Metadata.ManualNotes ?? "",
            summaryMarkdown = summaryMarkdown ?? "",
            chatRecap = FollowUpFormatter.FormatForChat(recording.DisplayName, recording.StartedAt, summaryMarkdown ?? "", recording.Metadata.ManualNotes),
            actionItems
        };
    }

    private async Task<WebhookDeliveryResult> PostJsonAsync(
        string? webhookUrl,
        string? secretHeaderValue,
        object payload,
        CancellationToken cancellationToken)
    {
        var trimmed = webhookUrl?.Trim() ?? "";
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new WebhookDeliveryResult(false, "Enter a valid http:// or https:// webhook URL first.");
        }

        if (isLocalOnlyMode() && !uri.IsLoopback)
        {
            return new WebhookDeliveryResult(false, "Local-Only Mode blocks non-loopback webhooks. Use a localhost URL or disable Local-Only Mode.");
        }

        try
        {
            var json = JsonSerializer.Serialize(payload, JsonDefaults.Options);
            using var request = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("WSR-Windows-Sound-Recorder", "5.4.0"));
            if (!string.IsNullOrWhiteSpace(secretHeaderValue))
            {
                var secret = secretHeaderValue.Trim();
                request.Headers.TryAddWithoutValidation("X-WSR-Secret", secret);
                if (secret.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    request.Headers.TryAddWithoutValidation("Authorization", secret);
                }
            }

            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return new WebhookDeliveryResult(true, $"Webhook delivered cleanly to {uri.Host} (HTTP {(int)response.StatusCode}).");
            }

            return new WebhookDeliveryResult(false, $"Webhook endpoint {uri.Host} returned HTTP {(int)response.StatusCode}.");
        }
        catch (Exception ex)
        {
            return new WebhookDeliveryResult(false, $"Webhook delivery failed: {ex.Message}");
        }
    }
}
