using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Aronia.DevTools.Core;

/// <summary>The one operation that takes several steps under one review: the host does one step a call, and says whether there is more.</summary>
public static class SyncPull
{
    public const string Name = "sync.pull";

    /// <summary>The name is compared as it is written.</summary>
    public static bool Is(Operation operation) => string.Equals(operation.Name, Name, StringComparison.Ordinal);

    /// <summary>
    /// The call of every step after the first: the same input without <c>reset</c>, which would start the pull over. The host reads names without regard to case.
    /// </summary>
    public static OperationCall Following(OperationCall call)
    {
        using var input = JsonDocument.Parse(call.Json);
        static bool Resets(JsonProperty property) => property.Name.Equals("reset", StringComparison.OrdinalIgnoreCase);
        if (!input.RootElement.EnumerateObject().Any(Resets))
        {
            return call;
        }
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            foreach (var property in input.RootElement.EnumerateObject().Where(p => !Resets(p)))
            {
                writer.WritePropertyName(property.Name);
                writer.WriteRawValue(property.Value.GetRawText());
            }
            writer.WriteEndObject();
        }
        return call with { Json = Encoding.UTF8.GetString(stream.ToArray()) };
    }
}
