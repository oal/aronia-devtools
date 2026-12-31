using System.Globalization;
using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// Sparse fixed-size chunks of values. A column allocates a chunk only when a row in it is set,
/// so a table grows with the listing instead of reserving the maximum up front. Readers take no lock.
/// </summary>
internal sealed class Chunks<T>
{
    public const int Size = 256;
    private const int Slots = 79; // 79 * 256 = 20224, over EntryTable.MaxRows
    private readonly T _initial;
    private readonly T[]?[] _chunks = new T[]?[Slots];

    public Chunks(T initial = default!)
    {
        _initial = initial;
    }

    public int AllocatedChunks
    {
        get
        {
            var count = 0;
            for (var i = 0; i < Slots; i++)
            {
                if (Volatile.Read(ref _chunks[i]) is not null)
                {
                    count++;
                }
            }
            return count;
        }
    }

    public T Get(int row)
    {
        var slot = row / Size;
        if ((uint)slot >= Slots)
        {
            return _initial;
        }
        var chunk = Volatile.Read(ref _chunks[slot]);
        return chunk is null ? _initial : chunk[row % Size];
    }

    public void Set(int row, T value)
    {
        var slot = row / Size;
        if ((uint)slot >= Slots)
        {
            return;
        }
        var chunk = Volatile.Read(ref _chunks[slot]);
        if (chunk is null)
        {
            var created = new T[Size];
            if (!EqualityComparer<T>.Default.Equals(_initial, default!))
            {
                Array.Fill(created, _initial);
            }
            chunk = Interlocked.CompareExchange(ref _chunks[slot], created, null) ?? created;
        }
        chunk[row % Size] = value;
    }
}

/// <summary>Per-row flags with release/acquire barriers, so values written before the flag are seen after it.</summary>
internal sealed class RowFlags
{
    private readonly Chunks<byte> _chunks = new();

    public byte Get(int row)
    {
        var value = _chunks.Get(row);
        if (value != 0)
        {
            Interlocked.MemoryBarrier();
        }
        return value;
    }

    public void Set(int row, byte value)
    {
        Interlocked.MemoryBarrier();
        _chunks.Set(row, value);
    }
}

/// <summary>Per-column storage for one table snapshot. Rows are published by count and by the row's detailed flag.</summary>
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
    private readonly RowFlags? _detailed;
    private Chunks<EntryRef[]?>? _refs;

    protected FieldColumnData(RowFlags? detailed)
    {
        _detailed = detailed;
    }

    protected bool Pending(int row) => _detailed is not null && _detailed.Get(row) == 0;

    /// <summary>True once this column has kept at least one nested reference.</summary>
    public bool HasRefsStorage => Volatile.Read(ref _refs) is not null;

    public void SetRefs(int row, EntryRef[] refs)
    {
        var storage = Volatile.Read(ref _refs);
        if (storage is null)
        {
            var created = new Chunks<EntryRef[]?>();
            storage = Interlocked.CompareExchange(ref _refs, created, null) ?? created;
        }
        storage.Set(row, refs);
    }

    public override IReadOnlyList<EntryRef> Refs(int row)
    {
        var storage = Volatile.Read(ref _refs);
        return storage?.Get(row) ?? [];
    }

    /// <summary>Takes the row's value away, before another one that may be null is written.</summary>
    public abstract void Clear(int row);

    protected void ClearRefs(int row) => Volatile.Read(ref _refs)?.Set(row, null);

    protected void CopyRefsFrom(FieldColumnData source, int sourceRow, int row)
    {
        var storage = source._refs;
        if (storage is null)
        {
            return;
        }
        var refs = storage.Get(sourceRow);
        if (refs is not null)
        {
            SetRefs(row, refs);
        }
    }
}

internal sealed class TextData : FieldColumnData
{
    private readonly Chunks<string?> _values;

    public TextData(RowFlags? detailed, bool refs = true) : base(detailed) => _values = new Chunks<string?>((string?)null);

    public int AllocatedChunks => _values.AllocatedChunks;

    public void Set(int row, string? value) => _values.Set(row, value);

    public override Cell CellAt(int row) => Pending(row) ? Cell.Pending : _values.Get(row) is null ? Cell.Null : Cell.Value;

    public override string? Text(int row) => Pending(row) ? null : _values.Get(row);

    public override int Compare(int a, int b) => string.Compare(Pending(a) ? null : _values.Get(a), Pending(b) ? null : _values.Get(b), StringComparison.OrdinalIgnoreCase);

    public override void Clear(int row)
    {
        _values.Set(row, null);
        ClearRefs(row);
    }

    public override void CopyRow(ColumnData source, int sourceRow, int row)
    {
        _values.Set(row, ((TextData)source)._values.Get(sourceRow));
        CopyRefsFrom((FieldColumnData)source, sourceRow, row);
    }
}

