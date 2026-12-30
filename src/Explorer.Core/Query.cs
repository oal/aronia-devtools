using System.Diagnostics;
using System.Globalization;

namespace Aronia.Explorer.Core;

/// <summary>A query line: <c>status:changed,draft words>1000 author:moe -kind:news sort:-updatedAt harbour</c>.</summary>
public sealed class Query
{
    private static readonly string[] Operators = [">=", "<=", ":", ">", "<", "="];
    private readonly List<string> _words = [];
    private string? Error { get; set; }
    private Column? Sort { get; set; }
    private bool Descending { get; set; }
    private readonly List<Func<int, bool>> _tests = [];
    private readonly HashSet<Column> _columns = [];
    private int _pending;

    public static List<string> Split(string text)
    {
        var parts = new List<string>();
        var start = -1;
        var quoted = false;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && text[i] == '"') { quoted = !quoted; }
            if (i == text.Length || (text[i] == ' ' && !quoted))
            {
                if (start >= 0) { parts.Add(text[start..i]); }
                start = -1;
            }
            else if (start < 0) { start = i; }
        }
        return parts;
    }

    public static QueryResult Run(ITable table, string text)
    {
        var watch = Stopwatch.StartNew();
        var q = new Query();
        foreach (var part in Split(text)) { q.Add(table, part); }
        var rows = new List<int>(table.Count);
        for (var i = 0; i < table.Count; i++)
        {
            // A field that isn't read yet neither matches nor fails: the row waits, and is counted.
            var ok = true;
            foreach (var c in q._columns) { if (c.State(i) == Cell.Pending) { ok = false; q._pending++; break; } }
            if (!ok) { continue; }
            foreach (var test in q._tests) { if (!test(i)) { ok = false; break; } }
            if (ok) { rows.Add(i); }
        }
        var result = rows.ToArray();
        if (q.Sort is { } sort)
        {
            var sign = q.Descending ? -1 : 1;
            if (sort.Kind is ColumnKind.Number or ColumnKind.Date)
            {
                var keys = Array.ConvertAll(result, r => { var v = sort.Number(r); return double.IsNaN(v) ? double.MaxValue : v * sign; });
                Array.Sort(keys, result);
                // Equal values keep the table's order, or rows would trade places each time more of the table is read.
                for (var (from, to) = (0, 1); to <= keys.Length; to++)
                {
                    if (to < keys.Length && keys[to] == keys[from]) { continue; }
                    if (to - from > 1) { Array.Sort(result, from, to - from); }
                    from = to;
                }
            }
            else { Array.Sort(result, (a, b) => sort.Compare(a, b) is var c && c != 0 ? c * sign : a.CompareTo(b)); }
        }
        return new(result, q._words, q.Sort, q.Descending, q.Error, q._pending, watch.Elapsed.TotalMilliseconds);
    }

    private void Add(ITable table, string part)
    {
        var not = part.Length > 1 && part[0] == '-';
        var body = not ? part[1..] : part;
        foreach (var op in Operators)
        {
            var at = body.IndexOf(op, StringComparison.Ordinal);
            if (at <= 0) { continue; }
            var name = body[..at];
            var raw = body[(at + op.Length)..];
            var value = raw.Trim('"');
            var any = Values(raw);
            if (value.Length == 0 || any.Length == 0) { return; }
            if (name == "sort")
            {
                Descending = value[0] == '-';
                Sort = Find(table, value.TrimStart('-'));
                if (Sort is null) { Error ??= $"{table.Type.Key} has no field '{value.TrimStart('-')}'"; }
                return;
            }
            if (name is "has" or "no")
            {
                if (Find(table, value) is not { } present) { Error ??= $"{table.Type.Key} has no field '{value}'"; return; }
                var want = (name == "has") != not; _columns.Add(present); _tests.Add(r => present.State(r) == Cell.Value == want);
                return;
            }
            if (Find(table, name) is not { } c) { Error ??= $"{table.Type.Key} has no field '{name}'"; return; }
            var test = Test(c, op, value, any);
            if (test is null) { Error ??= $"'{value}' isn't a value {name} can be compared with"; return; }
            _columns.Add(c);
            _tests.Add(not ? r => !test(r) : test);
            return;
        }
        var word = body.Trim('"');
        if (word.Length == 0) { return; }
        if (!not) { _words.Add(word); }
        _tests.Add(r => table.Title(r).Contains(word, StringComparison.OrdinalIgnoreCase) != not);
    }

    private static Func<int, bool>? Test(Column c, string op, string value, string[] any)
    {
        if (c.Kind == ColumnKind.Number || (c.Kind == ColumnKind.Date && op != ":"))
        {
            double wanted;
            if (c.Kind == ColumnKind.Date)
            {
                var full = value.Length == 4 ? value + "-01-01" : value.Length == 7 ? value + "-01" : value;
                if (!DateTime.TryParse(full, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)) { return null; }
                wanted = date.Ticks;
            }
            else if (!double.TryParse(value, CultureInfo.InvariantCulture, out wanted)) { return null; }
            return op switch
            {
                ">" => r => c.Number(r) > wanted,
                "<" => r => c.Number(r) < wanted,
                ">=" => r => c.Number(r) >= wanted,
                "<=" => r => c.Number(r) <= wanted,
                _ => r => c.Number(r) == wanted,
            };
        }
        // An id finds what refers to that entry, at any depth in the field: titles can be shared, ids can't.
        if (any.All(v => Guid.TryParse(v, out _)) && c.Kind != ColumnKind.Id)
        {
            var ids = any.Select(Guid.Parse).ToHashSet();
            return r => c.Refs(r).Any(x => ids.Contains(x.Id)) || (c.Text(r) is { } t && any.Any(v => t.Contains(v, StringComparison.OrdinalIgnoreCase)));
        }
        if (c.Categories is { } names)
        {
            var closed = c.Kind is ColumnKind.Status or ColumnKind.Enum or ColumnKind.Boolean;
            var hits = names.Select(n => any.Any(v => op == "=" ? n.Equals(v, StringComparison.OrdinalIgnoreCase) : closed ? n.StartsWith(v, StringComparison.OrdinalIgnoreCase) : n.Contains(v, StringComparison.OrdinalIgnoreCase))).ToArray();
            return r => c.Category(r) is var i && i >= 0 && i < hits.Length && hits[i];
        }
        return r => c.Text(r) is { } text && any.Any(v => text.Contains(v, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A value as a term takes it: in quotes when it has a space or a comma.</summary>
    public static string Quoted(string value) => value.AsSpan().ContainsAny(' ', ',') ? $"\"{value}\"" : value;

    /// <summary>The values of a term: commas separate them, except inside quotes.</summary>
    public static string[] Values(string raw)
    {
        var values = new List<string>();
        var start = 0;
        var quoted = false;
        for (var i = 0; i <= raw.Length; i++)
        {
            if (i < raw.Length && raw[i] == '"') { quoted = !quoted; }
            if (i < raw.Length && (raw[i] != ',' || quoted)) { continue; }
            if (raw[start..i].Trim('"') is { Length: > 0 } value) { values.Add(value); }
            start = i + 1;
        }
        return [.. values];
    }

    public static Column? Find(ITable table, string name) => table.Columns.FirstOrDefault(c => c.Key.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Adds a term, or replaces the term on the same field.</summary>
    public static string With(string text, string field, string? term)
    {
        var parts = Split(text);
        parts.RemoveAll(p => Operators.Any(op => p.StartsWith(field + op, StringComparison.OrdinalIgnoreCase)));
        if (term is not null) { parts.Add(term); }
        return string.Join(' ', parts);
    }
}
