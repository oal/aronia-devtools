using System.Globalization;
using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>
/// What is typed for an operation so far: its <see cref="Form"/>, and what a form can't hold. That is a text that can't be read as its input's kind, an input
/// that is opened but still left out, and what the host found wrong. It outlives the controls, so nothing typed is lost with them.
/// </summary>
public sealed class Draft(Operation operation)
{
    private readonly Dictionary<string, (string Text, string Message)> _unread = [];
    private readonly HashSet<string> _opened = [];
    private List<InputError> _found = [];

    public Form Form { get; private set; } = new(operation);
    public Operation Operation => Form.Operation;

    /// <summary>The whole input as text, while it is edited so. Null while it is edited in fields.</summary>
    public string? Text { get; private set; }

    /// <summary>What was here before an example or a button filled the form in, to bring back.</summary>
    public string? Before { get; private set; }

    /// <summary>Whether the person asked to go on, so that what is missing is an error and not only something still to do.</summary>
    public bool Tried { get; set; }

    public static string Pointer(IEnumerable<string> path) => string.Concat(path.Select(p => "/" + p.Replace("~", "~0").Replace("/", "~1")));

    // Values.

    public JsonElement? Get(string[] path)
    {
        var top = Form.Get(path[0]);
        JsonElement? at = top.IsAbsent ? null : top.Value;
        foreach (var segment in path.AsSpan(1)) { at = JsonEdit.Step(at, segment); }
        return at;
    }

    /// <param name="value">Null leaves it out.</param>
    public void Set(string[] path, JsonElement? value)
    {
        Forget(Pointer(path));
        var top = Form.Get(path[0]);
        if (JsonEdit.Put(top.IsAbsent ? null : top.Value, path.AsSpan(1), value) is { } whole) { Form.Set(path[0], whole); } else { Form.Remove(path[0]); }
    }

    /// <summary>Takes an item out of a list. What is typed for the items after it moves with them.</summary>
    public void RemoveItem(string[] list, int index)
    {
        Set([.. list, Text_(index)], null);
        var under = Pointer(list) + "/";
        foreach (var (pointer, unread) in _unread.Where(u => u.Key.StartsWith(under, StringComparison.Ordinal)).OrderBy(u => u.Key.Length).ThenBy(u => u.Key, StringComparer.Ordinal).ToList())
        {
            var rest = pointer[under.Length..];
            var end = rest.IndexOf('/') is >= 0 and var slash ? slash : rest.Length;
            if (int.TryParse(rest[..end], out var at) && at > index) { _unread.Remove(pointer); _unread[under + Text_(at - 1) + rest[end..]] = unread; }
        }
        _found.RemoveAll(e => e.Pointer.StartsWith(under, StringComparison.Ordinal));
        _opened.RemoveWhere(o => o.StartsWith(under, StringComparison.Ordinal));
    }

    private static string Text_(int number) => number.ToString(CultureInfo.InvariantCulture);

    /// <summary>Keeps a text that can't be read. The value before it stays in the form, so nothing may be sent until it is mended.</summary>
    public void Unreadable(string[] path, string text, string message) { var pointer = Pointer(path); Forget(pointer); _unread[pointer] = (text, message); }

    public string? Unread(string pointer) => _unread.TryGetValue(pointer, out var u) ? u.Text : null;

    public bool Opened(string pointer) => _opened.Contains(pointer);
    public void Open(string pointer) => _opened.Add(pointer);

    /// <summary>Leaves an input out and puts it away with the others that are.</summary>
    public void Close(string[] path)
    {
        Set(path, null);
        var pointer = Pointer(path);
        _opened.RemoveWhere(o => o == pointer || o.StartsWith(pointer + "/", StringComparison.Ordinal));
    }

