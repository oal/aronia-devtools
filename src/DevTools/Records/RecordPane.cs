using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

public enum RecordTab { Details, Json }

/// <summary>A record in the drawer's trail. <see cref="Whole"/> is one that needs no asking: what there is to say of the list, or a row without a detail.</summary>
public sealed record RecordStep(string Listing, string? Id, string Title, RecordDetail? Whole = null);

/// <summary>What a pane may ask for. The place gives it, with the open environment behind it.</summary>
public interface IRecords
{
    RecordDetail? Known(string listing, string id);
    Task<RecordDetail> GetAsync(string listing, string id, CancellationToken ct);
    Task<Section> MoreAsync(string listing, string id, string section, string after, CancellationToken ct);
    void Copy(string text, string what);
    /// <summary>Whether the failure ended the sign-in, which the window then shows instead of the place.</summary>
    bool Lost(Exception e);
}

/// <summary>One record: its state, facts and sections, and its JSON. Blocks are worked out away from the UI thread, and made into controls near the screen.</summary>
public sealed class RecordPane : UserPanel
{
    private const int LongText = 1500, Piece = 25, Context = 90;
    private const double Side = 16, Beside = 900;
    private readonly IRecords _records;
    private readonly Action<Target, string?> _follow;
    private readonly Action<RecordTab> _tabbed;
    private readonly TextBlock _title = Ui.Text("", 16, weight: FontWeight.SemiBold);
    private readonly Decorator _state = new(), _body = new();
    private readonly Dictionary<RecordTab, Tap> _heads = [];
    private readonly StackPanel _tabs = Ui.Across(2);
    private readonly CodeView _json = new();
    private readonly TextBlock _jsonState = Ui.Text("", 12, Ui.Ink3);
    private readonly Control _jsonView;
    private CancellationTokenSource _asked = new();
    private RecordTab _tab;

    public Sheet Sheet { get; } = new();
    public CodeView Json => _json;
    public RecordStep? Step { get; private set; }
    public RecordDetail? Detail { get; private set; }
    public Exception? Error { get; private set; }

    /// <summary>What stands before the record on its page.</summary>
    public IReadOnlyList<Block> Lead { get; init; } = [];

    /// <summary>For something to agree to: warnings come before everything else, and what changes before the single facts, unless the detail has an order of its own.</summary>
    public bool Weighed { get; init; }
    /// <summary>What leads it says enough when there is nothing else.</summary>
    public bool Brief { get; init; }

    /// <summary>Whether there is JSON to show, so that the page has tabs.</summary>
    public bool Tabbed { init => _tabs.IsVisible = value; }

    /// <param name="headed">Whether it has the record's title over it. A page that says what it is about has its own.</param>
    public RecordPane(IRecords records, Action<Target, string?> follow, Action<RecordTab> tabbed, bool headed = true)
    {
        (_records, _follow, _tabbed) = (records, follow, tabbed);
        var copy = Ui.Button("Copy", () => { if (Detail is { } d) { _records.Copy(d.Json, "the JSON"); } }).Named("Copy the JSON");
        (copy.HorizontalAlignment, copy.VerticalAlignment, copy.Margin) = (HorizontalAlignment.Right, VerticalAlignment.Top, new(0, 6, 18, 0));
        _json.Copied += text => _records.Copy(text, "the JSON");
        (_jsonState.HorizontalAlignment, _jsonState.VerticalAlignment, _jsonState.Margin) = (HorizontalAlignment.Left, VerticalAlignment.Top, new(16, 10));
        _jsonView = new Panel { Children = { _json, _jsonState, copy } };
        foreach (var (tab, name) in (ReadOnlySpan<(RecordTab, string)>)[(RecordTab.Details, "Details"), (RecordTab.Json, "JSON")])
        {
            var head = new Tap(Ui.Text(name, 13, weight: FontWeight.Medium), () => _tabbed(tab), name, new(9, 3));
            AutomationProperties.SetControlTypeOverride(head, AutomationControlType.TabItem);
            _heads[tab] = head;
            _tabs.Children.Add(head);
        }
        var head_ = Ui.Cells("*,Auto", "Auto", _title.At(), _state.Margin(12).At(1)).Margin(Side, 8, Side);
        head_.IsVisible = headed;
        Content = Ui.Box(Ui.Cells("*", "Auto,Auto,*", head_.At(), _tabs.Margin(10, 5, 10, 5).At(0, 1), Ui.Box(_body, border: new(0, 1, 0, 0)).At(0, 2)), Ui.Surface);
        KeyDown += (_, e) =>
        {
            if (e.Handled || e.KeyModifiers != KeyModifiers.None || !_tabs.IsKeyboardFocusWithin) { return; }
            if (e.Key is Key.Left or Key.Right) { var to = _tab == RecordTab.Json ? RecordTab.Details : RecordTab.Json; _tabbed(to); _heads[to].Focus(NavigationMethod.Directional); e.Handled = true; }
            else if (e.Key == Key.Down) { Enter(); e.Handled = true; }
        };
        Lay(RecordTab.Details);
    }

