using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Aronia.Cli.Host;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// An operation's call as HTTP: the input's path parameters in the path, and the rest in the query (GET and DELETE, as the host documents them) or the body.
/// Making one sends nothing. An input that can't be sent as it is written is refused, since the host would read it as something else.
/// </summary>
internal sealed class CallRequest
{
    public const string Api = "api/authoring/v1/";

    /// <summary>What the host reads from the query for itself. An input with one of these could turn a dry run into a real call, or the reverse.</summary>
    private static readonly string[] Reserved = ["dryRun", "confirmToken"];

    private CallRequest(HttpMethod method, Uri url, string? body)
    {
        (Method, Url, Body) = (method, url, body);
        DryRunUrl = new Uri(url.AbsoluteUri + (url.Query.Length > 0 ? "&" : "?") + "dryRun=true");
    }

    public HttpMethod Method { get; }
    public Uri Url { get; }
    public Uri DryRunUrl { get; }
    public string? Body { get; }

    /// <summary>Makes the body of an upload, a new one for each sending. Null for every other call.</summary>
    public Func<UploadBody>? File { get; private init; }

    /// <summary>The body as bytes that are sent as they are, instead of <see cref="Body"/>. A page of a push may have many megabytes.</summary>
    public byte[]? Bytes { get; private init; }

    /// <summary>The same call with a file as its body.</summary>
    public CallRequest With(Func<UploadBody> file) => new(Method, Url, null) { File = file };

    /// <summary>The same call with this JSON as its body, which is neither read nor copied.</summary>
    public CallRequest With(byte[] json) => new(Method, Url, null) { Bytes = json };

    /// <summary>The call's JSON, which must be an object without a property given twice: the host might go by the other one.</summary>
    public static JsonDocument Input(OperationCall call)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(call.Json, new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
        catch (JsonException e)
        {
            throw Invalid("", $"The input isn't valid JSON: {e.Message}");
        }
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw Invalid("", "The input must be a JSON object.");
        }
        return document;
    }

    public static CallRequest Make(Uri baseUrl, HostOperation operation, OperationCall call, JsonElement input)
    {
        var name = operation.Operation.Name;
        if (!CatalogPaths.IsHostPath(operation.Path))
        {
            throw new DevToolsException(Failure.Unexpected, $"The host gives '{operation.Path}' as the path of {name}, which isn't a path on the host. Nothing was sent.");
        }
        var inPath = new HashSet<string>(StringComparer.Ordinal);
        var path = string.Join('/', operation.Path.TrimStart('/').Split('/').Select(segment => Segment(segment, input, inPath)));
        var method = new HttpMethod(operation.Method.ToUpperInvariant());
        var query = "";
        string? body = null;
        if (method == HttpMethod.Get || method == HttpMethod.Delete)
        {
            query = Query(input, inPath);
        }
        else
        {
            body = inPath.Count == 0 ? call.Json : Without(input, inPath);
        }
        var expected = baseUrl.AbsolutePath + Api + path;
        // The path must come through as it was made. One that .NET shortens (a "..") would be another operation's.
        if (!Uri.TryCreate(baseUrl, Api + path + query, out var url) || !CatalogPaths.IsOnHost(baseUrl, url) || url.AbsolutePath != expected)
        {
            throw new DevToolsException(Failure.Unexpected, $"The address of {name} with this input isn't below {baseUrl.GetLeftPart(UriPartial.Path)}{Api}. Nothing was sent.");
        }
        return new CallRequest(method, url, body);
    }

    private static string Segment(string segment, JsonElement input, HashSet<string> inPath)
    {
        if (!segment.Contains('{') && !segment.Contains('}'))
        {
            return segment;
        }
        var name = segment.Trim('{', '}');
        if (segment != "{" + name + "}" || name.Length == 0)
        {
            throw new DevToolsException(Failure.Unexpected, $"The path segment '{segment}' can't be filled in. Nothing was sent.");
        }
        var value = input.TryGetProperty(name, out var given) && given.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.Null)
            ? Text(name, given) : "";
        if (value is "" or "." or "..")
        {
            throw Invalid(name, value.Length == 0 ? "is required, as a single value" : $"can't be '{value}'");
        }
        inPath.Add(name);
        return Uri.EscapeDataString(value);
    }

    private static string Query(JsonElement input, HashSet<string> inPath)
    {
        var parts = new List<string>();
        foreach (var property in input.EnumerateObject().Where(p => !inPath.Contains(p.Name) && p.Value.ValueKind != JsonValueKind.Null))
        {
            if (Reserved.Contains(property.Name, StringComparer.OrdinalIgnoreCase))
            {
                throw Invalid(property.Name, "isn't an input: the window decides it");
            }
            if (property.Value.ValueKind != JsonValueKind.Array)
            {
                parts.Add(Part(property.Name, Text(property.Name, property.Value)));
                continue;
            }
            foreach (var item in property.Value.EnumerateArray())
            {
                var text = Text(property.Name, item);
                if (text.Contains(',') || text.Trim().Length == 0)
                {
                    throw Invalid(property.Name, "has a value that is empty or has a comma, which the host would read as another list");
                }
                parts.Add(Part(property.Name, text));
            }
        }
        return parts.Count == 0 ? "" : "?" + string.Join('&', parts);

        static string Part(string name, string value) => $"{Uri.EscapeDataString(name)}={Uri.EscapeDataString(value)}";
    }

    /// <summary>A string as it is, and anything else as its JSON.</summary>
    private static string Text(string name, JsonElement value)
    {
        try
        {
            return value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        }
        catch (InvalidOperationException)
        {
            throw Invalid(name, "isn't valid text");
        }
    }

    private static string Without(JsonElement input, HashSet<string> inPath)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            foreach (var property in input.EnumerateObject().Where(p => !inPath.Contains(p.Name)))
            {
                writer.WritePropertyName(property.Name);
                // As it was written, so that a number keeps every digit.
                writer.WriteRawValue(property.Value.GetRawText());
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>An input refused here, before anything is sent.</summary>
    public static DevToolsException Invalid(string property, string message)
    {
        var pointer = property.Length == 0 ? "" : "/" + property.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
        return new DevToolsException(Failure.Refused, property.Length == 0 ? message : $"'{property}' {message}.") { Errors = [new InputError(pointer, message)] };
    }
}
