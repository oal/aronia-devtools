using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Aronia.DevTools.Core;

/// <summary>What a form holds for one property: nothing (it is left out), JSON null, or a JSON value.</summary>
public enum FormState { Absent, Null, Value }

/// <summary>One property of a <see cref="Form"/>: whether it is left out, null, or a value, and the value when there is one.</summary>
public sealed record FormValue(FormState State, JsonElement Value)
{
    public static FormValue Absent { get; } = new(FormState.Absent, default);

    public bool IsAbsent => State == FormState.Absent;
    public bool IsNull => State == FormState.Null;
    public bool HasValue => State == FormState.Value;
}

/// <summary>
/// A form for an operation: its values, kept apart as left out, null or a value, with unknown properties kept, turned into
/// stable JSON and back. It has no UI types, and reports missing required inputs and unreadable values as
/// <see cref="InputError"/>s with JSON Pointers.
/// </summary>
public sealed class Form
{
    private static readonly JsonDocumentOptions ParseOptions = new() { MaxDepth = 1000 };
    private static readonly JsonWriterOptions CompactOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonWriterOptions IndentedOptions = new() { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonElement NullElement = ParseCloned("null");

    private readonly Operation _operation;
    private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];
    private readonly Dictionary<string, InputError> _unreadable = new(StringComparer.Ordinal);
    private readonly InputError? _startError;

    public Form(Operation operation, string? json = null)
    {
        _operation = operation;
        if (string.IsNullOrWhiteSpace(json))
        {
            return;
        }
        try
        {
            using var document = JsonDocument.Parse(json, ParseOptions);
            Read(document.RootElement);
        }
        catch (JsonException e)
        {
            _startError = new InputError("", $"The starting JSON isn't readable: {e.Message}");
        }
    }

    public Operation Operation => _operation;

    /// <summary>The current problems: a bad starting JSON, values that couldn't be read, and missing required inputs. Stable order.</summary>
    public IReadOnlyList<InputError> Errors => Validate();

    public bool IsValid => Errors.Count == 0;

    /// <summary>The input as compact JSON, with known properties in the operation's order and unknown ones after them.</summary>
    public string Json => ToJson(false);

