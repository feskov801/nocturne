using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Shared.Services;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// A receipt Pushover reports acknowledged silences the excursion's escalation for everyone, while
/// the excursion stays open so glucose still resolves it; an unacknowledged or expired receipt
/// leaves the alert standing. A receipt whose send repeated across candidate rows is idempotent
/// through the acknowledgement service, and a token that no longer decrypts is skipped, not fatal.
/// </summary>
[Trait("Category", "Unit")]
public class PushoverReceiptJobTests
{
    private static readonly DateTimeOffset Now = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private const string PlaintextToken = "apptoken00000000000000000000001";

    private readonly Mock<IAlertRepository> _repository = new();
    private readonly Mock<IAlertAcknowledgementService> _acknowledgement = new();
    private readonly List<(Guid TenantId, Guid ExcursionId, string By, AlertAcknowledgementAuthority Authority, bool Broadcast)> _acks = [];
    private readonly List<(Guid DeliveryId, DateTime ExpiredAt)> _expired = [];
    private readonly List<string> _requestedUris = [];

    public PushoverReceiptJobTests()
    {
        _acknowledgement
            .Setup(a => a.AcknowledgeExcursionAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<AlertAcknowledgementAuthority>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((Guid tenant, Guid excursion, string by, AlertAcknowledgementAuthority authority, bool broadcast, CancellationToken _) =>
                _acks.Add((tenant, excursion, by, authority, broadcast)))
            .ReturnsAsync(Core.Models.Alerts.AlertAcknowledgementOutcome.Acknowledged);
        _repository
            .Setup(r => r.MarkPushoverReceiptExpiredAsync(
                It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback((Guid deliveryId, DateTime expiredAt, CancellationToken _) =>
                _expired.Add((deliveryId, expiredAt)))
            .Returns(Task.CompletedTask);
        _repository
            .Setup(r => r.GetPushoverOverdueCancellationsAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
    }

    [Fact]
    public async Task An_acknowledged_receipt_acknowledges_the_excursion_without_resolving_it()
    {
        var excursionId = Guid.CreateVersion7();
        _repository.Setup(r => r.GetPendingPushoverReceiptsAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Candidate(excursionId, "receipt1", Encryption().Encrypt(PlaintextToken))]);

        await RunAsync(receiptsAnswer: "{\"status\":1,\"acknowledged\":1,\"expired\":0}");

        _acks.Should().ContainSingle();
        _acks[0].ExcursionId.Should().Be(excursionId);
        _acks[0].By.Should().Be("system:pushover-receipt");
        _acks[0].Authority.Should().BeSameAs(AlertAcknowledgementAuthority.System);
        _acks[0].Broadcast.Should().BeTrue();
        _requestedUris.Should().ContainSingle();
        _requestedUris[0].Should().Contain("/1/receipts/receipt1.json").And.Contain($"token={PlaintextToken}");
    }

    [Fact]
    public async Task An_unacknowledged_receipt_leaves_the_alert_standing()
    {
        _repository.Setup(r => r.GetPendingPushoverReceiptsAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Candidate(Guid.CreateVersion7(), "receipt1", Encryption().Encrypt(PlaintextToken))]);

        await RunAsync(receiptsAnswer: "{\"status\":1,\"acknowledged\":0,\"expired\":0}");

        _acks.Should().BeEmpty();
    }

    [Fact]
    public async Task An_expired_receipt_is_not_an_acknowledgement()
    {
        var candidate = Candidate(Guid.CreateVersion7(), "receipt1", Encryption().Encrypt(PlaintextToken));
        _repository.Setup(r => r.GetPendingPushoverReceiptsAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([candidate]);

        await RunAsync(receiptsAnswer: "{\"status\":1,\"acknowledged\":0,\"expired\":1}");

        _acks.Should().BeEmpty();
        _expired.Should().Equal((candidate.DeliveryId, Now.UtcDateTime));
    }

    [Fact]
    public async Task An_expired_receipt_is_not_polled_again_on_a_later_run()
    {
        var candidate = Candidate(Guid.CreateVersion7(), "receipt1", Encryption().Encrypt(PlaintextToken));
        var pending = new List<PushoverReceiptCandidate> { candidate };
        _repository.Setup(r => r.GetPendingPushoverReceiptsAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => pending.ToList());
        _repository
            .Setup(r => r.MarkPushoverReceiptExpiredAsync(candidate.DeliveryId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback((Guid deliveryId, DateTime expiredAt, CancellationToken _) =>
            {
                _expired.Add((deliveryId, expiredAt));
                pending.RemoveAll(c => c.DeliveryId == deliveryId);
            })
            .Returns(Task.CompletedTask);

        await RunAsync(receiptsAnswer: "{\"status\":1,\"acknowledged\":0,\"expired\":1}");
        await RunAsync(receiptsAnswer: "{\"status\":1,\"acknowledged\":1,\"expired\":0}");

        _requestedUris.Should().ContainSingle();
        _acks.Should().BeEmpty();
        _expired.Should().Equal((candidate.DeliveryId, Now.UtcDateTime));
    }

    [Fact]
    public async Task A_delivery_whose_token_cannot_be_decrypted_is_skipped()
    {
        _repository.Setup(r => r.GetPendingPushoverReceiptsAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                Candidate(Guid.CreateVersion7(), "receipt1", "not-valid-ciphertext"),
                Candidate(Guid.CreateVersion7(), "receipt2", Encryption().Encrypt(PlaintextToken)),
            ]);

        await RunAsync(receiptsAnswer: "{\"status\":1,\"acknowledged\":1,\"expired\":0}");

        _requestedUris.Should().ContainSingle();
        _requestedUris[0].Should().Contain("receipt2");
        _acks.Should().ContainSingle();
    }

    [Fact]
    public async Task Duplicate_receipt_candidates_for_one_excursion_invoke_the_idempotent_acknowledgement_once_per_receipt()
    {
        var excursionId = Guid.CreateVersion7();
        _repository.Setup(r => r.GetPendingPushoverReceiptsAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                Candidate(excursionId, "receipt1", Encryption().Encrypt(PlaintextToken)),
                Candidate(excursionId, "receipt2", Encryption().Encrypt(PlaintextToken)),
            ]);

        await RunAsync(receiptsAnswer: "{\"status\":1,\"acknowledged\":1,\"expired\":0}");

        _acks.Should().HaveCount(2);
        _acks.Should().OnlyContain(a => a.ExcursionId == excursionId);
    }

    [Fact]
    public async Task A_run_with_no_pending_receipts_reads_no_receipts()
    {
        _repository.Setup(r => r.GetPendingPushoverReceiptsAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var outcome = await RunAsync(receiptsAnswer: "{}");

        _requestedUris.Should().BeEmpty();
        _acks.Should().BeEmpty();
        outcome.Should().Be(JobOutcome.Resume(null, Now + PushoverReceiptJob.Interval));
    }

    [Fact]
    public async Task Receipts_older_than_the_longest_possible_emergency_are_not_read()
    {
        _repository.Setup(r => r.GetPendingPushoverReceiptsAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        await RunAsync(receiptsAnswer: "{}");

        _repository.Verify(
            r => r.GetPendingPushoverReceiptsAsync(Now.UtcDateTime - PushoverReceiptJob.ReceiptHorizon, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task A_cancellation_that_failed_when_the_excursion_settled_is_retried_and_stamped()
    {
        // An acknowledgement or close whose cancel_by_tag met a Pushover outage left the message
        // repeating with nothing to stop it: the receipt job retries the cancellation by receipt
        // until Pushover takes it, then stamps the delivery so it is not retried again.
        var candidate = Candidate(Guid.CreateVersion7(), "receipt1", Encryption().Encrypt(PlaintextToken));
        _repository.Setup(r => r.GetPendingPushoverReceiptsAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _repository.Setup(r => r.GetPushoverOverdueCancellationsAsync(Now.UtcDateTime - PushoverReceiptJob.ReceiptHorizon, It.IsAny<CancellationToken>()))
            .ReturnsAsync([candidate]);

        await RunAsync(receiptsAnswer: "{\"status\":1}");

        _requestedUris.Should().ContainSingle().Which.Should().Contain("/1/receipts/receipt1/cancel.json");
        _expired.Should().Equal((candidate.DeliveryId, Now.UtcDateTime));
    }

    [Fact]
    public async Task A_cancellation_pushover_refuses_is_not_stamped_and_is_retried_on_a_later_run()
    {
        var candidate = Candidate(Guid.CreateVersion7(), "receipt1", Encryption().Encrypt(PlaintextToken));
        _repository.Setup(r => r.GetPendingPushoverReceiptsAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _repository.Setup(r => r.GetPushoverOverdueCancellationsAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([candidate]);

        await RunAsync(receiptsAnswer: "{\"status\":0}");

        _requestedUris.Should().ContainSingle().Which.Should().Contain("/1/receipts/receipt1/cancel.json");
        _expired.Should().BeEmpty();
    }

    private static PushoverReceiptCandidate Candidate(Guid excursionId, string receipt, string? token) =>
        new(Guid.CreateVersion7(), excursionId, receipt, token);

    private static ISecretEncryptionService Encryption() => new SecretEncryptionService(
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [ServiceNames.ConfigKeys.InstanceKey] = "test-instance-key",
            })
            .Build(),
        NullLogger<SecretEncryptionService>.Instance);

    private async Task<JobOutcome> RunAsync(string receiptsAnswer)
    {
        var provider = new PushoverProvider(
            new HandlerFactory(new ReceiptsHandler(receiptsAnswer, _requestedUris)),
            Mock.Of<ISecretEncryptionService>(),
            NullLogger<PushoverProvider>.Instance);

        await using var services = new ServiceCollection()
            .AddSingleton(_repository.Object)
            .AddSingleton(_acknowledgement.Object)
            .AddSingleton(Encryption())
            .AddSingleton(provider)
            .BuildServiceProvider();

        var tenant = new TenantContext(Guid.CreateVersion7(), "t", "T", IsActive: true, IsDemo: false);
        return await new PushoverReceiptJob(NullLogger<PushoverReceiptJob>.Instance)
            .RunAsync(new JobRun(tenant, null, 0, services, Now), CancellationToken.None);
    }

    private sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { BaseAddress = new Uri("https://api.pushover.net/") };
    }

    private sealed class ReceiptsHandler(string answer, List<string> requested) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            requested.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer) });
        }
    }
}
