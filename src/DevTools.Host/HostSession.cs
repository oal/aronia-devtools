using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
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
    IReadOnlyList<HostProblemError>? errors = null,
    bool fromAronia = false) : Exception($"HTTP {status}")
{
    public int Status { get; } = status;
    public string? Code { get; } = code;
    public string? Reason { get; } = reason;
    public IReadOnlyList<HostProblemError> Errors { get; } = errors ?? [];

    /// <summary>Whether the answer is a problem that Aronia wrote, and not one of a proxy in front of it.</summary>
    public bool FromAronia { get; } = fromAronia;
}

/// <summary>Why a request that was sent has no answer.</summary>
internal enum Lost { None, Broken, TimedOut, Cancelled }

/// <summary>What came of sending one request once: the host's answer, or why there is none. It has the host's headers, so it isn't a record: nothing prints it.</summary>
internal sealed class HostAnswer
{
    public int Status { get; init; }
    public string Text { get; init; } = "";
    public Lost Lost { get; init; }
    public Exception? Failure { get; init; }
    public bool Succeeded => Status is >= 200 and < 300;

    /// <summary>The bearer token it was sent with, for renewing it after a 401.</summary>
    internal string? Bearer { get; init; }
    internal HttpResponseHeaders? Headers { get; init; }

    /// <summary>For an upload: the sending of its file, which has ended.</summary>
    internal UploadBody? File { get; init; }

    /// <summary>Whether it was an upload whose end was never sent, so that the host has kept nothing of it, whatever else is known.</summary>
    public bool Unfinished { get; init; }

    public string? Header(string name) =>
        Headers is not null && Headers.TryGetValues(name, out var values) ? values.FirstOrDefault()?.Trim() : null;

    public bool Says(string header) => string.Equals(Header(header), "true", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The only request that can change something on a host: a dry run, or a call that a person agreed to, which always has an idempotency key.
/// Only Writer.cs makes one, and a test reads the sources to hold that. It isn't a record, so that nothing prints the key or the token.
/// </summary>
internal sealed class WriteCall
{
    private readonly string? _key;
    private readonly string? _confirmToken;

    private WriteCall(CallRequest request, bool dryRun, string? key, string? confirmToken)
    {
        (Method, Url, Body) = (request.Method, dryRun ? request.DryRunUrl : request.Url, request.Body);
        (Bytes, DryRun, _key, _confirmToken) = (request.Bytes, dryRun, key, confirmToken);
        File = request.File is not { } file ? null : dryRun ? throw new InvalidOperationException("An upload has no dry run.") : file();
    }

    public static WriteCall Try(CallRequest request) => new(request, true, null, null);

    public static WriteCall Agreed(CallRequest request, string key, string? confirmToken) => new(request, false, key, confirmToken);

    public HttpMethod Method { get; }
    public Uri Url { get; }
    public string? Body { get; }

    /// <summary>The JSON it sends instead of a <see cref="Body"/>.</summary>
    public byte[]? Bytes { get; }
    public bool DryRun { get; }

    /// <summary>The file it sends instead of a <see cref="Body"/>.</summary>
    public UploadBody? File { get; }

    public void AddHeaders(HttpRequestHeaders headers)
    {
        if (DryRun)
        {
            headers.Add("Aronia-Dry-Run", "true");
            return;
        }
        if (File is not null)
        {
            // A host that refuses the call says so before the file is sent.
            headers.ExpectContinue = true;
        }
        headers.Add("Idempotency-Key", _key);
        if (_confirmToken is not null)
        {
            headers.Add("Aronia-Confirm-Token", _confirmToken);
        }
    }

    /// <summary>An answer without the key and the token. The host quotes the key in some of its problems, and those are shown.</summary>
    public string Hide(string text)
    {
        foreach (var secret in new[] { _key, _confirmToken })
        {
            text = string.IsNullOrEmpty(secret) ? text : text.Replace(secret, "(hidden)", StringComparison.Ordinal);
        }
        return text;
    }
}

/// <summary>
/// One signed-in connection to an Aronia host. Its public methods only send GET. Two internal ones send
/// more, and only <see cref="Writer"/> calls them: <see cref="PostReadAsync"/> for operations that read,
/// and <see cref="SendAsync"/> for a <see cref="WriteCall"/>, the only way to change something. At most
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
    private readonly Func<TimeSpan> _elapsed;
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _writeTimeout;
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
    /// <param name="timeout">How long a read may wait for the host to begin its answer.</param>
    /// <param name="now">The UTC clock, for rate-limit windows and the age of a review; tests replace it.</param>
    /// <param name="writeTimeout">How long a dry run or a write may take. Longer than a read, since a plan or a large publish takes minutes.</param>
    /// <param name="elapsed">A clock that nobody can set, for ages; tests replace it.</param>
    public HostSession(Uri baseUrl, string? token, bool agent = false, HttpMessageHandler? handler = null,
        Func<string, CancellationToken, Task<string?>>? refreshToken = null, Func<TimeSpan, CancellationToken, Task>? delay = null, TimeSpan? timeout = null,
        Func<DateTimeOffset>? now = null, TimeSpan? writeTimeout = null, Func<TimeSpan>? elapsed = null)
    {
        _baseUrl = baseUrl.AbsoluteUri.EndsWith('/') ? baseUrl : new Uri(baseUrl.AbsoluteUri + "/");
        _token = token;
        _refreshToken = refreshToken;
        _delay = delay ?? Task.Delay;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _elapsed = elapsed ?? (() => TimeSpan.FromMilliseconds(Environment.TickCount64));
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
        _writeTimeout = writeTimeout ?? TimeSpan.FromMinutes(5);
        // Each request has a timer of its own (ExchangeAsync).
        _http = new HttpClient(handler ?? CreateHandler(), disposeHandler: true) { BaseAddress = _baseUrl, Timeout = Timeout.InfiniteTimeSpan };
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
        // An upload waits this long for leave to send the file, and then sends it anyway.
        Expect100ContinueTimeout = TimeSpan.FromSeconds(5),
    };

    public Uri BaseUrl => _baseUrl;

    internal DateTimeOffset Now => _now();

    /// <summary>Time that passes whatever is done to the machine's clock. It may stand still while the machine sleeps, so an age goes by the longer of the two.</summary>
    internal TimeSpan Elapsed => _elapsed();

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
        if (Uri.TryCreate(_baseUrl, path.TrimStart('/'), out var url))
        {
            RequireOnHost(url);
            return await ReadAsync(HttpMethod.Get, url, null, priority, ct).ConfigureAwait(false);
        }
        throw NotOnHost(path);
    }

