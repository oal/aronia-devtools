using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Aronia.DevTools.Core;

/// <summary>The operations that take several calls under one review: the host does one step a call, and says whether there is more.</summary>
public static class Stepped
{
    public static bool Is(Operation operation) => SyncPull.Is(operation) || FetchFiles.Is(operation);

    /// <summary>The same input without a property, or with another value of it. The host reads names without regard to case, so every spelling goes.</summary>
    internal static OperationCall With(OperationCall call, string name, string? value)
    {
        using var input = JsonDocument.Parse(call.Json);
        bool Named(JsonProperty property) => property.Name.Equals(name, StringComparison.OrdinalIgnoreCase);
        if (value is null && !input.RootElement.EnumerateObject().Any(Named))
        {
            return call;
        }
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            foreach (var property in input.RootElement.EnumerateObject().Where(p => !Named(p)))
            {
                writer.WritePropertyName(property.Name);
                writer.WriteRawValue(property.Value.GetRawText());
            }
            if (value is not null)
            {
                writer.WriteString(name, value);
            }
            writer.WriteEndObject();
        }
        return call with { Json = Encoding.UTF8.GetString(stream.ToArray()) };
    }
}

/// <summary>Pulling content from another environment. Names are compared as they are written, here and below.</summary>
public static class SyncPull
{
    public const string Name = "sync.pull";

    public static bool Is(Operation operation) => string.Equals(operation.Name, Name, StringComparison.Ordinal);

    /// <summary>The call of every step after the first: the same input without <c>reset</c>, which would start the pull over.</summary>
    public static OperationCall Following(OperationCall call) => Stepped.With(call, "reset", null);
}

/// <summary>Fetching the files that pulled content still has at its source, a page a call.</summary>
public static class FetchFiles
{
    public const string Name = "sync.fetchFiles";

    public static bool Is(Operation operation) => string.Equals(operation.Name, Name, StringComparison.Ordinal);

    /// <summary>The call of the page that starts after <paramref name="next"/>, which the page before it gave.</summary>
    public static OperationCall Following(OperationCall call, string next) => Stepped.With(call, "after", next);
}

/// <summary>Sending a page of another environment's changes to this one.</summary>
public static class SyncPush
{
    public const string Name = "sync.push";

    public static bool Is(Operation operation) => string.Equals(operation.Name, Name, StringComparison.Ordinal);
}

/// <summary>Making a restored database this environment's own, which revokes the tokens and sessions that came with it.</summary>
public static class Adopt
{
    public const string Name = "environment.adopt";

    public static bool Is(Operation operation) => string.Equals(operation.Name, Name, StringComparison.Ordinal);
}
