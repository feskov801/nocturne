using Nocturne.API.Services.Alerts.Providers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// Sends the relay outage notice through the tenant's fallback channels, beside the in-app one
/// (<see cref="RelayOutageNoticeJob"/>).
/// </summary>
/// <remarks>
/// The channels are the fallbacks the relay does not carry: a channel the bot reaches through the
/// relay would send the notice into the outage it reports. Each destination is sent in its own
/// failure, so one refusing does not take the rest down, and a send is not retried: the notice is
/// one logical message per outage episode, and re-sending it on every check would storm the
/// destinations. A chat send waits for the bot's report, which names a delivery id no
/// <c>alert_deliveries</c> row holds, so the report answers as a no-op. No row is written, so a
/// destination that did not get the notice is told by the logs alone.
/// </remarks>
public interface IRelayOutageFallbackDelivery
{
    /// <summary>Sends <paramref name="payload"/> through each channel of <paramref name="channels"/>.</summary>
    Task SendAsync(AlertPayload payload, IReadOnlyList<AlertRuleChannelSnapshot> channels, CancellationToken ct);
}

/// <inheritdoc />
internal sealed class RelayOutageFallbackDelivery(
    WebhookProvider? webhookProvider,
    ChatBotProvider? chatProvider,
    ILogger<RelayOutageFallbackDelivery> logger)
    : IRelayOutageFallbackDelivery
{
    public async Task SendAsync(AlertPayload payload, IReadOnlyList<AlertRuleChannelSnapshot> channels, CancellationToken ct)
    {
        if (channels.Count == 0)
            return;

        var sent = 0;
        foreach (var channel in channels.OrderBy(c => c.SortOrder))
        {
            try
            {
                switch (channel.ChannelType)
                {
                    case ChannelType.Webhook when webhookProvider is not null:
                        // A fallback webhook carries no signing secret (RelayFallbackChannel), as the
                        // alert fallback that already sends through one.
                        await webhookProvider.SendAsync(channel.Destination, encryptedSecret: null, payload, ct);
                        break;

                    case var ch when chatProvider is not null && ChatBotProvider.SupportedChannelTypes.Contains(ch):
                        await chatProvider.SendAsync(Guid.CreateVersion7(), ch, channel.Destination, payload, ct);
                        break;

                    default:
                        logger.LogWarning(
                            "No provider sends the relay outage notice via {ChannelType}", channel.ChannelType);
                        continue;
                }

                sent++;
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                // The destination is not logged with the failure: an email address or a webhook URL
                // is a recipient's own, and the channel type names the miss.
                logger.LogError(ex,
                    "The relay outage notice did not reach a {ChannelType} fallback channel of tenant {TenantId}",
                    channel.ChannelType, payload.TenantId);
            }
        }

        logger.LogInformation(
            "Sent the relay outage notice to {Sent} of {Count} fallback channels for tenant {TenantId}",
            sent, channels.Count, payload.TenantId);
    }
}