    // What is shown.

    /// <param name="row">The record's facts as the list has them, to show until the host answers.</param>
    /// <param name="wait">How long the selection must rest here before the host is asked.</param>
    /// <param name="again">Asks the host although the record is shown, and leaves it there until the answer.</param>
    public async void Show(RecordStep step, IReadOnlyList<Fact>? row, TimeSpan wait, bool again = false)
    {
        _asked.Cancel();
        _asked = new();
        var ct = _asked.Token;
        (Step, Error) = (step, null);
        if (!again) { Detail = null; }
        var whole = step.Whole ?? (step.Id is null || again ? null : _records.Known(step.Listing, step.Id));
        if (whole is null && !again) { Head(step.Title, null); Sheet.Set([.. Facts(row ?? []), Words("Reading", Ui.Ink3)]); Code(); }
        try
        {
            if (whole is null)
            {
                if (wait > TimeSpan.Zero) { await Task.Delay(wait, ct); }
                whole = await _records.GetAsync(step.Listing, step.Id!, ct);
            }
            if (ct.IsCancellationRequested) { return; }
            // A short one takes less time than going to another thread and back.
            var blocks = Rows(whole) <= 200 ? Blocks(whole) : await Task.Run(() => Blocks(whole), ct);
            if (ct.IsCancellationRequested) { return; }
            Detail = whole;
            Head(whole.Title, whole.State);
            var inside = Sheet.IsKeyboardFocusWithin;
            Sheet.Set(blocks);
            if (inside) { Sheet.Focus(NavigationMethod.Directional); }
        }
        catch (Exception e)
        {
            if (ct.IsCancellationRequested || _records.Lost(e)) { return; }
            Error = e;
            if (Detail is null) { Sheet.Set([.. Facts(row ?? []), Problem(e)]); } else { Sheet.Set([Problem(e, "This is from before. "), .. Blocks(Detail)]); }
        }
        Code();
    }

    private static int Rows(RecordDetail d) => d.Facts.Count + d.Sections.Sum(s => s switch { RecordsSection r => r.Records.Count, ChangesSection c => c.Changes.Sum(x => 1 + x.Fields.Count), TextSection t => t.Text.Length / 100, LinesSection l => l.Lines.Count, _ => 1 });

    public void Stop() => _asked.Cancel();

    private void Head(string title, Value? state)
    {
        _title.Text = title.ReplaceLineEndings(" ");
        ToolTip.SetTip(_title, title);
        _state.Child = state?.Text is null ? null : Toned(state, 13);
    }

    private static Control Toned(Value value, double size) =>
        Ui.Sign(value.Tone) is { } sign ? Ui.Across(5, sign, Ui.Text(value.Text, size, Ui.Of(value.Tone), FontWeight.Medium)) : Ui.Text(value.Text, size, Ui.Of(value.Tone), FontWeight.Medium);

    public void Lay(RecordTab tab)
    {
        _tab = tab;
        foreach (var (t, head) in _heads) { head.On = t == tab; AutomationProperties.SetItemStatus(head, t == tab ? "selected" : ""); }
        Control part = tab == RecordTab.Details ? Sheet : _jsonView;
        if (_body.Child != part) { _body.Child = part; }
        Code();
    }

    /// <summary>The JSON is only gone through when it is looked at.</summary>
    private void Code()
    {
        if (_tab != RecordTab.Json) { return; }
        _json.Text = Detail?.Json ?? "";
        _jsonState.Text = Detail is { Json.Length: > 0 } ? "" : Error?.Message ?? (Detail is null ? "Reading" : "The host gives no JSON for this.");
        _jsonState.Foreground = Error is null ? Ui.Ink3 : Ui.Bad;
    }

    public void Enter()
    {
        if (_tab == RecordTab.Json) { _json.Surface.Focus(NavigationMethod.Directional); return; }
        UpdateLayout();
        // Something to follow that is in sight, or else the page itself, for its scrolling.
        var first = Sheet.Shown.SelectMany(Stops.In).FirstOrDefault(c => c.TranslatePoint(default, Sheet) is { Y: >= 0 } p && p.Y < Sheet.Bounds.Height - 20);
        (first ?? Sheet).Focus(NavigationMethod.Directional);
    }

    // The blocks. These say what is on the page without making any control.

    private static Block Words(string text, IBrush ink) => new(30, (_, _) => Ui.Selectable(text, 13, ink).Margin(Side, 6, Side, 6));
    private static Block Problem(Exception e, string before = "") => Words(before + (e is DevToolsException { Hint: { } hint } && hint != e.Message ? $"{e.Message}\n{hint}" : e.Message), Ui.Bad);

