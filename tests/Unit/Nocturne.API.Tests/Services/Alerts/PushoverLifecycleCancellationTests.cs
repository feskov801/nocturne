using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.Services.Alerts.Webhooks;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// Closing an excursion, acknowledging it for everyone and test-firing a Pushover emergency channel
/// all ask <see cref="PushoverCancellationService"/> to stop the remaining Pushover retries, and a
/// cancellation failure never breaks the operation that triggered it.
/// </summary>
[Trait("Category", "Unit")]
public class PushoverLifecycleCancellationTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private const string PlaintextToken = "apptoken00000000000000000000001";
    private const string UserKey = "userkey00000000000000000000001";
    private const string Receipt = "receipt00000000000000000000001";

    [Fact]
    public async Task Closing_an_excursion_cancels_its_pushover_emergency_messages()
    {
        var excursionId = Guid.CreateVersion7();
        var repository = new Mock<IAlertRepository>();
        repository.Setup(r => r.GetInstancesForExcursionAsync(excursionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        repository.Setup(r => r.GetInAppDestinationsForExcursionAsync(excursionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        repository.Setup(r => r.GetExcursionRuleAsync(excursionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExcursionRuleSnapshot(Guid.CreateVersion7(), "Low"));
        var cancellation = NewCancellation();

        var handler = new ExcursionResolutionHandler(
            repository.Object,
            Mock.Of<ISignalRBroadcastService>(),
            Mock.Of<IInAppNotificationService>(),
            Mock.Of<IEngineAlarmRelay>(),
            TimeProvider.System,
            NullLogger<ExcursionResolutionHandler>.Instance,
            cancellation.Object);

        await handler.HandleClosedAsync(
            new ExcursionTransition(ExcursionTransitionType.ExcursionClosed, excursionId, ExcursionCloseReason.AutoResolve),
            Tenant,
            CancellationToken.None);

        cancellation.Verify(c => c.CancelExcursionAsync(excursionId, It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(r => r.ResolveInstancesForExcursionAsync(
            excursionId, It.IsAny<DateTime>(), "auto", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_cancellation_failure_does_not_break_closing_an_excursion()
    {
        var excursionId = Guid.CreateVersion7();
        var repository = new Mock<IAlertRepository>();
        repository.Setup(r => r.GetInstancesForExcursionAsync(excursionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        repository.Setup(r => r.GetInAppDestinationsForExcursionAsync(excursionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        repository.Setup(r => r.GetExcursionRuleAsync(excursionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ExcursionRuleSnapshot?)null);
        var cancellation = NewCancellation();
        cancellation.Setup(c => c.CancelExcursionAsync(excursionId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("cancellation failed"));

        var handler = new ExcursionResolutionHandler(
            repository.Object,
            Mock.Of<ISignalRBroadcastService>(),
            Mock.Of<IInAppNotificationService>(),
            Mock.Of<IEngineAlarmRelay>(),
            TimeProvider.System,
            NullLogger<ExcursionResolutionHandler>.Instance,
            cancellation.Object);

        var act = () => handler.HandleClosedAsync(
            new ExcursionTransition(ExcursionTransitionType.ExcursionClosed, excursionId, ExcursionCloseReason.Manual),
            Tenant,
            CancellationToken.None);

        await act.Should().NotThrowAsync();
        repository.Verify(r => r.ResolveInstancesForExcursionAsync(
            excursionId, It.IsAny<DateTime>(), "manual", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Acknowledging_an_excursion_for_everyone_cancels_its_pushover_emergency_messages()
    {
        var cancellation = NewCancellation();
        var (service, factory, excursionId) = await CreateAcknowledgementServiceAsync(cancellation);

        var outcome = await service.AcknowledgeExcursionAsync(
            Tenant, excursionId, "user:caretaker", AlertAcknowledgementAuthority.System,
            broadcast: true, CancellationToken.None);

        outcome.Should().Be(AlertAcknowledgementOutcome.Acknowledged);
        cancellation.Verify(c => c.CancelExcursionAsync(excursionId, It.IsAny<CancellationToken>()), Times.Once);
        await using var db = await factory.CreateAsync();
        (await db.AlertExcursions.SingleAsync(e => e.Id == excursionId)).AcknowledgedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Acknowledging_an_already_acknowledged_excursion_cancels_again_without_failing()
    {
        var cancellation = NewCancellation();
        var (service, _, excursionId) = await CreateAcknowledgementServiceAsync(cancellation, acknowledgedAt: DateTime.UtcNow);

        var outcome = await service.AcknowledgeExcursionAsync(
            Tenant, excursionId, "user:caretaker", AlertAcknowledgementAuthority.System,
            broadcast: true, CancellationToken.None);

        outcome.Should().Be(AlertAcknowledgementOutcome.Acknowledged);
        cancellation.Verify(c => c.CancelExcursionAsync(excursionId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Muting_an_excursion_for_oneself_does_not_cancel_pushover_emergency_messages()
    {
        var cancellation = NewCancellation();
        var subject = Guid.CreateVersion7();
        var (service, _, excursionId) = await CreateAcknowledgementServiceAsync(cancellation, subject);
        var authority = new AlertAcknowledgementAuthority(subject, new HashSet<string> { Scope.DeviceNotify });

        var outcome = await service.AcknowledgeExcursionAsync(
            Tenant, excursionId, "user:viewer", authority, broadcast: true, CancellationToken.None);

        outcome.Should().Be(AlertAcknowledgementOutcome.Muted);
        cancellation.Verify(
            c => c.CancelExcursionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_cancellation_failure_does_not_break_acknowledging_an_excursion()
    {
        var cancellation = NewCancellation();
        var (service, factory, excursionId) = await CreateAcknowledgementServiceAsync(cancellation);
        cancellation.Setup(c => c.CancelExcursionAsync(excursionId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("cancellation failed"));

        var outcome = await service.AcknowledgeExcursionAsync(
            Tenant, excursionId, "user:caretaker", AlertAcknowledgementAuthority.System,
            broadcast: true, CancellationToken.None);

        outcome.Should().Be(AlertAcknowledgementOutcome.Acknowledged);
        await using var db = await factory.CreateAsync();
        (await db.AlertExcursions.SingleAsync(e => e.Id == excursionId)).AcknowledgedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Test_fire_with_emergency_pushover_sends_once_and_cancels_retries_afterwards()
    {
        var encryption = WebhookTestHarness.Encryption();
        var factory = TestDbContextFactory.ForInMemoryDatabase($"pushover_test_fire_{Guid.NewGuid()}", Tenant);
        var ruleId = Guid.CreateVersion7();
        var channelId = Guid.CreateVersion7();
        var encryptedToken = encryption.Encrypt(PlaintextToken);
        const string metadata = "{\"priority\":2,\"retry\":60,\"expire\":1800}";
        await using (var seed = await factory.CreateAsync())
        {
            seed.AlertRules.Add(new AlertRuleEntity
            {
                Id = ruleId,
                TenantId = Tenant,
                Name = "Low",
                ConditionType = AlertConditionType.Threshold,
                ConditionParams = "{}",
                ClientConfiguration = "{}",
                Severity = AlertRuleSeverity.Critical,
                ScopeClass = RuleScopeClass.Low,
                IsEnabled = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            seed.AlertRuleChannels.Add(new AlertRuleChannelEntity
            {
                Id = channelId,
                TenantId = Tenant,
                AlertRuleId = ruleId,
                ChannelType = ChannelType.Pushover,
                Destination = UserKey,
                Secret = encryptedToken,
                Metadata = metadata,
                SortOrder = 0,
                CreatedAt = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        var handler = new RecordingPushoverHandler();
        var provider = new PushoverProvider(
            new HandlerFactory(handler), encryption, NullLogger<PushoverProvider>.Instance);
        var repository = new AlertRepository(factory.AsNocturneFactory());
        var cancellation = new PushoverCancellationService(
            repository, encryption, provider, NullLogger<PushoverCancellationService>.Instance);
        var services = new ServiceCollection()
            .AddSingleton(provider)
            .AddSingleton(cancellation)
            .BuildServiceProvider();
        var service = DeliveryServices.Build(
            factory.AsNocturneFactory(),
            SettableTenantAccessor.Resolved(Tenant),
            providers: services);
        var channel = new AlertRuleChannelSnapshot(
            channelId, ruleId, ChannelType.Pushover, UserKey, null, 0,
            Metadata: metadata,
            Secret: encryptedToken);

        var result = await service.TestFireAsync(ruleId, [channel], TestPayload(), CancellationToken.None);

        result.NotSent.Should().BeEmpty();
        await using var db = await factory.CreateAsync();
        var excursion = await db.AlertExcursions.SingleAsync();
        var tag = PushoverProvider.TagFor(excursion.Id);

        handler.Requests.Where(r => r.Uri.AbsolutePath.EndsWith("/messages.json", StringComparison.Ordinal))
            .Should().ContainSingle();
        handler.Requests.Last().Uri.AbsoluteUri.Should()
            .Be($"https://api.pushover.net/1/receipts/cancel_by_tag/{tag}.json");
        handler.Requests.Where(r => r.Uri.AbsolutePath.Contains("cancel_by_tag", StringComparison.Ordinal))
            .Should().NotBeEmpty().And.OnlyContain(r => r.Form["token"] == PlaintextToken);

        // The fire's cancellation can only cancel the message it follows when the message went out
        // tagged with the excursion the fire cancels by — a test fire dispatches its payload with
        // the synthesized excursion's id, not the empty one a test payload carries.
        var message = handler.Requests.Single(r => r.Uri.AbsolutePath.EndsWith("/messages.json", StringComparison.Ordinal));
        message.Form["tags"].Should().Be($"{tag},{PushoverProvider.TagFor(excursion.Id, UserKey)}");

        var delivery = await db.AlertDeliveries.SingleAsync();
        delivery.Status.Should().Be("delivered");
        delivery.PlatformMessageId.Should().Be(Receipt);
        delivery.ProviderSecret.Should().Be(encryptedToken);
    }

    [Fact]
    public async Task A_cancellation_failure_does_not_break_the_test_fire_result()
    {
        var factory = TestDbContextFactory.ForInMemoryDatabase($"pushover_test_fire_fail_{Guid.NewGuid()}", Tenant);
        var cancellation = NewCancellation();
        Guid? cancelledExcursion = null;
        cancellation.Setup(c => c.CancelExcursionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback((Guid id, CancellationToken _) => cancelledExcursion = id)
            .ThrowsAsync(new InvalidOperationException("cancellation failed"));
        var services = new ServiceCollection()
            .AddSingleton(cancellation.Object)
            .BuildServiceProvider();
        var service = DeliveryServices.Build(
            factory.AsNocturneFactory(),
            SettableTenantAccessor.Resolved(Tenant),
            providers: services);
        var channel = new AlertRuleChannelSnapshot(
            Guid.CreateVersion7(), Guid.CreateVersion7(), ChannelType.Pushover, UserKey, null, 0,
            Secret: "unused");

        AlertTestFire? result = null;
        var act = async () => result = await service.TestFireAsync(
            Guid.CreateVersion7(), [channel], TestPayload(), CancellationToken.None);

        await act.Should().NotThrowAsync();
        result.Should().NotBeNull();
        result!.InstanceId.Should().NotBeEmpty();
        cancelledExcursion.Should().NotBeNull();
    }

    [Fact]
    public async Task A_dry_run_emergency_is_cancelled_by_receipt_after_its_send()
    {
        var encryption = WebhookTestHarness.Encryption();
        var factory = TestDbContextFactory.ForInMemoryDatabase($"pushover_dry_run_{Guid.NewGuid()}", Tenant);
        var handler = new RecordingPushoverHandler();
        var provider = new PushoverProvider(
            new HandlerFactory(handler), encryption, NullLogger<PushoverProvider>.Instance);
        var services = new ServiceCollection()
            .AddSingleton(provider)
            .BuildServiceProvider();
        var service = DeliveryServices.Build(
            factory.AsNocturneFactory(),
            SettableTenantAccessor.Resolved(Tenant),
            providers: services);
        var channel = new AlertRuleChannelSnapshot(
            Guid.CreateVersion7(), Guid.CreateVersion7(), ChannelType.Pushover, UserKey, null, 0,
            Metadata: "{\"priority\":2,\"retry\":60,\"expire\":1800}",
            Secret: encryption.Encrypt(PlaintextToken));

        var result = await service.TestFireDryRunAsync([channel], TestPayload(), CancellationToken.None);

        result.Should().BeEmpty();
        // The preview persists no deliveries, so nothing could cancel its emergency message by the
        // excursion's tag: the retries it started are cancelled by the receipt the send received,
        // after the send.
        var messageIndex = handler.Requests
            .Select((r, i) => (r, i))
            .Single(x => x.r.Uri.AbsolutePath.EndsWith("/messages.json", StringComparison.Ordinal)).i;
        var (receiptCancellation, receiptCancellationIndex) = handler.Requests
            .Select((r, i) => (r, i))
            .Last();
        receiptCancellation.Uri.AbsoluteUri.Should()
            .Be($"https://api.pushover.net/1/receipts/{Receipt}/cancel.json");
        receiptCancellation.Form["token"].Should().Be(PlaintextToken);
        receiptCancellationIndex.Should().BeGreaterThan(messageIndex);

        await using var db = await factory.CreateAsync();
        db.AlertDeliveries.IgnoreQueryFilters().Should().BeEmpty();
    }

    [Fact]
    public async Task An_emergency_send_that_finishes_after_its_excursion_was_acknowledged_cancels_itself()
    {
        // The acknowledgement that lands while a dispatch is still in flight finds only pending
        // rows — the receipt is stored after it — so nothing would cancel the message the send
        // just delivered, and the receipt job no longer lists a settled excursion. The send must
        // catch this itself by the receipt.
        var encryption = WebhookTestHarness.Encryption();
        var factory = TestDbContextFactory.ForInMemoryDatabase($"pushover_ack_race_{Guid.NewGuid()}", Tenant);
        var ruleId = Guid.CreateVersion7();
        var channelId = Guid.CreateVersion7();
        var instanceId = Guid.CreateVersion7();
        var excursionId = Guid.CreateVersion7();
        await using (var seed = await factory.CreateAsync())
        {
            seed.AlertExcursions.Add(new AlertExcursionEntity
            {
                Id = excursionId,
                TenantId = Tenant,
                AlertRuleId = ruleId,
                StartedAt = DateTime.UtcNow.AddMinutes(-5),
                AcknowledgedAt = DateTime.UtcNow.AddSeconds(-1),
            });
            seed.AlertInstances.Add(new AlertInstanceEntity
            {
                Id = instanceId,
                TenantId = Tenant,
                AlertExcursionId = excursionId,
                Status = "triggered",
                TriggeredAt = DateTime.UtcNow.AddMinutes(-5),
            });
            seed.AlertRules.Add(new AlertRuleEntity
            {
                Id = ruleId,
                TenantId = Tenant,
                Name = "Urgent low",
                ConditionType = AlertConditionType.Threshold,
                ConditionParams = "{}",
                ClientConfiguration = "{}",
                Severity = AlertRuleSeverity.Critical,
                ScopeClass = RuleScopeClass.Low,
                IsEnabled = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            seed.AlertRuleChannels.Add(new AlertRuleChannelEntity
            {
                Id = channelId,
                TenantId = Tenant,
                AlertRuleId = ruleId,
                ChannelType = ChannelType.Pushover,
                Destination = UserKey,
                Secret = encryption.Encrypt(PlaintextToken),
                Metadata = "{\"priority\":2,\"retry\":60,\"expire\":1800}",
                SortOrder = 0,
                CreatedAt = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        var handler = new RecordingPushoverHandler();
        var provider = new PushoverProvider(
            new HandlerFactory(handler), encryption, NullLogger<PushoverProvider>.Instance);
        var services = new ServiceCollection()
            .AddSingleton(provider)
            .BuildServiceProvider();
        var service = DeliveryServices.Build(
            factory.AsNocturneFactory(),
            SettableTenantAccessor.Resolved(Tenant),
            providers: services);
        var channel = new AlertRuleChannelSnapshot(
            channelId, ruleId, ChannelType.Pushover, UserKey, null, 0,
            Metadata: "{\"priority\":2,\"retry\":60,\"expire\":1800}",
            Secret: encryption.Encrypt(PlaintextToken));
        var payload = TestPayload() with { ExcursionId = excursionId, InstanceId = instanceId };

        await service.DispatchAsync(instanceId, [channel], payload, CancellationToken.None);

        await using var db = await factory.CreateAsync();
        (await db.AlertDeliveries.SingleAsync()).Status.Should().Be("delivered");
        handler.Requests.Last().Uri.AbsoluteUri.Should()
            .Be($"https://api.pushover.net/1/receipts/{Receipt}/cancel.json");
        handler.Requests.Last().Form["token"].Should().Be(PlaintextToken);
    }

    [Fact]
    public async Task A_dry_run_whose_send_is_refused_reports_the_channel_as_not_sent()
    {
        // A preview whose Pushover send is refused (a rate limit, an invalid token after the
        // save) must not leave the editor claiming the test alert was sent.
        var encryption = WebhookTestHarness.Encryption();
        var factory = TestDbContextFactory.ForInMemoryDatabase($"pushover_dry_run_fail_{Guid.NewGuid()}", Tenant);
        var handler = new RefusingPushoverHandler();
        var provider = new PushoverProvider(
            new HandlerFactory(handler), encryption, NullLogger<PushoverProvider>.Instance);
        var services = new ServiceCollection()
            .AddSingleton(provider)
            .BuildServiceProvider();
        var service = DeliveryServices.Build(
            factory.AsNocturneFactory(),
            SettableTenantAccessor.Resolved(Tenant),
            providers: services);
        var channel = new AlertRuleChannelSnapshot(
            Guid.CreateVersion7(), Guid.CreateVersion7(), ChannelType.Pushover, UserKey, null, 0,
            Secret: encryption.Encrypt(PlaintextToken));

        var result = await service.TestFireDryRunAsync([channel], TestPayload(), CancellationToken.None);

        result.Should().ContainSingle();
        result[0].Index.Should().Be(0);
        result[0].State.Should().Be(AlertChannelState.SendFailed);
    }

    [Fact]
    public async Task A_cancelled_caller_does_not_skip_a_dry_run_emergency_or_its_receipt_cancel()
    {
        var encryption = WebhookTestHarness.Encryption();
        var factory = TestDbContextFactory.ForInMemoryDatabase($"pushover_dry_run_abort_{Guid.NewGuid()}", Tenant);
        using var caller = new CancellationTokenSource();
        var handler = new ObservingPushoverHandler(caller);
        var provider = new PushoverProvider(
            new HandlerFactory(handler), encryption, NullLogger<PushoverProvider>.Instance);
        var service = DeliveryServices.Build(
            factory.AsNocturneFactory(),
            SettableTenantAccessor.Resolved(Tenant),
            providers: new ServiceCollection().AddSingleton(provider).BuildServiceProvider());
        var channel = EmergencyChannel(encryption);

        var result = await service.TestFireDryRunAsync([channel], TestPayload(), caller.Token);

        result.Should().BeEmpty();
        handler.MessageUsedCallerToken.Should().BeFalse();
        handler.Requests.Should().Contain(r => r.Uri.AbsolutePath.EndsWith("/messages.json", StringComparison.Ordinal));
        handler.Requests.Last().Uri.AbsoluteUri.Should()
            .Be($"https://api.pushover.net/1/receipts/{Receipt}/cancel.json");
    }

    [Fact]
    public async Task A_cancelled_caller_does_not_skip_a_test_fire_emergency_or_its_receipt_cancel()
    {
        var encryption = WebhookTestHarness.Encryption();
        var factory = TestDbContextFactory.ForInMemoryDatabase($"pushover_test_fire_abort_{Guid.NewGuid()}", Tenant);
        using var caller = new CancellationTokenSource();
        var handler = new ObservingPushoverHandler(caller);
        var provider = new PushoverProvider(
            new HandlerFactory(handler), encryption, NullLogger<PushoverProvider>.Instance);
        var repository = new AlertRepository(factory.AsNocturneFactory());
        var cancellation = new PushoverCancellationService(
            repository, encryption, provider, NullLogger<PushoverCancellationService>.Instance);
        var service = DeliveryServices.Build(
            factory.AsNocturneFactory(),
            SettableTenantAccessor.Resolved(Tenant),
            providers: new ServiceCollection().AddSingleton(provider).AddSingleton(cancellation).BuildServiceProvider());
        var channel = EmergencyChannel(encryption);

        try
        {
            await service.TestFireAsync(Guid.CreateVersion7(), [channel], TestPayload(), caller.Token);
        }
        catch (OperationCanceledException)
        {
            // The excursion-tag cancel after the send still observes the caller. The post and the
            // receipt cancel must already have run.
        }

        handler.MessageUsedCallerToken.Should().BeFalse();
        handler.Requests.Should().Contain(r => r.Uri.AbsolutePath.EndsWith("/messages.json", StringComparison.Ordinal));
        handler.Requests.Should().Contain(r =>
            r.Uri.AbsoluteUri == $"https://api.pushover.net/1/receipts/{Receipt}/cancel.json");
        await using var db = await factory.CreateAsync();
        (await db.AlertDeliveries.SingleAsync()).ProviderSecret.Should().Be(channel.Secret);
    }

    [Fact]
    public async Task A_real_send_still_uses_the_caller_token()
    {
        var encryption = WebhookTestHarness.Encryption();
        var factory = TestDbContextFactory.ForInMemoryDatabase($"pushover_send_token_{Guid.NewGuid()}", Tenant);
        using var caller = new CancellationTokenSource();
        var handler = new ObservingPushoverHandler(caller);
        var provider = new PushoverProvider(
            new HandlerFactory(handler), encryption, NullLogger<PushoverProvider>.Instance);
        var service = DeliveryServices.Build(
            factory.AsNocturneFactory(),
            SettableTenantAccessor.Resolved(Tenant),
            providers: new ServiceCollection().AddSingleton(provider).BuildServiceProvider());

        try
        {
            await service.DispatchAsync(Guid.CreateVersion7(), [EmergencyChannel(encryption)], TestPayload(), caller.Token);
        }
        catch (OperationCanceledException)
        {
        }

        handler.MessageUsedCallerToken.Should().BeTrue();
        handler.Requests.Should().Contain(r => r.Uri.AbsolutePath.EndsWith("/messages.json", StringComparison.Ordinal));
        handler.Requests.Should().NotContain(r => r.Uri.AbsolutePath.Contains("/cancel.json", StringComparison.Ordinal)
            && !r.Uri.AbsolutePath.Contains("cancel_by_tag", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_non_emergency_test_fire_does_not_store_the_application_token()
    {
        var encryption = WebhookTestHarness.Encryption();
        var factory = TestDbContextFactory.ForInMemoryDatabase($"pushover_test_fire_normal_{Guid.NewGuid()}", Tenant);
        var handler = new RecordingPushoverHandler();
        var provider = new PushoverProvider(
            new HandlerFactory(handler), encryption, NullLogger<PushoverProvider>.Instance);
        var service = DeliveryServices.Build(
            factory.AsNocturneFactory(),
            SettableTenantAccessor.Resolved(Tenant),
            providers: new ServiceCollection().AddSingleton(provider).BuildServiceProvider());
        var channel = new AlertRuleChannelSnapshot(
            Guid.CreateVersion7(), Guid.CreateVersion7(), ChannelType.Pushover, UserKey, null, 0,
            Metadata: "{\"priority\":0}",
            Secret: encryption.Encrypt(PlaintextToken));

        await service.TestFireAsync(Guid.CreateVersion7(), [channel], TestPayload(), CancellationToken.None);

        await using var db = await factory.CreateAsync();
        var delivery = await db.AlertDeliveries.SingleAsync();
        delivery.ProviderSecret.Should().BeNull();
        delivery.Status.Should().Be("delivered");
    }

    private static AlertRuleChannelSnapshot EmergencyChannel(ISecretEncryptionService encryption) =>
        new(
            Guid.CreateVersion7(), Guid.CreateVersion7(), ChannelType.Pushover, UserKey, null, 0,
            Metadata: "{\"priority\":2,\"retry\":60,\"expire\":1800}",
            Secret: encryption.Encrypt(PlaintextToken));

    private static Mock<PushoverCancellationService> NewCancellation()
    {
        var encryption = Mock.Of<ISecretEncryptionService>();
        var provider = new PushoverProvider(
            Mock.Of<IHttpClientFactory>(), encryption, NullLogger<PushoverProvider>.Instance);
        var cancellation = new Mock<PushoverCancellationService>(
            Mock.Of<IAlertRepository>(),
            encryption,
            provider,
            NullLogger<PushoverCancellationService>.Instance);
        cancellation.Setup(c => c.CancelExcursionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        return cancellation;
    }

    private static async Task<(AlertAcknowledgementService Service, TestNocturneDbContextFactory Factory, Guid ExcursionId)>
        CreateAcknowledgementServiceAsync(
            Mock<PushoverCancellationService> cancellation, Guid? subject = null, DateTime? acknowledgedAt = null)
    {
        var factory = TestDbContextFactory.ForInMemoryDatabase($"ack_cancel_{Guid.NewGuid()}", Tenant);
        var excursionId = Guid.CreateVersion7();
        await using (var db = await factory.CreateAsync())
        {
            db.AlertExcursions.Add(new AlertExcursionEntity
            {
                Id = excursionId,
                TenantId = Tenant,
                AlertRuleId = Guid.CreateVersion7(),
                StartedAt = DateTime.UtcNow.AddMinutes(-5),
                AcknowledgedAt = acknowledgedAt,
            });
            db.AlertInstances.Add(new AlertInstanceEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = Tenant,
                AlertExcursionId = excursionId,
                Status = "triggered",
                TriggeredAt = DateTime.UtcNow.AddMinutes(-5),
            });
            await db.SaveChangesAsync();
        }

        var members = new Mock<ITenantMemberService>();
        if (subject is { } subjectId)
        {
            members.Setup(m => m.GetMemberAccessAsync(subjectId, Tenant, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TenantMemberAccess(new HashSet<string> { Scope.GlucoseRead }, false, null));
        }

        var service = new AlertAcknowledgementService(
            factory,
            Mock.Of<ISignalRBroadcastService>(),
            members.Object,
            Mock.Of<IEngineAlarmRelay>(),
            Lifecycles.Engine(),
            NullLogger<AlertAcknowledgementService>.Instance,
            TimeProvider.System,
            changes: null,
            pushoverCancellation: cancellation.Object);
        return (service, factory, excursionId);
    }

    private static AlertPayload TestPayload() => new()
    {
        AlertType = AlertConditionType.Threshold,
        RuleName = "[Test] Low",
        Severity = AlertRuleSeverity.Critical,
        TenantId = Tenant,
        GlucoseValue = null,
        Trend = null,
        TrendRate = null,
        ReadingTimestamp = DateTime.UtcNow,
        SubjectName = "Test fire",
        ExcursionId = Guid.Empty,
        InstanceId = Guid.Empty,
        ActiveExcursionCount = 0,
    };

    private sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { BaseAddress = new Uri("https://api.pushover.net/") };
    }

    /// <summary>A Pushover that answers the message API with a refusal and accepts cancellations.</summary>
    private sealed class RefusingPushoverHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(
                request.RequestUri!.AbsolutePath.EndsWith("/messages.json", StringComparison.Ordinal)
                    ? new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("{\"status\":0,\"errors\":[\"monthly message limit reached\"]}"),
                    }
                    : new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"status\":1}"),
                    });
    }

    private sealed class RecordingPushoverHandler : HttpMessageHandler
    {
        private readonly List<RecordedRequest> _requests = [];

        public IReadOnlyList<RecordedRequest> Requests => _requests;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var form = new Dictionary<string, string>();
            if (request.Content is not null)
            {
                var content = await request.Content.ReadAsStringAsync(cancellationToken);
                foreach (var (key, value) in QueryHelpers.ParseQuery(content))
                {
                    form[key] = value.ToString();
                }
            }

            _requests.Add(new RecordedRequest(request.Method, request.RequestUri!, form));
            var body = request.RequestUri!.AbsolutePath.Contains("cancel_by_tag", StringComparison.Ordinal)
                ? "{\"status\":1,\"canceled\":1}"
                : $"{{\"status\":1,\"receipt\":\"{Receipt}\"}}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }

    private sealed record RecordedRequest(HttpMethod Method, Uri Uri, Dictionary<string, string> Form);

    /// <summary>
    /// Cancels <paramref name="caller"/> when the message post arrives, then records whether that
    /// post's token was the caller's.
    /// </summary>
    private sealed class ObservingPushoverHandler(CancellationTokenSource caller) : HttpMessageHandler
    {
        private readonly List<RecordedRequest> _requests = [];

        public IReadOnlyList<RecordedRequest> Requests => _requests;

        public bool? MessageUsedCallerToken { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var form = new Dictionary<string, string>();
            if (request.Content is not null)
            {
                var content = await request.Content.ReadAsStringAsync(cancellationToken);
                foreach (var (key, value) in QueryHelpers.ParseQuery(content))
                    form[key] = value.ToString();
            }

            _requests.Add(new RecordedRequest(request.Method, request.RequestUri!, form));
            if (request.RequestUri!.AbsolutePath.EndsWith("/messages.json", StringComparison.Ordinal))
            {
                caller.Cancel();
                MessageUsedCallerToken = cancellationToken.IsCancellationRequested;
            }

            var body = request.RequestUri.AbsolutePath.Contains("cancel", StringComparison.Ordinal)
                ? "{\"status\":1,\"canceled\":1}"
                : $"{{\"status\":1,\"receipt\":\"{Receipt}\"}}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }
}
