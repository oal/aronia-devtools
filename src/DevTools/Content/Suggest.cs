using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>Something that can come next in the query line.</summary>
/// <param name="Term">What replaces the word being typed.</param>
/// <param name="Note">A count, or nothing.</param>
/// <param name="Open">A value must follow, so no space is added.</param>
public sealed record Suggestion(string Term, string? Note = null, bool Open = false);

/// <summary>What can come next in the query line: types, then fields, then the values of the field with their counts.</summary>
public static class Suggest
{
    public const int Most = 40;

    /// <summary>The word that ends at the caret, or goes on past it: from where to where in the text. Spaces in quotes belong to a word.</summary>
    public static (int From, int To) Word(string text, int caret)
    {
        var (from, quoted) = (0, false);
        for (var i = 0; i < caret && i < text.Length; i++)
        {
            if (text[i] == '"') { quoted = !quoted; }
            if (text[i] == ' ' && !quoted) { from = i + 1; }
        }
        var to = Math.Min(caret, text.Length);
        for (; to < text.Length; to++)
        {
            if (text[to] == '"') { quoted = !quoted; }
            if (text[to] == ' ' && !quoted) { break; }
        }
        return (from, to);
    }

    /// <param name="table">The table of the line's type, when it is open.</param>
    public static List<Suggestion> For(IReadOnlyList<TypeInfo> types, ITable? table, string text, int caret)
    {
        var (from, _) = Word(text, caret);
        var word = text[from..Math.Min(caret, text.Length)];
        if (text[..from].Trim().Length == 0)
        {
            return [.. Best(types, t => t.Key, word).Select(t => new Suggestion(t.Key, t.Count is { } n ? Ui.Short(n) : null))];
        }
        if (table is null) { return []; }
        var not = word.StartsWith('-') ? "-" : "";
        word = word[not.Length..];
        var at = word.IndexOfAny([':', '>', '<', '=']);
        if (at < 0)
        {
            var fields = Best(table.Columns, c => c.Key, word).Select(c => new Suggestion(not + c.Key + (c.Kind is ColumnKind.Number or ColumnKind.Date ? ">" : ":"), null, true));
            return [.. fields.Concat(Best(not.Length > 0 ? [] : (string[])["sort:", "has:", "no:"], k => k, word).Select(k => new Suggestion(k, null, true))).Take(Most)];
        }
        var (name, op, value) = (word[..at], word[at..(at + (at + 1 < word.Length && word[at + 1] == '=' ? 2 : 1))], word[(at + 1)..].TrimStart('='));
        if (name == "sort")
        {
            var down = value.StartsWith('-');
            return [.. Best(table.Columns, c => c.Key, value.TrimStart('-')).SelectMany(c => down ? (Suggestion[])[new("sort:-" + c.Key)] : [new("sort:-" + c.Key, "last first"), new("sort:" + c.Key)]).Take(Most)];
        }
        if (name is "has" or "no") { return [.. Best(table.Columns, c => c.Key, value).Take(Most).Select(c => new Suggestion($"{not}{name}:{c.Key}"))]; }
        if (Query.Find(table, name) is not { Categories: { } names } column || op is not (":" or "=")) { return []; }

        // Only the last value of a list is being typed.
        var (last, quoted) = (0, false);
        for (var i = 0; i < value.Length; i++) { if (value[i] == '"') { quoted = !quoted; } else if (value[i] == ',' && !quoted) { last = i + 1; } }
        var (before, typed) = (value[..last], value[last..].Trim('"'));
        var tally = new int[names.Count];
        for (var r = 0; r < table.Count; r++) { if (column.Category(r) is var c && c >= 0 && c < tally.Length) { tally[c]++; } }
        return [.. Enumerable.Range(0, names.Count).Where(i => tally[i] > 0 && names[i].Contains(typed, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(i => names[i].StartsWith(typed, StringComparison.OrdinalIgnoreCase)).ThenByDescending(i => tally[i]).Take(Most)
            .Select(i => new Suggestion(not + name + op + before + Query.Quoted(names[i]), Ui.Short(tally[i])))];
    }

    private static IEnumerable<T> Best<T>(IEnumerable<T> all, Func<T, string> name, string typed) =>
        all.Where(t => name(t).Contains(typed, StringComparison.OrdinalIgnoreCase)).OrderByDescending(t => name(t).StartsWith(typed, StringComparison.OrdinalIgnoreCase));
}
