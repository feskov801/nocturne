using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Shared.Services;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts.Providers;

/// <summary>
/// A Pushover channel sends a form-encoded message to the message API: the destination user key,
/// the channel's encrypted application token, and the priority its severity — or its metadata —
/// chooses. Emergency sends tag the message with the excursion, cancel older retries for that tag,
/// carry retry and expire, and return the receipt the receipt job polls; a refusal, a rate limit
/// or a transport failure fails the delivery with what Pushover said. Receipt lookups, receipt and
/// tag cancellations, credential validation, metadata validation and the retry handler follow
/// Pushover's documented answers.
/// </summary>
[Trait("Category", "Unit")]
public class PushoverProviderTests
{
    private const string PlaintextToken = "apptoken00000000000000000000001";
    private const string UserKey = "userkey00000000000000000000001";
    private const string Receipt = "receipt00000000000000000000001";
    private static readonly Guid Excursion = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly string Tag = PushoverProvider.TagFor(Excursion);
    private static readonly string DestinationTag = PushoverProvider.TagFor(Excursion, UserKey);

    [Fact]
    public async Task SendAsync_posts_the_message_with_the_priority_its_severity_chooses()
    {
        var (provider, handler, encryption, _) = CreateProvider(Ok("{\"status\":1,\"request\":\"r\"}"));

        var receipt = await provider.SendAsync(
            UserKey, encryption.Encrypt(PlaintextToken), null, Payload(AlertRuleSeverity.Warning), CancellationToken.None);

        receipt.Should().BeNull();
        handler.Requests.Should().ContainSingle();
        handler.Request!.Method.Should().Be(HttpMethod.Post);
        handler.Request.RequestUri!.AbsoluteUri.Should().Be("https://api.pushover.net/1/messages.json");
        handler.Form["token"].Should().Be(PlaintextToken);
        handler.Form["user"].Should().Be(UserKey);
        handler.Form["title"].Should().Be("Low glucose");
        handler.Form["message"].Should().Be("Alex 62 ↘");
        handler.Form["priority"].Should().Be("1");
        handler.Form["timestamp"].Should().Be(
            new DateTimeOffset(Payload(AlertRuleSeverity.Warning).ReadingTimestamp, TimeSpan.Zero)
                .ToUnixTimeSeconds().ToString());
        handler.Form.Should().NotContainKey("retry");
        handler.Form.Should().NotContainKey("expire");
        handler.Form.Should().NotContainKey("tags");
    }

    [Fact]
    public async Task SendAsync_sends_an_emergency_with_tags_pre_cancel_retry_expire_and_returns_the_receipt()
    {
        var (provider, handler, encryption, _) = CreateProvider(Ok($"{{\"status\":1,\"receipt\":\"{Receipt}\"}}"));
        const string metadata = "{\"device\":\"iphone\",\"sound\":\"siren\",\"retry\":60,\"expire\":1800}";

        var receipt = await provider.SendAsync(
            UserKey, encryption.Encrypt(PlaintextToken), metadata,
            Payload(AlertRuleSeverity.Critical), CancellationToken.None);

        receipt.Should().Be(Receipt);
        handler.Requests.Should().HaveCount(2);

        var cancel = handler.Requests[0];
        cancel.Method.Should().Be(HttpMethod.Post);
        // The pre-send cancellation goes by this destination's own tag, so a channel sharing the
        // application token with another destination cannot stop the other's ringing message.
        cancel.RequestUri.AbsoluteUri.Should()
            .Be($"https://api.pushover.net/1/receipts/cancel_by_tag/{DestinationTag}.json");
        cancel.Form["token"].Should().Be(PlaintextToken);
        cancel.Form.Should().NotContainKey("ack");

        var message = handler.MessageRequest!;
        message.Method.Should().Be(HttpMethod.Post);
        message.RequestUri.AbsoluteUri.Should().Be("https://api.pushover.net/1/messages.json");
        message.Form["priority"].Should().Be("2");
        message.Form["retry"].Should().Be("60");
        message.Form["expire"].Should().Be("1800");
        message.Form["device"].Should().Be("iphone");
        message.Form["sound"].Should().Be("siren");
        message.Form["tags"].Should().Be($"{Tag},{DestinationTag}");
    }

    [Fact]
    public async Task SendAsync_defaults_an_emergencys_retry_and_expire_when_the_metadata_names_none()
    {
        PushoverProvider.DefaultRetry.Should().Be(60);
        PushoverProvider.DefaultExpire.Should().Be(1800);

        var (provider, handler, encryption, _) = CreateProvider(Ok($"{{\"status\":1,\"receipt\":\"{Receipt}\"}}"));

        var receipt = await provider.SendAsync(
            UserKey, encryption.Encrypt(PlaintextToken), null, Payload(AlertRuleSeverity.Critical), CancellationToken.None);

        receipt.Should().Be(Receipt);
        handler.Requests.Should().HaveCount(2);
        handler.Requests[0].RequestUri.AbsoluteUri.Should()
            .Be($"https://api.pushover.net/1/receipts/cancel_by_tag/{DestinationTag}.json");
        handler.MessageForm["priority"].Should().Be("2");
        handler.MessageForm["retry"].Should().Be("60");
        handler.MessageForm["expire"].Should().Be("1800");
        handler.MessageForm["tags"].Should().Be($"{Tag},{DestinationTag}");
    }

    [Fact]
    public void TagFor_identifies_the_excursion_without_dashes()
    {
        PushoverProvider.TagFor(Excursion).Should().Be($"nocturne-{Excursion:N}");
    }

