#pragma warning disable xUnit1051
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;

namespace DevTools.Host.Tests;

/// <summary>One upload as it came over the wire.</summary>
internal sealed class Arrived
{
    public string? Key { get; set; }
    public string? Bearer { get; set; }
    public string Name { get; set; } = "";
    /// <summary>How many bytes of the body came.</summary>
    public long Bytes { get; set; }
    /// <summary>Whether the body came to its end, so that a host takes the file.</summary>
    public bool Whole { get; set; }
    public string? Sha { get; set; }
}

/// <summary>
/// An Aronia host on a real socket, for what only a connection shows: a body that is cut off, and an answer that is lost. It treats a file as Aronia does.
/// A body without an end leaves nothing. The same bytes are kept once. A key that it knows gives the first answer again, whatever file came with it.
/// </summary>
internal sealed class UploadHost : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Dictionary<string, string> _keys = [];
    private readonly Lock _lock = new();
    public List<Arrived> Uploads { get; } = [];
    public List<string> Requests { get; } = [];
    /// <summary>What it keeps: the bytes by their hash, or by the one of the file that was sent when it changed them.</summary>
    public Dictionary<string, byte[]> Files { get; } = [];
    public Dictionary<string, string> Sources { get; } = [];
    public Dictionary<string, string> Names { get; } = [];
    public FakeClock Clock { get; } = new(DateTimeOffset.UtcNow);
    public string Environment { get; init; } = "development";

    /// <summary>Answers an upload before its body is read. Gets its number from 1.</summary>
    public Func<int, string?> Refuse { get; set; } = _ => null;
    /// <summary>After how many bytes of the body the connection breaks. Null for never.</summary>
    public Func<int, long?> Break { get; set; } = _ => null;
    /// <summary>Whether the answer is lost after the host has done its part.</summary>
    public Func<int, bool> Lose { get; set; } = _ => false;
    /// <summary>Waits before it reads on in a body.</summary>
    public Func<long, Task> Slowly { get; set; } = _ => Task.CompletedTask;
    /// <summary>What the host does to a file before it keeps it.</summary>
    public Func<byte[], byte[]> Change { get; set; } = b => b;
    /// <summary>What it says of the operations, and in the answer to an upload.</summary>
    public Func<string, string> Catalog { get; set; } = t => t;
    public Func<string, string> Rewrite { get; set; } = t => t;
    /// <summary>Whether a question about a file goes wrong.</summary>
    public Func<bool> Silent { get; set; } = () => false;
    /// <summary>Answers any other GET. Gets the path and the stream to write the whole answer on.</summary>
    public Func<string, Stream, Task<bool>> Other { get; set; } = (_, _) => Task.FromResult(false);

    public UploadHost() { _listener.Start(); _ = AcceptAsync(); }

    public Uri Url => new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");

    public async Task<Workspace> OpenAsync(TimeSpan? writeTimeout = null, Func<string, CancellationToken, Task<string?>>? renew = null)
    {
        var session = new HostSession(Url, "tok", false, null, renew, (_, _) => Task.CompletedTask, null, Clock.Read, writeTimeout);
        return await Workspace.ConnectAsync(new EnvironmentRef("local", Url, null, true), session, CancellationToken.None);
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true) { var client = await _listener.AcceptTcpClientAsync(); _ = Task.Run(() => ServeAsync(client)); }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            while (await HeadAsync(stream) is { } head && await AnswerAsync(stream, head)) { }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    private static async Task<string?> HeadAsync(NetworkStream stream)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (await stream.ReadAsync(one) > 0)
        {
            bytes.Add(one[0]);
            if (bytes.Count > 3 && bytes[^4] == '\r' && bytes[^3] == '\n' && bytes[^2] == '\r' && bytes[^1] == '\n') { return Encoding.UTF8.GetString([.. bytes]); }
        }
        return null;
    }

    private async Task<bool> AnswerAsync(NetworkStream stream, string head)
    {
        var lines = head.Split("\r\n");
        var (method, path) = (lines[0].Split(' ')[0], lines[0].Split(' ')[1]["/api/authoring/v1/".Length..]);
        string? Header(string name) => lines.FirstOrDefault(l => l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))?[(name.Length + 1)..].Trim();
        lock (_lock) { Requests.Add($"{method} {path}"); }
        if (method == "POST" && path == "uploads") { return await UploadAsync(stream, Header); }
        if (path.StartsWith("uploads/", StringComparison.Ordinal) && !path.Split('?')[0].EndsWith("/file", StringComparison.Ordinal))
        {
            if (Silent()) { return false; }
            string? found;
            lock (_lock) { found = path["uploads/".Length..] is var sha && Files.ContainsKey(sha) ? sha : Sources.GetValueOrDefault(sha); }
            await SayAsync(stream, found is null ? 404 : 200, found is null ? Problem("notFound", "blob", 404, "There is no such file.") : Blob(found));
            return true;
        }
        if (await Other(path, stream)) { return true; }
        var body = path.Split('?')[0] switch
        {
            "meta" => Sample.Meta(environment: Environment),
            "schema" => Sample.Schema(Sample.Type("image", "asset", Sample.Field("blob", "blob"))),
            "sites" => Sample.Sites("en,nb"),
            "operations" => Catalog(OperationFixture.OperationsPage()),
            "access" => OperationFixture.Access,
            _ => null,
        };
        await SayAsync(stream, body is null ? 404 : 200, body ?? Problem("notFound", "route", 404, "Nothing here."));
        return true;
    }

    private async Task<bool> UploadAsync(NetworkStream stream, Func<string, string?> header)
    {
        int number;
        var upload = new Arrived { Key = header("Idempotency-Key"), Bearer = header("Authorization") };
        lock (_lock) { Uploads.Add(upload); number = Uploads.Count; }
        if (Refuse(number) is { } refusal)
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(refusal));
            return false;
        }
        if (header("Expect") is not null) { await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray()); }
        var (length, limit) = (long.Parse(header("Content-Length")!, System.Globalization.CultureInfo.InvariantCulture), Break(number));
        using var body = new MemoryStream();
        var buffer = new byte[32 * 1024];
        while (body.Length < length)
        {
            await Slowly(body.Length);
            if (body.Length >= limit) { return false; }
            var count = 0;
            try { count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, Math.Min(length, limit ?? length) - body.Length))); } catch (IOException) { }
            if (count == 0) { return false; }
            body.Write(buffer, 0, count);
            upload.Bytes = body.Length;
        }
        var all = body.ToArray();
        var start = all.AsSpan().IndexOf("\r\n\r\n"u8) + 4;
        var end = all.AsSpan().LastIndexOf("\r\n--"u8);
        var part = Encoding.ASCII.GetString(all, 0, start);
        upload.Name = Uri.UnescapeDataString(part.Split("filename*=UTF-8''")[1].Split("\r\n")[0]);
        var sent = all[start..end];
        upload.Sha = Hash(sent);
        string answer;
        var known = false;
        lock (_lock)
        {
            if (_keys.TryGetValue(upload.Key!, out var first)) { (answer, known) = (first, true); }
            else
            {
                var kept = Change(sent);
                var sha = Hash(kept);
                var made = Files.TryAdd(sha, kept);
                Names.TryAdd(sha, upload.Name);
                if (sha != upload.Sha) { Sources[upload.Sha] = sha; }
                answer = _keys[upload.Key!] = $$"""{"blob":{{Blob(sha, upload.Name)}},"created":{{(made ? "true" : "false")}}}""";
            }
            upload.Whole = true;
        }
        if (Lose(number)) { return false; }
        await SayAsync(stream, 201, Rewrite(answer), known ? "Aronia-Idempotent-Replay: true\r\n" : "");
        return true;
    }

    /// <param name="name">An answer to an upload has the name that came with it, and any other the first one.</param>
    private string Blob(string sha, string? name = null) =>
        $$"""{"sha256":"{{sha}}","size":{{Files[sha].Length}},"mediaType":"{{HostFiles.Sniff(Files[sha])}}","width":null,"height":null,"duration":null,"name":{{Sample.Json(name ?? Names.GetValueOrDefault(sha, "kept.bin"))}},"createdAt":"2026-01-01T00:00:00Z"}""";

    public string Keep(byte[] bytes, string name) { var sha = Hash(bytes); (Files[sha], Names[sha]) = (bytes, name); return sha; }

    public static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string Problem(string code, string reason, int status, string detail) =>
        $$"""{"type":"urn:aronia:problem:{{code}}","title":"Problem","status":{{status}},"code":"{{code}}","reason":"{{reason}}","detail":{{Sample.Json(detail)}}}""";

    public static string Raw(int status, string body, string headers = "") =>
        $"HTTP/1.1 {status} Said\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n{headers}\r\n{body}";

    public static Task SayAsync(Stream stream, int status, string body, string headers = "") => stream.WriteAsync(Encoding.UTF8.GetBytes(Raw(status, body, headers))).AsTask();

    public void Dispose() => _listener.Stop();
}
