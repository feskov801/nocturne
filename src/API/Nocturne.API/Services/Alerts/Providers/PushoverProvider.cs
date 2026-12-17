using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts.Providers;

/// <summary>
/// Delivers alert payloads to Pushover as a form-encoded POST to its message API
/// (https://pushover.net/api). The channel's destination is the user's Pushover user key, and the
/// application token is the channel's secret, encrypted like every other channel secret. Priority
/// follows the payload's severity unless the channel's metadata names one explicitly; emergency
/// priority carries retry and expire from the metadata, with defaults when they are absent, tags
/// the message with the excursion so a newer send can cancel older retries, and returns the
/// receipt Pushover returns, which is stored on the delivery as its platform message id and which
/// <see cref="PushoverReceiptJob"/> polls for the acknowledgement.
/// </summary>
/// <remarks>
/// A Pushover answer of <c>status</c> other than 1 (a refused input, an invalid token or user key,
/// an exhausted monthly quota) throws, so the delivery records why it failed and a resend of the
/// same request is not attempted blindly: Pushover replies that repeating a refused request never
/// works. Transport failures propagate as <see cref="HttpRequestException"/>, which the dispatch
/// also records on the delivery.
/// </remarks>
internal sealed partial class PushoverProvider(
    IHttpClientFactory httpClientFactory,
    ISecretEncryptionService encryption,
    ILogger<PushoverProvider> logger)
{
    public const string HttpClientName = "Pushover";

    /// <summary>Pushover requires at least 30 seconds between emergency retries.</summary>
    internal const int RetryMin = 30;

    /// <summary>Pushover stops retrying an unacknowledged emergency message after at most 3 hours.</summary>
    internal const int ExpireMax = 10_800;

    internal const int DefaultRetry = 60;

    internal const int DefaultExpire = 1_800;

    internal const int DeviceMaxChars = 25;

    /// <summary>
    /// The most devices one channel may name. Each is validated with its own Pushover call at
    /// save, so an unbounded list would hang the save for minutes against a degraded Pushover.
    /// </summary>
    internal const int DeviceMaxCount = 10;

    internal const int TitleMaxChars = 250;

    internal const int MessageMaxChars = 1024;

    /// <summary>Pushover sound names are built-in names or uploaded custom sounds with this character set.</summary>
    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex SoundNamePattern();

    /// <summary>Sounds Pushover refuses for an emergency-priority message because they cannot alert.</summary>
    private static readonly IReadOnlySet<string> SilentEmergencySounds =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "vibrate", "none" };

    /// <summary>The wire name of the channel type this provider delivers.</summary>
    private static readonly string ChannelName = EnumWireNames<ChannelType>.Of(ChannelType.Pushover);

    /// <summary>
    /// The Pushover tag that identifies emergency messages belonging to one excursion, so a newer
    /// send can cancel the retries of earlier ones via <c>cancel_by_tag</c>, and so closing or
    /// acknowledging the excursion stops every message it started.
    /// </summary>
    internal static string TagFor(Guid excursionId) => $"nocturne-{excursionId:N}";

    /// <summary>
    /// The per-destination tag one send carries alongside the excursion's: cancelling by it stops
    /// only this destination's earlier messages for the excursion, so a channel sharing its
    /// application token with another destination cannot stop the other's ringing message
    /// (<c>cancel_by_tag</c> cancels every active message of the token carrying the tag, whatever
    /// user key they went to).
    /// </summary>
    internal static string TagFor(Guid excursionId, string destination) =>
        $"{TagFor(excursionId)}-{DestinationShard(destination)}";

    /// <summary>Enough hex of the destination's SHA-256 to tell two user keys' tags apart.</summary>
    internal static string DestinationShard(string destination) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(destination)))[..8].ToLowerInvariant();

    /// <summary>
    /// Reads a channel's metadata: an optional device to send to instead of every device, an
    /// explicit priority overriding the severity's, a sound overriding the user's default tone,
    /// and the emergency retry and expire. Null when the channel names none.
    /// </summary>
    /// <exception cref="InvalidOperationException">When the metadata cannot be read.</exception>
    public static PushoverDeliveryOptions? ParseMetadata(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            if (document.RootElement is not { ValueKind: JsonValueKind.Object } root)
            {
                throw new InvalidOperationException($"A {ChannelName} channel's metadata must be a JSON object.");
            }

            string? device = OptionalString(root, "device");
            string? sound = OptionalString(root, "sound");
            int? priority = OptionalInt(root, "priority");
            int? retry = OptionalInt(root, "retry");
            int? expire = OptionalInt(root, "expire");
            return new PushoverDeliveryOptions(device, priority, sound, retry, expire);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"A {ChannelName} channel's metadata could not be read: {ex.Message}", ex);
        }
    }

    /// <summary>Why the channel's metadata cannot be used, or null when it is usable.</summary>
    public static string? ValidateMetadata(string? metadataJson) =>
        ValidateMetadata(metadataJson, severity: null);

    /// <summary>
    /// Why the channel's metadata cannot be used, or null when it is usable, taking the rule's
    /// severity into account: a critical rule sends emergency priority unless the metadata names
    /// one explicitly, so a silent sound that only an emergency send refuses is refused here too,
    /// where the editor's "by the rule's severity" default would otherwise save a channel that
    /// never delivers.
    /// </summary>
    public static string? ValidateMetadata(string? metadataJson, AlertRuleSeverity? severity)
    {
        var shapeError = ValidateMetadataShape(metadataJson);
        if (shapeError is not null)
        {
            return shapeError;
        }

        PushoverDeliveryOptions? options;
        try
        {
            options = ParseMetadata(metadataJson);
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }

        var effectivePriority = options?.Priority ?? (severity == AlertRuleSeverity.Critical ? 2 : null);
        return ValidateOptions(options, effectivePriority);
    }

    /// <summary>
    /// The keys and value kinds a saved channel's metadata may carry: only the five keys a send
    /// reads, with whole numbers for the numeric ones. Anything else is a typo a save would
    /// otherwise accept and a send would then silently ignore — a misspelled <c>device</c> or a
    /// fractional <c>priority</c> would save fine and send to every device at the wrong priority.
    /// Null and absent values are fine: they mean "not set".
    /// </summary>
    private static string? ValidateMetadataShape(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson))
        {
            return null;
        }

        System.Text.Json.JsonDocument document;
        try
        {
            document = System.Text.Json.JsonDocument.Parse(metadataJson);
        }
        catch (System.Text.Json.JsonException)
        {
            return null; // ParseMetadata reports this as its own readable error.
        }

        using (document)
        {
            if (document.RootElement is not { ValueKind: System.Text.Json.JsonValueKind.Object } root)
            {
                return null; // ParseMetadata reports this too.
            }

            foreach (var property in root.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "device" or "sound":
                        if (property.Value.ValueKind is not (System.Text.Json.JsonValueKind.String
                            or System.Text.Json.JsonValueKind.Null))
                        {
                            return $"A {ChannelName} channel's {property.Name} must be a string; got {property.Value.ValueKind}.";
                        }
                        break;
                    case "priority" or "retry" or "expire":
                        if (property.Value.ValueKind is System.Text.Json.JsonValueKind.Number
                            && property.Value.TryGetInt32(out _))
                        {
                            break;
                        }
                        if (property.Value.ValueKind is System.Text.Json.JsonValueKind.Null)
                        {
                            break;
                        }
                        return property.Value.ValueKind == System.Text.Json.JsonValueKind.Number
                            ? $"A {ChannelName} channel's {property.Name} must be a whole number; got {property.Value.GetRawText()}."
                            : $"A {ChannelName} channel's {property.Name} must be a whole number; got {property.Value.ValueKind}.";
                    default:
                        return $"A {ChannelName} channel's metadata has an unknown key '{property.Name}'; "
                            + "only device, sound, priority, retry and expire are read.";
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The priority a send goes out at: the channel's explicit one, or the severity's — emergency
    /// for a critical rule, high for a warning, normal for the rest.
    /// </summary>
    public static int PriorityFor(AlertPayload payload, PushoverDeliveryOptions? options) =>
        options?.Priority ?? payload.Severity switch
        {
            AlertRuleSeverity.Critical => 2,
            AlertRuleSeverity.Warning => 1,
            _ => 0,
        };

    /// <summary>
    /// Sends the payload as a Pushover message to the destination user key.
    /// </summary>
    /// <param name="destination">The Pushover user (or group) key the message goes to.</param>
    /// <param name="encryptedToken">The channel's application token as ciphertext.</param>
    /// <param name="metadataJson">The channel's metadata as JSON, or null when it names none.</param>
    /// <param name="payload">The alert payload rendered into a title and message.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// The receipt Pushover issued for an emergency-priority send, which
    /// <see cref="PushoverReceiptJob"/> polls, or null for every other priority.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the token is missing or undecryptable, the metadata cannot be read or is
    /// invalid, or Pushover answered that it refuses the message.
    /// </exception>
    public async Task<string?> SendAsync(
        string destination, string? encryptedToken, string? metadataJson, AlertPayload payload, CancellationToken ct)
    {
        var token = DecryptToken(encryptedToken);
        var options = ParseMetadata(metadataJson);
        var priority = PriorityFor(payload, options);
        if (ValidateOptions(options, priority) is { } invalid)
        {
            throw new InvalidOperationException(invalid);
        }

        var tag = TagFor(payload.ExcursionId);
        var destinationTag = TagFor(payload.ExcursionId, destination);
        var form = new Dictionary<string, string>
        {
            ["token"] = token,
            ["user"] = destination,
            ["title"] = Title(payload),
            ["message"] = Message(payload),
            ["priority"] = priority.ToString(CultureInfo.InvariantCulture),
            ["timestamp"] = new DateTimeOffset(payload.ReadingTimestamp, TimeSpan.Zero)
                .ToUnixTimeSeconds()
                .ToString(CultureInfo.InvariantCulture),
        };
        if (options?.Device is { } device)
        {
            // The device list is validated trimmed and split, so it is sent that way too: Pushover
            // device names carry no spaces, and a raw " droid " or "droid, other" would not match
            // the devices the save checked.
            var devices = device.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (devices.Length > 0)
            {
                form["device"] = string.Join(",", devices);
            }
        }
        if (!string.IsNullOrEmpty(options?.Sound))
        {
            form["sound"] = options.Sound;
        }
        if (priority == 2)
        {
            form["retry"] = (options?.Retry ?? DefaultRetry).ToString(CultureInfo.InvariantCulture);
            form["expire"] = (options?.Expire ?? DefaultExpire).ToString(CultureInfo.InvariantCulture);
            // Both tags: the excursion's, which a close or acknowledgement cancels for every
            // destination at once, and this send's own, which only its pre-send cancellation uses.
            form["tags"] = $"{tag},{destinationTag}";
        }

        var client = httpClientFactory.CreateClient(HttpClientName);
        if (priority == 2)
        {
            // Best-effort: stop this destination's older emergency messages for this excursion
            // from retrying in parallel with the new one, by the per-destination tag so a channel
            // sharing the token with another destination leaves that one ringing. A failed
            // cancellation is logged inside the call and must not prevent this message from
            // being sent.
            try
            {
                await CancelByTagAsync(token, destinationTag, ct);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                logger.LogWarning(
                    ex, "Pushover pre-send cancellation by tag failed for instance {InstanceId}", payload.InstanceId);
            }
        }

        using var response = await client.PostAsync("1/messages.json", new FormUrlEncodedContent(form), ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        var (status, reason, receipt) = ReadMessageResponse(body);
        if (status == 1)
        {
            logger.LogDebug(
                "Pushover message sent for instance {InstanceId} at priority {Priority}{Receipt}",
                payload.InstanceId, priority, receipt is null ? "" : $" with receipt {receipt.Length} characters");
            return receipt;
        }

        throw new HttpRequestException(
            $"Pushover refused the message for instance {payload.InstanceId} "
            + $"{(int)response.StatusCode}: {reason ?? "no reason given"}",
            inner: null,
            response.StatusCode);
    }

    /// <summary>
    /// Asks Pushover's receipts API whether the message a send received its receipt for has been
    /// acknowledged or has expired. Null when the answer cannot be read, so the caller waits for a
    /// later run rather than acting on an unreadable answer.
    /// </summary>
    public async Task<PushoverReceiptStatus?> GetReceiptAsync(string token, string receipt, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.GetAsync(
            $"1/receipts/{Uri.EscapeDataString(receipt)}.json?token={Uri.EscapeDataString(token)}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            logger.LogInformation("Pushover has no receipt {Receipt}; it may have expired", receipt);
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "Pushover receipts API answered {StatusCode} for receipt {Receipt}", (int)response.StatusCode, receipt);
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                logger.LogWarning("Pushover receipts API answered a body that is not a JSON object");
                return null;
            }

            var status = StatusIn(root);
            if (status != 1)
            {
                logger.LogError(
                    "Pushover receipts API refused receipt {Receipt} with status {Status}: {Reason}",
                    receipt, status, ErrorText(root) ?? "no reason given");
                return null;
            }

            return new PushoverReceiptStatus(
                IsOne(root, "acknowledged"),
                IsOne(root, "expired"),
                UnixTime(root, "last_delivered_at"));
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Pushover receipts API answered a body that is not readable JSON");
            return null;
        }
    }

    /// <summary>
    /// Cancels the remaining emergency retries for a receipt. Returns true when Pushover accepted
    /// the cancellation or the receipt is already gone (404), and false when the request failed in
    /// a way a later run may retry.
    /// </summary>
    public async Task<bool> CancelReceiptAsync(string token, string receipt, CancellationToken ct) =>
        await CancelAsync(
            $"1/receipts/{Uri.EscapeDataString(receipt)}/cancel.json", token, $"receipt {receipt}", ct);

    /// <summary>
    /// Cancels the remaining emergency retries of one message this channel sent, by the receipt its
    /// send received. The application token is the channel's secret as ciphertext, decrypted like a
    /// send's. Used where no excursion row carries the message's tag — a rule-editor preview sends
    /// without persisting deliveries — so the cancellation cannot go by tag.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the token is missing or undecryptable.
    /// </exception>
    public async Task<bool> CancelEmergencyMessageAsync(string? encryptedToken, string receipt, CancellationToken ct)
    {
        var token = DecryptToken(encryptedToken);
        return await CancelReceiptAsync(token, receipt, ct);
    }

    /// <summary>
    /// Cancels the remaining emergency retries for every active message carrying the tag. Returns
    /// true when Pushover accepted the cancellation or nothing matched (404), and false when the
    /// request failed in a way a later run may retry.
    /// </summary>
    public async Task<bool> CancelByTagAsync(string token, string tag, CancellationToken ct) =>
        await CancelAsync(
            $"1/receipts/cancel_by_tag/{Uri.EscapeDataString(tag)}.json", token, $"tag {tag}", ct);

    /// <summary>
    /// Validates the user (or group) key and optional device with Pushover's validation API
    /// (https://pushover.net/api#validate). Returns null when Pushover accepted the credentials, or
    /// a readable error when it rejected them.
    /// </summary>
    /// <exception cref="HttpRequestException">
    /// Thrown when Pushover could not be reached or answered with a 5xx response, after the HTTP
    /// client's retry handler gave up.
    /// </exception>
    public async Task<string?> ValidateCredentialsAsync(
        string token, string userKey, string? device, CancellationToken ct)
    {
        var form = new Dictionary<string, string>
        {
            ["token"] = token,
            ["user"] = userKey,
        };
        if (!string.IsNullOrWhiteSpace(device))
        {
            form["device"] = device;
        }

        var client = httpClientFactory.CreateClient(HttpClientName);
        HttpResponseMessage response;
        try
        {
            response = await client.PostAsync("1/users/validate.json", new FormUrlEncodedContent(form), ct);
        }
        catch (IOException ex)
        {
            throw new HttpRequestException("Pushover credential validation could not reach the API", ex);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            var (status, reason) = ReadStatusAndReason(body);
            if ((int)response.StatusCode >= 500)
            {
                throw new HttpRequestException(
                    $"Pushover credential validation failed with HTTP {(int)response.StatusCode}: "
                    + $"{reason ?? "no reason given"}",
                    inner: null,
                    response.StatusCode);
            }

            if (response.IsSuccessStatusCode && status == 1)
            {
                return null;
            }

            if (reason is not null)
            {
                return reason;
            }

            return response.IsSuccessStatusCode
                ? $"Pushover did not accept the credentials (status {status})."
                : $"Pushover rejected the credentials with HTTP {(int)response.StatusCode}.";
        }
    }

    /// <summary>
    /// Checks that the sound name exists in Pushover's sounds API (https://pushover.net/api#sounds)
    /// for the account owning the application. Returns null when Pushover lists the sound, or a
    /// readable error when the name is unknown, Pushover rejected the request, or the answer could
    /// not be read. Never logs or returns the token.
    /// </summary>
    public async Task<string?> ValidateSoundAsync(string token, string sound, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient(HttpClientName);
        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get, $"1/sounds.json?token={Uri.EscapeDataString(token)}");
            response = await client.SendAsync(request, ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogWarning(
                "Pushover sounds API could not be reached while checking sound '{Sound}' ({ErrorType})",
                sound, ex.GetType().Name);
            return SoundVerificationUnavailable;
        }

        using (response)
        {
            string body;
            try
            {
                body = await response.Content.ReadAsStringAsync(ct);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                logger.LogWarning(
                    "Pushover sounds API answered a body that could not be read while checking sound '{Sound}' ({ErrorType})",
                    sound, ex.GetType().Name);
                return SoundVerificationUnavailable;
            }

            if ((int)response.StatusCode >= 500)
            {
                logger.LogWarning(
                    "Pushover sounds API failed with HTTP {StatusCode} while checking sound '{Sound}'",
                    (int)response.StatusCode, sound);
                return SoundVerificationUnavailable;
            }

            if (!response.IsSuccessStatusCode)
            {
                var (_, reason) = ReadStatusAndReason(body);
                logger.LogWarning(
                    "Pushover sounds API rejected sound '{Sound}' with HTTP {StatusCode}: {Reason}",
                    sound, (int)response.StatusCode, reason ?? "no reason given");
                return reason ?? $"Pushover rejected the sound check with HTTP {(int)response.StatusCode}.";
            }

            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    logger.LogWarning("Pushover sounds API answered a body that is not a JSON object");
                    return SoundVerificationUnavailable;
                }

                var status = StatusIn(root);
                if (status != 1)
                {
                    var reason = ErrorText(root) ?? $"Pushover did not accept the sound check (status {status}).";
                    logger.LogWarning(
                        "Pushover sounds API answered status {Status} while checking sound '{Sound}': {Reason}",
                        status, sound, reason);
                    return reason;
                }

                if (!root.TryGetProperty("sounds", out var sounds) || sounds.ValueKind != JsonValueKind.Object)
                {
                    logger.LogWarning("Pushover sounds API answered without a sounds object");
                    return SoundVerificationUnavailable;
                }

                return sounds.TryGetProperty(sound, out _)
                    ? null
                    : $"Pushover has no sound named '{sound}'; choose a built-in Pushover sound or one uploaded to the account that owns the application.";
            }
            catch (JsonException ex)
            {
                logger.LogWarning(
                    "Pushover sounds API answered a body that is not readable JSON while checking sound '{Sound}' ({ErrorType})",
                    sound, ex.GetType().Name);
                return SoundVerificationUnavailable;
            }
        }
    }

    private const string SoundVerificationUnavailable =
        "Pushover could not verify the sound name right now; try again.";

    private async Task<bool> CancelAsync(string relativeUri, string token, string target, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient(HttpClientName);
        HttpResponseMessage response;
        try
        {
            response = await client.PostAsync(
                relativeUri, new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = token }), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            logger.LogWarning(ex, "Pushover cancellation for {Target} could not reach the API", target);
            return false;
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                logger.LogInformation(
                    "Pushover has no active emergency message for {Target} to cancel (404)", target);
                return true;
            }

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Pushover cancellation for {Target} answered {StatusCode}", target, (int)response.StatusCode);
                return false;
            }

            try
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                if (!string.IsNullOrWhiteSpace(body))
                {
                    using var document = JsonDocument.Parse(body);
                    var root = document.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        if (root.TryGetProperty("status", out var statusElement)
                            && statusElement.ValueKind == JsonValueKind.Number
                            && statusElement.TryGetInt32(out var status)
                            && status != 1)
                        {
                            logger.LogWarning(
                                "Pushover cancellation for {Target} answered status {Status}", target, status);
                            return false;
                        }

                        if (root.TryGetProperty("canceled", out var canceledElement)
                            && canceledElement.ValueKind == JsonValueKind.Number
                            && canceledElement.TryGetInt32(out var canceled))
                        {
                            logger.LogInformation(
                                "Pushover cancellation for {Target} canceled {Canceled} active emergency messages",
                                target, canceled);
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // A 2xx with an unreadable body still means Pushover accepted the cancellation.
                logger.LogDebug("Pushover cancellation for {Target} answered a body that is not readable JSON", target);
            }

            return true;
        }
    }

    /// <summary>
    /// The options a send cannot use, taking the effective priority into account (a critical
    /// severity chooses emergency priority even when the metadata leaves priority unset).
    /// </summary>
    private static string? ValidateOptions(PushoverDeliveryOptions? options, int? effectivePriority)
    {
        if (options is null)
        {
            return null;
        }

        if (options.Priority is { } priority && priority is < -2 or > 2)
        {
            return $"A {ChannelName} channel's priority must be between -2 and 2; got {priority}.";
        }

        if (options.Device is { } device)
        {
            var names = device.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (names.Length == 0)
            {
                return $"A {ChannelName} channel's device must name at least one device; got '{device}'.";
            }

            if (names.Length > DeviceMaxCount)
            {
                return $"A {ChannelName} channel may name at most {DeviceMaxCount} devices; got {names.Length}.";
            }

            var bad = names.FirstOrDefault(name => name.Length is 0 or > DeviceMaxChars || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-'));
            if (bad is not null)
            {
                return $"A {ChannelName} channel's device must be at most {DeviceMaxChars} characters of "
                    + $"letters, digits, '_' or '-', comma-separated for several; got '{bad}'.";
            }
        }

        if (options.Sound is { } sound)
        {
            if (sound.Length > 64)
            {
                return $"A {ChannelName} channel's sound must be at most 64 characters; got '{sound}'.";
            }

            if (sound.Length > 0 && !SoundNamePattern().IsMatch(sound))
            {
                return $"A {ChannelName} channel's sound may contain only letters, digits, '_' or '-'; got '{sound}'.";
            }

            if ((effectivePriority ?? options.Priority) == 2 && SilentEmergencySounds.Contains(sound))
            {
                return $"A {ChannelName} channel's sound '{sound}' cannot be used with emergency priority (2).";
            }
        }

        if (options.Retry is { } retry && retry < RetryMin)
        {
            return $"A {ChannelName} channel's retry must be at least {RetryMin} seconds; got {retry}.";
        }

        if (options.Expire is { } expire && expire is < 1 or > ExpireMax)
        {
            return $"A {ChannelName} channel's expire must be between 1 and {ExpireMax} seconds; got {expire}.";
        }

        return null;
    }

    /// <summary>
    /// The message's title: the rule's name, cut to Pushover's title bound (a test fire's payload
    /// already carries the <c>"[Test] "</c> prefix its sender gave the name).
    /// </summary>
    private static string Title(AlertPayload payload) =>
        payload.RuleName.Length <= TitleMaxChars ? payload.RuleName : payload.RuleName[..TitleMaxChars];

    /// <summary>
    /// The message under the title: the subject's glucose and its trend arrow for an excursion,
    /// and the same subtitle the in-app notification shows for a notice, which has no reading.
    /// </summary>
    private static string Message(AlertPayload payload)
    {
        var text = payload.GlucoseValue is { } value
            ? $"{payload.SubjectName} {InAppProvider.GlucoseSummary(value, payload.TrendRate)}"
            : InAppProvider.NoticeSubtitle(payload.Kind) ?? payload.RuleName;
        return text.Length <= MessageMaxChars ? text : text[..MessageMaxChars];
    }

    private string DecryptToken(string? encryptedToken)
    {
        if (string.IsNullOrWhiteSpace(encryptedToken))
        {
            throw new InvalidOperationException($"A {ChannelName} channel without an application token cannot send.");
        }

        if (!encryption.IsConfigured)
        {
            throw new SecretEncryptionNotConfiguredException();
        }

        return encryption.TryDecrypt(encryptedToken, out var token)
            ? token
            : throw new InvalidOperationException("The Pushover application token could not be decrypted");
    }

    private static string? OptionalString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? OptionalInt(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;

    private static int StatusIn(JsonElement root) =>
        root.TryGetProperty("status", out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var status)
            ? status
            : 0;

    private static bool IsOne(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number)
        && number == 1;

    private static DateTimeOffset? UnixTime(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt64(out var seconds)
            || seconds <= 0)
        {
            return null;
        }

        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static string? ErrorText(JsonElement root)
    {
        if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
        {
            var messages = errors.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString())
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .ToList();
            if (messages.Count > 0)
            {
                return string.Join("; ", messages);
            }
        }

        if (root.TryGetProperty("error", out var error)
            && error.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(error.GetString()))
        {
            return error.GetString();
        }

        return null;
    }

    private static (int Status, string? Reason, string? Receipt) ReadMessageResponse(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (0, null, null);
            }

            var receipt = root.TryGetProperty("receipt", out var receiptElement)
                && receiptElement.ValueKind == JsonValueKind.String
                    ? receiptElement.GetString()
                    : null;

            return (StatusIn(root), ErrorText(root), receipt);
        }
        catch (JsonException)
        {
            return (0, null, null);
        }
    }

    private static (int Status, string? Reason) ReadStatusAndReason(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return (0, null);
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                ? (StatusIn(root), ErrorText(root))
                : (0, null);
        }
        catch (JsonException)
        {
            return (0, null);
        }
    }
}

/// <summary>The channel-specific configuration a Pushover send reads from its metadata.</summary>
/// <param name="Device">A device name, or several comma-separated, to send to instead of every device.</param>
/// <param name="Priority">An explicit priority overriding the severity's, from -2 to 2.</param>
/// <param name="Sound">A sound name overriding the user's default tone. Empty keeps the default.</param>
/// <param name="Retry">The emergency retry interval in seconds, at least <see cref="PushoverProvider.RetryMin"/>.</param>
/// <param name="Expire">The emergency expiry in seconds, at most <see cref="PushoverProvider.ExpireMax"/>.</param>
internal sealed record PushoverDeliveryOptions(
    string? Device,
    int? Priority,
    string? Sound,
    int? Retry,
    int? Expire);

/// <summary>What Pushover's receipts API says about an emergency message.</summary>
/// <param name="Acknowledged">Whether a user of the destination has acknowledged the message.</param>
/// <param name="Expired">Whether the message's expiry passed without an acknowledgement.</param>
/// <param name="LastDeliveredAt">When Pushover last retried delivery, or null when it has not retried or the value is missing.</param>
internal sealed record PushoverReceiptStatus(bool Acknowledged, bool Expired, DateTimeOffset? LastDeliveredAt);
