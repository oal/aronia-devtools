using System.Collections.Concurrent;
using System.Globalization;
using Aronia.Explorer.Core;

namespace Aronia.Explorer.Host;

/// <summary>Per-column storage for one table snapshot. Arrays have the snapshot's capacity; rows are published by count.</summary>
internal abstract class ColumnData
{
    public abstract Cell CellAt(int row);
    public abstract string? Text(int row);
    public virtual double Number(int row) => double.NaN;
    public virtual IReadOnlyList<string>? Categories => null;
    public virtual int Category(int row) => -1;
    public virtual IReadOnlyList<EntryRef> Refs(int row) => [];
    public virtual int Compare(int a, int b) => string.Compare(Text(a), Text(b), StringComparison.OrdinalIgnoreCase);
    public abstract void CopyRow(ColumnData source, int sourceRow, int row);
}

/// <summary>A field column: its cells are Pending until the row's fields have been read.</summary>
internal abstract class FieldColumnData : ColumnData
{
    private readonly byte[]? _detailed;
    private readonly EntryRef[]?[]? _refs;

    protected FieldColumnData(byte[]? detailed, int capacity, bool refs)
    {
        _detailed = detailed;
        if (refs)
        {
            _refs = new EntryRef[]?[capacity];
        }
    }

    protected bool Pending(int row) => _detailed is not null && Volatile.Read(ref _detailed[row]) == 0;

    public void SetRefs(int row, EntryRef[] refs)
    {
        if (_refs is not null)
        {
            _refs[row] = refs;
        }
    }

    public override IReadOnlyList<EntryRef> Refs(int row) =>
        _refs is not null && _refs[row] is { } refs ? refs : [];

    protected void CopyRefsFrom(FieldColumnData source, int sourceRow, int row)
    {
        if (_refs is not null && source._refs is not null)
        {
            _refs[row] = source._refs[sourceRow];
        }
    }
}

internal sealed class TextData : FieldColumnData
{
    private readonly string?[] _values;

    public TextData(byte[]? detailed, int capacity, bool refs = true) : base(detailed, capacity, refs) => _values = new string?[capacity];

    public void Set(int row, string? value) => _values[row] = value;

    public override Cell CellAt(int row) => Pending(row) ? Cell.Pending : _values[row] is null ? Cell.Null : Cell.Value;

    public override string? Text(int row) => _values[row];

    public override int Compare(int a, int b) => string.Compare(_values[a], _values[b], StringComparison.OrdinalIgnoreCase);

    public override void CopyRow(ColumnData source, int sourceRow, int row)
    {
        _values[row] = ((TextData)source)._values[sourceRow];
        CopyRefsFrom((FieldColumnData)source, sourceRow, row);
    }
}

internal sealed class NumberData : FieldColumnData
{
    private readonly double[] _values;

    public NumberData(byte[]? detailed, int capacity) : base(detailed, capacity, refs: false) => _values = new double[capacity];

    public void Set(int row, double value) => _values[row] = value;

    public override Cell CellAt(int row) => Pending(row) ? Cell.Pending : double.IsNaN(_values[row]) ? Cell.Null : Cell.Value;

    public override string? Text(int row) => double.IsNaN(_values[row]) ? null : Format(_values[row]);

    public override double Number(int row) => _values[row];

    public static string Format(double value) =>
        value == Math.Floor(value) && Math.Abs(value) < 1e15
            ? ((long)value).ToString(CultureInfo.InvariantCulture)
            : value.ToString("G", CultureInfo.InvariantCulture);

    public override int Compare(int a, int b) => _values[a].CompareTo(_values[b]);

    public override void CopyRow(ColumnData source, int sourceRow, int row) => _values[row] = ((NumberData)source)._values[sourceRow];
}

internal sealed class DateData : FieldColumnData
{
    private readonly long[] _ticks;
    private readonly string _format;

    public DateData(byte[]? detailed, int capacity, bool withTime) : base(detailed, capacity, refs: false)
    {
        _ticks = new long[capacity];
        _format = withTime ? "yyyy-MM-dd HH:mm" : "yyyy-MM-dd";
    }

