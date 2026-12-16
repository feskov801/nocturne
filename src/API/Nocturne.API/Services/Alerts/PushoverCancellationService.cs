using Nocturne.API.Services.Alerts.Providers;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Stops Pushover's emergency retries for an excursion by cancelling every active message tagged
/// with <see cref="PushoverProvider.TagFor"/>. Closing or acknowledging an excursion calls it so
/// a phone that keeps ringing after the alert was handled in Nocturne falls silent, and a test
/// fire calls it so its emergency message is delivered once instead of repeating until expiry.
/// </summary>
/// <remarks>
/// Cancellation is best-effort: a token that does not decrypt, an unreachable Pushover or a
/// failed request is logged and never propagates to the caller that closed or acknowledged the
/// excursion, except for the caller's own cancellation. One application token is cancelled once
/// for every channel sharing it.
/// </remarks>
internal class PushoverCancellationService(
    IAlertRepository repository,
    ISecretEncryptionService encryption,
    PushoverProvider provider,
    ILogger<PushoverCancellationService> logger)
{
    /// <summary>
    /// Cancels every active Pushover emergency message of <paramref name="excursionId"/>, for each
    /// distinct application token among its delivered Pushover emergency channels.
    /// </summary>
    public virtual async Task CancelExcursionAsync(Guid excursionId, CancellationToken ct)
    {
        IReadOnlyList<PushoverCancellationTarget> targets;
        try
        {
            targets = await repository.GetPushoverEmergencyTargetsAsync(excursionId, ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogWarning(
                ex, "Failed to load Pushover emergency targets for excursion {ExcursionId}", excursionId);
            return;
        }

        if (targets.Count == 0)
        {
            return;
        }

        var tag = PushoverProvider.TagFor(excursionId);
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (var target in targets)
        {
            if (string.IsNullOrWhiteSpace(target.EncryptedToken))
            {
                logger.LogWarning(
                    "Pushover delivery {DeliveryId} has no application token; its emergency message is not cancelled",
                    target.DeliveryId);
                continue;
            }

            string? token;
            try
            {
                if (!encryption.TryDecrypt(target.EncryptedToken, out token) || string.IsNullOrWhiteSpace(token))
                {
                    logger.LogWarning(
                        "The application token of Pushover delivery {DeliveryId} cannot be decrypted; its emergency message is not cancelled",
                        target.DeliveryId);
                    continue;
                }
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                logger.LogWarning(
                    ex,
                    "The application token of Pushover delivery {DeliveryId} could not be read; its emergency message is not cancelled",
                    target.DeliveryId);
                continue;
            }

            tokens.Add(token);
        }

        foreach (var token in tokens)
        {
            try
            {
                await provider.CancelByTagAsync(token, tag, ct);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                logger.LogWarning(
                    ex,
                    "Failed to cancel Pushover emergency messages of excursion {ExcursionId} with one application token",
                    excursionId);
            }
        }
    }
}
