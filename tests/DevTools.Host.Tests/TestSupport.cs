#pragma warning disable xUnit1051
using System.Globalization;
using System.Net;
using System.Text;
using Aronia.Cli;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;

namespace DevTools.Host.Tests;

internal sealed record SentRequest(string Method, string PathAndQuery, string? Bearer, string UserAgent, string? Client, string? Agent);

internal sealed class FakeHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handle;
    private readonly object _lock = new();
    private readonly List<SentRequest> _requests = [];

    public FakeHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handle)
    {
        _handle = (request, _) => Task.FromResult(handle(request, CancellationToken.None));
    }

    private FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle, bool _)
    {
        _handle = handle;
    }

    public static FakeHandler ForAsync(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle) => new(handle, true);

    public IReadOnlyList<SentRequest> Requests
    {
        get
        {
            lock (_lock)
            {
                return [.. _requests];
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var authorization = request.Headers.Authorization;
        var entry = new SentRequest(
            request.Method.Method,
            request.RequestUri!.PathAndQuery,
            authorization?.Scheme == "Bearer" ? authorization.Parameter : null,
            string.Join(" ", request.Headers.UserAgent.Select(u => u.ToString())),
            Header(request, "Aronia-Client"),
            Header(request, "Aronia-Agent"));
        lock (_lock)
        {
            _requests.Add(entry);
        }
        var response = await _handle(request, cancellationToken).ConfigureAwait(false);
        response.RequestMessage ??= request;
        return response;
    }

    private static string? Header(HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;
}

internal static class Reply
{
    public static HttpResponseMessage Json(string json, int status = 200, params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        foreach (var (name, value) in headers)
        {
            response.Headers.TryAddWithoutValidation(name, value);
        }
        return response;
    }

    public static HttpResponseMessage Problem(int status, string detail, string? hint = null)
    {
        var body = $$$"""{"type":"urn:aronia:problem:test","title":"Problem","status":{{{status}}},"code":"internal","reason":"test","detail":{{{Sample.Json(detail)}}},"hint":{{{Sample.Json(hint)}}}}""";
        return Json(body, status);
    }

    public static HttpResponseMessage Usage(string detail, string pointer = "", string message = "")
    {
        var body = "{\"type\":\"urn:aronia:problem:usage\",\"title\":\"The request is invalid\",\"status\":400,\"code\":\"usage\",\"reason\":\"badInput\",\"detail\":"
            + Sample.Json(detail) + ",\"errors\":[{\"pointer\":" + Sample.Json(pointer) + ",\"code\":\"badInput\",\"message\":" + Sample.Json(message) + "}]}";
        return Json(body, 400);
    }

    public static HttpResponseMessage SelectRefused()
    {
        const string message = "'select' isn't a property here (properties: type, site, q, locale, changeset, deleted, status, editedBy, mediaType, publishUntilFailed, sort, limit, cursor)";
        return Usage("The input for 'entries.find' is invalid: /select " + message, "/select", message);
    }
}

internal static class Sample
{
    public static string Json(string? value) =>
        value is null ? "null" : "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    public const string Base = "https://example.com/";

    public static string Meta(string version = "9.9.9", string environment = "production", string actor = "Ada", string? client = "aronia-cli") =>
        $$$"""{"version":{{{Json(version)}}},"environment":{{{Json(environment)}}},"catalogHash":"h","schemaHash":"h","schemaApplied":true,"actor":{"kind":"user","id":"u1","name":{{{Json(actor)}}},"client":{{{Json(client)}}},"agent":false,"token":"t1"},"scopes":[],"permissions":[],"features":[]}""";

    public static string Schema(params string[] types) =>
        $$$"""{"hash":"h","applied":true,"appliedHash":"h","manifest":{"formatVersion":1,"hash":"h","sites":[],"types":[{{{string.Join(",", types)}}}],"enums":[{"name":"Tone","values":["note","tip"]}],"objects":[]}}""";

    public static string Type(string key, string kind, params string[] fields) =>
        $$$"""{"key":{{{Json(key)}}},"name":{{{Json(key)}}},"label":{{{Json(key)}}},"kind":{{{Json(kind)}}},"fields":[{{{string.Join(",", fields)}}}]}""";

    public static string TitledType(string key, string kind, string? titleField, params string[] fields) =>
        "{\"key\":" + Json(key) + ",\"name\":" + Json(key) + ",\"label\":" + Json(key) + ",\"kind\":" + Json(kind)
        + ",\"titleField\":" + Json(titleField) + ",\"fields\":[" + string.Join(",", fields) + "]}";

    public static string Field(string key, string kind, bool localized = false, bool required = false, string? enumName = null,
        string? format = null, string? targets = null, string? item = null, bool readOnly = false, bool retired = false)
    {
        var extra = "";
        if (enumName is not null) { extra += ",\"enum\":" + Json(enumName); }
        if (format is not null) { extra += ",\"format\":" + Json(format); }
        if (targets is not null) { extra += ",\"targets\":" + targets; }
        if (item is not null) { extra += ",\"item\":" + item; }
        if (readOnly) { extra += ",\"readOnly\":true"; }
        if (retired) { extra += ",\"retired\":true"; }
        return $$$"""{"key":{{{Json(key)}}},"kind":{{{Json(kind)}}},"localized":{{{(localized ? "true" : "false")}}},"required":{{{(required ? "true" : "false")}}}{{{extra}}}}""";
    }

    public static string Sites(params string[] locales)
    {
        var items = locales.Select((s, i) =>
            $$$"""{"id":"site{{{i}}}","locales":[{{{string.Join(",", s.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Json))}}}],"defaultLocale":{{{Json(s.Split(',')[0])}}},"urlStrategy":"path","origin":null,"aliases":[],"indexable":true,"origins":{},"localeAliases":{}}""");
        return $$$"""{"items":[{{{string.Join(",", items)}}}]}""";
    }

    public static string Summary(Guid id, string type, string? title, string status = "published", string? site = "main",
        string? url = "/x", string locales = "en", string updatedAt = "2026-01-01T00:00:00Z", string? scheduledAt = null, string? by = "Ada", string? locale = "en",
        string? fields = null, string? withheld = null)
    {
        var localesJson = string.IsNullOrEmpty(locales) ? "[]" : "[" + string.Join(",", locales.Split(',').Select(Json)) + "]";
        var extra = (fields is null ? "" : ",\"fields\":" + fields) + (withheld is null ? "" : ",\"withheld\":" + withheld);
        return "{\"id\":\"" + id + "\",\"type\":" + Json(type) + ",\"locale\":" + Json(locale) + ",\"title\":" + Json(title)
            + ",\"status\":" + Json(status) + ",\"site\":" + Json(site) + ",\"url\":" + Json(url)
            + ",\"locales\":" + localesJson + ",\"parent\":null,\"updatedAt\":" + Json(updatedAt)
            + ",\"scheduledAt\":" + Json(scheduledAt) + ",\"lastEdit\":{\"at\":" + Json(updatedAt)
            + ",\"by\":{\"kind\":\"user\",\"id\":\"u1\",\"client\":\"aronia-cli\",\"name\":" + Json(by) + "}}" + extra + "}";
    }

    public static string Find(params string[] items) => $$$"""{"items":[{{{string.Join(",", items)}}}],"next":null}""";

    public static string FindPage(IEnumerable<string> items, string? next) =>
        $$$"""{"items":[{{{string.Join(",", items)}}}],"next":{{{Json(next)}}}}""";

    public static string Entry(Guid id, string type, string fieldsJson, string status = "published", string? title = "Title",
        string? url = "/x", string? locale = "en", string locales = "en", string updatedAt = "2026-01-01T00:00:00Z")
    {
        var localesJson = string.IsNullOrEmpty(locales) ? "[]" : "[" + string.Join(",", locales.Split(',').Select(Json)) + "]";
        return "{\"id\":\"" + id + "\",\"type\":" + Json(type) + ",\"locale\":" + Json(locale)
            + ",\"sys\":{\"site\":\"main\",\"status\":" + Json(status) + ",\"title\":" + Json(title)
            + ",\"url\":" + Json(url) + ",\"locales\":" + localesJson
            + ",\"version\":null,\"revision\":1,\"createdAt\":" + Json(updatedAt) + ",\"updatedAt\":" + Json(updatedAt)
            + ",\"publishedAt\":null,\"firstPublishedAt\":null,\"parent\":null},\"fields\":" + fieldsJson + "}";
    }

    public static FakeHandler Host(string schemaTypes, Func<HttpRequestMessage, HttpResponseMessage?>? content = null, string? sites = null)
    {
        var sitesJson = sites ?? Sites("en,nb");
        return new FakeHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta")
            {
                return Reply.Json(Meta());
            }
            if (path == "/api/authoring/v1/schema")
            {
                return Reply.Json(Schema(schemaTypes));
            }
            if (path == "/api/authoring/v1/sites")
            {
                return Reply.Json(sitesJson);
            }
            if (content?.Invoke(request) is { } response)
            {
                return response;
            }
            return Reply.Problem(404, "not found");
        });
    }

    public static async Task<Workspace> OpenWorkspaceAsync(FakeHandler handler, string? token = "tok", bool agent = false,
        Func<DateTimeOffset>? now = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        var session = new HostSession(new Uri(Base), token, agent, handler, null, delay ?? ((_, _) => Task.CompletedTask), null, now);
        return await Workspace.ConnectAsync(new EnvironmentRef("test", new Uri(Base), null, true), session, CancellationToken.None);
    }

    public static async Task WaitCompleteAsync(ITable table, int timeoutMs = 10000)
    {
        if (table.Loading.Complete)
        {
            return;
        }
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            if (table.Loading.Complete)
            {
                done.TrySetResult();
            }
        }
        table.Changed += Check;
        Check();
        await done.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
    }

    public static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition was not met in time.");
            }
            await Task.Delay(10);
        }
    }
}