    /// <summary>POSTs an operation that only reads. Only <see cref="Writer.ReadAsync"/> calls it, and only when the host declares the effect as read.</summary>
    internal async Task<JsonDocument> PostReadAsync(Uri url, string body, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        RequireOnHost(url);
        return await ReadAsync(HttpMethod.Post, url, body, RequestPriority.Person, ct).ConfigureAwait(false);
    }

    /// <summary>GETs an answer that is a file, and gives it to <paramref name="take"/> as it comes. It is asked for again after a broken connection.</summary>
    /// <param name="take">Gets the answer, and what to call each time something of it has come. What it throws as a <see cref="DevToolsException"/> ends it.</param>
    internal async Task GetFileAsync(Uri url, Func<HttpResponseMessage, Action, CancellationToken, Task> take, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        RequireOnHost(url);
        await ReadAnswerAsync(HttpMethod.Get, url, null, RequestPriority.Person, ct, take).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a write once. Throws only when nothing was sent, a cancellation while it waits for its turn included, or when an upload was cancelled before the
    /// end of its file was sent. Everything after that is told by the answer. Whether to send again is for <see cref="Writer"/> to decide.
    /// </summary>
    internal async Task<HostAnswer> SendAsync(WriteCall call, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        RequireOnHost(call.Url);
        return await SendOnceAsync(call.Method, call.Url, call.Body, call, false, ct).ConfigureAwait(false);
    }

    private void RequireOnHost(Uri url)
    {
        if (!CatalogPaths.IsOnHost(_baseUrl, url))
        {
            throw NotOnHost(url.GetLeftPart(UriPartial.Path));
        }
    }

    private DevToolsException NotOnHost(string path) => new(Failure.Unexpected,
        $"Refused to send a request to '{path}': it isn't on {_baseUrl.GetLeftPart(UriPartial.Path)}.",
        "Check the environment's URL.");

    /// <summary>Sends a request that only reads, again when that may help, and gives the JSON of its answer.</summary>
    private async Task<JsonDocument> ReadAsync(HttpMethod method, Uri url, string? body, RequestPriority priority, CancellationToken ct) =>
        Json(await ReadAnswerAsync(method, url, body, priority, ct).ConfigureAwait(false)) ?? throw NotJson(url);

    private async Task<HostAnswer> ReadAnswerAsync(HttpMethod method, Uri url, string? body, RequestPriority priority, CancellationToken ct,
        Func<HttpResponseMessage, Action, CancellationToken, Task>? take = null)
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
            var answer = await SendOnceAsync(method, url, body, null, background, ct, take).ConfigureAwait(false);
            if (answer.Lost != Lost.None)
            {
                ct.ThrowIfCancellationRequested();
                if (answer.Failure is DevToolsException own)
                {
                    throw own;
                }
                if (!connectionRetried)
                {
                    connectionRetried = true;
                    continue;
                }
                throw Unreachable(answer);
            }
            if (answer.Succeeded)
            {
                return answer;
            }
            if (answer.Status == 401 && !authRetried)
            {
                authRetried = true;
                if (await RenewTokenAsync(answer, ct).ConfigureAwait(false))
                {
                    continue;
                }
            }
            if (answer.Status is 429 or 503 && rateRetries < MaxRateLimitRetries)
            {
                rateRetries++;
                await WaitToRetryAsync(answer, rateRetries, ct).ConfigureAwait(false);
                continue;
            }
            throw Problem(answer, method, url);
        }
    }

    /// <summary>Waits for a turn and sends one request once. A cancellation is thrown only while nothing was sent.</summary>
    private async Task<HostAnswer> SendOnceAsync(HttpMethod method, Uri url, string? body, WriteCall? write, bool background, CancellationToken ct,
        Func<HttpResponseMessage, Action, CancellationToken, Task>? take = null)
    {
        var lease = await _gate.AcquireAsync(background, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
        {
            lease.Dispose();
            ct.ThrowIfCancellationRequested();
        }
        // Cancelling a call that a person agreed to stops the waiting and not the call, so that the host can finish what it began.
        // A file that isn't sent to its end is another matter: the host keeps nothing of it, so then the call itself is stopped.
        var file = write?.File;
        var stopFile = file is null ? null : new CancellationTokenSource();
        var stop = stopFile?.Token ?? (write is { DryRun: false } ? CancellationToken.None : ct);
        var exchange = ExchangeAsync(method, url, body, write, lease, stop, take);
        try
        {
            return await exchange.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (file?.Stop() == true)
            {
                await stopFile!.CancelAsync().ConfigureAwait(false);
                await exchange.ConfigureAwait(false);
                throw;
            }
            if (take is not null)
            {
                // What takes the answer must be done with it before it is put away.
                await exchange.ConfigureAwait(false);
            }
            return new HostAnswer { Lost = Lost.Cancelled };
        }
    }

    /// <summary>Sends and reads the answer, then gives the turn back. It never throws: the request may have reached the host, whatever went wrong.</summary>
    private async Task<HostAnswer> ExchangeAsync(HttpMethod method, Uri url, string? body, WriteCall? write, IDisposable lease, CancellationToken stop,
        Func<HttpResponseMessage, Action, CancellationToken, Task>? take)
    {
        using var turn = lease;
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var watch = Stopwatch.StartNew();
        var file = write?.File;
        try
        {
            var token = Volatile.Read(ref _token);
            using var request = new HttpRequestMessage(method, url)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                Content = file is not null ? file : write?.Bytes is { } bytes ? new ByteArrayContent(bytes) { Headers = { ContentType = new("application/json", "utf-8") } } : body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrEmpty(token))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            write?.AddHeaders(request.Headers);
            if (take is not null)
            {
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
            }
            timer.CancelAfter(write is null ? _timeout : _writeTimeout);
            if (file is not null)
            {
                // The limit is for a connection that stands still. A large file over a slow one takes the time it takes.
                file.Moved = () => Later(timer, _writeTimeout);
            }
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timer.Token).ConfigureAwait(false);
            if (take is not null && response.IsSuccessStatusCode)
            {
                UpdateRateLimit(response);
                Later(timer, _writeTimeout);
                await take(response, () => Later(timer, _writeTimeout), timer.Token).ConfigureAwait(false);
                Record(watch.Elapsed);
                return new HostAnswer { Status = (int)response.StatusCode };
            }
            if (write is null)
            {
                // A read that has begun to answer may take its time over a slow connection.
                timer.CancelAfter(Timeout.InfiniteTimeSpan);
            }
            var text = await response.Content.ReadAsStringAsync(timer.Token).ConfigureAwait(false);
            UpdateRateLimit(response);
            Record(watch.Elapsed);
            return new HostAnswer
            {
                Status = (int)response.StatusCode,
                Text = write?.Hide(text) ?? text,
                Headers = response.Headers,
                Bearer = token,
                File = file,
                Unfinished = file?.Stop() == true,
            };
        }
        catch (Exception e)
        {
            var lost = stop.IsCancellationRequested ? Lost.Cancelled : timer.IsCancellationRequested ? Lost.TimedOut : Lost.Broken;
            if (lost != Lost.Cancelled)
            {
                Record(watch.Elapsed);
            }
            return new HostAnswer { Lost = lost, Failure = e, File = file, Unfinished = file?.Stop() == true };
        }
    }

    private static void Later(CancellationTokenSource timer, TimeSpan limit)
    {
        try
        {
            timer.CancelAfter(limit);
        }
        catch (ObjectDisposedException)
        {
            // The answer came before the rest of the file was sent.
        }
    }

    /// <summary>Gets a new token after a 401. False when there is none to get.</summary>
    internal async Task<bool> RenewTokenAsync(HostAnswer refused, CancellationToken ct)
    {
        if (_refreshToken is null || refused.Bearer is null)
        {
            return false;
        }
        var fresh = await _refreshToken(refused.Bearer, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(fresh))
        {
            return false;
        }
        Volatile.Write(ref _token, fresh);
        return true;
    }

    /// <summary>Waits as long as the host asked for, or half a second more each time.</summary>
    internal Task WaitToRetryAsync(HostAnswer answer, int retry, CancellationToken ct) =>
        _delay(RetryAfter(answer) ?? TimeSpan.FromMilliseconds(500 * retry), ct);

    /// <summary>The answer's JSON, or null when it isn't JSON. No text is an empty object.</summary>
    internal static JsonDocument? Json(HostAnswer answer)
    {
        try
        {
            return JsonDocument.Parse(answer.Text.Length > 0 ? answer.Text : "{}", JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static DevToolsException NotJson(Uri url) => new(Failure.NotAronia,
        $"{url.GetLeftPart(UriPartial.Path)} answered with something that isn't JSON.",
        "Is this an Aronia host? Check the URL.");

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

    private static TimeSpan? RetryAfter(HostAnswer answer)
    {
        var text = answer.Header("Retry-After");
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

    internal DevToolsException Unreachable(HostAnswer lost) =>
        new(Failure.Unreachable,
            $"Can't reach {_baseUrl.GetLeftPart(UriPartial.Authority)}: {(lost.Lost == Lost.TimedOut ? "the request timed out" : lost.Failure?.Message.TrimEnd('.') ?? "the connection broke")}.",
            "Check that the host is running and that the environment's URL points at it.", lost.Failure);

    /// <summary>
    /// Turns an error answer (RFC 9457 problem details) into a DevToolsException. Its inner exception is always a <see cref="HostStatusException"/>.
    /// </summary>
    /// <param name="needsAdmin">Whether signing in with admin rights gives the scope, when a scope is what is missing.</param>
    internal static DevToolsException Problem(HostAnswer answer, HttpMethod method, Uri url, bool needsAdmin = false)
    {
        var (status, body, fromAronia) = (answer.Status, answer.Text, false);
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
                    fromAronia = JsonValues.String(root, "type")?.StartsWith("urn:aronia:problem:", StringComparison.Ordinal) == true;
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
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                // Not a problem document, or text that isn't valid in one: the status says what happened.
                fromAronia = false;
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
        var message = detail ?? title ?? $"{method} {url.GetLeftPart(UriPartial.Path)} failed with HTTP {status}.";
        hint ??= failure switch
        {
            Failure.NotSignedIn => "Sign in with aronia login.",
            Failure.Unreachable => "Check that the host is running and that the environment's URL points at it.",
            _ => null,
        };
        return new DevToolsException(failure, message, hint, new HostStatusException(status, code, reason, errors, fromAronia))
        {
            Errors = [.. errors.Select(e => new InputError(e.Pointer, e.Message))],
            NeedsAdmin = needsAdmin && reason == "missingScope",
            ChangesetGone = status == 404 && fromAronia && reason == "changeset",
        };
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
