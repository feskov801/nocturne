using Nocturne.API.Services.Alerts.Providers;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Every <see cref="Interval"/>, asks Pushover's receipts API about each of an active tenant's
/// unanswered emergency receipts (<see cref="IAlertRepository.GetPendingPushoverReceiptsAsync"/>),
/// and when a user of the destination has acknowledged the message, acknowledges the excursion for
/// everyone: escalation stops, while the excursion stays open for hysteresis, so the medical
/// lifecycle resolves on glucose as usual even though one channel's emergency message was answered.
/// </summary>
/// <remarks>
/// A receipt Pushover reports expired without an acknowledgement is not an acknowledgement: the
/// message repeated until its expiry, and the alert keeps standing. The delivery is stamped as
/// expired so the receipt is not polled again, keeping its delivered status and history. Pushover
/// keeps answering for a receipt up to a week, but no emergency message repeats past
/// <see cref="PushoverProvider.ExpireMax"/> seconds, so receipts of older deliveries are not read.
/// A delivery whose application token no longer decrypts is skipped until the excursion ends. The
/// run also retries the cancellations a settled excursion's acknowledgement or close failed to
/// make at the time (<see cref="IAlertRepository.GetPushoverOverdueCancellationsAsync"/>).
/// </remarks>
internal sealed class PushoverReceiptJob(ILogger<PushoverReceiptJob> logger) : IScheduledJob
{
    internal const string JobName = "pushover-receipt";

    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>A failing run is retried at the job's cadence, so an unread receipt is not left standing.</summary>
    internal static readonly TimeSpan JobMaxBackoff = Interval;

    /// <summary>
    /// How far back pending receipts are read: the longest an emergency message can still repeat,
    /// with slack for the send and the first poll.
    /// </summary>
    internal static readonly TimeSpan ReceiptHorizon = TimeSpan.FromSeconds(PushoverProvider.ExpireMax + 300);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public TimeSpan MaxBackoff => JobMaxBackoff;

    public TimeSpan Spread => Interval;

    public bool SkipsInactiveTenants => true;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var tenantId = run.Tenant!.TenantId;
        var repository = run.Services.GetRequiredService<IAlertRepository>();
        var candidates = await repository.GetPendingPushoverReceiptsAsync(run.StartedAt.UtcDateTime - ReceiptHorizon, ct);

        var acknowledgement = run.Services.GetRequiredService<IAlertAcknowledgementService>();
        var encryption = run.Services.GetRequiredService<ISecretEncryptionService>();
        var provider = run.Services.GetRequiredService<PushoverProvider>();

        foreach (var candidate in candidates)
        {
            try
            {
                if (!encryption.TryDecrypt(candidate.EncryptedToken, out var token))
                {
                    logger.LogWarning(
                        "The application token of Pushover delivery {DeliveryId} cannot be decrypted; its receipt is not read",
                        candidate.DeliveryId);
                    continue;
                }

                var status = await provider.GetReceiptAsync(token, candidate.Receipt, ct);
                if (status is null)
                {
                    continue;
                }

                if (status is { Acknowledged: false, Expired: true })
                {
                    await repository.MarkPushoverReceiptExpiredAsync(
                        candidate.DeliveryId, run.StartedAt.UtcDateTime, ct);
                    logger.LogInformation(
                        "Pushover delivery {DeliveryId}'s receipt expired without acknowledgement; excursion {ExcursionId} stands",
                        candidate.DeliveryId, candidate.ExcursionId);
                    continue;
                }

                if (!status.Acknowledged)
                {
                    continue;
                }

                var outcome = await acknowledgement.AcknowledgeExcursionAsync(
                    tenantId, candidate.ExcursionId, "system:pushover-receipt", AlertAcknowledgementAuthority.System,
                    broadcast: true, ct);
                logger.LogInformation(
                    "Pushover delivery {DeliveryId}'s receipt was acknowledged; excursion {ExcursionId}: {Outcome}",
                    candidate.DeliveryId, candidate.ExcursionId, outcome);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Error reading Pushover receipt of delivery {DeliveryId}", candidate.DeliveryId);
            }
        }

        await CancelOverdueAsync(repository, encryption, provider, run, ct);
        return JobOutcome.Resume(null, run.StartedAt + Interval);
    }

    /// <summary>
    /// Retries the cancellations an acknowledgement, close or test fire asked for but Pushover did
    /// not accept at the time — an outage or an unreadable token then left the message repeating
    /// with nothing to stop it. Each overdue receipt is cancelled by itself until Pushover takes
    /// the cancellation or the message is already gone, and then stamped so it is not retried
    /// again; a receipt whose token no longer reads is left for the horizon to drop.
    /// </summary>
    private async Task CancelOverdueAsync(
        IAlertRepository repository,
        ISecretEncryptionService encryption,
        PushoverProvider provider,
        JobRun run,
        CancellationToken ct)
    {
        var overdue = await repository.GetPushoverOverdueCancellationsAsync(
            run.StartedAt.UtcDateTime - ReceiptHorizon, ct);
        foreach (var candidate in overdue)
        {
            try
            {
                if (!encryption.TryDecrypt(candidate.EncryptedToken, out var token))
                {
                    logger.LogWarning(
                        "The application token of Pushover delivery {DeliveryId} cannot be decrypted; "
                        + "its emergency message cannot be cancelled and repeats until Pushover expires it",
                        candidate.DeliveryId);
                    continue;
                }

                if (await provider.CancelReceiptAsync(token, candidate.Receipt, ct))
                {
                    await repository.MarkPushoverReceiptExpiredAsync(
                        candidate.DeliveryId, run.StartedAt.UtcDateTime, ct);
                    logger.LogInformation(
                        "Pushover delivery {DeliveryId}'s emergency message was cancelled after its excursion {ExcursionId} settled",
                        candidate.DeliveryId, candidate.ExcursionId);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Error cancelling Pushover receipt of delivery {DeliveryId}", candidate.DeliveryId);
            }
        }
    }
}