    public void Set(int row, long ticks) => _ticks[row] = ticks;

    public long Get(int row) => _ticks[row];

    public override Cell CellAt(int row) => Pending(row) ? Cell.Pending : _ticks[row] == 0 ? Cell.Null : Cell.Value;

    public override string? Text(int row) =>
        _ticks[row] == 0 ? null : new DateTime(_ticks[row], DateTimeKind.Utc).ToString(_format, CultureInfo.InvariantCulture);

    public override double Number(int row) => _ticks[row] == 0 ? double.NaN : _ticks[row];

    public override int Compare(int a, int b) => _ticks[a].CompareTo(_ticks[b]);

    public override void CopyRow(ColumnData source, int sourceRow, int row) => _ticks[row] = ((DateData)source)._ticks[sourceRow];
}

internal sealed class BoolData : FieldColumnData
{
    private static readonly string[] Names = ["false", "true"];
    private readonly sbyte[] _values;

    public BoolData(byte[]? detailed, int capacity) : base(detailed, capacity, refs: false)
    {
        _values = new sbyte[capacity];
        Array.Fill(_values, (sbyte)-1);
    }

    public void Set(int row, bool value) => _values[row] = value ? (sbyte)1 : (sbyte)0;

    public override Cell CellAt(int row) => Pending(row) ? Cell.Pending : _values[row] < 0 ? Cell.Null : Cell.Value;

    public override string? Text(int row) => _values[row] < 0 ? null : Names[_values[row]];

    public override IReadOnlyList<string>? Categories => Names;

    public override int Category(int row) => _values[row];

    public override int Compare(int a, int b) => _values[a].CompareTo(_values[b]);

    public override void CopyRow(ColumnData source, int sourceRow, int row) => _values[row] = ((BoolData)source)._values[sourceRow];
}

internal sealed class EnumData : FieldColumnData
{
    private readonly string?[] _values;
    private readonly int[] _categories;
    private readonly CategorySet _set;

    public EnumData(byte[]? detailed, int capacity, IEnumerable<string>? seed = null, bool refs = false) : base(detailed, capacity, refs)
    {
        _values = new string?[capacity];
        _categories = new int[capacity];
        Array.Fill(_categories, -1);
        _set = new CategorySet(seed);
    }

    public void Set(int row, string value)
    {
        var index = _set.Intern(value);
        _values[row] = _set.ValueAt(index);
        _categories[row] = index;
    }

    public override IReadOnlyList<string>? Categories => _set.Values;

    public override Cell CellAt(int row) => Pending(row) ? Cell.Pending : _values[row] is null ? Cell.Null : Cell.Value;

    public override string? Text(int row) => _values[row];

    public override int Category(int row) => _categories[row];

    public override void CopyRow(ColumnData source, int sourceRow, int row)
    {
        var other = (EnumData)source;
        _values[row] = other._values[sourceRow];
        _categories[row] = other._categories[sourceRow];
    }
}

internal sealed class RefData : FieldColumnData
{
    private readonly Guid[] _ids;
    private readonly string?[] _types;
    private readonly string?[] _titles;
    private readonly int[] _categories;
    private readonly CategorySet _set;

    public RefData(byte[]? detailed, int capacity, IEnumerable<string>? seed = null) : base(detailed, capacity, refs: false)
    {
        _ids = new Guid[capacity];
        _types = new string?[capacity];
        _titles = new string?[capacity];
        _categories = new int[capacity];
        Array.Fill(_categories, -1);
        _set = new CategorySet(seed);
    }

    public void Set(int row, EntryRef reference)
    {
        _ids[row] = reference.Id;
        _types[row] = reference.Type;
        _titles[row] = reference.Title;
        _categories[row] = _set.Intern(reference.Title ?? reference.Id.ToString());
    }

    public override IReadOnlyList<string>? Categories => _set.Values;

    public override Cell CellAt(int row) => Pending(row) ? Cell.Pending : _ids[row] == Guid.Empty ? Cell.Null : Cell.Value;

