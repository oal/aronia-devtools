using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>
/// The records of a listing that are read, as rows for the grid. A record keeps its row number when more come and when the list is read again, so the
/// selection and the scroll position hold. Pages are taken in away from the UI thread, which sees them all at once.
/// </summary>
public sealed class RecordTable : ITable
{
    /// <param name="Records">By row number. Those that are gone from the host keep theirs.</param>
    /// <param name="Order">The rows that are there now, in the host's order.</param>
    private sealed record State(Record[] Records, int[] Order);
    private volatile State _state = new([], []);
    private readonly Dictionary<string, int> _rows = [];
    private readonly Lock _lock = new();

    public RecordTable(Listing listing, IReadOnlyList<RecordColumn> columns, IReadOnlyList<Record> records)
    {
        Type = new(listing.Key, listing.Label, "entry", listing.Description, null, []);
        Columns = [.. columns.Select((c, i) => new Cells(this, c, i, records))];
        Append(records);
    }

    public TypeInfo Type { get; }
    public string? Locale => null;
    public IReadOnlyList<Column> Columns { get; }
    /// <summary>How many records are read.</summary>
    public int Count => _state.Order.Length;
    public Loading Loading => new(Count, Count, true, false, null) { ListingDone = true };
    // The place that reads the pages knows when they have come.
    public event Action? Changed { add { } remove { } }
    public Record this[int row] => _state.Records[row];
    /// <summary>Records have ids of their own, which are text.</summary>
    public Guid Id(int row) => default;
    public int? RowOf(Guid id) => null;
    public int? RowOf(string id) { lock (_lock) { return _rows.TryGetValue(id, out var row) && Array.IndexOf(_state.Order, row) >= 0 ? row : null; } }
    public string Status(int row) => "";
    public string Title(int row) => TitleOf(_state.Records[row], Columns);

    /// <summary>What to call a record: its first cell with words in it.</summary>
    public static string TitleOf(Record record, IReadOnlyList<Column> columns)
    {
        for (var i = 0; i < Math.Min(record.Cells.Count, columns.Count); i++) { if (columns[i].Kind is ColumnKind.Text or ColumnKind.Ref && record.Cells[i].Text is { Length: > 0 } t) { return t; } }
        return record.Cells.FirstOrDefault(c => c.Text is { Length: > 0 })?.Text ?? record.Id ?? "(no title)";
    }

    public bool Fits(IReadOnlyList<RecordColumn> columns) => columns.Select(c => (c.Key, c.Kind)).SequenceEqual(Columns.Select(c => (c.Key, c.Kind)));

    /// <summary>Takes the next page in. A record that moved between two pages comes twice, and counts once.</summary>
    /// <returns>How many are new.</returns>
    public int Append(IReadOnlyList<Record> page) { lock (_lock) { var before = _state.Order; Take(page, before); return _state.Order.Length - before.Length; } }

    /// <summary>The list as it is now, read again from the start.</summary>
    /// <returns>Whether a column needs more room than it had.</returns>
    public bool Replace(IReadOnlyList<Record> records)
    {
        lock (_lock) { Take(records, []); }
        return Columns.Cast<Cells>().Count(c => c.Widen(records)) > 0;
    }

    private void Take(IReadOnlyList<Record> page, int[] before)
    {
        List<Record> records = [.. _state.Records];
        List<int> order = [.. before];
        var seen = before.ToHashSet();
        foreach (var record in page)
        {
            if (record.Id is { } id && _rows.TryGetValue(id, out var row)) { records[row] = record; }
            else { row = records.Count; records.Add(record); if (record.Id is not null) { _rows[record.Id] = row; } }
            if (seen.Add(row)) { order.Add(row); }
        }
        _state = new([.. records], [.. order]);
    }

    /// <summary>How far down the host's order these rows reach, so that reading the list again can stop there.</summary>
    public int Reach(IReadOnlyCollection<int> rows) { var order = _state.Order; return rows.Count == 0 ? 0 : 1 + rows.Max(r => Array.IndexOf(order, r)); }

    /// <summary>The rows that have every word in some cell, in the host's order or by a column. Rows without a value come last either way.</summary>
    public Answer Find(string text, string? sort, bool descending)
    {
        var state = _state;
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var rows = words.Length == 0 ? state.Order : [.. state.Order.Where(r => words.All(w => state.Records[r].Cells.Any(c => c.Text?.Contains(w, StringComparison.OrdinalIgnoreCase) == true)))];
        var column = Columns.FirstOrDefault(c => c.Key == sort);
        if (column is not null)
        {
            var at = Columns.ToList().IndexOf(column);
            Value? Cell(int r) => at < state.Records[r].Cells.Count && state.Records[r].Cells[at] is { Text: not null } v ? v : null;
            var full = rows.Where(r => Cell(r) is not null).ToList();
            var none = rows.Where(r => Cell(r) is null);
            var order = Comparer<int>.Create((a, b) => Compare(Cell(a)!, Cell(b)!));
            rows = [.. descending ? full.OrderDescending(order) : full.Order(order), .. none];
        }
        return new(new(rows, words, column, descending, null, 0, 0), new Facet?[Columns.Count], new bool[Columns.Count]);
    }

    /// <summary>By number when both have one. A value without one, such as "unknown" among dates, comes after those that have.</summary>
    private static int Compare(Value a, Value b) => (double.IsNaN(a.Number), double.IsNaN(b.Number)) switch
    {
        (false, false) => a.Number.CompareTo(b.Number), (true, false) => 1, (false, true) => -1, _ => string.Compare(a.Text, b.Text, StringComparison.OrdinalIgnoreCase),
    };

    private sealed class Cells : Column, IRecordCells
    {
        private readonly RecordTable _table;
        private readonly int _index;
        public double Usual { get; private set; }

        public Cells(RecordTable table, RecordColumn column, int index, IReadOnlyList<Record> first) : base(column.Key, column.Kind)
        {
            (_table, _index) = (table, index);
            Widen(first);
        }

        /// <summary>Makes room for the longest of these, and never takes any away.</summary>
        public bool Widen(IReadOnlyList<Record> records)
        {
            var longest = records.Take(200).Select(r => _index < r.Cells.Count ? r.Cells[_index].Text?.Length ?? 4 : 4).DefaultIfEmpty(0).Max();
            var most = _index == 0 ? 420 : Kind == ColumnKind.Id ? 290 : 320;
            var before = Usual;
            Usual = Math.Max(before, Math.Round(Math.Max(Key.Length * 7.3 + 34, Math.Min(most, longest * 7.3 + 20 + (Kind == ColumnKind.Status ? 15 : 0)))));
            return Usual > before;
        }

        private Value? At(int row) => _table._state.Records[row].Cells is var cells && _index < cells.Count ? cells[_index] : null;
        public override Cell State(int row) => At(row)?.Text is null ? Cell.Null : Cell.Value;
        public override string? Text(int row) => At(row)?.Text is { } text ? text.AsSpan().IndexOfAny('\r', '\n') < 0 ? text : text.ReplaceLineEndings(" ") : null;
        public override double Number(int row) => At(row)?.Number ?? double.NaN;
        public Tone Tone(int row) => At(row)?.Tone ?? Core.Tone.Plain;
        public bool Leads(int row) => At(row)?.Target is not null;
        public Value? Value(int row) => At(row);
    }

    /// <summary>What a cell leads to.</summary>
    public Target? TargetOf(Column column, int row) => (column as Cells)?.Value(row)?.Target;
}
