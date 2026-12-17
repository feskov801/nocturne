using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// The repository reads behind Pushover receipt polling and cancellation: an expired receipt leaves
/// the pending poll without changing the delivery's delivered history, and cancellation targets
/// include the delivered emergency deliveries of an excursion even after it closed or was
/// acknowledged.
/// </summary>
[Trait("Category", "Unit")]
public class PushoverReceiptRepositoryTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    [Fact]
    public async Task Marking_a_receipt_expired_removes_it_from_pending_polls_and_keeps_delivery_history()
    {
        using var store = TestDbContextFactory.CreateSqliteWithTenant(Tenant);
        var now = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
        var seeded = await SeedAsync(store, excursionEnded: false, instanceResolved: false, excursionAcknowledged: false,
            now, ("receipt-active", null), ("receipt-expired", now.AddMinutes(-1)));
        var repository = new AlertRepository(store.ContextFactory.AsNocturneFactory());

        var pending = await repository.GetPendingPushoverReceiptsAsync(now.AddHours(-1), CancellationToken.None);

        pending.Select(p => p.DeliveryId).Should().Equal(seeded.Deliveries[0].Id);

        await repository.MarkPushoverReceiptExpiredAsync(seeded.Deliveries[0].Id, now, CancellationToken.None);

        (await repository.GetPendingPushoverReceiptsAsync(now.AddHours(-1), CancellationToken.None))
            .Should().BeEmpty();
        await using var read = store.CreateContext();
        var marked = await read.AlertDeliveries.SingleAsync(d => d.Id == seeded.Deliveries[0].Id);
        marked.Status.Should().Be("delivered");
        marked.PlatformMessageId.Should().Be("receipt-active");
        marked.PushoverReceiptExpiredAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Cancellation_targets_include_delivered_pushover_receipts_of_a_closed_and_acknowledged_excursion()
    {
        using var store = TestDbContextFactory.CreateSqliteWithTenant(Tenant);
        var now = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
        var seeded = await SeedAsync(store, excursionEnded: true, instanceResolved: true, excursionAcknowledged: true,
            now, ("receipt1", null));
        await using (var seed = store.CreateContext())
        {
            seed.AlertDeliveries.Add(new AlertDeliveryEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = Tenant,
                AlertInstanceId = seeded.InstanceId,
                AlertRuleChannelId = seeded.ChannelId,
                ChannelType = ChannelType.Pushover,
                Destination = "user-key",
                Payload = "{}",
                Status = "failed",
                PlatformMessageId = "receipt-failed",
                CreatedAt = now,
            });
            seed.AlertDeliveries.Add(new AlertDeliveryEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = Tenant,
                AlertInstanceId = seeded.InstanceId,
                AlertRuleChannelId = seeded.ChannelId,
                ChannelType = ChannelType.InApp,
                Destination = "member",
                Payload = "{}",
                Status = "delivered",
                PlatformMessageId = "other",
                CreatedAt = now,
            });
            await seed.SaveChangesAsync();
        }
        var repository = new AlertRepository(store.ContextFactory.AsNocturneFactory());

        var targets = await repository.GetPushoverEmergencyTargetsAsync(
            seeded.ExcursionId, CancellationToken.None);

        targets.Should().Equal(new PushoverCancellationTarget(
            seeded.Deliveries[0].Id, "receipt1", "ciphertext-token"));
    }

    [Fact]
    public async Task A_delivery_whose_channel_the_rule_no_longer_carries_is_not_polled()
    {
        // The channel row is gone, so the delivery has no secret to decrypt: its receipt could
        // never be read, and listing it would only repeat a warning on every run.
        using var store = TestDbContextFactory.CreateSqliteWithTenant(Tenant);
        var now = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
        var seeded = await SeedAsync(store, excursionEnded: false, instanceResolved: false, excursionAcknowledged: false,
            now, ("receipt-active", null));
        await using (var seed = store.CreateContext())
        {
            var detached = await seed.AlertDeliveries.SingleAsync(d => d.Id == seeded.Deliveries[0].Id);
            detached.AlertRuleChannelId = null;
            await seed.SaveChangesAsync();
        }
        var repository = new AlertRepository(store.ContextFactory.AsNocturneFactory());

        var pending = await repository.GetPendingPushoverReceiptsAsync(now.AddHours(-1), CancellationToken.None);

        pending.Should().BeEmpty();
    }

    private static async Task<Seeded> SeedAsync(
        SqliteTestDatabase store,
        bool excursionEnded,
        bool instanceResolved,
        bool excursionAcknowledged,
        DateTime now,
        params (string Receipt, DateTime? ExpiredAt)[] deliveries)
    {
        var ruleId = Guid.CreateVersion7();
        var excursionId = Guid.CreateVersion7();
        var instanceId = Guid.CreateVersion7();
        var channelId = Guid.CreateVersion7();
        await using var seed = store.CreateContext();
        seed.AlertRules.Add(new AlertRuleEntity
        {
            Id = ruleId,
            TenantId = Tenant,
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = "{}",
            ClientConfiguration = "{}",
            Severity = AlertRuleSeverity.Warning,
            ScopeClass = RuleScopeClass.Low,
            IsEnabled = true,
            CreatedAt = now.AddHours(-1),
            UpdatedAt = now.AddHours(-1),
        });
        seed.AlertRuleChannels.Add(new AlertRuleChannelEntity
        {
            Id = channelId,
            TenantId = Tenant,
            AlertRuleId = ruleId,
            ChannelType = ChannelType.Pushover,
            Destination = "user-key",
            Secret = "ciphertext-token",
            SortOrder = 0,
            CreatedAt = now.AddHours(-1),
        });
        seed.AlertExcursions.Add(new AlertExcursionEntity
        {
            Id = excursionId,
            TenantId = Tenant,
            AlertRuleId = ruleId,
            StartedAt = now.AddHours(-1),
            EndedAt = excursionEnded ? now.AddMinutes(-1) : null,
            AcknowledgedAt = excursionAcknowledged ? now.AddMinutes(-2) : null,
        });
        seed.AlertInstances.Add(new AlertInstanceEntity
        {
            Id = instanceId,
            TenantId = Tenant,
            AlertExcursionId = excursionId,
            Status = instanceResolved ? "resolved" : "triggered",
            TriggeredAt = now.AddHours(-1),
            ResolvedAt = instanceResolved ? now.AddMinutes(-1) : null,
        });
        var rows = new List<AlertDeliveryEntity>();
        foreach (var (receipt, expiredAt) in deliveries)
        {
            var delivery = new AlertDeliveryEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = Tenant,
                AlertInstanceId = instanceId,
                AlertRuleChannelId = channelId,
                ChannelType = ChannelType.Pushover,
                Destination = "user-key",
                Payload = "{}",
                Status = "delivered",
                PlatformMessageId = receipt,
                CreatedAt = now,
                PushoverReceiptExpiredAt = expiredAt,
            };
            seed.AlertDeliveries.Add(delivery);
            rows.Add(delivery);
        }

        await seed.SaveChangesAsync();
        return new Seeded(ruleId, excursionId, instanceId, channelId, rows);
    }

    private sealed record Seeded(
        Guid RuleId,
        Guid ExcursionId,
        Guid InstanceId,
        Guid ChannelId,
        IReadOnlyList<AlertDeliveryEntity> Deliveries);
}
