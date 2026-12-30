using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Aronia.Cli.Host;
using Aronia.Cli.Output;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>A request a person waits for, or background reading that gives way to it.</summary>
public enum RequestPriority { Person, Background }

/// <summary>One error in a host's problem answer: where it points and what it says.</summary>
internal sealed record HostProblemError(string Pointer, string Message);

/// <summary>
/// Marks an error answer that came from the host over HTTP, as opposed to an unreachable host.
/// The detail reader retries an HTTP error once at the end instead of stopping the table.
/// </summary>
internal sealed class HostStatusException(
    int status,
    string? code = null,
    string? reason = null,
    IReadOnlyList<HostProblemError>? errors = null) : Exception($"HTTP {status}")
{
    public int Status { get; } = status;
    public string? Code { get; } = code;
    public string? Reason { get; } = reason;
    public IReadOnlyList<HostProblemError> Errors { get; } = errors ?? [];
}

/// <summary>
/// One signed-in connection to an Aronia host. Only GET requests of JSON are possible:
/// the method isn't a parameter, so a content write can't be made through it. At most
/// six requests run at once, a waiting person's request goes before background reading,
/// background reading uses at most five places and pauses when a rate limit is nearly
/// spent, a connection failure is retried once, 429 and 503 wait for Retry-After, and
/// every failure becomes an <see cref="DevToolsException"/>.
/// </summary>
public sealed class HostSession : IDisposable
{
    public const int MaxConcurrency = 6;
    public const int MaxBackground = 5;
    public const string Product = "aronia-devtools";
    private const int MaxRateLimitRetries = 3;
    private const string RateLimitPolicyHeader = "RateLimit-Policy";
    private const string RateLimitHeader = "RateLimit";
    private static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = 1000 };

    private readonly HttpClient _http;
    private readonly RequestGate _gate = new(MaxConcurrency, MaxBackground);
    private readonly Uri _baseUrl;
    private readonly Func<string, CancellationToken, Task<string?>>? _refreshToken;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<DateTimeOffset> _now;
    private string? _token;
    private long _requests;
    private long _lastMillisecondsBits;
    private long _pausedUntilTicks;
    private int _disposed;

    /// <param name="baseUrl">The host's base URL.</param>
    /// <param name="token">The bearer token of the sign-in.</param>
    /// <param name="agent">Whether the token is an agent's: it sets the CLI's Aronia-Client and Aronia-Agent headers.</param>
    /// <param name="handler">The HTTP handler; null makes the configured SocketsHttpHandler.</param>
    /// <param name="refreshToken">Called on 401 with the token that failed; returns a new token or null.</param>
    /// <param name="delay">Waits for Retry-After and rate-limit pauses; tests replace it.</param>
    /// <param name="timeout">How long one attempt may take.</param>
    /// <param name="now">The UTC clock, for rate-limit windows; tests replace it.</param>
    public HostSession(Uri baseUrl, string? token, bool agent = false, HttpMessageHandler? handler = null,
        Func<string, CancellationToken, Task<string?>>? refreshToken = null, Func<TimeSpan, CancellationToken, Task>? delay = null, TimeSpan? timeout = null,
        Func<DateTimeOffset>? now = null)
    {
        _baseUrl = baseUrl.AbsoluteUri.EndsWith('/') ? baseUrl : new Uri(baseUrl.AbsoluteUri + "/");
        _token = token;
        _refreshToken = refreshToken;
        _delay = delay ?? Task.Delay;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _http = new HttpClient(handler ?? CreateHandler(), disposeHandler: true)
        {
            BaseAddress = _baseUrl,
            Timeout = timeout ?? TimeSpan.FromSeconds(30),
        };
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(Product, CliOutput.Version));
        _http.DefaultRequestHeaders.Add("Aronia-Client", agent ? "aronia-agent" : "aronia-cli");
        if (agent)
        {
            _http.DefaultRequestHeaders.Add("Aronia-Agent", "true");
        }
    }

    /// <summary>The pooled handler the app uses: HTTP/2 when offered, decompression, bounded connections.</summary>
    public static HttpMessageHandler CreateHandler() => new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        EnableMultipleHttp2Connections = true,
        MaxConnectionsPerServer = MaxConcurrency,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(10),
        AllowAutoRedirect = false,
    };

    public Uri BaseUrl => _baseUrl;

    /// <summary>When background reading goes on, while it waits so as not to spend the person's request share.</summary>
    public DateTimeOffset? BackgroundWaitingUntil
    {
        get
        {
            var ticks = Volatile.Read(ref _pausedUntilTicks);
            if (ticks == 0)
            {
                return null;
            }
            var until = new DateTimeOffset(ticks, TimeSpan.Zero);
            return until > _now() ? until : null;
        }
    }

    /// <summary>Raised when background reading starts or stops waiting for a rate-limit window.</summary>
    public event Action? WaitingChanged;

    /// <summary>
    /// GETs JSON from a path on the host. Only GET exists here, and the token only goes to the host
    /// this session was made for. The caller disposes the document.
    /// </summary>
    public Task<JsonDocument> GetJsonAsync(string path, CancellationToken ct) => GetJsonAsync(path, RequestPriority.Person, ct);

    /// <summary>
    /// GETs JSON at a priority. A person's request never waits for a rate-limit pause and always
    /// goes before waiting background requests; background reading pauses under the limit.
    /// </summary>
    public async Task<JsonDocument> GetJsonAsync(string path, RequestPriority priority, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Uri.TryCreate(_baseUrl, path.TrimStart('/'), out var url) && CatalogPaths.IsOnHost(_baseUrl, url))
        {
            return await GetAsyncCore(url, priority, ct).ConfigureAwait(false);
        }
        throw new DevToolsException(Failure.Unexpected,
            $"Refused to send a request to '{path}': it isn't on {_baseUrl.GetLeftPart(UriPartial.Path)}.",
            "Check the environment's URL.");
    }

    private async Task<JsonDocument> GetAsyncCore(Uri url, RequestPriority priority, CancellationToken ct)
    {
        var background = priority == RequestPriority.Background;
        var connectionRetried = false;
        var authRetried = false;
        var rateRetries = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (background)
            {
                await WaitForBackgroundAsync(ct).ConfigureAwait(false);
            }
            var token = Volatile.Read(ref _token);
            using var request = new HttpRequestMessage(HttpMethod.Get, url)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
            if (!string.IsNullOrEmpty(token))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            var watch = Stopwatch.StartNew();
            HttpResponseMessage? response = null;
            Exception? failure = null;
            int status = 0;
            string? text = null;
            TimeSpan? retryAfter = null;

            using (var lease = await _gate.AcquireAsync(background, ct).ConfigureAwait(false))
            {
                try
                {
                    response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    status = (int)response.StatusCode;
                    retryAfter = RetryAfter(response);
                    UpdateRateLimit(response);
                }
                catch (HttpRequestException e)
                {
                    failure = e;
                }
                catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
                {
                    failure = e;
                }
                catch (IOException e)
                {
                    failure = e;
                }
                finally
                {
                    response?.Dispose();
                }
            }
            Record(watch.Elapsed);

            if (failure is not null)
            {
                if (!connectionRetried)
                {
                    connectionRetried = true;
                    continue;
                }
                throw failure is HttpRequestException requestError
                    ? Unreachable(url, requestError.Message, requestError)
                    : Unreachable(url, "the request timed out", failure);
            }

            if (status is >= 200 and < 300)
            {
                try
                {
                    return JsonDocument.Parse(text is { Length: > 0 } ? text : "{}", JsonOptions);
                }
                catch (JsonException e)
                {
                    throw new DevToolsException(Failure.NotAronia,
                        $"{url.GetLeftPart(UriPartial.Path)} answered with something that isn't JSON.",
                        "Is this an Aronia host? Check the URL.", e);
                }
            }

            if (status == 401)
            {
                if (!authRetried && _refreshToken is not null && token is not null)
                {
                    authRetried = true;
                    var fresh = await _refreshToken(token, ct).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(fresh))
                    {
                        Volatile.Write(ref _token, fresh);
                        continue;
                    }
                }
                throw Problem(status, text, url);
            }

            if (status is 429 or 503 && rateRetries < MaxRateLimitRetries)
            {
                rateRetries++;
                await _delay(retryAfter ?? TimeSpan.FromMilliseconds(500 * rateRetries), ct).ConfigureAwait(false);
                continue;
            }

            throw Problem(status, text, url);
        }
    }

    /// <summary>
    /// Reads the rate-limit headers of every answer. When any limit has less than a quarter of its
    /// share left, background reading waits until that window resets. Hosts without the headers
    /// (development) never pause.
    /// </summary>
    private void UpdateRateLimit(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues(RateLimitHeader, out var rateValues)
            || !response.Headers.TryGetValues(RateLimitPolicyHeader, out var policyValues))
        {
            SetPausedUntil(null);
            return;
        }
        var policies = ParseLimitItems(policyValues);
        var rates = ParseLimitItems(rateValues);
        DateTimeOffset? until = null;
        foreach (var (name, parameters) in rates)
        {
            if (!policies.TryGetValue(name, out var policy)
                || !TryNumber(policy, "q", out var quota) || quota <= 0
                || !TryNumber(parameters, "r", out var remaining))
            {
                continue;
            }
            if (remaining * 4 >= quota)
            {
                continue;
            }
            var reset = TryNumber(parameters, "t", out var t) ? t : TryNumber(policy, "w", out var w) ? w : 1;
            if (reset < 1)
            {
                reset = 1;
            }
            var candidate = _now().AddSeconds(reset);
            if (until is null || candidate > until)
            {
                until = candidate;
            }
        }
        SetPausedUntil(until);
    }

    private void SetPausedUntil(DateTimeOffset? until)
    {
        var ticks = until?.UtcTicks ?? 0;
        var previous = Interlocked.Exchange(ref _pausedUntilTicks, ticks);
        if (previous != ticks)
        {
            WaitingChanged?.Invoke();
        }
    }

    private async Task WaitForBackgroundAsync(CancellationToken ct)
    {
        while (true)
        {
            var ticks = Volatile.Read(ref _pausedUntilTicks);
            if (ticks == 0)
            {
                return;
            }
            var until = new DateTimeOffset(ticks, TimeSpan.Zero);
            var now = _now();
            if (until <= now)
            {
                Interlocked.CompareExchange(ref _pausedUntilTicks, 0, ticks);
                WaitingChanged?.Invoke();
                return;
            }
            await _delay(until - now, ct).ConfigureAwait(false);
        }
    }

    private static Dictionary<string, Dictionary<string, string>> ParseLimitItems(IEnumerable<string> headers)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in headers)
        {
            foreach (var item in SplitItems(header))
            {
                var parts = item.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length == 0)
                {
                    continue;
                }
                var name = parts[0].Trim().Trim('"');
                if (name.Length == 0)
                {
                    continue;
                }
                var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 1; i < parts.Length; i++)
                {
                    var at = parts[i].IndexOf('=');
                    if (at > 0)
                    {
                        parameters[parts[i][..at].Trim()] = parts[i][(at + 1)..].Trim().Trim('"');
                    }
                }
                result[name] = parameters;
            }
        }
        return result;
    }

    private static IEnumerable<string> SplitItems(string header)
    {
        var start = 0;
        var quoted = false;
        for (var i = 0; i <= header.Length; i++)
        {
            if (i < header.Length && header[i] == '"')
            {
                quoted = !quoted;
            }
            if (i == header.Length || (header[i] == ',' && !quoted))
            {
                yield return header[start..i];
                start = i + 1;
            }
        }
    }

    private static bool TryNumber(Dictionary<string, string> parameters, string name, out double value)
    {
        value = 0;
        return parameters.TryGetValue(name, out var text)
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private void Record(TimeSpan elapsed)
    {
        Interlocked.Increment(ref _requests);
        Volatile.Write(ref _lastMillisecondsBits, BitConverter.DoubleToInt64Bits(elapsed.TotalMilliseconds));
    }

    /// <summary>Requests made against the host, and how long the latest one took.</summary>
    public (int Requests, double LastMilliseconds) Traffic =>
        ((int)Math.Min(int.MaxValue, Interlocked.Read(ref _requests)),
            BitConverter.Int64BitsToDouble(Volatile.Read(ref _lastMillisecondsBits)));

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Retry-After", out var values))
        {
            return null;
        }
        var text = values.FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
        {
            return TimeSpan.FromSeconds(Math.Max(0, seconds));
        }
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
        {
            var wait = at - DateTimeOffset.UtcNow;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }
        return null;
    }

    private static DevToolsException Unreachable(Uri url, string reason, Exception inner) =>
        new(Failure.Unreachable,
            $"Can't reach {url.GetLeftPart(UriPartial.Authority)}: {reason}.",
            "Check that the host is running and that the environment's URL points at it.", inner);

    /// <summary>Turns an error answer (RFC 9457 problem details) into an DevToolsException.</summary>
    private DevToolsException Problem(int status, string? body, Uri url)
    {
        string? detail = null, title = null, hint = null, code = null, reason = null;
        var errors = new List<HostProblemError>();
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body, JsonOptions);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    detail = JsonValues.String(root, "detail");
                    title = JsonValues.String(root, "title");
                    hint = JsonValues.String(root, "hint");
                    code = JsonValues.String(root, "code");
                    reason = JsonValues.String(root, "reason");
                    if (root.TryGetProperty("errors", out var errorArray) && errorArray.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var error in errorArray.EnumerateArray())
                        {
                            if (error.ValueKind == JsonValueKind.Object)
                            {
                                errors.Add(new HostProblemError(JsonValues.String(error, "pointer") ?? "",
                                    JsonValues.String(error, "message") ?? ""));
                            }
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Not a problem document: the status says what happened.
            }
        }
        var failure = status switch
        {
            401 => Failure.NotSignedIn,
            403 => Failure.Refused,
            404 => Failure.NotFound,
            400 or 409 or 422 or 428 => Failure.Refused,
            429 or 500 or 502 or 503 or 504 => Failure.Unreachable,
            _ => Failure.Unexpected,
        };
        var message = detail ?? title ?? $"GET {url.GetLeftPart(UriPartial.Path)} failed with HTTP {status}.";
        hint ??= failure switch
        {
            Failure.NotSignedIn => "Sign in with aronia login.",
            Failure.Unreachable => "Check that the host is running and that the environment's URL points at it.",
            _ => null,
        };
        return new DevToolsException(failure, message, hint, new HostStatusException(status, code, reason, errors));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _http.Dispose();
    }
}