    private List<Block> Blocks(RecordDetail detail)
    {
        List<Block> blocks = [new(6, (_, _) => new Border { Height = 6 }), .. Lead];
        var before = blocks.Count;
        var weighed = Weighed && !detail.Ordered;
        var (first, rest) = weighed ? (detail.Facts.Where(f => Needs(f.Value.Tone)).ToList(), detail.Facts.Where(f => !Needs(f.Value.Tone)).ToList()) : ([.. detail.Facts], []);
        blocks.AddRange(Facts(first));
        // Nobody scrolls past hundreds of changes to what sums them up.
        var @long = detail.Sections.Where(s => weighed && s is ChangesSection { Changes.Count: > Many }).ToList();
        foreach (var section in detail.Sections.Where(s => weighed && Weighs(s) && !@long.Contains(s)).OrderBy(s => s is ChangesSection or LinesSection)) { blocks.AddRange(Part(detail, section)); }
        blocks.AddRange(Facts(rest));
        foreach (var section in (weighed ? detail.Sections.Where(s => !Weighs(s)) : detail.Sections).OrderBy(s => @long.Count > 0 && s is TextSection)) { if (section is TextSection) { Changes(); } blocks.AddRange(Part(detail, section)); }
        Changes();
        if (blocks.Count == before && !Brief) { blocks.Add(Words("The host says nothing more of this.", Ui.Ink3)); }
        blocks.Add(new(20, (_, _) => new Border { Height = 20 }));
        return blocks;
        void Changes() { foreach (var section in @long) { blocks.AddRange(Part(detail, section)); } @long.Clear(); }
    }

    /// <summary>More changes than this come after what sums them up.</summary>
    private const int Many = 10;

    /// <summary>Warnings and changes. A list whose rows ask for attention is a warning, whatever it is called.</summary>
    private static bool Weighs(Section s) => s is ChangesSection or LinesSection || Loud(s);

    /// <summary>Whether a section says something to notice before anything else.</summary>
    public static bool Loud(Section s) => Needs(s.NoteTone) || s switch
    {
        RecordsSection r => r.Records.Any(x => x.Cells.Any(v => Needs(v.Tone))),
        ChangesSection c => c.Changes.Any(Needs),
        _ => false,
    };

    private IEnumerable<Block> Facts(IReadOnlyList<Fact> facts)
    {
        var label = Math.Clamp(facts.Select(f => f.Label.Length).DefaultIfEmpty(8).Max() * 6.8 + 16, 96, 190);
        foreach (var fact in facts)
        {
            Block? block = null;
            yield return block = new(27, (me, _) =>
            {
                var name = Ui.Text(fact.Label, 12.5, Ui.Ink3).Margin(0, 2, 8);
                name.VerticalAlignment = VerticalAlignment.Top;
                if (fact.Label.Length * 6.8 + 8 > label) { ToolTip.SetTip(name, fact.Label); }
                return Ui.Box(Ui.Cells($"{Text(label)},*", "Auto", name.At(), Shown(fact.Value, me).At(1)), padding: new(0, 3), border: new(0, 0, 0, 1)).Margin(Side, 0, Side);
            });
        }
    }

    private static string Text(double number) => number.ToString(CultureInfo.InvariantCulture);

    /// <summary>A value: a link, a text with the sign of its tone, or that there is none.</summary>
    private Control Shown(Value value, Block block)
    {
        if (value.Target is { } target) { return Link(value, target); }
        if (value.Text is not { } text) { return Left(Ui.Text("null", 12, Ui.Ink3, mono: true)); }
        if (text.Length == 0) { return Left(Ui.Text("empty text", 12, Ui.Ink3, mono: true)); }
        var whole = block.Open || text.Length <= LongText;
        var words = Ui.Selectable(whole ? text : text[..Cut(text, LongText)] + "…", 13, value.Tone == Tone.Plain ? Ui.Ink : Ui.Of(value.Tone));
        Control shown = Left(words);
        if (Ui.Sign(value.Tone) is { } sign) { sign.VerticalAlignment = VerticalAlignment.Top; shown = Ui.Cells("Auto,*", "Auto", sign.Margin(0, 2, 5).At(), words.At(1)); }
        return whole ? shown : Ui.Down(2, shown, More($"Show all {text.Length:N0} characters", block));
    }