    public string ToJson(bool indented = false)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, indented ? IndentedOptions : CompactOptions))
        {
            writer.WriteStartObject();
            var written = new HashSet<string>(StringComparer.Ordinal);
            foreach (var input in _operation.Inputs)
            {
                if (_values.TryGetValue(input.Key, out var value))
                {
                    WriteProperty(writer, input.Key, value);
                    written.Add(input.Key);
                }
            }
            foreach (var key in _order)
            {
                if (written.Add(key) && _values.TryGetValue(key, out var value))
                {
                    WriteProperty(writer, key, value);
                }
            }
            foreach (var pair in _values)
            {
                if (written.Add(pair.Key))
                {
                    WriteProperty(writer, pair.Key, pair.Value);
                }
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public FormValue Get(string key)
    {
        if (!_values.TryGetValue(key, out var value))
        {
            return FormValue.Absent;
        }
        return value.ValueKind == JsonValueKind.Null
            ? new FormValue(FormState.Null, value)
            : new FormValue(FormState.Value, value);
    }

    public FormValue this[string key] => Get(key);

    public bool Has(string key) => _values.ContainsKey(key);

    /// <summary>Sets a JSON value. <see cref="JsonElement.ValueKind.Undefined"/> leaves the property out.</summary>
    public void Set(string key, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Undefined)
        {
            Remove(key);
            return;
        }
        Store(key, value.Clone());
    }

    /// <summary>
    /// Sets a property from JSON text: null or blank leaves it out, <c>"null"</c> is null, anything else is a value.
    /// Returns false and reports an <see cref="InputError"/> at the property when the text isn't readable JSON;
    /// the previous value stays.
    /// </summary>
    public bool Set(string key, string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            Remove(key);
            return true;
        }
        try
        {
            using var document = JsonDocument.Parse(json, ParseOptions);
            Store(key, document.RootElement.Clone());
            return true;
        }
        catch (JsonException e)
        {
            _unreadable[key] = new InputError("/" + EscapePointer(key), $"This value isn't readable JSON: {e.Message}");
            return false;
        }
    }

    public bool SetJson(string key, string? json) => Set(key, json);

    /// <summary>Sets the property to JSON null.</summary>
    public void SetNull(string key) => Store(key, NullElement);

    /// <summary>Sets a text value as a JSON string. Null leaves the property out.</summary>
    public void SetText(string key, string? text)
    {
        if (text is null)
        {
            Remove(key);
            return;
        }
        Store(key, ParseCloned(Quote(text)));
    }

    /// <summary>Leaves the property out.</summary>
    public void Remove(string key)
    {
        _values.Remove(key);
        _unreadable.Remove(key);
        _order.Remove(key);
    }

    public void Clear(string key) => Remove(key);

    /// <summary>
    /// The input a JSON Pointer names, or the nearest parent input when the pointer is deeper than the schema or names
    /// an unknown child. Null when the pointer belongs to no input.
    /// </summary>
    public Input? Find(string pointer)
    {
        if (string.IsNullOrEmpty(pointer))
        {
            return null;
        }
        var segments = SplitPointer(pointer);
        var fields = _operation.Inputs;
        Input? found = null;
        var index = 0;
        while (index < segments.Count)
        {
            var segment = segments[index];
            Input? match = null;
            foreach (var field in fields)
            {
                if (string.Equals(field.Key, segment, StringComparison.Ordinal))
                {
                    match = field;
                    break;
                }
            }
            if (match is null)
            {
                if (found is not null && found.Many && IsIndex(segment))
                {
                    index++;
                    if (index < segments.Count && fields.Count == 0)
                    {
                        return found;
                    }
                    continue;
                }
                return found;
            }
            found = match;
            fields = match.Fields;
            index++;
            if (match.Many && index < segments.Count && IsIndex(segments[index]))
            {
                index++;
                if (index < segments.Count && fields.Count == 0)
                {
                    return found;
                }
            }
        }
        return found;
    }

    public Input? InputAt(string pointer) => Find(pointer);

    /// <summary>Checks required inputs and whether each value can be read as its input's kind, at every depth.</summary>
    public IReadOnlyList<InputError> Validate()
    {
        var errors = new List<InputError>();
        if (_startError is not null)
        {
            errors.Add(_startError);
        }
        foreach (var pair in _unreadable.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            errors.Add(pair.Value);
        }
        foreach (var input in _operation.Inputs)
        {
            var pointer = "/" + EscapePointer(input.Key);
            if (_unreadable.ContainsKey(input.Key))
            {
                continue;
            }
            if (!_values.TryGetValue(input.Key, out var value))
            {
                if (input.Required)
                {
                    errors.Add(new InputError(pointer, "This input is required."));
                }
                continue;
            }
            ValidateValue(input, value, pointer, errors);
        }
        return errors;
    }

    private void Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("The input must be a JSON object.");
        }
        foreach (var property in root.EnumerateObject())
        {
            if (!_values.ContainsKey(property.Name))
            {
                _order.Add(property.Name);
            }
            _values[property.Name] = property.Value.Clone();
        }
    }

    private void Store(string key, JsonElement value)
    {
        if (!_values.ContainsKey(key))
        {
            _order.Add(key);
        }
        _values[key] = value;
        _unreadable.Remove(key);
    }

    private static void WriteProperty(Utf8JsonWriter writer, string key, JsonElement value)
    {
        writer.WritePropertyName(key);
        value.WriteTo(writer);
    }

    private static void ValidateValue(Input input, JsonElement value, string pointer, List<InputError> errors)
    {
        if (value.ValueKind == JsonValueKind.Null)
        {
            if (!input.Nullable)
            {
                errors.Add(new InputError(pointer, "This input can't be null."));
            }
            return;
        }
        if (input.Many)
        {
            if (value.ValueKind != JsonValueKind.Array)
            {
                errors.Add(new InputError(pointer, "Expected a list."));
                return;
            }
            var index = 0;
            foreach (var item in value.EnumerateArray())
            {
                ValidateSingle(input, item, pointer + "/" + index.ToString(CultureInfo.InvariantCulture), errors);
                index++;
            }
            return;
        }
        ValidateSingle(input, value, pointer, errors);
    }

    private static void ValidateSingle(Input input, JsonElement value, string pointer, List<InputError> errors)
    {
        switch (input.Kind)
        {
            case InputKind.Json:
                return;
            case InputKind.Text:
            case InputKind.Id:
            case InputKind.Entry:
            case InputKind.Type:
            case InputKind.Site:
            case InputKind.Locale:
            case InputKind.Changeset:
            case InputKind.Time:
                if (value.ValueKind != JsonValueKind.String)
                {
                    errors.Add(new InputError(pointer, "Expected text."));
                }
                return;
            case InputKind.Integer:
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out _))
                {
                    errors.Add(new InputError(pointer, "Expected a whole number."));
                }
                return;
            case InputKind.Number:
                if (value.ValueKind != JsonValueKind.Number)
                {
                    errors.Add(new InputError(pointer, "Expected a number."));
                }
                return;
            case InputKind.Switch:
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    errors.Add(new InputError(pointer, "Expected true or false."));
                }
                return;
            case InputKind.Choice:
                if (!MatchesChoice(input, value))
                {
                    errors.Add(new InputError(pointer, input.Choices.Count == 0
                        ? "Not one of the choices."
                        : $"Expected one of: {string.Join(", ", input.Choices.Select(c => c.Text))}."));
                }
                return;
            case InputKind.Object:
                if (value.ValueKind != JsonValueKind.Object)
                {
                    errors.Add(new InputError(pointer, "Expected an object."));
                    return;
                }
                foreach (var field in input.Fields)
                {
                    var fieldPointer = pointer + "/" + EscapePointer(field.Key);
                    if (!value.TryGetProperty(field.Key, out var child))
                    {
                        if (field.Required)
                        {
                            errors.Add(new InputError(fieldPointer, "This input is required."));
                        }
                        continue;
                    }
                    ValidateValue(field, child, fieldPointer, errors);
                }
                return;
        }
    }

    private static bool MatchesChoice(Input input, JsonElement value)
    {
        foreach (var choice in input.Choices)
        {
            try
            {
                using var document = JsonDocument.Parse(choice.Json, ParseOptions);
                if (Equivalent(document.RootElement, value))
                {
                    return true;
                }
            }
            catch (JsonException)
            {
                // A choice that isn't JSON can't match.
            }
        }
        return false;
    }

    private static bool Equivalent(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
        {
            return false;
        }
        return left.ValueKind switch
        {
            JsonValueKind.String => string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal),
            JsonValueKind.Number => left.TryGetDecimal(out var leftNumber) && right.TryGetDecimal(out var rightNumber)
                ? leftNumber == rightNumber
                : left.TryGetDouble(out var leftDouble) && right.TryGetDouble(out var rightDouble) && leftDouble == rightDouble,
            JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null => true,
            _ => string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal),
        };
    }

    private static List<string> SplitPointer(string pointer)
    {
        var text = pointer.StartsWith('/') ? pointer[1..] : pointer;
        var parts = new List<string>();
        if (text.Length == 0)
        {
            return parts;
        }
        foreach (var part in text.Split('/'))
        {
            parts.Add(part.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal));
        }
        return parts;
    }

    private static string EscapePointer(string key) =>
        key.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static bool IsIndex(string text)
    {
        if (text.Length == 0)
        {
            return false;
        }
        foreach (var c in text)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }
        return true;
    }

    private static string Quote(string text)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, CompactOptions))
        {
            writer.WriteStringValue(text);
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static JsonElement ParseCloned(string json)
    {
        using var document = JsonDocument.Parse(json, ParseOptions);
        return document.RootElement.Clone();
    }
}