    [Fact]
    public void TagFor_names_the_destination_so_tokens_holding_two_users_do_not_cancel_each_others_messages()
    {
        var other = PushoverProvider.TagFor(Excursion, "anotherkey0000000000000000001");
        PushoverProvider.TagFor(Excursion, UserKey).Should().NotBe(other);
        PushoverProvider.TagFor(Excursion, UserKey).Should()
            .Be($"nocturne-{Excursion:N}-{PushoverProvider.DestinationShard(UserKey)}");
    }

    [Fact]
    public async Task SendAsync_lets_the_channels_metadata_override_the_priority_the_severity_chooses()
    {
        var (provider, handler, encryption, _) = CreateProvider(Ok("{\"status\":1}"));

        await provider.SendAsync(
            UserKey, encryption.Encrypt(PlaintextToken), "{\"priority\":0}", Payload(AlertRuleSeverity.Critical), CancellationToken.None);

        handler.Requests.Should().ContainSingle();
        handler.Form["priority"].Should().Be("0");
        handler.Form.Should().NotContainKey("retry");
        handler.Form.Should().NotContainKey("tags");
    }

    [Fact]
    public async Task SendAsync_still_sends_when_the_pre_cancel_fails()
    {
        var (provider, handler, encryption, _) = CreateProvider(responder: request =>
            request.RequestUri!.AbsolutePath.Contains("cancel_by_tag", StringComparison.Ordinal)
                ? Status(HttpStatusCode.InternalServerError, "{\"status\":0}")
                : Ok($"{{\"status\":1,\"receipt\":\"{Receipt}\"}}"));

        var receipt = await provider.SendAsync(
            UserKey, encryption.Encrypt(PlaintextToken), null, Payload(AlertRuleSeverity.Critical), CancellationToken.None);

        receipt.Should().Be(Receipt);
        handler.Requests.Should().HaveCount(2);
        handler.Requests[0].RequestUri.AbsolutePath.Should().Contain("cancel_by_tag");
        handler.MessageForm["tags"].Should().Be($"{Tag},{DestinationTag}");
    }

    [Fact]
    public async Task SendAsync_fails_with_pushovers_reason_when_the_credentials_are_invalid()
    {
        var (provider, _, encryption, _) = CreateProvider(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("{\"user\":\"invalid\",\"errors\":[\"user identifier is invalid\"],\"status\":0}"),
        });

        var send = () => provider.SendAsync(
            UserKey, encryption.Encrypt(PlaintextToken), null, Payload(AlertRuleSeverity.Warning), CancellationToken.None);

