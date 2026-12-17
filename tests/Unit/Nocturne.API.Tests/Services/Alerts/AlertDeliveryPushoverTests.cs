using System.Net;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Tests.Services.Alerts.Webhooks;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// Pins the whole carriage of a Pushover channel on a real fire: the stored application token and
/// metadata must survive the repository's channel projection and the delivery service's dispatch
/// to arrive in the message Pushover receives, an emergency send first cancels older retries for
/// the excursion's tag, and its receipt must be recorded on the delivery row for the receipt job
/// to poll.
/// </summary>
[Trait("Category", "Unit")]
public class AlertDeliveryPushoverTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid Excursion = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private const string PlaintextToken = "apptoken00000000000000000000001";
    private const string UserKey = "userkey00000000000000000000001";
    private const string Receipt = "receipt00000000000000000000001";
    private static readonly string Tag = PushoverProvider.TagFor(Excursion);
    private static readonly string DestinationTag = PushoverProvider.TagFor(Excursion, UserKey);

    [Fact]
    public async Task Stored_token_and_metadata_reach_pushover_and_the_emergency_receipt_is_recorded()
    {
        var handler = new RecordingHandler($"{{\"status\":1,\"receipt\":\"{Receipt}\"}}");
        var encryption = WebhookTestHarness.Encryption();
        var factory = TestDbContextFactory.ForInMemoryDatabase($"pushover_delivery_{Guid.NewGuid()}", tenantId: Tenant);
        var (service, channels) = await CreateSeamAsync(factory, handler, encryption);

        await service.DispatchAsync(Guid.CreateVersion7(), channels, Payload(), CancellationToken.None);

        handler.Requests.Should().HaveCount(2);
        var cancel = handler.Requests[0];
        cancel.Method.Should().Be(HttpMethod.Post);
        // The pre-send cancellation goes by this destination's own tag, not the excursion's.
        cancel.RequestUri.AbsoluteUri.Should()
            .Be($"https://api.pushover.net/1/receipts/cancel_by_tag/{DestinationTag}.json");
        cancel.Form["token"].Should().Be(PlaintextToken);

        var message = handler.Requests[1];
        message.Method.Should().Be(HttpMethod.Post);
        message.RequestUri.AbsoluteUri.Should().Be("https://api.pushover.net/1/messages.json");
        message.Form["token"].Should().Be(PlaintextToken);
        message.Form["user"].Should().Be(UserKey);
        message.Form["priority"].Should().Be("2");
        message.Form["retry"].Should().Be("60");
        message.Form["expire"].Should().Be("1800");
        message.Form["sound"].Should().Be("siren");
        message.Form["tags"].Should().Be($"{Tag},{DestinationTag}");

        await using var db = factory.CreateDbContext();
        db.TenantId = Tenant;
        var delivery = await db.AlertDeliveries.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        delivery.Status.Should().Be("delivered");
        delivery.PlatformMessageId.Should().Be(Receipt);
        delivery.ProviderSecret.Should().Be(channels[0].Secret);
    }

    [Fact]
    public async Task A_non_emergency_send_does_not_keep_the_application_token()
    {
        var handler = new RecordingHandler("{\"status\":1}");
        var encryption = WebhookTestHarness.Encryption();
        var factory = TestDbContextFactory.ForInMemoryDatabase($"pushover_delivery_normal_{Guid.NewGuid()}", tenantId: Tenant);
        var (service, channels) = await CreateSeamAsync(
            factory, handler, encryption, metadata: "{\"priority\":0}");

        await service.DispatchAsync(Guid.CreateVersion7(), channels, Payload(), CancellationToken.None);

        handler.Requests.Should().ContainSingle();
        handler.Requests[0].Form["priority"].Should().Be("0");
        handler.Requests[0].Form.Should().NotContainKey("tags");
        await using var db = factory.CreateDbContext();
        db.TenantId = Tenant;
        var delivery = await db.AlertDeliveries.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        delivery.ProviderSecret.Should().BeNull();
    }

    private static async Task<(AlertDeliveryService Service, IReadOnlyList<AlertRuleChannelSnapshot> Channels)>
        CreateSeamAsync(
            TestNocturneDbContextFactory factory,
            RecordingHandler handler,
            ISecretEncryptionService encryption,
            string metadata = "{\"priority\":2,\"retry\":60,\"expire\":1800,\"sound\":\"siren\"}")
    {
        var ruleId = Guid.CreateVersion7();

        await using (var seed = factory.CreateDbContext())
        {
            seed.TenantId = Tenant;
            seed.AlertRuleChannels.Add(new AlertRuleChannelEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = Tenant,
                AlertRuleId = ruleId,
                ChannelType = ChannelType.Pushover,
                Destination = UserKey,
                Secret = encryption.Encrypt(PlaintextToken),
                Metadata = metadata,
                SortOrder = 0,
            });
            await seed.SaveChangesAsync(CancellationToken.None);
        }

        var channels = (await new AlertRuleRepository(factory.AsNocturneFactory(Tenant), TimeProvider.System)
            .GetChannelsAsync([ruleId], CancellationToken.None))[ruleId];

        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory
            .Setup(f => f.CreateClient(PushoverProvider.HttpClientName))
            .Returns(() => new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("https://api.pushover.net/") });
        var provider = new PushoverProvider(httpClientFactory.Object, encryption, NullLogger<PushoverProvider>.Instance);

        var services = new ServiceCollection();
        services.AddSingleton(provider);

        var service = DeliveryServices.Build(
            factory.AsNocturneFactory(),
            SettableTenantAccessor.Resolved(Tenant),
            providers: services.BuildServiceProvider());

        return (service, channels);
    }

    private static AlertPayload Payload() => new()
    {
        AlertType = AlertConditionType.Threshold,
        RuleName = "Low",
        Severity = AlertRuleSeverity.Warning,
        TenantId = Tenant,
        GlucoseValue = 62,
        Trend = null,
        TrendRate = null,
        ReadingTimestamp = DateTime.UtcNow,
        SubjectName = "Subject",
        ExcursionId = Excursion,
        InstanceId = Guid.Empty,
        ActiveExcursionCount = 1,
    };

    internal sealed record RecordedRequest(HttpMethod Method, Uri RequestUri, Dictionary<string, string> Form);

    internal sealed class RecordingHandler(string body) : HttpMessageHandler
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
                foreach (var (key, value) in Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(content))
                {
                    form[key] = value.ToString();
                }
            }

            _requests.Add(new RecordedRequest(request.Method, request.RequestUri!, form));
            var responseBody = request.RequestUri!.AbsolutePath.Contains("cancel_by_tag", StringComparison.Ordinal)
                ? "{\"status\":1}"
                : body;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(responseBody) };
        }
    }
}
