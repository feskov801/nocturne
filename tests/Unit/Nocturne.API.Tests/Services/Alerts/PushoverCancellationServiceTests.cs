using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Tests.Services.Alerts.Webhooks;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// <see cref="PushoverCancellationService"/> cancels every active Pushover emergency message of an
/// excursion by its tag, once per distinct decrypted application token. Failures of one token's
/// decryption or cancellation are isolated so the remaining tokens are still cancelled and the
/// caller is never broken.
/// </summary>
[Trait("Category", "Unit")]
public class PushoverCancellationServiceTests
{
    private readonly Mock<IAlertRepository> _repository = new();
    private readonly ISecretEncryptionService _encryption = WebhookTestHarness.Encryption();

    [Fact]
    public async Task Cancels_by_tag_once_for_each_distinct_decrypted_token()
    {
        var excursionId = Guid.CreateVersion7();
        const string tokenA = "app-token-a";
        const string tokenB = "app-token-b";
        _repository.Setup(r => r.GetPushoverEmergencyTargetsAsync(excursionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new PushoverCancellationTarget(Guid.NewGuid(), "receipt1", _encryption.Encrypt(tokenA)),
                new PushoverCancellationTarget(Guid.NewGuid(), "receipt2", _encryption.Encrypt(tokenA)),
                new PushoverCancellationTarget(Guid.NewGuid(), "receipt3", _encryption.Encrypt(tokenB)),
            ]);
        var handler = new RecordingHandler();

        await Service(handler).CancelExcursionAsync(excursionId, CancellationToken.None);

        var tag = PushoverProvider.TagFor(excursionId);
        tag.Should().Be($"nocturne-{excursionId:N}");
        handler.Requests.Should().HaveCount(2);
        handler.Requests.Should().OnlyContain(r =>
            r.Method == HttpMethod.Post
            && r.Uri.AbsoluteUri == $"https://api.pushover.net/1/receipts/cancel_by_tag/{tag}.json");
        handler.Requests.Select(r => r.Form["token"]).Should().BeEquivalentTo([tokenA, tokenB]);
    }

    [Fact]
    public async Task An_undecryptable_token_is_skipped_and_remaining_tokens_are_cancelled()
    {
        var excursionId = Guid.CreateVersion7();
        const string validToken = "valid-token";
        _repository.Setup(r => r.GetPushoverEmergencyTargetsAsync(excursionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new PushoverCancellationTarget(Guid.NewGuid(), "receipt1", "not-valid-ciphertext"),
                new PushoverCancellationTarget(Guid.NewGuid(), "receipt2", null),
                new PushoverCancellationTarget(Guid.NewGuid(), "receipt3", _encryption.Encrypt(validToken)),
            ]);
        var handler = new RecordingHandler();

        await Service(handler).CancelExcursionAsync(excursionId, CancellationToken.None);

        handler.Requests.Should().ContainSingle();
        handler.Requests[0].Form["token"].Should().Be(validToken);
    }

    [Fact]
    public async Task A_cancellation_failure_for_one_token_does_not_stop_the_others_or_propagate()
    {
        var excursionId = Guid.CreateVersion7();
        const string badToken = "bad-token";
        const string goodToken = "good-token";
        _repository.Setup(r => r.GetPushoverEmergencyTargetsAsync(excursionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new PushoverCancellationTarget(Guid.NewGuid(), "receipt1", _encryption.Encrypt(badToken)),
                new PushoverCancellationTarget(Guid.NewGuid(), "receipt2", _encryption.Encrypt(goodToken)),
            ]);
        var handler = new TokenFailingHandler(badToken);

        var act = () => Service(handler).CancelExcursionAsync(excursionId, CancellationToken.None);

        await act.Should().NotThrowAsync();
        handler.Tokens.Should().BeEquivalentTo([badToken, goodToken]);
    }

    [Fact]
    public async Task A_failed_target_read_does_not_propagate()
    {
        var excursionId = Guid.CreateVersion7();
        _repository.Setup(r => r.GetPushoverEmergencyTargetsAsync(excursionId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("repository down"));
        var handler = new RecordingHandler();

        var act = () => Service(handler).CancelExcursionAsync(excursionId, CancellationToken.None);

        await act.Should().NotThrowAsync();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task No_targets_sends_no_cancellation()
    {
        var excursionId = Guid.CreateVersion7();
        _repository.Setup(r => r.GetPushoverEmergencyTargetsAsync(excursionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var handler = new RecordingHandler();

        await Service(handler).CancelExcursionAsync(excursionId, CancellationToken.None);

        handler.Requests.Should().BeEmpty();
    }

    private PushoverCancellationService Service(HttpMessageHandler handler) =>
        new(
            _repository.Object,
            _encryption,
            new PushoverProvider(
                new HandlerFactory(handler),
                Mock.Of<ISecretEncryptionService>(),
                NullLogger<PushoverProvider>.Instance),
            NullLogger<PushoverCancellationService>.Instance);

    private sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { BaseAddress = new Uri("https://api.pushover.net/") };
    }

    internal sealed record RecordedRequest(HttpMethod Method, Uri Uri, Dictionary<string, string> Form);

    private sealed class RecordingHandler : HttpMessageHandler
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
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":1,\"canceled\":1}"),
            };
        }
    }

    private sealed class TokenFailingHandler(string failingToken) : HttpMessageHandler
    {
        private readonly List<string> _tokens = [];

        public IReadOnlyList<string> Tokens => _tokens;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = await request.Content!.ReadAsStringAsync(cancellationToken);
            var token = QueryHelpers.ParseQuery(content)["token"].ToString();
            _tokens.Add(token);
            if (token == failingToken)
                throw new InvalidOperationException("cancellation failed");

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":1,\"canceled\":1}"),
            };
        }
    }
}
