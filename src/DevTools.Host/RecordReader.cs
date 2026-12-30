using System.Globalization;
using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// The small things every listing reads its answer with: JSON values, times as UTC ticks, names, and a section
/// whose failure becomes a note instead of losing the detail.
/// </summary>
internal static class RecordReader
{
    public const int PageSize = 100;

    public static async Task<JsonDocument> GetAsync(Workspace workspace, string path, CancellationToken ct) =>
        await workspace.Session.GetJsonAsync(path, RequestPriority.Person, ct).ConfigureAwait(false);

    /// <summary>
    /// GETs a listing that needs the admin scope. When the host refuses because this sign-in lacks that scope, the
    /// refusal says so and names <c>aronia login --admin</c> for this environment; a role's missing permission keeps
    /// the host's own words.
    /// </summary>
    public static async Task<JsonDocument> GetAdminAsync(Workspace workspace, string path, CancellationToken ct)
    {
        try
        {
            return await GetAsync(workspace, path, ct).ConfigureAwait(false);
        }
        catch (DevToolsException e) when (IsMissingScope(e))
        {
            var environment = workspace.Environment.Name;
            throw new DevToolsException(Failure.Refused,
                $"Admin rights are missing for {environment}: {e.Message}",
                $"Sign in with admin rights for {environment}: aronia login --admin --env {environment}", e);
        }
    }

    private static bool IsMissingScope(DevToolsException e) =>
        e.Failure == Failure.Refused && e.InnerException is HostStatusException { Reason: "missingScope" };

    private static bool IsAdminRefusal(DevToolsException e) =>
        e.Failure == Failure.Refused && e.InnerException is DevToolsException inner && IsMissingScope(inner);

    public static string PageUrl(string path, string name, string? after)
    {
        if (string.IsNullOrEmpty(after))
        {
            return path;
        }
        var separator = path.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return $"{path}{separator}{name}={Uri.EscapeDataString(after)}";
    }

    public static Value Text(string? text, Tone tone = Tone.Plain, Target? target = null) =>
        new(text, double.NaN, tone, target);

    public static Value Number(int? number, Tone tone = Tone.Plain) =>
        number is null ? new Value(null) : new Value(number.Value.ToString(CultureInfo.InvariantCulture), number.Value, tone);

    public static Value Number(long? number, Tone tone = Tone.Plain) =>
        number is null ? new Value(null) : new Value(number.Value.ToString(CultureInfo.InvariantCulture), number.Value, tone);

    /// <summary>A count, shown with the UI's thousands separator; its number stays the raw count.</summary>
    public static Value Count(int? number, Tone tone = Tone.Plain) =>
        number is null ? new Value(null) : new Value(number.Value.ToString("N0", CultureInfo.InvariantCulture), number.Value, tone);

    public static Value Count(long? number, Tone tone = Tone.Plain) =>
        number is null ? new Value(null) : new Value(number.Value.ToString("N0", CultureInfo.InvariantCulture), number.Value, tone);

    /// <summary>A time as the entry table shows it, with UTC ticks to sort by.</summary>
    public static Value Time(long ticks, Tone tone = Tone.Plain) =>
        ticks == 0 ? new Value(null) : new Value(DateData.Format(ticks, withTime: true), ticks, tone);

    public static Value Time(JsonElement obj, string name, Tone tone = Tone.Plain) => Time(JsonValues.Ticks(obj, name), tone);

    public static Value YesNo(bool? value, Tone tone = Tone.Plain) =>
        value is null ? new Value(null) : Text(value.Value ? "yes" : "no", tone);

    public static bool? Bool(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value)
            && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    public static int? Int(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number)
        {
            return null;
        }
        if (value.TryGetInt32(out var number))
        {
            return number;
        }
        return value.TryGetDouble(out var real) && real >= int.MinValue && real <= int.MaxValue ? (int)real : null;
    }

    public static long? Long(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number)
        {
            return null;
        }
        return value.TryGetInt64(out var number) ? number : null;
    }

    public static long FirstTicks(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return 0;
        }
        foreach (var name in names)
        {
            var ticks = JsonValues.Ticks(obj, name);
            if (ticks != 0)
            {
                return ticks;
            }
        }
        return 0;
    }

    public static string? ActorName(JsonElement actor)
    {
        if (actor.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        return JsonValues.String(actor, "name") ?? JsonValues.String(actor, "id");
    }

    public static IReadOnlyList<string> Strings(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        var result = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
            {
                result.Add(text);
            }
        }
        return result;
    }

    public static string Join(IReadOnlyList<string> values) => values.Count == 0 ? "" : string.Join(", ", values);

    public static string ListText(JsonElement obj, string name, Func<string, string>? nameOf = null)
    {
        var values = Strings(obj, name);
        return nameOf is null ? Join(values) : Join([.. values.Select(nameOf)]);
    }

    /// <summary>An array's values, or null when it is missing or empty.</summary>
    public static string? FilterText(JsonElement obj, string name, Func<string, string>? nameOf = null)
    {
        var values = Strings(obj, name);
        if (values.Count == 0)
        {
            return null;
        }
        return nameOf is null ? Join(values) : Join([.. values.Select(nameOf)]);
    }

    /// <summary>An array's values, "all" when it is present and empty (no filter), null when it is missing.</summary>
    public static string? FilterAllText(JsonElement obj, string name, Func<string, string>? nameOf = null)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        var values = Strings(obj, name);
        if (values.Count == 0)
        {
            return "all";
        }
        return nameOf is null ? Join(values) : Join([.. values.Select(nameOf)]);
    }

    /// <summary>The first line of a text, for a cell or a fact that may quote a stack trace.</summary>
    public static string? FirstLine(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }
        var end = text.IndexOfAny(['\r', '\n']);
        return end < 0 ? text : text[..end];
    }

    /// <summary>Adds a fact unless its value has nothing to show (null or empty text).</summary>
    public static void AddFact(List<Fact> facts, string label, Value? value)
    {
        if (value?.Text is { Length: > 0 })
        {
            facts.Add(new Fact(label, value));
        }
    }

    public static string? Link(string? title, string? url)
    {
        if (!string.IsNullOrEmpty(title) && !string.IsNullOrEmpty(url) && !title.Equals(url, StringComparison.Ordinal))
        {
            return $"{title} ({url})";
        }
        return title is { Length: > 0 } ? title : url is { Length: > 0 } ? url : null;
    }

    /// <summary>Runs a section's request: a refusal or other failure becomes the section's note; a lost sign-in or cancellation is thrown.</summary>
    public static async Task<Section> SectionAsync(Func<Task<Section>> read, Func<string, Section> failed)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DevToolsException e) when (e.Failure == Failure.NotSignedIn || IsAdminRefusal(e))
        {
            throw;
        }
        catch (DevToolsException e)
        {
            return failed(ProblemText(e));
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException)
        {
            return failed(e.Message);
        }
    }

    public static string ProblemText(DevToolsException e) =>
        string.IsNullOrEmpty(e.Hint) ? e.Message : $"{e.Message} {e.Hint}";
}