    public override string? Text(int row) => _ids[row] == Guid.Empty ? null : _titles[row] ?? _ids[row].ToString();

    public override IReadOnlyList<EntryRef> Refs(int row) =>
        _ids[row] == Guid.Empty ? [] : [new EntryRef(_ids[row], _types[row] ?? "", _titles[row])];

    public override int Category(int row) => _categories[row];

    public override void CopyRow(ColumnData source, int sourceRow, int row)
    {
        var other = (RefData)source;
        _ids[row] = other._ids[sourceRow];
        _types[row] = other._types[sourceRow];
        _titles[row] = other._titles[sourceRow];
        _categories[row] = other._categories[sourceRow];
    }
}

internal sealed class RefsData : FieldColumnData
{
    private readonly EntryRef[]?[] _values;

    public RefsData(byte[]? detailed, int capacity) : base(detailed, capacity, refs: false) => _values = new EntryRef[]?[capacity];

    public void Set(int row, EntryRef[] refs) => _values[row] = refs;

    public override Cell CellAt(int row) => Pending(row) ? Cell.Pending : _values[row] is null ? Cell.Null : Cell.Value;

    public override string? Text(int row) =>
        _values[row] is { } refs ? string.Join(", ", refs.Select(r => r.Title ?? r.Id.ToString())) : null;

    public override IReadOnlyList<EntryRef> Refs(int row) => _values[row] ?? [];

    public override void CopyRow(ColumnData source, int sourceRow, int row) => _values[row] = ((RefsData)source)._values[sourceRow];
}

/// <summary>
/// The distinct values of a column with few of them (status, enums, references). Readers take the published
/// array without a lock; writers append a new copy and publish it.
/// </summary>
internal sealed class CategorySet
{
    private readonly object _lock = new();
    private readonly Dictionary<string, int> _index = new(StringComparer.Ordinal);
    private string[] _values = [];

    public CategorySet(IEnumerable<string>? seed = null)
    {
        foreach (var value in seed ?? [])
        {
            Intern(value);
        }
    }

    public string[] Values => Volatile.Read(ref _values);

    public int Intern(string value)
    {
        lock (_lock)
        {
            if (_index.TryGetValue(value, out var index))
            {
                return index;
            }
            var values = _values;
            var next = new string[values.Length + 1];
            Array.Copy(values, next, values.Length);
            next[values.Length] = value;
            _index[value] = values.Length;
            Volatile.Write(ref _values, next);
            return values.Length;
        }
    }

    public string ValueAt(int index) => Volatile.Read(ref _values)[index];
}

/// <summary>One column of a table: reads from whichever snapshot the table currently publishes.</summary>
internal sealed class EntryColumn(EntryTable table, int index, string key, ColumnKind kind) : Column(key, kind)
{
    private ColumnData Data
    {
        get
        {
            var state = table.Current;
            return index < state.Columns.Length ? state.Columns[index]! : throw new InvalidOperationException("No such column.");
        }
    }

    public override Cell State(int row)
    {
        var state = table.Current;
        return (uint)row >= (uint)state.Count ? Cell.Null : state.Columns[index].CellAt(row);
    }

    public override string? Text(int row)
    {
        var state = table.Current;
        return (uint)row >= (uint)state.Count ? null : state.Columns[index].Text(row);
    }

    public override double Number(int row)
    {
        var state = table.Current;
        return (uint)row >= (uint)state.Count ? double.NaN : state.Columns[index].Number(row);
    }

    public override IReadOnlyList<string>? Categories => Data.Categories;

    public override int Category(int row)
    {
        var state = table.Current;
        return (uint)row >= (uint)state.Count ? -1 : state.Columns[index].Category(row);
    }

    public override IReadOnlyList<EntryRef> Refs(int row)
    {
        var state = table.Current;
        return (uint)row >= (uint)state.Count ? [] : state.Columns[index].Refs(row);
    }

    public override int Compare(int a, int b) => Data.Compare(a, b);
}
