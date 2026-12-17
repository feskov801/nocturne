using System.Net;
using System.Runtime.ExceptionServices;

namespace Nocturne.API.Services.Alerts.Providers;

/// <summary>
/// Retries Pushover API calls that failed with a transport error or an HTTP 5xx response,
/// except <c>POST /1/messages.json</c>. Pushover documents that a 4xx answer (including 429 for
/// an exhausted monthly quota) refuses the same request no matter how often it is repeated, while
/// 5xx and connection failures are temporary and may be repeated after at least five seconds.
/// A message post is the exception: if Pushover accepted it and the response was then lost, a
/// retry starts a second emergency and the first receipt is never stored, so acknowledging that
/// first message never reaches Nocturne. That post fails the attempt. Receipt polls, sound
/// checks, validation and cancellations stay retryable. Each attempt gets a fresh copy of the
/// request with a buffered body so the request can be sent again, and its own timeout because
/// <see cref="HttpClient.Timeout"/> spans the whole pipeline including the retry delays.
/// </summary>
internal sealed class PushoverRetryHandler : DelegatingHandler
{
    /// <summary>The initial attempt plus at most two retries.</summary>
    internal const int MaxAttempts = 3;

    /// <summary>Pushover asks callers not to repeat a failed request sooner than five seconds.</summary>
    internal static readonly TimeSpan MinDelay = TimeSpan.FromSeconds(5);

    /// <summary>The per-attempt limit, matching the delivery client's usual timeout.</summary>
    internal static readonly TimeSpan DefaultAttemptTimeout = AlertDeliveryClient.Timeout;

    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    private readonly TimeSpan _attemptTimeout;

    private readonly Func<TimeSpan> _jitter;

    /// <summary>Creates the handler registered on the Pushover HTTP client.</summary>
    public PushoverRetryHandler()
        : this(delay: null, attemptTimeout: null, jitter: null)
    {
    }

    internal PushoverRetryHandler(
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TimeSpan? attemptTimeout = null,
        Func<TimeSpan>? jitter = null)
    {
        _delay = delay ?? ((duration, ct) => Task.Delay(duration, ct));
        _attemptTimeout = attemptTimeout ?? DefaultAttemptTimeout;
        _jitter = jitter ?? (() => TimeSpan.FromMilliseconds(Random.Shared.Next(0, 1000)));
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var content = request.Content is null
            ? null
            : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var messagePost = IsMessagePost(request);

        for (var attempt = 1; ; attempt++)
        {
            using var attemptRequest = CloneRequest(request, content);
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attemptCts.CancelAfter(_attemptTimeout);

            HttpResponseMessage? response = null;
            Exception? transportFailure = null;
            try
            {
                response = await base.SendAsync(attemptRequest, attemptCts.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex) when (attemptCts.IsCancellationRequested)
            {
                // The per-attempt timeout is a temporary transport failure, not caller cancellation.
                transportFailure = new HttpRequestException("The Pushover request timed out.", ex);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                transportFailure = ex;
            }

            if (response is not null)
            {
                if (messagePost || !IsRetryable(response.StatusCode) || attempt >= MaxAttempts)
                {
                    return response;
                }

                response.Dispose();
            }
            else if (messagePost || attempt >= MaxAttempts)
            {
                ExceptionDispatchInfo.Capture(transportFailure!).Throw();
                throw new InvalidOperationException("Unreachable");
            }

            await _delay(BackoffDelay(attempt), cancellationToken);
        }
    }

    private static bool IsMessagePost(HttpRequestMessage request)
    {
        if (request.Method != HttpMethod.Post || request.RequestUri is not { } uri)
        {
            return false;
        }

        var path = (uri.IsAbsoluteUri ? uri.AbsolutePath : uri.OriginalString).TrimEnd('/');
        return path.EndsWith("/1/messages.json", StringComparison.OrdinalIgnoreCase)
            || path.Equals("1/messages.json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The delay before retry number <paramref name="failedAttempt"/>: a five-second base that
    /// doubles after each failure, plus a small non-negative jitter, never below the base.
    /// </summary>
    internal TimeSpan BackoffDelay(int failedAttempt)
    {
        var seconds = MinDelay.TotalSeconds * Math.Pow(2, failedAttempt - 1);
        var jitter = _jitter();
        if (jitter < TimeSpan.Zero)
        {
            jitter = TimeSpan.Zero;
        }

        return TimeSpan.FromSeconds(seconds) + jitter;
    }

    private static bool IsRetryable(HttpStatusCode statusCode) =>
        (int)statusCode is >= 500 and <= 599;

    private static HttpRequestMessage CloneRequest(HttpRequestMessage request, byte[]? content)
    {
        var clone = new HttpRequestMessage(request.Method, request.RequestUri)
        {
            Version = request.Version,
            VersionPolicy = request.VersionPolicy,
        };

        foreach (var header in request.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        foreach (var option in request.Options)
        {
            clone.Options.Set(new HttpRequestOptionsKey<object?>(option.Key), option.Value);
        }

        if (content is not null)
        {
            var cloneContent = new ByteArrayContent(content);
            if (request.Content is not null)
            {
                foreach (var header in request.Content.Headers)
                {
                    if (!string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                    {
                        cloneContent.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    }
                }
            }

            clone.Content = cloneContent;
        }

        return clone;
    }
}
