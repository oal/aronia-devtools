namespace Aronia.Explorer.Core;

/// <summary>How a column's values are spread over some rows: a histogram, or the three commonest.</summary>
public static class Facets
{
    public static Facet? Of(Column column, IReadOnlyList<int> rows)
    {
        if (column.Kind is ColumnKind.Number or ColumnKind.Date)
        {
            double low = double.MaxValue, high = double.MinValue;
            foreach (var r in rows) { var v = column.Number(r); if (!double.IsNaN(v)) { low = Math.Min(low, v); high = Math.Max(high, v); } }
            if (low > high) { return new([], true); }
            const int bins = 24;
            var counts = new int[bins];
            var step = Math.Max(1e-9, (high - low) / bins);
            foreach (var r in rows) { var v = column.Number(r); if (!double.IsNaN(v)) { counts[Math.Min(bins - 1, (int)((v - low) / step))]++; } }
            return new([.. counts.Select((n, i) =>
            {
                var from = low + i * step;
                var text = column.Kind == ColumnKind.Date ? new DateTime((long)from, DateTimeKind.Utc).ToString("yyyy-MM-dd") : ((int)from).ToString();
                return new Bucket("from " + text, n, $"{column.Key}>={text}");
            })], true);
        }
        if (column.Categories is not { Count: < 1000 } names) { return null; }
        var tally = new int[names.Count];
        foreach (var r in rows) { if (column.Category(r) is var v && v >= 0 && v < tally.Length) { tally[v]++; } }
        string Name(int i) => names[i];
        return new([.. tally.Select((n, i) => (n, i)).Where(t => t.n > 0).OrderByDescending(t => t.n).Take(3)
            .Select(t => new Bucket(Name(t.i), t.n, $"{column.Key}:{(Name(t.i).Contains(' ') ? $"\"{Name(t.i)}\"" : Name(t.i))}"))], false);
    }
}