internal sealed class NumberData : FieldColumnData
{
    private readonly Chunks<double> _values;

    public NumberData(RowFlags? detailed) : base(detailed) => _values = new Chunks<double>(double.NaN);

    public void Set(int row, double value) => _values.Set(row, value);

    public override Cell CellAt(int row) => Pending(row) ? Cell.Pending : double.IsNaN(_values.Get(row)) ? Cell.Null : Cell.Value;

    public override string? Text(int row) => Pending(row) ? null : double.IsNaN(_values.Get(row)) ? null : Format(_values.Get(row));

    public override double Number(int row) => Pending(row) ? double.NaN : _values.Get(row);

    public static string Format(double value) =>
        value == Math.Floor(value) && Math.Abs(value) < 1e15
            ? ((long)value).ToString(CultureInfo.InvariantCulture)
            : value.ToString("G", CultureInfo.InvariantCulture);

    public override int Compare(int a, int b) => _values.Get(a).CompareTo(_values.Get(b));

    public override void Clear(int row) => _values.Set(row, double.NaN);

    public override void CopyRow(ColumnData source, int sourceRow, int row) => _values.Set(row, ((NumberData)source)._values.Get(sourceRow));
}

internal sealed class DateData : FieldColumnData
{
    private readonly Chunks<long> _values = new(0);
    private readonly TimeShape _shape;

    public DateData(RowFlags? detailed, TimeShape shape) : base(detailed) => _shape = shape;

    public static TimeShape ShapeOf(string kind) => kind switch { "date" => TimeShape.Day, "time" => TimeShape.Clock, _ => TimeShape.Moment };

    /// <summary>Zero when it has no such value.</summary>
    public long Read(JsonElement value) => _shape != TimeShape.Clock ? JsonValues.Ticks(value)
        : value.ValueKind == JsonValueKind.String && TimeOnly.TryParse(value.GetString(), CultureInfo.InvariantCulture, out var time) ? Times.OfClock(time) : 0;

    public void Set(int row, long ticks) => _values.Set(row, ticks);

    public long Get(int row) => _values.Get(row);

    public override Cell CellAt(int row) => Pending(row) ? Cell.Pending : _values.Get(row) == 0 ? Cell.Null : Cell.Value;

    public override string? Text(int row)
    {
        if (Pending(row))
        {
            return null;
        }
        var ticks = _values.Get(row);
        return ticks == 0 ? null : Times.Text(ticks, _shape);
    }

    public override double Number(int row)
    {
        if (Pending(row))
        {
            return double.NaN;
        }
        var ticks = _values.Get(row);
        return ticks == 0 ? double.NaN : ticks;
    }

    public override int Compare(int a, int b) => _values.Get(a).CompareTo(_values.Get(b));

    public override void Clear(int row) => _values.Set(row, 0);

    public override void CopyRow(ColumnData source, int sourceRow, int row) => _values.Set(row, ((DateData)source)._values.Get(sourceRow));
}

internal sealed class BoolData : FieldColumnData
{
    private static readonly string[] Names = ["false", "true"];
    private readonly Chunks<sbyte> _values;

    public BoolData(RowFlags? detailed) : base(detailed) => _values = new Chunks<sbyte>((sbyte)-1);

    public void Set(int row, bool value) => _values.Set(row, value ? (sbyte)1 : (sbyte)0);

    public override Cell CellAt(int row) => Pending(row) ? Cell.Pending : _values.Get(row) < 0 ? Cell.Null : Cell.Value;

    public override string? Text(int row)
    {
        if (Pending(row))
        {
            return null;
        }
        var value = _values.Get(row);
        return value < 0 ? null : Names[value];
    }

    public override IReadOnlyList<string>? Categories => Names;

    public override int Category(int row) => Pending(row) ? -1 : _values.Get(row);

    public override int Compare(int a, int b) => _values.Get(a).CompareTo(_values.Get(b));

    public override void Clear(int row) => _values.Set(row, -1);

    public override void CopyRow(ColumnData source, int sourceRow, int row) => _values.Set(row, ((BoolData)source)._values.Get(sourceRow));
}

internal sealed class EnumData : FieldColumnData
{
    private readonly Chunks<string?> _values;
    private readonly Chunks<int> _categories;
    private readonly CategorySet _set;

    public EnumData(RowFlags? detailed, IEnumerable<string>? seed = null, bool refs = false) : base(detailed)
    {
        _values = new Chunks<string?>((string?)null);
        _categories = new Chunks<int>(-1);
        _set = new CategorySet(seed);
    }

    public void Set(int row, string value)
    {
        var index = _set.Intern(value);
        _values.Set(row, _set.ValueAt(index));
        _categories.Set(row, index);
    }