    /// <summary>What was wrong with a value no longer is known once it is another one. An error above it may be about it.</summary>
    private void Forget(string pointer)
    {
        foreach (var key in _unread.Keys.Where(k => k == pointer || k.StartsWith(pointer + "/", StringComparison.Ordinal)).ToList()) { _unread.Remove(key); }
        _found.RemoveAll(e => e.Pointer == pointer || e.Pointer.StartsWith(pointer + "/", StringComparison.Ordinal) || pointer.StartsWith(e.Pointer + "/", StringComparison.Ordinal));
        // Naming a changeset answers what was said of the target, and the other way round.
        if (pointer is "/changeset" or "/target") { _found.RemoveAll(e => e.Pointer is "/changeset" or "/target"); }
    }

    /// <summary>The same input for the operation as it is now, such as a job's own fields once the job is chosen.</summary>
    public void Use(Operation now) => Form = new(now, Form.Json);

    public void Fill(string json)
    {
        Before = Text ?? Form.ToJson(indented: true);
        if (Before == "{}") { Before = null; }
        Take(json);
    }

    public void BringBack() { if (Before is { } before) { Before = null; Take(before); } }

    /// <summary>Makes a text the whole input, in the place of what is here.</summary>
    public void Take(string json)
    {
        var asText = Text is not null;
        Clear();
        // A text that a form can't hold is brought back as the text it was.
        if (Readable(json, out _)) { Form = new(Operation, json); if (asText) { Text = Form.ToJson(indented: true); } } else { Text = json; }
    }

    private void Clear() { _unread.Clear(); _opened.Clear(); _found = []; Tried = false; Text = null; }

    // What is wrong.

    /// <summary>Everything that stands in the way: what can't be read, what is missing, and what the host found.</summary>
    public IReadOnlyList<InputError> Errors
    {
        get
        {
            if (Text is { } text) { return Readable(text, out var error) ? [.. new Form(Operation, text).Errors, .. _found] : [error!]; }
            List<InputError> errors = [.. _unread.Select(u => new InputError(u.Key, u.Value.Message))];
            errors.AddRange(Form.Errors.Where(e => !_unread.ContainsKey(e.Pointer)));
            if (Operation.Layer == Layer.Named && !Form.Has("changeset") && !Form.Has("target") && !_unread.ContainsKey("/changeset")) { errors.Add(new("/changeset", "Choose where it writes.")); }
            return [.. errors, .. _found];
        }
    }

    /// <summary>What stops the call from being checked. What the host found last time doesn't: only the host knows whether it still holds.</summary>
    public IReadOnlyList<InputError> Stops => [.. Errors.Except(_found)];

    /// <summary>The host's own errors. The inputs they are about are opened, so that each shows at its field.</summary>
    public void Found(IReadOnlyList<InputError> errors)
    {
        _found = [.. errors];
        foreach (var error in errors)
        {
            var at = "";
            foreach (var part in error.Pointer.Split('/').Skip(1)) { at += "/" + part; Open(at); }
        }
    }

    // The whole input as text.

    private static bool Readable(string text, out InputError? error)
    {
        error = !JsonEdit.TryRead(text, out var value, out var said) ? new("", said) : value.ValueKind != JsonValueKind.Object ? new("", "The input must be an object, between { and }.") : null;
        return error is null;
    }

    /// <summary>Goes on as text. Refused while a field has a text that no JSON can hold, which would be lost.</summary>
    /// <returns>The error to mend first, or null.</returns>
    public InputError? ToText()
    {
        if (_unread.Count > 0) { var (pointer, unread) = _unread.First(); return new(pointer, unread.Message); }
        Text = Form.ToJson(indented: true);
        return null;
    }

    /// <summary>Goes on in fields. Refused while the text isn't an object that can be read.</summary>
    public InputError? ToFields()
    {
        if (Text is not { } text) { return null; }
        if (!Readable(text, out var error)) { return error; }
        Form = new(Operation, text);
        Text = null;
        return null;
    }

    public void Write(string text) { Text = text; _found = []; }

    /// <summary>The input as it is sent. Only when nothing <see cref="Stops"/> it.</summary>
    public string Json => Text is { } text ? new Form(Operation, text).Json : Form.Json;

    /// <summary>What to keep when the window has to let go of the form: as it is typed, whether it can be read or not.</summary>
    public string Kept => Text ?? Form.ToJson(indented: true);
}
