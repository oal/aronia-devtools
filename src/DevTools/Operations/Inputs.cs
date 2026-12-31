using System.Globalization;
using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>What the parts of a form need to know of inputs and operations, in words and without controls.</summary>
public static class Inputs
{
    /// <summary>Whether a value can be edited by the control of its input's kind. Any other value is edited as JSON, so that it isn't lost.</summary>
    public static bool Fits(Input input, JsonElement value) => value.ValueKind == JsonValueKind.Null || (input.Many ? value.ValueKind == JsonValueKind.Array : input.Kind switch
    {
        InputKind.Integer or InputKind.Number => value.ValueKind == JsonValueKind.Number,
        InputKind.Switch => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        InputKind.Object => value.ValueKind == JsonValueKind.Object,
        InputKind.Choice => ChoiceOf(input, value) is not null,
        InputKind.Json => true,
        _ => value.ValueKind == JsonValueKind.String,
    });

    public static Core.Choice? ChoiceOf(Input input, JsonElement value) =>
        input.Choices.FirstOrDefault(c => JsonEdit.TryRead(c.Json, out var json, out _) && JsonElement.DeepEquals(json, value));

    /// <summary>What the state is called when it isn't an ordinary value. The three states must never be taken for each other, nor for an empty value.</summary>
    public static string? State(JsonElement? value, bool required) => value switch
    {
        null => required ? "not filled in" : "left out",
        { ValueKind: JsonValueKind.Null } => "null",
        { ValueKind: JsonValueKind.String } s when s.ValueEquals("") => "empty text",
        { ValueKind: JsonValueKind.Array } a when a.GetArrayLength() == 0 => "empty list",
        { ValueKind: JsonValueKind.Object } o when !o.EnumerateObject().MoveNext() => "empty object",
        _ => null,
    };

    /// <summary>What a text says as a kind. No value and no error means that it says nothing, so the input is left out.</summary>
    public static (JsonElement? Value, string? Error) Read(InputKind kind, string text)
    {
        if (kind == InputKind.Text) { return (JsonEdit.Text(text), null); }
        text = text.Trim();
        if (text.Length == 0) { return (null, null); }
        switch (kind)
        {
            case InputKind.Integer:
                return JsonEdit.TryRead(text, out var whole, out _) && whole.ValueKind == JsonValueKind.Number && whole.TryGetInt64(out _) ? (whole, null) : (null, "Write a whole number, such as 25.");
            case InputKind.Number:
                return JsonEdit.TryRead(text, out var number, out _) && number.ValueKind == JsonValueKind.Number ? (number, null) : (null, "Write a number with a point, such as 0.75.");
            case InputKind.Time:
                return Time(text) is { } time ? (JsonEdit.Text(time), null) : (null, "Write a date such as 2027-06-01 or a time such as 2027-06-01 14:30, in UTC.");
            case InputKind.Json:
                return JsonEdit.TryRead(text, out var json, out var error) ? (json, null) : (null, error);
            default: return (JsonEdit.Text(text), null);
        }
    }

    private static readonly string[] Short = ["yyyy-MM-dd", "yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss"];

    /// <summary>A time as the host takes it. One with its zone stays as it is typed, and any other is in UTC.</summary>
    public static string? Time(string text)
    {
        if (DateTime.TryParseExact(text, Short, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) { return Text(new DateTimeOffset(time, TimeSpan.Zero)); }
        return text.Length > 16 && text[10] is 'T' or 't' && (text[^1] is 'Z' or 'z' || text[^6] is '+' or '-') && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? text : null;
    }

    public static string Text(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    /// <summary>What a kind and its limits ask for, in a few words.</summary>
    public static string About(Input input)
    {
        var one = input.Kind switch
        {
            InputKind.Text => "text", InputKind.Integer => "whole number", InputKind.Number => "number", InputKind.Switch => "true or false", InputKind.Time => "time", InputKind.Choice => "choice", InputKind.Id => "id",
            InputKind.Entry => "entry", InputKind.Type => "content type", InputKind.Site => "site", InputKind.Locale => "locale", InputKind.Changeset => "changeset", InputKind.Object => "object", InputKind.File => "file on this machine", _ => "JSON",
        };
        var limits = (input.Minimum, input.Maximum) switch { ({ } a, { } b) => $", {a} to {b}", ({ } a, null) => $", at least {a}", (null, { } b) => $", at most {b}", _ => "" };
        var most = input.MaxLength is { } max ? input.Many ? $", at most {max:N0}" : $", at most {max:N0} characters" : "";
        return (input.Many ? $"list, each a{(one[0] is 'e' or 'i' or 'o' ? "n" : "")} {one}" : one) + limits + most;
    }

    // Operations.

    public static string Group(Operation o) => o.Name.IndexOf('.') is > 0 and var dot ? o.Name[..dot] : o.Name;

    /// <summary>What an operation does, in a word or two.</summary>
    public static string Word(Operation o) => o.Effect switch
    {
        Effect.Read => "reads", Effect.Write => "writes", Effect.Publish => "publishes", Effect.Destructive => "deletes", Effect.External => "calls out", _ => "unknown effect",
    } + (o.Destructive && o.Effect != Effect.Destructive ? ", can delete" : "");

    public static Tone Tone(Operation o) => o.Effect == Effect.Destructive || o.Destructive ? Core.Tone.Bad : o.Effect switch { Effect.Read => Core.Tone.Quiet, Effect.Write => Core.Tone.Plain, _ => Core.Tone.Attention };
}