public enum FakeSelectMode { Supported, Ignored, Refused }

internal sealed record FakeEntry(Guid Id, string Fields = "{}", string Title = "Title", string Status = "published",
    string UpdatedAt = "2026-01-01T00:00:00Z", string? Withheld = null, string Type = "article");

/// <summary>A fake Aronia host that is new (select supported), or old and ignores or refuses select.</summary>
internal sealed class FakeHost
{
    private readonly string _schemaTypes;
    private readonly string _sitesJson;
    private readonly FakeHandler _handler;

    public FakeHost(string schemaTypes, IEnumerable<FakeEntry> entries, FakeSelectMode select = FakeSelectMode.Supported,
        int? maxPage = null, string? sites = null)
    {
        _schemaTypes = schemaTypes;
        _sitesJson = sites ?? Sample.Sites("en,nb");
        Entries = [.. entries];
        Select = select;
        MaxPage = maxPage;
        _handler = new FakeHandler((request, _) => Handle(request));
    }

    public List<FakeEntry> Entries { get; set; }
    public FakeSelectMode Select { get; set; }
    /// <summary>A host-side cap on a page's entries, as a page cut short by size is.</summary>
    public int? MaxPage { get; set; }
    public Func<HttpRequestMessage, HttpResponseMessage?>? Intercept { get; set; }
    public FakeHandler Handler => _handler;