        var failure = await send.Should().ThrowAsync<HttpRequestException>();
        failure.Which.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        failure.Which.Message.Should().Contain("user identifier is invalid");
    }

    [Fact]
    public async Task SendAsync_fails_when_pushover_rate_limits_the_account()
    {
        var (provider, _, encryption, _) = CreateProvider(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("{\"status\":0,\"errors\":[\"monthly message limit exceeded\"]}"),
        });

        var send = () => provider.SendAsync(
            UserKey, encryption.Encrypt(PlaintextToken), null, Payload(AlertRuleSeverity.Warning), CancellationToken.None);

        var failure = await send.Should().ThrowAsync<HttpRequestException>();
        failure.Which.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        failure.Which.Message.Should().Contain("monthly message limit exceeded");
    }

    [Fact]
    public async Task SendAsync_propagates_a_network_failure()
    {
        var (provider, _, encryption, _) = CreateProvider(handler: new ThrowingHandler());

        var send = () => provider.SendAsync(
            UserKey, encryption.Encrypt(PlaintextToken), null, Payload(AlertRuleSeverity.Warning), CancellationToken.None);

        await send.Should().ThrowAsync<HttpRequestException>().WithMessage("*pushover unreachable*");
    }

    [Fact]
    public async Task SendAsync_fails_a_channel_without_an_application_token()
    {
        var (provider, handler, _, _) = CreateProvider(Ok("{\"status\":1}"));

        var send = () => provider.SendAsync(
            UserKey, null, null, Payload(AlertRuleSeverity.Warning), CancellationToken.None);

        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("*without an application token*");
        handler.Request.Should().BeNull();
    }

    [Fact]
    public async Task SendAsync_fails_a_token_that_cannot_be_decrypted()
    {
        var (provider, handler, _, _) = CreateProvider(Ok("{\"status\":1}"));

        var send = () => provider.SendAsync(
            UserKey, "not-valid-ciphertext", null, Payload(AlertRuleSeverity.Warning), CancellationToken.None);

        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("*could not be decrypted*");
        handler.Request.Should().BeNull();
    }

    [Fact]
    public async Task SendAsync_fails_with_the_not_configured_error_when_no_instance_key_is_set()
    {
        var handler = new RecordingHandler(_ => Ok("{\"status\":1}"));
        var provider = new PushoverProvider(
            Factory(handler),
            new SecretEncryptionService(new ConfigurationBuilder().Build(), NullLogger<SecretEncryptionService>.Instance),
            NullLogger<PushoverProvider>.Instance);

        var send = () => provider.SendAsync(
            UserKey, "stored-ciphertext", null, Payload(AlertRuleSeverity.Warning), CancellationToken.None);

        await send.Should().ThrowAsync<SecretEncryptionNotConfiguredException>();
        handler.Request.Should().BeNull();
    }

    [Theory]
    [InlineData("{\"retry\":29}", "retry must be at least 30 seconds")]
    [InlineData("{\"expire\":0}", "expire must be between 1 and 10800 seconds")]
    [InlineData("{\"expire\":10801}", "expire must be between 1 and 10800 seconds")]
    [InlineData("{\"priority\":3}", "priority must be between -2 and 2")]
    [InlineData("{\"sound\":\"bad sound\"}", "sound may contain only")]
    [InlineData("{\"device\":\"bad device\"}", "device must be at most 25 characters")]
    public async Task SendAsync_rejects_invalid_metadata_before_calling_pushover(string metadata, string expected)
    {
        var (provider, handler, encryption, _) = CreateProvider(Ok("{\"status\":1}"));

        var send = () => provider.SendAsync(
            UserKey, encryption.Encrypt(PlaintextToken), metadata, Payload(AlertRuleSeverity.Warning), CancellationToken.None);

        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{expected}*");
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("{\"sound\":\"vibrate\"}")]
    [InlineData("{\"sound\":\"none\"}")]
    [InlineData("{\"priority\":2,\"sound\":\"vibrate\"}")]
    [InlineData("{\"priority\":2,\"sound\":\"NONE\"}")]
    public async Task SendAsync_rejects_silent_sounds_for_emergency_priority_before_calling_pushover(string metadata)
    {
        var (provider, handler, encryption, _) = CreateProvider(Ok("{\"status\":1}"));

        var send = () => provider.SendAsync(
            UserKey, encryption.Encrypt(PlaintextToken), metadata, Payload(AlertRuleSeverity.Critical), CancellationToken.None);

        await send.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*cannot be used with emergency priority (2)*");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task SendAsync_allows_a_vibrate_sound_for_a_non_emergency_priority()
    {
        var (provider, handler, encryption, _) = CreateProvider(Ok("{\"status\":1}"));

        await provider.SendAsync(
            UserKey, encryption.Encrypt(PlaintextToken), "{\"sound\":\"vibrate\"}",
            Payload(AlertRuleSeverity.Warning), CancellationToken.None);

        handler.Requests.Should().ContainSingle();
        handler.Form["priority"].Should().Be("1");
        handler.Form["sound"].Should().Be("vibrate");
    }

    [Fact]
    public async Task GetReceiptAsync_reads_whether_pushover_reports_the_receipt_acknowledged()
    {
        var (provider, handler, _, _) = CreateProvider(Ok($"{{\"status\":1,\"receipt\":\"{Receipt}\",\"acknowledged\":1,\"expired\":0}}"));

        var status = await provider.GetReceiptAsync(PlaintextToken, Receipt, CancellationToken.None);

        status.Should().Be(new PushoverReceiptStatus(Acknowledged: true, Expired: false, LastDeliveredAt: null));
        handler.Request!.Method.Should().Be(HttpMethod.Get);
        handler.Request.RequestUri!.AbsoluteUri.Should()
            .Be($"https://api.pushover.net/1/receipts/{Receipt}.json?token={PlaintextToken}");
    }

    [Fact]
    public async Task GetReceiptAsync_reads_an_expired_unacknowledged_receipt()
    {
        var (provider, _, _, _) = CreateProvider(Ok("{\"status\":1,\"acknowledged\":0,\"expired\":1}"));

        var status = await provider.GetReceiptAsync(PlaintextToken, Receipt, CancellationToken.None);

        status.Should().Be(new PushoverReceiptStatus(Acknowledged: false, Expired: true, LastDeliveredAt: null));
    }

    [Fact]
    public async Task GetReceiptAsync_parses_last_delivered_at()
    {
        var lastDelivered = DateTimeOffset.FromUnixTimeSeconds(1_900_000_000);
        var (provider, _, _, _) = CreateProvider(
            Ok($"{{\"status\":1,\"acknowledged\":1,\"expired\":1,\"last_delivered_at\":{lastDelivered.ToUnixTimeSeconds()}}}"));

        var status = await provider.GetReceiptAsync(PlaintextToken, Receipt, CancellationToken.None);

        status.Should().Be(new PushoverReceiptStatus(
            Acknowledged: true, Expired: true, LastDeliveredAt: lastDelivered));
    }

    [Fact]
    public async Task GetReceiptAsync_returns_null_and_logs_information_when_the_receipt_is_not_found()
    {
        var (provider, handler, _, logger) = CreateProvider(Status(HttpStatusCode.NotFound,
            "{\"status\":0,\"errors\":[\"resource not found\"]}"));

        var status = await provider.GetReceiptAsync(PlaintextToken, Receipt, CancellationToken.None);

        status.Should().BeNull();
        handler.Requests.Should().ContainSingle();
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Information);
        logger.Text.Should().NotContain(PlaintextToken);
    }

    [Fact]
    public async Task GetReceiptAsync_returns_null_when_the_answer_is_not_successful()
    {
        var (provider, _, _, logger) = CreateProvider(Status(HttpStatusCode.BadGateway, "not json"));

        (await provider.GetReceiptAsync(PlaintextToken, Receipt, CancellationToken.None)).Should().BeNull();
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task GetReceiptAsync_returns_null_and_logs_an_error_when_pushover_reports_status_zero()
    {
        var (provider, _, _, logger) = CreateProvider(
            Ok("{\"status\":0,\"errors\":[\"receipt not found\"]}"));

        (await provider.GetReceiptAsync(PlaintextToken, Receipt, CancellationToken.None)).Should().BeNull();
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && e.Message.Contains("receipt not found"));
        logger.Text.Should().NotContain(PlaintextToken);
    }

    [Fact]
    public async Task GetReceiptAsync_returns_null_when_the_body_is_not_json()
    {
        var (provider, _, _, logger) = CreateProvider(Ok("not json"));

        (await provider.GetReceiptAsync(PlaintextToken, Receipt, CancellationToken.None)).Should().BeNull();
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task CancelReceiptAsync_posts_the_token_to_the_cancel_endpoint()
    {
        var (provider, handler, _, logger) =
            CreateProvider(responder: _ => Ok("{\"status\":1,\"canceled\":2}"));

        var canceled = await provider.CancelReceiptAsync(PlaintextToken, Receipt, CancellationToken.None);

        canceled.Should().BeTrue();
        handler.Requests.Should().ContainSingle();
        handler.Request!.Method.Should().Be(HttpMethod.Post);
        handler.Request.RequestUri!.AbsoluteUri.Should()
            .Be($"https://api.pushover.net/1/receipts/{Receipt}/cancel.json");
        handler.Form["token"].Should().Be(PlaintextToken);
        handler.Form.Should().NotContainKey("ack");
        logger.Entries.Should().Contain(e => e.Message.Contains("2") && e.Message.Contains("canceled"));
        logger.Text.Should().NotContain(PlaintextToken);
    }

    [Fact]
    public async Task CancelByTagAsync_posts_the_token_to_the_cancel_by_tag_endpoint()
    {
        var (provider, handler, _, _) = CreateProvider(Ok("{\"status\":1}"));

        var canceled = await provider.CancelByTagAsync(PlaintextToken, Tag, CancellationToken.None);

        canceled.Should().BeTrue();
        handler.Requests.Should().ContainSingle();
        handler.Request!.Method.Should().Be(HttpMethod.Post);
        handler.Request.RequestUri!.AbsoluteUri.Should()
            .Be($"https://api.pushover.net/1/receipts/cancel_by_tag/{Tag}.json");
        handler.Form["token"].Should().Be(PlaintextToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_methods_treat_404_as_a_success(bool byTag)
    {
        var (provider, _, _, logger) = CreateProvider(
            responder: _ => Status(HttpStatusCode.NotFound, "{\"status\":0,\"errors\":[\"resource not found\"]}"));

        var canceled = await CancelAsync(provider, byTag, PlaintextToken, Receipt, CancellationToken.None);

        canceled.Should().BeTrue();
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Information);
        logger.Text.Should().NotContain(PlaintextToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_methods_return_false_on_a_server_error(bool byTag)
    {
        var (provider, _, _, logger) = CreateProvider(
            responder: _ => Status(HttpStatusCode.InternalServerError, "{\"status\":0}"));

        var canceled = await CancelAsync(provider, byTag, PlaintextToken, Receipt, CancellationToken.None);

        canceled.Should().BeFalse();
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_methods_return_false_on_a_network_failure(bool byTag)
    {
        var (provider, _, _, logger) = CreateProvider(handler: new ThrowingHandler());

        var canceled = await CancelAsync(provider, byTag, PlaintextToken, Receipt, CancellationToken.None);

        canceled.Should().BeFalse();
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task CancelEmergencyMessageAsync_cancels_by_the_receipt_with_the_decrypted_token()
    {
        var (provider, handler, encryption, logger) = CreateProvider();

        var canceled = await provider.CancelEmergencyMessageAsync(
            encryption.Encrypt(PlaintextToken), Receipt, CancellationToken.None);

        canceled.Should().BeTrue();
        handler.Request.Should().NotBeNull();
        handler.Request!.RequestUri.AbsoluteUri.Should()
            .Be($"https://api.pushover.net/1/receipts/{Receipt}/cancel.json");
        handler.Form["token"].Should().Be(PlaintextToken);
        logger.Text.Should().NotContain(PlaintextToken);
    }

    [Fact]
    public async Task CancelEmergencyMessageAsync_fails_a_channel_without_an_application_token()
    {
        var (provider, handler, _, _) = CreateProvider();

        var cancel = () => provider.CancelEmergencyMessageAsync(null, Receipt, CancellationToken.None);

        await cancel.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*without an application token*");
        handler.Request.Should().BeNull();
    }

    [Fact]
    public async Task ValidateCredentialsAsync_returns_null_and_posts_the_device_when_pushover_accepts()
    {
        var (provider, handler, _, _) = CreateProvider(Ok("{\"status\":1,\"devices\":[\"iphone\"]}"));

        var error = await provider.ValidateCredentialsAsync(PlaintextToken, UserKey, "iphone", CancellationToken.None);

        error.Should().BeNull();
        handler.Requests.Should().ContainSingle();
        handler.Request!.Method.Should().Be(HttpMethod.Post);
        handler.Request.RequestUri!.AbsoluteUri.Should().Be("https://api.pushover.net/1/users/validate.json");
        handler.Form["token"].Should().Be(PlaintextToken);
        handler.Form["user"].Should().Be(UserKey);
        handler.Form["device"].Should().Be("iphone");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ValidateCredentialsAsync_omits_an_empty_device(string? device)
    {
        var (provider, handler, _, _) = CreateProvider(Ok("{\"status\":1}"));

        var error = await provider.ValidateCredentialsAsync(PlaintextToken, UserKey, device, CancellationToken.None);

        error.Should().BeNull();
        handler.Form["token"].Should().Be(PlaintextToken);
        handler.Form["user"].Should().Be(UserKey);
        handler.Form.Should().NotContainKey("device");
    }

    [Fact]
    public async Task ValidateCredentialsAsync_returns_pushovers_errors_when_the_user_is_rejected()
    {
        var (provider, _, _, logger) = CreateProvider(Status(HttpStatusCode.BadRequest,
            "{\"status\":0,\"errors\":[\"user identifier is invalid\"]}"));

        var error = await provider.ValidateCredentialsAsync(PlaintextToken, UserKey, null, CancellationToken.None);

        error.Should().Contain("user identifier is invalid");
        logger.Text.Should().NotContain(PlaintextToken);
    }

    [Fact]
    public async Task ValidateCredentialsAsync_returns_the_error_field_when_status_is_zero()
    {
        var (provider, _, _, _) = CreateProvider(Ok("{\"status\":0,\"error\":\"user is not valid\"}"));

        var error = await provider.ValidateCredentialsAsync(PlaintextToken, UserKey, null, CancellationToken.None);

        error.Should().Contain("user is not valid");
    }

    [Fact]
    public async Task ValidateCredentialsAsync_returns_a_generic_error_when_pushover_rejects_without_a_reason()
    {
        var (provider, _, _, _) = CreateProvider(Status(HttpStatusCode.BadRequest, ""));

        var error = await provider.ValidateCredentialsAsync(PlaintextToken, UserKey, null, CancellationToken.None);

        error.Should().Contain("400").And.Contain("rejected");
    }

    [Fact]
    public async Task ValidateCredentialsAsync_throws_HttpRequestException_on_a_server_error()
    {
        var (provider, _, _, logger) = CreateProvider(Status(HttpStatusCode.InternalServerError,
            "{\"status\":0,\"errors\":[\"temporary failure\"]}"));

        var validate = () => provider.ValidateCredentialsAsync(PlaintextToken, UserKey, null, CancellationToken.None);

        var failure = await validate.Should().ThrowAsync<HttpRequestException>();
        failure.Which.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        logger.Text.Should().NotContain(PlaintextToken);
    }

    [Fact]
    public async Task ValidateCredentialsAsync_propagates_a_network_failure()
    {
        var (provider, _, _, _) = CreateProvider(handler: new ThrowingHandler());

        var validate = () => provider.ValidateCredentialsAsync(PlaintextToken, UserKey, null, CancellationToken.None);

        await validate.Should().ThrowAsync<HttpRequestException>().WithMessage("*pushover unreachable*");
    }

    [Theory]
    [InlineData("{\"priority\":3}", "priority must be between -2 and 2")]
    [InlineData("{\"priority\":-3}", "priority must be between -2 and 2")]
    [InlineData("{\"retry\":29}", "retry must be at least 30 seconds")]
    [InlineData("{\"expire\":0}", "expire must be between 1 and 10800 seconds")]
    [InlineData("{\"expire\":10801}", "expire must be between 1 and 10800 seconds")]
    [InlineData("{\"device\":\"this device name is too long\"}", "device must be at most 25 characters")]
    [InlineData("{\"device\":\"bad device\"}", "device must be at most 25 characters")]
    [InlineData("{\"sound\":\"sssssssssssssssssssssssssssssssssssssssssssssssssssssssssssssssss\"}", "sound must be at most 64 characters")]
    [InlineData("{\"sound\":\"bad sound\"}", "sound may contain only")]
    [InlineData("{\"sound\":\"bad.sound\"}", "sound may contain only")]
    [InlineData("{\"priority\":2,\"sound\":\"vibrate\"}", "cannot be used with emergency priority (2)")]
    [InlineData("{\"priority\":2,\"sound\":\"none\"}", "cannot be used with emergency priority (2)")]
    public void ValidateMetadata_rejects_an_option_pushover_cannot_use(string metadata, string expected)
    {
        PushoverProvider.ValidateMetadata(metadata).Should().Contain(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("{\"priority\":2,\"retry\":30,\"expire\":10800,\"device\":\"phone,tray\",\"sound\":\"siren\"}")]
    [InlineData("{\"priority\":2,\"sound\":\"\"}")]
    [InlineData("{\"sound\":\"my-custom_sound-1\"}")]
    [InlineData("{\"priority\":-2}")]
    public void ValidateMetadata_accepts_the_options_pushover_documents(string? metadata)
    {
        PushoverProvider.ValidateMetadata(metadata).Should().BeNull();
    }

    [Fact]
    public void ValidateMetadata_rejects_metadata_that_is_not_a_json_object()
    {
        PushoverProvider.ValidateMetadata("[1,2]").Should().Contain("must be a JSON object");
        PushoverProvider.ValidateMetadata("{not json").Should().Contain("could not be read");
    }

    [Theory]
    [InlineData("{\"sound\":\"vibrate\"}")]
    [InlineData("{\"sound\":\"none\"}")]
    public void ValidateMetadata_of_a_critical_rule_refuses_the_silent_sounds_its_send_would(
        string metadata)
    {
        // The channel leaves the priority to the rule's severity, so the send of a critical rule
        // goes at emergency priority and would refuse the sound. The save must refuse it too,
        // where the editor's "by the rule's severity" default would otherwise store a channel
        // that never delivers.
        PushoverProvider.ValidateMetadata(metadata, AlertRuleSeverity.Critical)
            .Should().Contain("cannot be used with emergency priority (2)");
    }

    [Fact]
    public void ValidateMetadata_of_a_critical_rule_accepts_the_sounds_an_explicit_lower_priority_sends()
    {
        // An explicit priority wins over the severity, so a critical rule that pins itself to a
        // normal priority may use the silent sounds.
        PushoverProvider.ValidateMetadata("{\"priority\":0,\"sound\":\"none\"}", AlertRuleSeverity.Critical)
            .Should().BeNull();
    }

    [Fact]
    public void ValidateMetadata_of_a_non_critical_rule_accepts_the_silent_sounds()
    {
        PushoverProvider.ValidateMetadata("{\"sound\":\"none\"}", AlertRuleSeverity.Warning)
            .Should().BeNull();
        PushoverProvider.ValidateMetadata("{\"sound\":\"vibrate\"}", AlertRuleSeverity.Info)
            .Should().BeNull();
    }

    [Theory]
    [InlineData("{\"devcie\":\"droid\"}")]
    [InlineData("{\"Device\":\"droid\"}")]
    [InlineData("{\"html\":1}")]
    public void ValidateMetadata_rejects_a_key_no_send_reads(string metadata)
    {
        // A key the send never reads would save fine and silently change what the send does — a
        // misspelled device sends to every device of the account instead of the one meant.
        PushoverProvider.ValidateMetadata(metadata).Should().Contain("unknown key").And.Contain("only device, sound, priority, retry and expire");
    }

    [Theory]
    [InlineData("{\"priority\":1.5}", "priority")]
    [InlineData("{\"retry\":\"60\"}", "retry")]
    [InlineData("{\"expire\":true}", "expire")]
    [InlineData("{\"expire\":99999999999}", "expire")]
    public void ValidateMetadata_rejects_a_numeric_field_that_is_not_a_whole_number(string metadata, string field)
    {
        // The send drops such a value and uses the default: a fractional priority or an out-of-range
        // expire would save fine and send something the user did not choose.
        PushoverProvider.ValidateMetadata(metadata).Should()
            .Contain($"'s {field}").And.Contain("must be a whole number");
    }

    [Fact]
    public void ValidateMetadata_accepts_absent_and_null_values()
    {
        PushoverProvider.ValidateMetadata(
            "{\"device\":null,\"sound\":null,\"priority\":null,\"retry\":null,\"expire\":null}").Should().BeNull();
    }

    [Theory]
    [InlineData("{\"device\":\",\"}")]
    [InlineData("{\"device\":\" , , \"}")]
    [InlineData("{\"device\":\"\"}")]
    public void ValidateMetadata_rejects_a_device_list_that_names_no_device(string metadata)
    {
        // Pushover's fallback for a device no device matches is every device, so an empty list
        // must be refused where the user can fix it rather than widen the send silently.
        PushoverProvider.ValidateMetadata(metadata).Should().Contain("must name at least one device");
    }

    [Fact]
    public void ValidateMetadata_rejects_more_devices_than_a_save_validates()
    {
        var devices = string.Join(",", Enumerable.Range(1, PushoverProvider.DeviceMaxCount + 1).Select(i => $"d{i}"));
        PushoverProvider.ValidateMetadata($"{{\"device\":\"{devices}\"}}").Should()
            .Contain($"at most {PushoverProvider.DeviceMaxCount} devices");
    }

    [Fact]
    public async Task SendAsync_sends_the_device_list_the_way_the_save_validated_it()
    {
        // The save validates trimmed device names, so the send posts them trimmed and joined: a
        // raw " droid2 , droid3 " would not match the devices Pushover validated and could fall
        // back to every device.
        var (provider, handler, encryption, _) = CreateProvider(Ok("{\"status\":1,\"request\":\"r\"}"));

        await provider.SendAsync(
            UserKey, encryption.Encrypt(PlaintextToken), "{\"device\":\" droid2 , droid3 \"}",
            Payload(AlertRuleSeverity.Warning), CancellationToken.None);

        handler.Form["device"].Should().Be("droid2,droid3");
    }

    [Fact]
    public async Task ValidateSoundAsync_accepts_a_builtin_sound_and_gets_sounds_with_the_token_query()
    {
        var (provider, handler, _, logger) = CreateProvider(Ok("{\"status\":1,\"sounds\":{\"siren\":\"Siren\",\"cosmic\":\"Cosmic\"}}"));

        var error = await provider.ValidateSoundAsync(PlaintextToken, "siren", CancellationToken.None);

        error.Should().BeNull();
        handler.Requests.Should().ContainSingle();
        handler.Request!.Method.Should().Be(HttpMethod.Get);
        handler.Request.RequestUri!.AbsolutePath.Should().Be("/1/sounds.json");
        QueryHelpers.ParseQuery(handler.Request.RequestUri.Query)["token"].ToString().Should().Be(PlaintextToken);
        logger.Text.Should().NotContain(PlaintextToken);
    }

    [Fact]
    public async Task ValidateSoundAsync_accepts_a_custom_sound_uploaded_to_the_account()
    {
        var (provider, _, _, _) = CreateProvider(Ok("{\"status\":1,\"sounds\":{\"my_alarm\":\"My alarm\"}}"));

        var error = await provider.ValidateSoundAsync(PlaintextToken, "my_alarm", CancellationToken.None);

        error.Should().BeNull();
    }

    [Fact]
    public async Task ValidateSoundAsync_returns_a_clear_error_for_an_unknown_sound()
    {
        var (provider, _, _, logger) = CreateProvider(Ok("{\"status\":1,\"sounds\":{\"siren\":\"Siren\"}}"));

        var error = await provider.ValidateSoundAsync(PlaintextToken, "sirenn", CancellationToken.None);

        error.Should().Contain("no sound named 'sirenn'").And.Contain("built-in");
        logger.Text.Should().NotContain(PlaintextToken);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "{\"status\":0,\"errors\":[\"invalid token\"]}")]
    [InlineData(HttpStatusCode.OK, "{\"status\":0,\"error\":\"application token is invalid\"}")]
    public async Task ValidateSoundAsync_returns_pushovers_reason_when_it_rejects_the_request(
        HttpStatusCode statusCode, string body)
    {
        var (provider, _, _, logger) = CreateProvider(Status(statusCode, body));

        var error = await provider.ValidateSoundAsync(PlaintextToken, "siren", CancellationToken.None);

        error.Should().NotBeNull().And.NotContain("could not verify the sound name right now");
        error.Should().Contain(statusCode == HttpStatusCode.OK ? "application token is invalid" : "invalid token");
        logger.Text.Should().NotContain(PlaintextToken);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "")]
    [InlineData(HttpStatusCode.Unauthorized, "{\"status\":0}")]
    public async Task ValidateSoundAsync_returns_a_generic_error_when_pushover_rejects_without_a_reason(
        HttpStatusCode statusCode, string body)
    {
        var (provider, _, _, _) = CreateProvider(Status(statusCode, body));

        var error = await provider.ValidateSoundAsync(PlaintextToken, "siren", CancellationToken.None);

        error.Should().Contain(((int)statusCode).ToString()).And.Contain("sound check");
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task ValidateSoundAsync_returns_a_clear_error_without_throwing_on_a_server_error(HttpStatusCode statusCode)
    {
        var (provider, _, _, logger) = CreateProvider(Status(statusCode, "{\"status\":0}"));

        var error = await provider.ValidateSoundAsync(PlaintextToken, "siren", CancellationToken.None);

        error.Should().Be("Pushover could not verify the sound name right now; try again.");
        logger.Text.Should().NotContain(PlaintextToken);
    }

    [Fact]
    public async Task ValidateSoundAsync_returns_a_clear_error_without_throwing_on_a_transport_failure()
    {
        var (provider, _, _, logger) = CreateProvider(handler: new ThrowingHandler());

        var error = await provider.ValidateSoundAsync(PlaintextToken, "siren", CancellationToken.None);

        error.Should().Be("Pushover could not verify the sound name right now; try again.");
        logger.Text.Should().NotContain(PlaintextToken);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"status\":1}")]
    [InlineData("{\"status\":1,\"sounds\":[]}")]
    public async Task ValidateSoundAsync_returns_a_clear_error_without_throwing_on_an_unreadable_answer(string body)
    {
        var (provider, _, _, logger) = CreateProvider(Ok(body));

        var error = await provider.ValidateSoundAsync(PlaintextToken, "siren", CancellationToken.None);

        error.Should().Be("Pushover could not verify the sound name right now; try again.");
        logger.Text.Should().NotContain(PlaintextToken);
    }

    [Fact]
    public async Task ValidateSoundAsync_escapes_the_token_in_the_query_and_never_puts_it_in_errors_or_logs()
    {
        const string token = "token+with/special=chars";
        var (provider, handler, _, logger) = CreateProvider(Ok("{\"status\":1,\"sounds\":{}}"));

        var error = await provider.ValidateSoundAsync(token, "siren", CancellationToken.None);

        error.Should().NotBeNull().And.NotContain(token);
        handler.Request!.RequestUri!.Query.Should().NotContain("+with").And.NotContain("special=chars&");
        QueryHelpers.ParseQuery(handler.Request.RequestUri.Query)["token"].ToString().Should().Be(token);
        logger.Text.Should().NotContain(token);
    }

    [Fact]
    public async Task RetryHandler_retries_a_5xx_response_and_replays_the_request_content()
    {
        var inner = new ScriptedHandler(
            _ => Status(HttpStatusCode.ServiceUnavailable, "unavailable"),
            _ => Ok("{\"status\":1}"));
        var (client, delays) = RetryClient(inner);
        using var _client = client;

        using var response = await client.PostAsync(
            "https://api.pushover.net/1/users/validate.json",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = "tok", ["message"] = "hello world" }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        inner.Calls.Should().Be(2);
        delays.Should().ContainSingle().Which.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(5));
        inner.Bodies.Should().HaveCount(2).And.OnlyContain(body =>
            body.Contains("token=tok", StringComparison.Ordinal)
            && body.Contains("message=hello+world", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RetryHandler_gives_up_after_three_attempts_on_5xx_with_exponential_backoff()
    {
        var inner = new ScriptedHandler(
            _ => Status(HttpStatusCode.InternalServerError, "{}"),
            _ => Status(HttpStatusCode.InternalServerError, "{}"),
            _ => Status(HttpStatusCode.InternalServerError, "{}"),
            _ => Ok("{\"status\":1}"));
        var (client, delays) = RetryClient(inner);
        using var _client = client;

        using var response = await client.GetAsync("https://api.pushover.net/1/receipts/r.json?token=tok");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        inner.Calls.Should().Be(3);
        delays.Should().HaveCount(2);
        delays.Should().OnlyContain(delay => delay >= TimeSpan.FromSeconds(5));
        delays[1].Should().BeGreaterThan(delays[0]);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task RetryHandler_does_not_retry_4xx_responses(HttpStatusCode statusCode)
    {
        var inner = new ScriptedHandler(_ => Status(statusCode, "{\"status\":0}"));
        var (client, delays) = RetryClient(inner);
        using var _client = client;

        using var response = await client.PostAsync(
            "https://api.pushover.net/1/messages.json",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = "tok" }));

        response.StatusCode.Should().Be(statusCode);
        inner.Calls.Should().Be(1);
        delays.Should().BeEmpty();
    }

    [Fact]
    public async Task RetryHandler_retries_a_transport_exception()
    {
        var inner = new ScriptedHandler(
            _ => throw new HttpRequestException("pushover unreachable"),
            _ => Ok("{\"status\":1}"));
        var (client, delays) = RetryClient(inner);
        using var _client = client;

        using var response = await client.GetAsync("https://api.pushover.net/1/receipts/r.json?token=tok");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        inner.Calls.Should().Be(2);
        delays.Should().ContainSingle().Which.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task RetryHandler_retries_an_io_exception_and_rethrows_when_attempts_are_exhausted()
    {
        var inner = new ScriptedHandler(_ => throw new IOException("connection reset"));
        var (client, delays) = RetryClient(inner);
        using var _client = client;

        var get = () => client.GetAsync("https://api.pushover.net/1/receipts/r.json?token=tok");

        await get.Should().ThrowAsync<IOException>().WithMessage("*connection reset*");
        inner.Calls.Should().Be(3);
        delays.Should().HaveCount(2);
    }

    [Fact]
    public async Task RetryHandler_preserves_cancellation_during_the_retry_delay()
    {
        using var cts = new CancellationTokenSource();
        var inner = new ScriptedHandler(_ => Status(HttpStatusCode.InternalServerError, "{}"));
        var handler = new PushoverRetryHandler(
            delay: (_, token) =>
            {
                cts.Cancel();
                return Task.FromCanceled(token);
            },
            attemptTimeout: null,
            jitter: () => TimeSpan.Zero)
        {
            InnerHandler = inner,
        };
        using var client = new HttpClient(handler);

        var send = () => client.PostAsync(
            "https://api.pushover.net/1/users/validate.json",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = "tok" }),
            cts.Token);

        await send.Should().ThrowAsync<OperationCanceledException>();
        inner.Calls.Should().Be(1);
    }

    [Fact]
    public async Task RetryHandler_does_not_retry_a_message_post_that_gets_a_5xx()
    {
        var inner = new ScriptedHandler(
            _ => Status(HttpStatusCode.BadGateway, "{}"),
            _ => Ok("{\"status\":1,\"receipt\":\"r\"}"));
        var (client, delays) = RetryClient(inner);
        using var _client = client;

        using var response = await client.PostAsync(
            "https://api.pushover.net/1/messages.json",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = "tok", ["message"] = "hello" }));

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        inner.Calls.Should().Be(1);
        delays.Should().BeEmpty();
    }

    [Fact]
    public async Task RetryHandler_does_not_retry_a_message_post_that_fails_in_transport()
    {
        var inner = new ScriptedHandler(_ => throw new HttpRequestException("connection reset"));
        var (client, delays) = RetryClient(inner);
        using var _client = client;

        var send = () => client.PostAsync(
            "https://api.pushover.net/1/messages.json",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = "tok" }));

        await send.Should().ThrowAsync<HttpRequestException>().WithMessage("*connection reset*");
        inner.Calls.Should().Be(1);
        delays.Should().BeEmpty();
    }

    private static Task<bool> CancelAsync(
        PushoverProvider provider, bool byTag, string token, string target, CancellationToken ct) =>
        byTag
            ? provider.CancelByTagAsync(token, target, ct)
            : provider.CancelReceiptAsync(token, target, ct);

    private static AlertPayload Payload(AlertRuleSeverity severity) => new()
    {
        AlertType = AlertConditionType.Threshold,
        RuleName = "Low glucose",
        Severity = severity,
        TenantId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
        GlucoseValue = 62,
        Trend = null,
        TrendRate = -1.5m,
        ReadingTimestamp = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc),
        SubjectName = "Alex",
        ExcursionId = Excursion,
        InstanceId = Guid.Empty,
        ActiveExcursionCount = 1,
    };

    private static HttpResponseMessage Ok(string body) => Status(HttpStatusCode.OK, body);

    private static HttpResponseMessage Status(HttpStatusCode statusCode, string body) =>
        new(statusCode) { Content = new StringContent(body) };

    private static bool IsCancelRequest(HttpRequestMessage request) =>
        request.RequestUri?.AbsolutePath.Contains("/cancel", StringComparison.Ordinal) == true;

    private static (HttpClient Client, List<TimeSpan> Delays) RetryClient(
        HttpMessageHandler inner, TimeSpan? attemptTimeout = null, Func<TimeSpan>? jitter = null)
    {
        var delays = new List<TimeSpan>();
        var handler = new PushoverRetryHandler(
            delay: (duration, _) =>
            {
                delays.Add(duration);
                return Task.CompletedTask;
            },
            attemptTimeout: attemptTimeout,
            jitter: jitter ?? (() => TimeSpan.Zero))
        {
            InnerHandler = inner,
        };
        return (new HttpClient(handler), delays);
    }

    private static (PushoverProvider Provider, RecordingHandler Handler, ISecretEncryptionService Encryption, ListLogger<PushoverProvider> Logger)
        CreateProvider(
            HttpResponseMessage? response = null,
            HttpMessageHandler? handler = null,
            Func<HttpRequestMessage, HttpResponseMessage>? responder = null,
            ListLogger<PushoverProvider>? logger = null)
    {
        var recording = handler as RecordingHandler
            ?? new RecordingHandler(responder ?? (request =>
                IsCancelRequest(request)
                    ? Ok("{\"status\":1}")
                    : response ?? Ok("{\"status\":1}")));
        var encryption = new SecretEncryptionService(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [ServiceNames.ConfigKeys.InstanceKey] = "test-instance-key",
                })
                .Build(),
            NullLogger<SecretEncryptionService>.Instance);
        var log = logger ?? new ListLogger<PushoverProvider>();

        var provider = new PushoverProvider(
            Factory(handler ?? recording), encryption, log);
        return (provider, recording, encryption, log);
    }

    private static IHttpClientFactory Factory(HttpMessageHandler handler)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(PushoverProvider.HttpClientName))
            .Returns(() => new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("https://api.pushover.net/") });
        return factory.Object;
    }

    internal sealed record RecordedRequest(HttpMethod Method, Uri RequestUri, Dictionary<string, string> Form);

    internal sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        private readonly List<RecordedRequest> _requests = [];

        public IReadOnlyList<RecordedRequest> Requests => _requests;

        public RecordedRequest? Request => _requests.LastOrDefault();

        public Dictionary<string, string> Form => Request?.Form ?? [];

        public RecordedRequest? MessageRequest => _requests.LastOrDefault(request =>
            request.RequestUri.AbsolutePath.EndsWith("/messages.json", StringComparison.Ordinal));

        public Dictionary<string, string> MessageForm => MessageRequest?.Form ?? [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var form = new Dictionary<string, string>();
            if (request.Content is not null)
            {
                var body = await request.Content.ReadAsStringAsync(cancellationToken);
                foreach (var (key, value) in QueryHelpers.ParseQuery(body))
                {
                    form[key] = value.ToString();
                }
            }

            _requests.Add(new RecordedRequest(request.Method, request.RequestUri!, form));
            return responder(request);
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("pushover unreachable");
    }

    private sealed class ScriptedHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] steps) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => _calls;

        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _calls);
            if (request.Content is not null)
            {
                Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            }

            var step = steps[Math.Min(call - 1, steps.Length - 1)];
            return step(request);
        }
    }
}
