using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Shared.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// A pushover channel is accepted only with an application token, a destination shaped like a
/// Pushover user key, metadata whose options Pushover can use, and credentials that Pushover's
/// validate API accepts, so a saved channel never silently fails to deliver.
/// </summary>
[Trait("Category", "Unit")]
public class PushoverChannelValidationTests
{
    private const string ValidToken = "apptoken0000000000000000000001";
    private const string UserKey = "userkey00000000000000000000001";

    [Fact]
    public async Task A_pushover_channel_with_a_user_key_and_documented_options_is_accepted()
    {
        var handler = new RecordingHandler(request =>
            IsSoundsRequest(request) ? Ok("{\"status\":1,\"sounds\":{\"siren\":\"Siren\"}}") : Ok());
        var error = await ValidateAsync(Channel(
            UserKey, new { device = "iphone,tray", priority = 2, sound = "siren", retry = 60, expire = 1800 }), handler);

        error.Should().BeNull();
        // Pushover's validate API takes one device, so each device the channel names is validated
        // in its own call before the sound is checked.
        handler.Requests.Should().HaveCount(3);
        handler.Requests[0].Method.Should().Be(HttpMethod.Post);
        handler.Requests[0].RequestUri.AbsoluteUri.Should().Be("https://api.pushover.net/1/users/validate.json");
        handler.Requests[0].Form["token"].Should().Be(ValidToken);
        handler.Requests[0].Form["user"].Should().Be(UserKey);
        handler.Requests[0].Form["device"].Should().Be("iphone");
        handler.Requests[1].Form["device"].Should().Be("tray");
        handler.Requests[2].Method.Should().Be(HttpMethod.Get);
        handler.Requests[2].RequestUri.AbsolutePath.Should().Be("/1/sounds.json");
        QueryHelpers.ParseQuery(handler.Requests[2].RequestUri.Query)["token"].ToString().Should().Be(ValidToken);
    }