    public HttpResponseMessage Handle(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        switch (path)
        {
            case "/api/authoring/v1/meta":
                return Reply.Json(Sample.Meta());
            case "/api/authoring/v1/schema":
                return Reply.Json(Sample.Schema(_schemaTypes));
            case "/api/authoring/v1/sites":
                return Reply.Json(_sitesJson);
        }
        if (Intercept?.Invoke(request) is { } answer)
        {
            return answer;
        }
        if (path == "/api/authoring/v1/entries")
        {
            var select = UrlQuery.Value(request.RequestUri, "select");
            if (select is not null && Select == FakeSelectMode.Refused)
            {
                return Reply.SelectRefused();
            }
            var withFields = select is not null && Select == FakeSelectMode.Supported;
            var limitText = UrlQuery.Value(request.RequestUri, "limit");
            var limit = int.TryParse(limitText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 20;
            if (MaxPage is { } max)
            {
                limit = Math.Min(limit, max);
            }
            var type = UrlQuery.Value(request.RequestUri, "type");
            var matching = Entries.Where(e => type is null || e.Type == type).ToList();
            var cursor = UrlQuery.Value(request.RequestUri, "cursor");
            var start = int.TryParse(cursor, NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset) ? offset : 0;
            var end = Math.Min(matching.Count, start + Math.Max(1, limit));
            var items = matching.Skip(start).Take(end - start).Select(e => Sample.Summary(e.Id, e.Type, e.Title, status: e.Status,
                updatedAt: e.UpdatedAt, fields: withFields ? e.Fields : null, withheld: withFields ? e.Withheld : null));
            var next = end < matching.Count ? end.ToString(CultureInfo.InvariantCulture) : null;
            return Reply.Json(Sample.FindPage(items, next));
        }
        if (path.StartsWith("/api/authoring/v1/entries/", StringComparison.Ordinal))
        {
            var id = Guid.Parse(path["/api/authoring/v1/entries/".Length..]);
            var entry = Entries.FirstOrDefault(e => e.Id == id);
            return entry is null
                ? Reply.Problem(404, "gone")
                : Reply.Json(Sample.Entry(id, entry.Type, entry.Fields, status: entry.Status, title: entry.Title, updatedAt: entry.UpdatedAt));
        }
        return Reply.Problem(404, "not found");
    }
}

internal sealed class TestColumn : Column
{
    private readonly Cell[] _states;
    private readonly string?[] _texts;
    private readonly double[] _numbers;
    private readonly string[]? _categories;
    private readonly int[]? _indices;

