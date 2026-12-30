using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Aronia.Cli.Host;
using Aronia.Cli.Output;
using Aronia.Explorer.Core;

namespace Aronia.Explorer.Host;

/// <summary>
/// One signed-in connection to an Aronia host. Only GET requests of JSON are possible:
/// the method isn't a parameter, so a content write can't be made through it. At most
/// six requests run at once, a connection failure is retried once, 429 and 503 wait
/// for Retry-After, and every failure becomes an <see cref="ExplorerException"/>.
/// </summary>
public sealed class HostSession : IDisposable
{
    public const int MaxConcurrency = 6;
    public const string Product = "aronia-devtools";
    private const int MaxRateLimitRetries = 3;
    private static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = 1000 };

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(MaxConcurrency, MaxConcurrency);
    private readonly Uri _baseUrl;
    private readonly Func<string, CancellationToken, Task<string?>>? _refreshToken;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private string? _token;
    private long _requests;
    private long _lastMillisecondsBits;
    private int _disposed;

    /// <param name="baseUrl">The host's base URL.</param>
    /// <param name="token">The bearer token of the sign-in.</param>
    /// <param name="agent">Whether the token is an agent's: it sets the CLI's Aronia-Client and Aronia-Agent headers.</param>
    /// <param name="handler">The HTTP handler; null makes the configured SocketsHttpHandler.</param>
    /// <param name="refreshToken">Called on 401 with the token that failed; returns a new token or null.</param>
    /// <param name="delay">Waits for Retry-After; tests replace it.</param>
    /// <param name="timeout">How long one attempt may take.</param>
    public HostSession(Uri baseUrl, string? token, bool agent = false, HttpMessageHandler? handler = null,
        Func<string, CancellationToken, Task<string?>>? refreshToken = null, Func<TimeSpan, CancellationToken, Task>? delay = null, TimeSpan? timeout = null)
    {
        _baseUrl = baseUrl.AbsoluteUri.EndsWith('/') ? baseUrl : new Uri(baseUrl.AbsoluteUri + "/");
        _token = token;
        _refreshToken = refreshToken;
        _delay = delay ?? Task.Delay;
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

    /// <summary>The pooled handler the explorer uses in production: HTTP/2 when offered, decompression, bounded connections.</summary>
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

    /// <summary>
    /// GETs JSON from a path on the host. Only GET exists here, and the token only goes to the host
    /// this session was made for. The caller disposes the document.
    /// </summary>
    public async Task<JsonDocument> GetJsonAsync(string path, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Uri.TryCreate(_baseUrl, path.TrimStart('/'), out var url) && CatalogPaths.IsOnHost(_baseUrl, url))
        {
            return await GetAsyncCore(url, ct).ConfigureAwait(false);
        }
        throw new ExplorerException(Failure.Unexpected,
            $"Refused to send a request to '{path}': it isn't on {_baseUrl.GetLeftPart(UriPartial.Path)}.",
            "Check the environment's URL.");
    }

    private async Task<JsonDocument> GetAsyncCore(Uri url, CancellationToken ct)
    {
        var connectionRetried = false;
        var authRetried = false;
        var rateRetries = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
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

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                try
                {
                    response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    status = (int)response.StatusCode;
                    retryAfter = RetryAfter(response);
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
            finally
            {
                Record(watch.Elapsed);
                _gate.Release();
            }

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
                    throw new ExplorerException(Failure.NotAronia,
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

    private static ExplorerException Unreachable(Uri url, string reason, Exception inner) =>
        new(Failure.Unreachable,
            $"Can't reach {url.GetLeftPart(UriPartial.Authority)}: {reason}.",
            "Check that the host is running and that the environment's URL points at it.", inner);

    /// <summary>Turns an error answer (RFC 9457 problem details) into an ExplorerException.</summary>
    private ExplorerException Problem(int status, string? body, Uri url)
    {
        string? detail = null, title = null, hint = null;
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
        return new ExplorerException(failure, message, hint);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _http.Dispose();
        _gate.Dispose();
    }
}