    [Fact]
    public async Task A_pushover_channel_whose_sound_is_listed_by_pushover_is_accepted()
    {
        var handler = new RecordingHandler(request =>
            IsSoundsRequest(request) ? Ok("{\"status\":1,\"sounds\":{\"siren\":\"Siren\"}}") : Ok());

        var error = await ValidateAsync(Channel(UserKey, new { sound = "siren" }), handler);

        error.Should().BeNull();
        handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_pushover_channel_with_a_custom_uploaded_sound_is_accepted()
    {
        var handler = new RecordingHandler(request =>
            IsSoundsRequest(request) ? Ok("{\"status\":1,\"sounds\":{\"my_alarm\":\"My alarm\"}}") : Ok());

        var error = await ValidateAsync(Channel(UserKey, new { sound = "my_alarm" }), handler);

        error.Should().BeNull();
        handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_pushover_channel_naming_an_unknown_sound_is_rejected_with_the_sound_name()
    {
        var handler = new RecordingHandler(request =>
            IsSoundsRequest(request) ? Ok("{\"status\":1,\"sounds\":{\"siren\":\"Siren\"}}") : Ok());

        var error = await ValidateAsync(Channel(UserKey, new { sound = "sirenn" }), handler);

        error.Should().Contain("sirenn").And.Contain("no sound named");
        handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_pushover_channel_without_a_sound_does_not_call_the_sounds_api()
    {
        var handler = new RecordingHandler(_ => Ok());

        var error = await ValidateAsync(Channel(UserKey, new { device = "iphone" }), handler);

        error.Should().BeNull();
        handler.Requests.Should().ContainSingle();
        handler.Requests.Select(r => r.RequestUri.AbsolutePath).Should().NotContain("/1/sounds.json");
    }

    [Fact]
    public async Task A_pushover_channel_with_an_empty_sound_does_not_call_the_sounds_api()
    {
        var handler = new RecordingHandler(_ => Ok());

        var error = await ValidateAsync(Channel(UserKey, new { sound = "" }), handler);

        error.Should().BeNull();
        handler.Requests.Should().ContainSingle();
        handler.Requests.Select(r => r.RequestUri.AbsolutePath).Should().NotContain("/1/sounds.json");
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{\"status\":0,\"errors\":[\"temporary failure\"]}")]
    [InlineData(HttpStatusCode.BadRequest, "{\"status\":0,\"errors\":[\"application token is invalid\"]}")]
    public async Task When_the_sounds_api_fails_the_channel_is_rejected_with_a_readable_error(
        HttpStatusCode status, string body)
    {
        var handler = new RecordingHandler(request =>
            IsSoundsRequest(request) ? Status(status, body) : Ok());

        var error = await ValidateAsync(Channel(UserKey, new { sound = "siren" }), handler);

        error.Should().Contain("sound").And.Contain("siren");
        handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task When_the_sounds_api_cannot_be_reached_the_channel_is_rejected_without_throwing()
    {
        var handler = new RecordingHandler(request =>
            IsSoundsRequest(request) ? throw new HttpRequestException("pushover unreachable") : Ok());

        var error = await ValidateAsync(Channel(UserKey, new { sound = "siren" }), handler);

        error.Should().Contain("could not verify the sound name right now").And.Contain("try again");
        handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task Editing_a_pushover_channel_with_a_stored_token_validates_its_sound_with_that_token()
    {
        var encryption = CreateEncryption();
        var stored = new[]
        {
            new AlertRuleChannelSnapshot(
                Guid.NewGuid(), Guid.NewGuid(), ChannelType.Pushover, UserKey, null, 0,
                Metadata: null, Secret: encryption.Encrypt(ValidToken)),
        };
        var handler = new RecordingHandler(request =>
            IsSoundsRequest(request) ? Ok("{\"status\":1,\"sounds\":{\"siren\":\"Siren\"}}") : Ok());

        var error = await ValidateAsync(
            Channel(UserKey, new { sound = "siren" }, secret: null), handler, stored, encryption);

        error.Should().BeNull();
        handler.Requests.Should().HaveCount(2);
        QueryHelpers.ParseQuery(handler.Requests[1].RequestUri.Query)["token"].ToString().Should().Be(ValidToken);
    }

    [Fact]
    public async Task A_pushover_channel_without_options_is_accepted()
    {
        var handler = new RecordingHandler(_ => Ok());

        var error = await ValidateAsync(Channel(UserKey, null), handler);

        error.Should().BeNull();
        handler.Requests.Should().ContainSingle();
        handler.Requests[0].RequestUri.AbsoluteUri.Should().Be("https://api.pushover.net/1/users/validate.json");
        handler.Requests[0].Form["token"].Should().Be(ValidToken);
        handler.Requests[0].Form["user"].Should().Be(UserKey);
        handler.Requests[0].Form.Should().NotContainKey("device");
    }

    [Fact]
    public async Task A_pushover_channel_validates_credentials_with_its_device_when_it_names_one()
    {
        var handler = new RecordingHandler(_ => Ok());

        var error = await ValidateAsync(Channel(UserKey, new { device = "iphone" }), handler);

        error.Should().BeNull();
        handler.Requests.Should().ContainSingle();
        handler.Requests[0].Form["device"].Should().Be("iphone");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_pushover_channel_without_an_application_token_is_rejected(string? secret)
    {
        var handler = new RecordingHandler(_ => Ok());

        var error = await ValidateAsync(Channel(UserKey, null, secret), handler);

        error.Should().Contain("needs an application token");
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("too-short")]
    [InlineData("apptoken0000000000000000000000!")]
    [InlineData("apptoken00000000000000000000001")]
    public async Task An_application_token_that_is_not_30_letters_or_digits_is_rejected(string token)
    {
        var handler = new RecordingHandler(_ => Ok());

        var error = await ValidateAsync(Channel(UserKey, null, token), handler);

        error.Should().Contain("application token must be 30 letters or digits");
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("too-short")]
    [InlineData("userkey0000000000000000000000!")]
    [InlineData("userkey000000000000000000000011")]
    public async Task A_destination_that_is_not_a_user_key_is_rejected(string destination)
    {
        var error = await ValidateAsync(Channel(destination, null));

        error.Should().Contain("must be a Pushover user key (30 letters or digits)");
    }

    [Fact]
    public async Task A_pushover_channel_without_a_destination_is_rejected()
    {
        var error = await ValidateAsync(Channel("", null));

        error.Should().Contain("requires a destination");
    }

    [Theory]
    [InlineData("{\"priority\":3}", "priority must be between -2 and 2")]
    [InlineData("{\"priority\":2,\"sound\":\"vibrate\"}", "cannot be used with emergency priority (2)")]
    [InlineData("{\"priority\":2,\"sound\":\"none\"}", "cannot be used with emergency priority (2)")]
    [InlineData("{\"retry\":29}", "retry must be at least 30 seconds")]
    [InlineData("{\"expire\":10801}", "expire must be between 1 and 10800 seconds")]
    [InlineData("{\"device\":\"a device name that is far too long\"}", "device must be at most 25 characters")]
    public async Task Metadata_whose_options_pushover_cannot_use_is_rejected(string metadataJson, string expected)
    {
        var handler = new RecordingHandler(_ => Ok());
        var channel = Channel(UserKey, null);
        channel.Metadata = System.Text.Json.JsonSerializer.Deserialize<object>(metadataJson);

        var error = await ValidateAsync(channel, handler);

        error.Should().Contain(expected);
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Metadata_that_is_not_a_json_object_is_rejected()
    {
        var error = await ValidateAsync(Channel(UserKey, new[] { 1, 2 }));

        error.Should().Contain("metadata must be a JSON object");
    }

    [Fact]
    public async Task A_critical_rules_silent_sound_is_refused_where_the_editor_leaves_the_priority_to_the_severity()
    {
        // Without an explicit priority the send of a critical rule goes at emergency priority and
        // would refuse the sound every time; the save refuses it too, so the channel never stores
        // as one that cannot deliver.
        var handler = new RecordingHandler(_ => Ok());
        var error = await ValidateAsync(Channel(UserKey, new { sound = "none" }), handler, severity: AlertRuleSeverity.Critical);

        error.Should().Contain("cannot be used with emergency priority (2)");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_critical_rules_silent_sound_is_stored_when_the_channel_pins_a_lower_priority()
    {
        var handler = new RecordingHandler(request =>
            IsSoundsRequest(request) ? Ok("{\"status\":1,\"sounds\":{\"none\":\"None\"}}") : Ok());

        var error = await ValidateAsync(
            Channel(UserKey, new { priority = 0, sound = "none" }), handler, severity: AlertRuleSeverity.Critical);

        error.Should().BeNull();
    }

    [Fact]
    public async Task A_non_critical_rules_silent_sound_is_stored()
    {
        var handler = new RecordingHandler(request =>
            IsSoundsRequest(request) ? Ok("{\"status\":1,\"sounds\":{\"none\":\"None\"}}") : Ok());

        var error = await ValidateAsync(
            Channel(UserKey, new { sound = "none" }), handler, severity: AlertRuleSeverity.Warning);

        error.Should().BeNull();
    }

    [Fact]
    public async Task A_device_pushover_refuses_is_reported_with_its_name()
    {
        var calls = 0;
        var handler = new RecordingHandler(_ => ++calls == 1
            ? Ok()
            : Status(HttpStatusCode.BadRequest, "{\"status\":0,\"errors\":[\"device tray is not recognized by Pushover\"]}"));

        var error = await ValidateAsync(Channel(UserKey, new { device = "iphone,tray" }), handler);

        error.Should().Contain("device tray is not recognized by Pushover");
        handler.Requests.Should().HaveCount(2);
        handler.Requests[0].Form["device"].Should().Be("iphone");
        handler.Requests[1].Form["device"].Should().Be("tray");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "{\"status\":0,\"errors\":[\"user identifier is invalid\"]}", "user identifier is invalid")]
    [InlineData(HttpStatusCode.OK, "{\"status\":0,\"error\":\"user is not valid\"}", "user is not valid")]
    public async Task When_pushover_rejects_the_credentials_the_channel_is_rejected(
        HttpStatusCode status, string body, string expectedReason)
    {
        var handler = new RecordingHandler(_ => Status(status, body));

        var error = await ValidateAsync(Channel(UserKey, null), handler);

        error.Should().Contain("Pushover rejected the channel").And.Contain(UserKey).And.Contain(expectedReason);
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task When_pushover_cannot_be_reached_the_channel_is_rejected_without_throwing()
    {
        var handler = new RecordingHandler(_ => throw new HttpRequestException("pushover unreachable"));

        var error = await ValidateAsync(Channel(UserKey, null), handler);

        error.Should().Contain("Pushover could not verify the channel's token and user key right now")
            .And.Contain("try again");
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task When_pushover_answers_a_server_error_the_channel_is_rejected_without_throwing()
    {
        var handler = new RecordingHandler(_ => Status(
            HttpStatusCode.InternalServerError, "{\"status\":0,\"errors\":[\"temporary failure\"]}"));

        var error = await ValidateAsync(Channel(UserKey, null), handler);

        error.Should().Contain("Pushover could not verify the channel's token and user key right now")
            .And.Contain("try again");
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task Editing_a_pushover_channel_without_resending_its_token_uses_the_stored_secret()
    {
        var encryption = CreateEncryption();
        var stored = new[]
        {
            new AlertRuleChannelSnapshot(
                Guid.NewGuid(), Guid.NewGuid(), ChannelType.Pushover, UserKey, null, 0,
                Metadata: null, Secret: encryption.Encrypt(ValidToken)),
        };
        var handler = new RecordingHandler(_ => Ok());

        var error = await ValidateAsync(Channel(UserKey, null, secret: null), handler, stored, encryption);

        error.Should().BeNull();
        handler.Requests.Should().ContainSingle();
        handler.Requests[0].Form["token"].Should().Be(ValidToken);
        handler.Requests[0].Form["user"].Should().Be(UserKey);
    }

    [Fact]
    public async Task A_new_pushover_channel_without_a_token_is_not_helped_by_another_destinations_stored_secret()
    {
        var encryption = CreateEncryption();
        var otherUserKey = "userkey00000000000000000000002";
        var stored = new[]
        {
            new AlertRuleChannelSnapshot(
                Guid.NewGuid(), Guid.NewGuid(), ChannelType.Pushover, otherUserKey, null, 0,
                Metadata: null, Secret: encryption.Encrypt(ValidToken)),
        };
        var handler = new RecordingHandler(_ => Ok());

        var error = await ValidateAsync(Channel(UserKey, null, secret: null), handler, stored, encryption);

        error.Should().Contain("needs an application token");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_stored_token_that_cannot_be_decrypted_is_rejected_with_a_clear_error()
    {
        var storedEncryption = CreateEncryption();
        var currentEncryption = new SecretEncryptionService(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [ServiceNames.ConfigKeys.InstanceKey] = "a-different-instance-key",
                })
                .Build(),
            NullLogger<SecretEncryptionService>.Instance);
        var stored = new[]
        {
            new AlertRuleChannelSnapshot(
                Guid.NewGuid(), Guid.NewGuid(), ChannelType.Pushover, UserKey, null, 0,
                Metadata: null, Secret: storedEncryption.Encrypt(ValidToken)),
        };
        var handler = new RecordingHandler(_ => Ok());

        var error = await ValidateAsync(Channel(UserKey, null, secret: null), handler, stored, currentEncryption);

        error.Should().Contain("stored Pushover application token could not be read");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_non_pushover_channel_makes_no_pushover_request()
    {
        var handler = new RecordingHandler(_ => Ok());
        var channel = new CreateAlertRuleChannelRequest
        {
            ChannelType = ChannelType.Webhook,
            Destination = "https://example.com/hook",
            Secret = "signing-secret",
        };

        var error = await ValidateAsync(channel, handler);

        error.Should().BeNull();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Two_pushover_channels_to_one_user_key_are_rejected()
    {
        // Two channels to one destination would save, then lose their stored tokens on the next
        // edit: the repository retains a secret only when one stored channel holds the pair, and
        // randomized encryption makes even the same token two ciphertexts it cannot match.
        var handler = new RecordingHandler(_ => Ok());
        await using var db = TestDbContextFactory.CreateInMemoryContext($"pushover_channel_{Guid.NewGuid()}");
        db.TenantId = Guid.CreateVersion7();
        var encryption = CreateEncryption();
        var provider = new PushoverProvider(Factory(handler), encryption, NullLogger<PushoverProvider>.Instance);
        var writer = new AlertRuleChannelWriter(encryption, provider);

        var error = await writer.ResolveAndValidateAsync(
            [Channel(UserKey, null), Channel(UserKey, null)],
            AlertRuleChannelWriter.NoStoredRecipients,
            db,
            Mock.Of<ITenantMembershipRepository>(),
            subjectId: null,
            DateTime.UtcNow,
            CancellationToken.None);

        error.Should().Contain("Only one").And.Contain("pushover").And.Contain(UserKey);
    }

    private static CreateAlertRuleChannelRequest Channel(
        string destination, object? metadata, string? secret = ValidToken) => new()
    {
        ChannelType = ChannelType.Pushover,
        Destination = destination,
        Metadata = metadata,
        Secret = secret,
    };

    private static async Task<string?> ValidateAsync(
        CreateAlertRuleChannelRequest channel,
        RecordingHandler? handler = null,
        IReadOnlyList<AlertRuleChannelSnapshot>? storedChannels = null,
        ISecretEncryptionService? encryption = null,
        AlertRuleSeverity? severity = null)
    {
        encryption ??= CreateEncryption();
        handler ??= new RecordingHandler(_ => Ok());
        var provider = new PushoverProvider(Factory(handler), encryption, NullLogger<PushoverProvider>.Instance);
        await using var db = TestDbContextFactory.CreateInMemoryContext($"pushover_channel_{Guid.NewGuid()}");
        db.TenantId = Guid.CreateVersion7();
        return await new AlertRuleChannelWriter(encryption, provider).ResolveAndValidateAsync(
            [channel],
            AlertRuleChannelWriter.NoStoredRecipients,
            db,
            Mock.Of<ITenantMembershipRepository>(),
            subjectId: null,
            DateTime.UtcNow,
            CancellationToken.None,
            storedChannels,
            severity);
    }

    private static ISecretEncryptionService CreateEncryption() => new SecretEncryptionService(
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [ServiceNames.ConfigKeys.InstanceKey] = "test-instance-key",
            })
            .Build(),
        NullLogger<SecretEncryptionService>.Instance);

    private static IHttpClientFactory Factory(HttpMessageHandler handler)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(PushoverProvider.HttpClientName))
            .Returns(() => new HttpClient(handler, disposeHandler: false)
            {
                BaseAddress = new Uri("https://api.pushover.net/"),
            });
        return factory.Object;
    }

    private static bool IsSoundsRequest(HttpRequestMessage request) =>
        request.RequestUri?.AbsolutePath.EndsWith("/sounds.json", StringComparison.Ordinal) == true;

    private static HttpResponseMessage Ok(string body = "{\"status\":1}") =>
        Status(HttpStatusCode.OK, body);

    private static HttpResponseMessage Status(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body) };

    private sealed record RecordedRequest(HttpMethod Method, Uri RequestUri, Dictionary<string, string> Form);

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        private readonly List<RecordedRequest> _requests = [];

        public IReadOnlyList<RecordedRequest> Requests => _requests;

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
}