    public TestColumn(string key, ColumnKind kind, string?[] texts, double[]? numbers = null, string[]? categories = null,
        int[]? indices = null, Cell[]? states = null) : base(key, kind)
    {
        _texts = texts;
        _states = states ?? texts.Select(t => t is null ? Cell.Null : Cell.Value).ToArray();
        _numbers = numbers ?? Enumerable.Repeat(double.NaN, texts.Length).ToArray();
        _categories = categories;
        _indices = indices;
    }

    public override Cell State(int row) => _states[row];
    public override string? Text(int row) => _texts[row];
    public override double Number(int row) => _numbers[row];
    public override IReadOnlyList<string>? Categories => _categories;
    public override int Category(int row) => _indices?[row] ?? -1;
    public override int Compare(int a, int b) => string.Compare(_texts[a], _texts[b], StringComparison.OrdinalIgnoreCase);
}

internal sealed class TestTable : ITable
{
    private readonly Guid[] _ids;

    public TestTable(TypeInfo type, Column[] columns, string[] titles)
    {
        Type = type;
        Columns = columns;
        Titles = titles;
        _ids = Enumerable.Range(0, titles.Length).Select(_ => Guid.NewGuid()).ToArray();
    }

    public string[] Titles { get; }
    public TypeInfo Type { get; }
    public string? Locale => null;
    public IReadOnlyList<Column> Columns { get; }
    public int Count => Titles.Length;
    public Loading Loading => new(Count, Count, true, false, null) { ListingDone = true };
    public event Action? Changed
    {
        add { }
        remove { }
    }

    public Guid Id(int row) => _ids[row];
    public string Title(int row) => Titles[row];
    public string Status(int row) => "published";
    public int? RowOf(Guid id) => Array.IndexOf(_ids, id) is var index and >= 0 ? index : null;

    public static TestTable Of(string[] titles, params Column[] columns) =>
        new(new TypeInfo("article", "Article", "entry", null, null, []), columns, titles);
}

internal sealed class FakeClock(DateTimeOffset start)
{
    private DateTimeOffset _now = start;
    public DateTimeOffset Now => _now;
    public void Advance(TimeSpan by) => _now += by;
    public DateTimeOffset Read() => _now;
}

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aronia-devtools-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }
}

internal static class UrlQuery
{
    public static string? Value(Uri uri, string name)
    {
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var at = part.IndexOf('=');
            var key = at < 0 ? part : part[..at];
            if (key == name)
            {
                return at < 0 ? "" : Uri.UnescapeDataString(part[(at + 1)..]);
            }
        }
        return null;
    }
}

internal static class TestCli
{
    public static CliContext Make(string configDirectory, string workingDirectory, Dictionary<string, string?>? environment = null,
        Func<HttpMessageHandler>? handler = null, Func<string, bool>? openBrowser = null)
    {
        return new CliContext
        {
            Out = TextWriter.Null,
            Error = TextWriter.Null,
            IsTerminal = false,
            IsInteractive = false,
            WorkingDirectory = workingDirectory,
            OpenBrowser = openBrowser ?? (url => throw new InvalidOperationException($"No browser in this test: {url}")),
            GetEnvironmentVariable = name =>
            {
                if (name == "ARONIA_CONFIG_DIR")
                {
                    return configDirectory;
                }
                return environment is not null && environment.TryGetValue(name, out var value) ? value : null;
            },
            CreateHttpHandler = handler ?? (() => throw new InvalidOperationException("No HTTP handler in this test.")),
        };
    }
}
