using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Moq.Protected;
using Nocturne.API.Configuration;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Alerts.Webhooks;
using Nocturne.API.Services.Relay;
using Nocturne.API.Tests.Services.Alerts.Webhooks;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// The relay outage notice that goes through the tenant's fallback channels: one send per
/// destination, each in its own failure.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RelayOutageFallbackDeliveryTests : IDisposable
{
    private static readonly Guid Tenant = Guid.NewGuid();

    private readonly List<(string Payload, IReadOnlyDictionary<string, string> Headers)> _webhookSends = [];
    private readonly List<string> _chatDispatches = [];
    private bool _chatRefuses;
    private readonly ServiceProvider _services;

    public RelayOutageFallbackDeliveryTests()
    {
        var services = new ServiceCollection();
        services.AddLogging(l => l.Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>)));
        services.AddSingleton(NewWebhookProvider());
        services.AddSingleton(NewChatProvider());
        services.AddSingleton<RelayOutageFallbackDelivery>();
        services.AddSingleton<IRelayOutageFallbackDelivery>(s => s.GetRequiredService<RelayOutageFallbackDelivery>());
        _services = services.BuildServiceProvider();
    }

    public void Dispose() => _services.Dispose();

    /// <summary>
    /// A webhook provider over the harness's real sender, whose client captures what a receiver
    /// would see instead of sending it.
    /// </summary>
    private WebhookProvider NewWebhookProvider() =>
        new(WebhookTestHarness.Sender(new CapturingHandler(_webhookSends)),
            WebhookTestHarness.Encryption(), NullLogger<WebhookProvider>.Instance);

    /// <summary>A chat provider whose web app accepts the dispatch or answers with a refusal.</summary>
    private ChatBotProvider NewChatProvider()
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns((HttpRequestMessage request, CancellationToken _) =>
            {
                if (_chatRefuses)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
                    {
                        Content = new StringContent("""{"error": "the platform is down"}"""),
                    });
                }

                _chatDispatches.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(ChatBotProvider.HttpClientName)).Returns(new HttpClient(handler.Object));

        var configuration = new Mock<IConfiguration>();
        configuration.Setup(c => c["WEB_URL"]).Returns("http://nocturne-web:8000");
        configuration.Setup(c => c[$"Parameters:{ServiceNames.Parameters.InstanceKey}"]).Returns("an-instance-key-of-at-least-32-characters");

        return new ChatBotProvider(
            factory.Object, configuration.Object, SettableTenantAccessor.Resolved(Tenant),
            NullLogger<ChatBotProvider>.Instance);
    }

    private RelayOutageFallbackDelivery Sender => _services.GetRequiredService<RelayOutageFallbackDelivery>();

    private static AlertRuleChannelSnapshot Channel(ChannelType type, string destination, int order = 0) =>
        new(Guid.Empty, Guid.Empty, type, destination, null, order);

    private static AlertPayload OutageNotice(bool restored = false) =>
        AlertPayloads.RelayOutage(restored, Tenant, "Family", DateTimeOffset.UtcNow, RelayHold.NotReachable, DateTime.UtcNow);

    [Fact]
    public async Task TheNoticeGoesToTheWebhookUnsignedAndToTheChatDispatch()
    {
        var payload = OutageNotice();
        var webhook = Channel(ChannelType.Webhook, WebhookTestHarness.Url);
        var telegram = Channel(ChannelType.TelegramGroup, "-1002345678901", order: 1);

        await Sender.SendAsync(payload, [telegram, webhook], CancellationToken.None);

        _webhookSends.Should().HaveCount(1);
        _webhookSends[0].Headers.Should().NotContainKey("X-Nocturne-Signature");
        _webhookSends[0].Payload.Should().Contain("\"relay_down\"");
        _chatDispatches.Should().ContainSingle(d => d.Contains("\"kind\":\"relay_down\"") && d.Contains("\"telegram_group\""));
    }

    [Fact]
    public async Task ARefusingDestinationDoesNotStopTheOthers()
    {
        _chatRefuses = true;
        var payload = OutageNotice();

        await Sender.SendAsync(
            payload,
            [Channel(ChannelType.SlackChannel, "C0NOCTURNE"), Channel(ChannelType.Webhook, WebhookTestHarness.Url, order: 1)],
            CancellationToken.None);

        _webhookSends.Should().HaveCount(1);
        _chatDispatches.Should().BeEmpty();
    }

    [Fact]
    public async Task AChannelNoProviderSendsIsSkipped()
    {
        var payload = OutageNotice();

        await Sender.SendAsync(payload, [Channel(ChannelType.InApp, Guid.NewGuid().ToString())], CancellationToken.None);

        _webhookSends.Should().BeEmpty();
        _chatDispatches.Should().BeEmpty();
    }

    [Fact]
    public void TheOutagePayloadIsANoticeAboutTheRelay()
    {
        var since = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(3);
        var payload = AlertPayloads.RelayOutage(false, Tenant, "Family", since, RelayHold.NotReachable, DateTime.UtcNow);

        payload.Kind.Should().Be(AlertPayloadKind.RelayDown);
        payload.AlertType.Should().BeNull();
        payload.RuleName.Should().BeEmpty();
        payload.GlucoseValue.Should().BeNull();
        payload.ExcursionId.Should().Be(Guid.Empty);
        payload.RelaySince.Should().Be(since.UtcDateTime);
        payload.RelayHold.Should().Be("not_reachable");
        payload.Severity.Should().Be(AlertRuleSeverity.Warning);
        JsonSerializer.Serialize(payload).Should().Contain("\"RelayHold\":\"not_reachable\"");

        var restored = AlertPayloads.RelayOutage(true, Tenant, "Family", since, RelayHold.None, DateTime.UtcNow);
        restored.Kind.Should().Be(AlertPayloadKind.RelayRestored);
        restored.RelayHold.Should().BeNull();
        restored.RelaySince.Should().BeNull();
        restored.Severity.Should().Be(AlertRuleSeverity.Info);
        JsonSerializer.Serialize(restored).Should().NotContain("RelayHold").And.NotContain("RelaySince");
    }

    /// <summary>What a webhook receiver would see, kept for every send of a test.</summary>
    private sealed class CapturingHandler(List<(string Payload, IReadOnlyDictionary<string, string> Headers)> sends)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var headers = request.Content.Headers.ToDictionary(h => h.Key, h => string.Join(',', h.Value));
            sends.Add((body, headers));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