    private static Control Left(Control c) { c.HorizontalAlignment = HorizontalAlignment.Left; c.Margin = new(0, 1); return c; }
    private static int Cut(string text, int at) => char.IsHighSurrogate(text[at - 1]) ? at - 1 : at;
    private Tap More(string label, Block block) => Small(label, () => { block.Open = !block.Open; Sheet.Renew(block); });
    private static Tap Small(string label, Action run) => new(Ui.Text(label, 13, Ui.Accent), run, label, new(5, 1)) { Margin = new(-6, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };

    private Tap Link(Value value, Target target, FontWeight weight = FontWeight.Normal)
    {
        var name = value.Text ?? (target as EntryTarget)?.Entry.Title ?? target switch { EntryTarget e => $"{e.Entry.Type} {e.Entry.Id}", RecordTarget r => r.Id, _ => "" };
        var ink = value.Tone is Tone.Plain or Tone.Quiet ? Ui.Accent : Ui.Of(value.Tone);
        var words = Ui.Cells("*,Auto", "Auto", Ui.Text(name.ReplaceLineEndings(" "), 13, ink, weight).At(), Ui.Icon(Ui.Follow, ink, 13).Margin(6).At(1));
        var tap = new Tap(words, () => _follow(target, name), $"Follow to {name}", new(5, 0)) { Margin = new(-6, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        ToolTip.SetTip(tap, name);
        return tap;
    }

    // Sections.

    /// <summary>What is read of a section, which grows with each page.</summary>
    private sealed class Reading(Section first)
    {
        public Section First => first;
        public string? Next = first.Next;
        public int Count, Noted;
        public RowColumns? Columns;
        public List<string> Texts = [];
        public Block? Head;
        /// <summary>How wide the actions are when no change has fields, which makes a list of them.</summary>
        public double? Actions;
        public bool Busy;
        public Exception? Error;
    }

    private List<Block> Part(RecordDetail detail, Section section)
    {
        var reading = new Reading(section);
        var rows = Take(reading, Rows(reading, section));
        var noted = reading.Noted > 0;
        List<Block> blocks = [reading.Head = new(38, (_, width) => Title(reading, width))];
        if (section.Note is { Length: > 0 } note)
        {
            // One that couldn't be read must not look like an empty one.
            var loud = Needs(section.NoteTone);
            blocks.Add(new(loud ? 32 : 26, (me, _) => loud ? Note(new(note, Tone: section.NoteTone), me).Margin(0, 2, 0, 6) : Ui.Selectable(note, 13, Ui.Ink2).Margin(Side, 2, Side, 6)) { Marked = loud });
        }
        else if (rows.Count == 0 && section.Next is null) { blocks.Add(Words("There are none.", Ui.Ink3)); }
        if (reading.Columns is { } columns && rows.Count > 0) { blocks.Add(new(22, (_, width) => Names(columns, width))); }
        blocks.AddRange(rows);
        if (section.Next is not null) { blocks.Add(Next(detail, reading)); }
        return blocks;
    }

    private Control Title(Reading reading, double width)
    {
        var (count, total, more) = (reading.Count, reading.First.Total, reading.Next is not null);
        var said = reading.First is LinesSection lines ? Counted(lines) : reading.First is TextSection ? more ? "there is more" : "" : count == 0 && !more ? "" : total > count ? $"{count:N0} of {total:N0}" : more ? $"{count:N0}, there are more" : $"{count:N0}";
        var line = Ui.Cells("Auto,Auto,*,Auto", "Auto", Ui.Text(reading.First.Title, 13, weight: FontWeight.SemiBold).At(), Ui.Text(said, 12, Ui.Ink3, mono: true).Margin(8).At(1));
        if (reading.Noted > 0)
        {
            var label = $"{reading.Noted:N0} {(reading.Noted == 1 ? "needs" : "need")} attention";
            line.Children.Add(new Tap(Ui.Across(5, Ui.Icon(Ui.Warning, Ui.Warn, 13), Ui.Text(label, 12.5, Ui.Warn, FontWeight.Medium)), () => Sheet.NextMarked(), $"{label}, go to the next", new(6, 1)).At(3));
            ToolTip.SetTip(line.Children[^1], Ui.Keys("Go to the next one (F8)"));
        }
        if (reading.Count > 0 && reading.Columns?.LeftOut(width - 2 * Side) is > 0 and var more_) { line.Children.Add(Ui.Text($"{more_} more {(more_ == 1 ? "column" : "columns")} in an opened row", 12, Ui.Ink3).At(3)); }
        if (reading.First is TextSection && reading.Texts.Count > 0) { line.Children.Add(new Tap(Ui.Text("Copy", 12.5, Ui.Accent), () => _records.Copy(string.Join('\n', reading.Texts), reading.Next is null ? "the text" : "the part of the text that is read"), $"Copy {reading.First.Title}", new(6, 1)).At(3)); }
        if (reading.First is LinesSection { Lines.Count: > 0 } changed) { line.Children.Add(new Tap(Ui.Text("Copy", 12.5, Ui.Accent), () => _records.Copy(string.Join('\n', changed.Lines.Select(l => $"{(l.Added ? '+' : '-')} {l.Text}")), "the changed lines"), $"Copy the changed lines of {changed.Title}", new(6, 1)).At(3)); }
        return line.Margin(Side, 14, Side, 4);
    }

    private static string Counted(LinesSection section)
    {
        var added = section.Lines.Count(l => l.Added);
        return $"{section.Lines.Count - added:N0} removed, {added:N0} new";
    }

    private static Control Names(RowColumns columns, double width)
    {
        var widths = columns.Fit(width - 2 * Side);
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        for (var i = 0; i < widths.Length; i++)
        {
            if (widths[i] == 0) { continue; }
            var name = Ui.Text(columns.Columns[i].Key, 12, Ui.Ink3, mono: true);
            (name.Width, name.Margin) = (Math.Max(8, widths[i] - 12), new(0, 0, 12, 3));
            if (columns.Columns[i].Kind == ColumnKind.Number) { name.TextAlignment = TextAlignment.Right; name.Width = Math.Max(8, widths[i] - 14); name.Margin = new(0, 0, 14, 3); }
            line.Children.Add(name);
        }
        return Ui.Box(line, padding: new(Side, 0), border: new(0, 0, 0, 1));
    }

    /// <param name="Noted">How many of the changes have a note that asks for attention.</param>
    private sealed record Page(List<Block> Blocks, int Count, int Noted, string? Text);

    private static List<Block> Take(Reading reading, Page page)
    {
        reading.Count += page.Count;
        reading.Noted += page.Noted;
        if (page.Text is not null) { reading.Texts.Add(page.Text); }
        return page.Blocks;
    }

    /// <summary>The blocks of a page's rows.</summary>
    private Page Rows(Reading reading, Section page)
    {
        List<Block> blocks = [];
        switch (page)
        {
            case RecordsSection records:
                reading.Columns ??= new(records.Columns, records.Records);
                for (var from = 0; from < records.Records.Count; from += Piece)
                {
                    IReadOnlyList<Record> some = [.. records.Records.Skip(from).Take(Piece)];
                    blocks.Add(new(some.Count * RecordRows.RowSize, (_, _) => new RecordRows(reading.Columns, some, _follow, _records.Copy)));
                }
                return new(blocks, records.Records.Count, 0, null);
            case ChangesSection changes:
                if (reading.Count == 0 && changes.Changes.Count > 1 && changes.Changes.All(c => c.Fields.Count == 0))
                {
                    reading.Actions = Math.Clamp(changes.Changes.Max(c => (c.Action.Text?.Length ?? 0) * 7.2 + (Needs(c.Action.Tone) || c.Action.Tone == Tone.Good ? 19 : 0)) + 12, 60, 170);
                }
                foreach (var change in changes.Changes)
                {
                    blocks.Add(new(34 + 24 * change.Notes.Count, (me, _) => Head(change, reading.Actions, me)) { Marked = Needs(change) });
                    var label = Math.Clamp(change.Fields.Select(f => f.Key.Length).DefaultIfEmpty(8).Max() * 7.3 + 12, 80, 190);
                    foreach (var field in change.Fields) { blocks.Add(new(52, (me, width) => Field(field, label, me, width))); }
                }
                return new(blocks, changes.Changes.Count, changes.Changes.Count(Needs), null);
            case TextSection { Text.Length: > 0 } text:
                foreach (var piece in Pieces(text.Text))
                {
                    blocks.Add(new(piece.Lines * 16, (_, _) => Ui.Box(Ui.Selectable(text.Text[piece.From..piece.To], 12, mono: true), Ui.Raised, new(12, 0)).Margin(Side, 0, Side)));
                }
                return new(blocks, 0, 0, text.Text);
            case LinesSection { Lines: { Count: > 0 } lines }:
                var digits = Math.Max(3, lines.Max(l => l.Number).ToString(CultureInfo.InvariantCulture).Length);
                foreach (var (from, to) in LineRows.Pieces(lines)) { blocks.Add(new((to - from) * LineRows.RowSize, (_, _) => new LineRows(lines, from, to, digits))); }
                // They are counted in the title, by what happens to them.
                return new(blocks, 0, 0, null);
            default: return new(blocks, 0, 0, null);
        }
    }

    /// <summary>A text as pieces of some lines each. A line that never ends is cut, since nothing can lay it out.</summary>
    public static IEnumerable<(int From, int To, int Lines)> Pieces(string text)
    {
        const int most = 4000;
        for (var from = 0; from < text.Length;)
        {
            var (to, lines) = (from, 0);
            var limit = Math.Min(text.Length, from + most);
            for (; lines < 40 && to < limit; lines++)
            {
                var end = text.IndexOf('\n', to, limit - to);
                if (end >= 0) { to = end + 1; continue; }
                if (lines > 0 && limit < text.Length) { break; }
                to = limit < text.Length ? Cut(text, limit) : limit;
            }
            // The line break itself is between two pieces.
            var stop = to > from && text[to - 1] == '\n' ? to - 1 : to;
            yield return (from, stop > from && text[stop - 1] == '\r' ? stop - 1 : stop, Math.Max(1, lines));
            from = to;
        }
    }

    /// <summary>Reads the next page of a section, when the person asks for it: a page has several sections, and scrolling past one is no wish for all of it.</summary>
    private Block Next(RecordDetail detail, Reading reading) => new(34, (block, width) =>
    {
        var left = reading.First.Total - reading.Count;
        var label = reading.Busy ? "Reading" : reading.Error is not null ? "Try again" : left > 0 ? $"Read more, {left:N0} left" : "Read more";
        var tap = Small(label, () => _ = MoreAsync(detail, reading, block)).Named($"{label}: {reading.First.Title}");
        return (reading.Error is null ? (Control)tap : Ui.Down(2, Ui.Selectable(reading.Error.Message, 13, Ui.Bad), tap)).Margin(Side, 6, Side, 6);
    });

    private async Task MoreAsync(RecordDetail detail, Reading reading, Block block)
    {
        if (reading.Busy || Step is not { } step || reading.Next is not { } after) { return; }
        var ct = _asked.Token;
        (reading.Busy, reading.Error) = (true, null);
        Sheet.Renew(block);
        try
        {
            var page = await _records.MoreAsync(step.Listing, step.Id ?? detail.Id, reading.First.Key, after, ct);
            if (ct.IsCancellationRequested) { return; }
            var rows = await Task.Run(() => Rows(reading, page), ct);
            if (ct.IsCancellationRequested) { return; }
            var blocks = Take(reading, rows);
            (reading.Next, reading.Busy) = (page.Next, false);
            if (page.Next is not null) { blocks.Add(Next(detail, reading)); }
            Sheet.Replace(block, blocks);
            if (reading.Head is { } head) { Sheet.Renew(head); }
        }
        catch (Exception e)
        {
            if (ct.IsCancellationRequested || _records.Lost(e)) { return; }
            (reading.Busy, reading.Error) = (false, e);
            Sheet.Renew(block);
        }
    }

    // Changes.

    private static bool Needs(Tone tone) => tone is Tone.Attention or Tone.Bad;
    private static bool Needs(Change change) => change.Notes.Any(n => Needs(n.Tone));

    /// <summary>What there is to notice, across the page with its sign. It may quote a field's value, so only the start of a long one shows.</summary>
    private Control Note(Value note, Block block)
    {
        var text = note.Text ?? "";
        var whole = block.Open || text.Length <= LongText;
        Control words = Ui.Selectable(whole ? text : text[..Cut(text, LongText)] + "…", 13, Ui.Of(note.Tone));
        if (!whole) { words = Ui.Down(2, words, More($"Show all {text.Length:N0} characters", block)); }
        var sign = Ui.Sign(note.Tone) ?? Ui.Icon(Ui.Info, Ui.Ink3, 14);
        sign.VerticalAlignment = VerticalAlignment.Top;
        return Ui.Box(Ui.Cells("Auto,*", "Auto", sign.Margin(0, 2, 7).At(), words.At(1)), note.Tone switch { Tone.Bad => Ui.BadSoft, Tone.Attention => Ui.WarnSoft, _ => null }, new(Side, 4), new(0, 0, 0, 1));
    }

    /// <param name="actions">The width of the actions in a list of changes without fields, where a change is a line and not a heading.</param>
    private Control Head(Change change, double? actions, Block block)
    {
        Control title = change.Target is { } target ? Link(new(change.Title), target, FontWeight.SemiBold) : Ui.Text(change.Title, 13, weight: FontWeight.SemiBold);
        ToolTip.SetTip(title, change.Title);
        var type = Ui.Text(change.Target is EntryTarget { Entry.Type: var t, Locale: var l } ? t + (l is null ? "" : " " + l) : null, 12, Ui.Ink3, mono: true);
        var line = Ui.Cells($"{(actions is { } wide ? Text(wide) : "Auto")},*,Auto", "Auto", Toned(change.Action, 12.5).Margin(0, 0, 12).At(), title.At(1), type.Margin(12).At(2));
        var stack = Ui.Down(0, actions is null ? Ui.Box(line, Ui.Raised, new(Side, 5), new(0, 1, 0, 1)) : Ui.Box(line, padding: new(Side, 3), border: new(0, 0, 0, 1)));
        foreach (var note in change.Notes) { stack.Children.Add(Note(note, block)); }
        return stack.Margin(0, actions is null ? 8 : 0, 0, 0);
    }

    /// <summary>A field before and after, beside each other when there is room. What changed is marked with a line through or under it, so colour isn't the only sign.</summary>
    private Control Field(FieldChange field, double label, Block block, double width)
    {
        var (before, after) = field is { Published: { } p, Draft: { } d } ? TextDiff.Of(p, d)
            : ([new(0, field.Published?.Length ?? 0, true)], new List<Stretch> { new(0, field.Draft?.Length ?? 0, true) });
        var (old, oldCut) = Side_(field.Published, before, false, block.Open, field.Draft is null);
        var (now, nowCut) = Side_(field.Draft, after, true, block.Open, field.Published is null);
        var name = Ui.Text(field.Key, 12, Ui.Ink3, mono: true, wrap: true).Margin(0, 3, 8);
        name.VerticalAlignment = VerticalAlignment.Top;
        ToolTip.SetTip(name, field.Key);
        var values = width >= Beside
            ? Ui.Cells("52,*,16,44,*", "Auto", Said("before").At(), old.At(1), Said("after").At(3), now.At(4))
            : Ui.Cells("52,*", "Auto,Auto", Said("before").At(), old.At(1), Said("after").At(0, 1), now.At(1, 1));
        Control all = values;
        if (field.Published == field.Draft) { all = Ui.Down(1, Left(Ui.Text("The value is the same before and after.", 12.5, Ui.Ink3)), Left(Ui.Text(field.Draft?.Length > 80 ? field.Draft[..Cut(field.Draft, 80)] + "…" : field.Draft ?? "null", 12, Ui.Ink3, mono: true))); }
        if (oldCut || nowCut || block.Open) { all = Ui.Down(2, all, More(block.Open ? "Show only what changed" : $"Show the whole text, {Math.Max(field.Published?.Length ?? 0, field.Draft?.Length ?? 0):N0} characters", block)); }
        return Ui.Box(Ui.Cells($"{Text(label)},*", "Auto", name.At(), all.At(1)), padding: new(0, 4), border: new(0, 0, 0, 1)).Margin(Side, 0, Side);
        static Control Said(string word) { var t = Ui.Text(word, 11.5, Ui.Ink3).Margin(0, 2); t.VerticalAlignment = VerticalAlignment.Top; return t; }
    }

    /// <param name="alone">The other side has no value, so there is nothing to mark.</param>
    private static (Control Text, bool Cut) Side_(string? text, List<Stretch> parts, bool now, bool whole, bool alone)
    {
        if (text is null) { return (Left(Ui.Text("null", 12, Ui.Ink3, mono: true)), false); }
        if (text.Length == 0) { return (Left(Ui.Text("empty text", 12, Ui.Ink3, mono: true)), false); }
        var block = Ui.Selectable(null, 13);
        block.Inlines = [];
        var (cut, left) = (false, whole ? int.MaxValue : LongText);
        for (var i = 0; i < parts.Count && left > 0; i++)
        {
            var (from, to, changed) = parts[i];
            if (!changed && !whole)
            {
                // Of what stayed, only the ends beside a change help to find it.
                var (head, tail) = (i == 0 ? 0 : Context, i == parts.Count - 1 ? 0 : Context);
                if (parts.Count == 1) { (head, tail) = (2 * Context, 0); }
                if (to - from > head + tail + 40)
                {
                    if (head > 0) { Add(from, Word(from + head), false); }
                    Gap(head == 0 ? "… " : char.IsWhiteSpace(text[Word(from + head) - 1]) ? "… " : " … ");
                    if (tail > 0) { Add(Word(to - tail), to, false); }
                    cut = true;
                    continue;
                }
            }
            Add(from, to, changed);
        }
        if (left <= 0) { Gap("…"); cut = true; }
        return (Left(block), cut);

        // A word near the cut stays whole.
        int Word(int at) { for (var i = 0; i < 30 && TextDiff.Inside(text, at); i++) { at--; } return Cut(text, at); }
        void Gap(string sign) => block.Inlines!.Add(new Run(sign) { Foreground = Ui.Ink3 });
        void Add(int at, int to, bool changed)
        {
            if (to - at > left) { to = Cut(text, at + left); left = 0; } else { left -= to - at; }
            var run = new Run(text[at..to]) { Foreground = changed ? now ? Ui.Good : Ui.Bad : Ui.Ink2 };
            if (changed && !alone) { (run.Background, run.TextDecorations) = (now ? Ui.GoodSoft : Ui.BadSoft, now ? TextDecorations.Underline : TextDecorations.Strikethrough); }
            block.Inlines!.Add(run);
        }
    }
}

/// <summary>
/// Some of the lines that would go and come in a text file, drawn in one go. A long line goes on below itself, so that nothing of it is out of sight. A long
/// file is many of these, of which the sheet keeps the ones near the screen.
/// </summary>
public sealed class LineRows : Control
{
    public const double RowSize = 17;
    /// <summary>More than this of a line is for copying.</summary>
    private const int LongText = 4000, Most = 16;
    private const double Side = 16, Size_ = 12, Apart = 7;
    private static readonly Typeface Mono = new(Ui.Mono);
    private static readonly double Letter = Advance();
    private readonly IReadOnlyList<ChangedLine> _lines;
    private readonly int _from, _to, _digits;
    private readonly double _gutter;
    private readonly List<Row> _rows = [];
    private double _wide;

    /// <param name="Skipped">Whether unchanged lines were left out above it.</param>
    /// <param name="Pieces">The line in rows, or none when it is shaped as a whole because its letters have widths of their own.</param>
    private sealed record Row(ChangedLine Line, double Top, double Height, bool Skipped, List<CellText> Pieces, TextLayout? Shaped) : IDisposable
    {
        public void Dispose() { foreach (var p in Pieces) { p.Dispose(); } Shaped?.Dispose(); }
    }

    /// <param name="digits">Of the largest number in the file, so that all pieces line up.</param>
    public LineRows(IReadOnlyList<ChangedLine> lines, int from, int to, int digits)
    {
        (_lines, _from, _to, _digits, _gutter) = (lines, from, to, digits, (digits + 4) * Letter);
        ClipToBounds = true;
        AutomationProperties.SetName(this, Said());
    }

    /// <summary>The lines as pieces of about as much text each.</summary>
    public static IEnumerable<(int From, int To)> Pieces(IReadOnlyList<ChangedLine> lines)
    {
        var (from, rows) = (0, 0);
        for (var i = 0; i < lines.Count; i++)
        {
            var more = 1 + Math.Min(lines[i].Text.Length, LongText) / 100;
            if (rows > 0 && rows + more > Most) { yield return (from, i); (from, rows) = (i, 0); }
            rows += more;
        }
        if (from < lines.Count) { yield return (from, lines.Count); }
    }

    private static double Advance() => new CellText("m", Mono, Size_, 100, Brushes.Black) is var m ? m.Width : 0;

    /// <summary>For a screen reader, which has nothing else to read here.</summary>
    private string Said()
    {
        var said = new System.Text.StringBuilder();
        for (var i = _from; i < _to && said.Length < 4000; i++)
        {
            var line = _lines[i];
            said.Append(line.Added ? "New line " : "Removed line ").Append(line.Number).Append(": ").Append(line.Text.AsSpan(0, Math.Min(line.Text.Length, 400))).Append('\n');
        }
        return said.ToString();
    }

    private bool Skips(int at)
    {
        if (at == 0) { return _lines[0].Number > 1; }
        var (before, now) = (_lines[at - 1], _lines[at]);
        return before.Added == now.Added ? now.Number != before.Number + 1 : before.Added;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); Ui.Changed += InvalidateVisual; }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); Ui.Changed -= InvalidateVisual; Forget(); }
    private void Forget() { foreach (var row in _rows) { row.Dispose(); } _rows.Clear(); _wide = 0; }