    public override IReadOnlyList<string>? Categories => _set.Values;

    public override Cell CellAt(int row) => Pending(row) ? Cell.Pending : _values.Get(row) is null ? Cell.Null : Cell.Value;

    public override string? Text(int row) => Pending(row) ? null : _values.Get(row);

    public override int Category(int row) => Pending(row) ? -1 : _categories.Get(row);

    public override void Clear(int row)
    {
        _values.Set(row, null);
        _categories.Set(row, -1);
    }

    public override void CopyRow(ColumnData source, int sourceRow, int row)
    {
        var other = (EnumData)source;
        _values.Set(row, other._values.Get(sourceRow));
        _categories.Set(row, other._categories.Get(sourceRow));
    }
}

internal sealed class RefData : FieldColumnData
{
    private readonly Chunks<Guid> _ids;
    private readonly Chunks<string?> _types;
    private readonly Chunks<string?> _titles;
    private readonly Chunks<int> _categories;
    private readonly CategorySet _set;

    public RefData(RowFlags? detailed, IEnumerable<string>? seed = null) : base(detailed)
    {
        _ids = new Chunks<Guid>(Guid.Empty);
        _types = new Chunks<string?>((string?)null);
        _titles = new Chunks<string?>((string?)null);
        _categories = new Chunks<int>(-1);
        _set = new CategorySet(seed);
    }

    public void Set(int row, EntryRef reference)
    {
        _ids.Set(row, reference.Id);
        _types.Set(row, reference.Type);
        _titles.Set(row, reference.Title);
        _categories.Set(row, _set.Intern(reference.Title ?? reference.Id.ToString()));
    }

    public override IReadOnlyList<string>? Categories => _set.Values;

    public override Cell CellAt(int row) => Pending(row) ? Cell.Pending : _ids.Get(row) == Guid.Empty ? Cell.Null : Cell.Value;

    public override string? Text(int row)
    {
        if (Pending(row))
        {
            return null;
        }
        var id = _ids.Get(row);
        return id == Guid.Empty ? null : _titles.Get(row) ?? id.ToString();
    }

    public override IReadOnlyList<EntryRef> Refs(int row)
    {
        if (Pending(row))
        {
            return [];
        }
        var id = _ids.Get(row);
        return id == Guid.Empty ? [] : [new EntryRef(id, _types.Get(row) ?? "", _titles.Get(row))];
    }

    public override int Category(int row) => Pending(row) ? -1 : _categories.Get(row);

    public override void Clear(int row)
    {
        _ids.Set(row, Guid.Empty);
        _types.Set(row, null);
        _titles.Set(row, null);
        _categories.Set(row, -1);
    }

    public override void CopyRow(ColumnData source, int sourceRow, int row)
    {
        var other = (RefData)source;
        _ids.Set(row, other._ids.Get(sourceRow));
        _types.Set(row, other._types.Get(sourceRow));
        _titles.Set(row, other._titles.Get(sourceRow));
        _categories.Set(row, other._categories.Get(sourceRow));
    }
}

internal sealed class RefsData : FieldColumnData
{
    private readonly Chunks<EntryRef[]?> _values;

    public RefsData(RowFlags? detailed) : base(detailed) => _values = new Chunks<EntryRef[]?>((EntryRef[]?)null);

    public void Set(int row, EntryRef[] refs) => _values.Set(row, refs.Length > 0 ? refs : null);

    public override Cell CellAt(int row) => Pending(row) ? Cell.Pending : _values.Get(row) is { Length: > 0 } ? Cell.Value : Cell.Null;

    public override string? Text(int row) =>
        !Pending(row) && _values.Get(row) is { Length: > 0 } refs ? string.Join(", ", refs.Select(r => r.Title ?? r.Id.ToString())) : null;

    public override IReadOnlyList<EntryRef> Refs(int row) => Pending(row) ? [] : _values.Get(row) ?? [];

    public override void Clear(int row) => _values.Set(row, null);

    public override void CopyRow(ColumnData source, int sourceRow, int row) => _values.Set(row, ((RefsData)source)._values.Get(sourceRow));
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
internal sealed class EntryColumn(EntryTable table, int index, string key, ColumnKind kind, TimeShape shape = TimeShape.Moment) : Column(key, kind)
{
    public override TimeShape Shape => shape;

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

    public override IReadOnlyList<string>? Categories => table.Current.Columns[index].Categories;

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

    public override int Compare(int a, int b)
    {
        var state = table.Current;
        if ((uint)a >= (uint)state.Count || (uint)b >= (uint)state.Count)
        {
            return a.CompareTo(b);
        }
        return state.Columns[index].Compare(a, b);
    }
}
