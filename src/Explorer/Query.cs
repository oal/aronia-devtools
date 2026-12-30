using System.Diagnostics;
using System.Globalization;

namespace Aronia.Explorer;

/// <summary>PROTOTYPE of a query line: <c>status:changed,draft words>1000 author:moe -kind:news sort:-updatedAt harbour</c>.</summary>
public sealed class Query
{
    private static readonly string[] Operators = [">=", "<=", ":", ">", "<", "="];
    public List<string> Words { get; } = [];
    public string? Error { get; private set; }
    public Column? Sort { get; private set; }
    public bool Descending { get; private set; }
    public double Milliseconds { get; private set; }
    private readonly List<Func<int, bool>> _tests = [];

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

    public static int[] Run(ContentType type, string text, out Query query)
    {
        var watch = Stopwatch.StartNew();
        var q = query = new Query();
        foreach (var part in Split(text)) { q.Add(type, part); }
        var rows = new List<int>(type.Count);
        for (var i = 0; i < type.Count; i++)
        {
            var ok = true;
            foreach (var test in q._tests) { if (!test(i)) { ok = false; break; } }
            if (ok) { rows.Add(i); }
        }
        var result = rows.ToArray();
        if (q.Sort is { } sort)
        {
            var sign = q.Descending ? -1 : 1;
            if (sort is NumberColumn or DateColumn)
            {
                var keys = Array.ConvertAll(result, r => { var v = sort.Number(r); return double.IsNaN(v) ? double.MaxValue : v * sign; });
                Array.Sort(keys, result);
            }
            else { Array.Sort(result, (a, b) => sort.Compare(a, b) is var c && c != 0 ? c * sign : a.CompareTo(b)); }
        }
        q.Milliseconds = watch.Elapsed.TotalMilliseconds;
        return result;
    }

    private void Add(ContentType type, string part)
    {
        var not = part.Length > 1 && part[0] == '-';
        var body = not ? part[1..] : part;
        foreach (var op in Operators)
        {
            var at = body.IndexOf(op, StringComparison.Ordinal);
            if (at <= 0) { continue; }
            var name = body[..at];
            var value = body[(at + op.Length)..].Trim('"');
            if (value.Length == 0) { return; }
            if (name == "sort")
            {
                Descending = value[0] == '-';
                Sort = type.Find(value.TrimStart('-'));
                if (Sort is null) { Error = $"{type.Key} has no field '{value.TrimStart('-')}'"; }
                return;
            }
            if (name is "has" or "no")
            {
                if (type.Find(value) is { } present) { var want = name == "has"; _tests.Add(r => present.Text(r) is not null == want); }
                return;
            }
            if (type.Find(name) is not { } c) { Error = $"{type.Key} has no field '{name}'"; return; }
            var test = Test(c, op, value);
            if (test is null) { Error = $"'{value}' isn't a value {name} can be compared with"; return; }
            _tests.Add(not ? r => !test(r) : test);
            return;
        }
        var word = body.Trim('"');
        if (word.Length == 0) { return; }
        if (!not) { Words.Add(word); }
        _tests.Add(r => type.Title(r).Contains(word, StringComparison.OrdinalIgnoreCase) != not);
    }

    private static Func<int, bool>? Test(Column c, string op, string value)
    {
        if (c is NumberColumn or DateColumn && (op != ":" || c is NumberColumn))
        {
            double wanted;
            if (c is DateColumn)
            {
                var full = value.Length == 4 ? value + "-01-01" : value.Length == 7 ? value + "-01" : value;
                if (!DateTime.TryParse(full, CultureInfo.InvariantCulture, out var date)) { return null; }
                wanted = (date - DateColumn.Epoch).TotalMinutes;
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
        var any = value.Split(',');
        if (c is EnumColumn e)
        {
            var set = e.Names.Select(n => any.Any(v => op == "=" ? n.Equals(v, StringComparison.OrdinalIgnoreCase) : n.StartsWith(v, StringComparison.OrdinalIgnoreCase))).ToArray();
            return r => set[e.Value(r)];
        }
        if (c is RefColumn one)
        {
            var hits = Enumerable.Range(0, one.Target.Count).Select(i => any.Any(v => one.Target.Title(i).Contains(v, StringComparison.OrdinalIgnoreCase))).ToArray();
            return r => one.Value(r) >= 0 && hits[one.Value(r)];
        }
        return r => c.Text(r) is { } text && any.Any(v => text.Contains(v, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Adds a term, or replaces the term on the same field.</summary>
    public static string With(string text, string field, string? term)
    {
        var parts = Split(text);
        parts.RemoveAll(p => Operators.Any(op => p.StartsWith(field + op, StringComparison.OrdinalIgnoreCase)));
        if (term is not null) { parts.Add(term); }
        return string.Join(' ', parts);
    }
}