    protected override Size MeasureOverride(Size size)
    {
        var width = double.IsFinite(size.Width) ? size.Width : 600;
        if (width != _wide)
        {
            Forget();
            _wide = width;
            var top = 0.0;
            for (var i = _from; i < _to; i++) { var row = Lay(i, top); _rows.Add(row); top += row.Height; }
        }
        return new(width, _rows.Count == 0 ? 0 : _rows[^1].Top + _rows[^1].Height);
    }

    private Row Lay(int at, double top)
    {
        var line = _lines[at];
        var skipped = Skips(at);
        var room = Math.Max(80, _wide - 2 * Side - _gutter);
        var text = line.Text.Replace("\t", "  ");
        if (text.Length > LongText) { text = $"{text[..(char.IsHighSurrogate(text[LongText - 1]) ? LongText - 1 : LongText)]}… The line has {line.Text.Length:N0} characters in all. Copy the changed lines to get them."; }
        var ink = line.Added ? Ui.Good : Ui.Bad;
        List<CellText> pieces = [];
        TextLayout? shaped = null;
        var height = RowSize;
        if (text.All(c => c is < '\u0300' and >= ' ' or >= '\u2010' and <= '\u2027'))
        {
            var columns = Math.Max(8, (int)(room / Letter));
            for (var from = 0; from < text.Length;)
            {
                var to = Math.Min(text.Length, from + columns);
                // A word near the end of the row goes on whole in the next one.
                if (to < text.Length && text.LastIndexOf(' ', to - 1, Math.Min(24, to - from)) is var space && space > from) { to = space + 1; }
                pieces.Add(new(text[from..to], Mono, Size_, room + 1, ink));
                from = to;
            }
            height = Math.Max(1, pieces.Count) * RowSize;
        }
        else
        {
            shaped = new(text, Mono, Size_, ink, textWrapping: TextWrapping.Wrap, maxWidth: room);
            height = Math.Max(RowSize, Math.Ceiling(shaped.Height) + 2);
        }
        return new(line, top, height + (skipped ? Apart : 0), skipped, pieces, shaped);
    }

    public override void Render(DrawingContext c)
    {
        foreach (var row in _rows)
        {
            var (top, height) = row.Skipped ? (row.Top + Apart, row.Height - Apart) : (row.Top, row.Height);
            var ink = row.Line.Added ? Ui.Good : Ui.Bad;
            c.FillRectangle(row.Line.Added ? Ui.GoodSoft : Ui.BadSoft, new Rect(Side, top, Math.Max(0, _wide - 2 * Side), height));
            // Made anew each time a piece comes on the screen, and never for one that isn't there.
            using (var mark = new CellText((row.Line.Added ? "+ " : "- ") + row.Line.Number.ToString(CultureInfo.InvariantCulture).PadLeft(_digits), Mono, Size_, _gutter, ink)) { mark.Draw(c, ink, new Point(Side + 6, top)); }
            if (row.Shaped is { } shaped) { shaped.Draw(c, new Point(Side + _gutter, top)); }
            for (var i = 0; i < row.Pieces.Count; i++) { row.Pieces[i].Draw(c, ink, new Point(Side + _gutter, top + i * RowSize)); }
        }
    }
}
