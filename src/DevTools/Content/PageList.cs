using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>Reads one page of a branch, as <see cref="IWorkspace.PagesAsync"/> does.</summary>
public delegate Task<PageBranch> ReadBranch(string site, Guid? parent, string? after, CancellationToken ct, Guid? changeset);

/// <summary>
/// The sites and their pages as a tree, drawn as one control. A branch is read when it is opened, and nothing is read while the tree isn't shown. Only the rows on
/// the screen are drawn.
/// </summary>
public sealed class PageList : Panel
{
    /// <summary>How many branches are read at once, when several are read again.</summary>
    private const int AtOnce = 4;
    private readonly Page _page;
    private readonly ScrollBar _bar = new() { Orientation = Orientation.Vertical, AllowAutoHide = false };
    private bool _syncing, _active;

    private ReadBranch? _read;
    private Guid? _changeset;
    private CancellationTokenSource _reads = new();
    private SemaphoreSlim _turns = new(AtOnce);
    private List<Node> _sites = [];
    // What was open and how far it was read, before the pages of another view took its place.
    private Dictionary<(string Site, Guid? Page), int> _wished = [];
    private (string Site, Guid? Page)? _wishedAt;

    public PageList()
    {
        _page = new(this);
        Children.AddRange([_page, _bar]);
        _bar.ValueChanged += (_, e) => { if (!_syncing) { _page.ScrollTo(e.NewValue); } };
    }

    /// <summary>A page was chosen, with a click or a key. The last value tells whether it was a key.</summary>
    public event Action<PageNode, bool>? Opened;
    /// <summary>The person goes back to the list of entries.</summary>
    public event Action? Left;
    /// <summary>An answer came.</summary>
    public event Action? Answered;
    public event Action<DevToolsException>? SignedOut;
    /// <summary>The host said that the changeset isn't there.</summary>
    public event Action<Guid>? ChangesetGone;

    public Control Surface => _page;
    public bool Reading => _sites.Any(Reads);
    /// <summary>What each row says, for the checks.</summary>
    public IReadOnlyList<string> Rows => [.. _page.Rows.Select(Page.Words)];
    public int At => _page.At;
    /// <summary>How many texts are kept, which stays small however long a branch is.</summary>
    public int Kept => _page.Kept;
    public Point MiddleOf(int row) => _page.MiddleOf(row);
    public Point ArrowOf(int row) => _page.ArrowOf(row);
    public double Scrolled => _page.Y;

    /// <summary>Whether the tree is shown. What it lacks is read when it is.</summary>
    public bool Active { get => _active; set { _active = value; Fill(); } }

    private static bool Reads(Node n) => n.Reading || n.Kids?.Any(Reads) == true;

    // The environment and the view.

    /// <param name="read">Null when no environment is open.</param>
    public void Enter(IReadOnlyList<Site> sites, ReadBranch? read, Guid? changeset = null)
    {
        Halt();
        (_read, _changeset, _wished, _wishedAt) = (read, changeset, [], null);
        _sites = [.. sites.Select((s, i) => new Node(s.Id, s.Label, null, null, i))];
        // With one site there is nothing to choose between.
        if (_sites is [var only]) { only.Open = true; }
        _page.Start(read is null);
        Fill();
    }

    /// <summary>Shows the pages as another changeset has them. What was read in the view before isn't shown any more, and what was open opens again as it is read.</summary>
    public void Through(Guid? changeset)
    {
        if (changeset == _changeset) { return; }
        Halt();
        _changeset = changeset;
        if (_page.Current is { } at) { _wishedAt = at.Owner.Key; }
        void Wish(Node n) { if (n.Open) { _wished[n.Key] = n.Kids?.Count ?? 0; } else { _wished.Remove(n.Key); } foreach (var kid in n.Kids ?? []) { Wish(kid); } }
        foreach (var site in _sites) { Wish(site); (site.Kids, site.Next, site.Failure, site.Stale) = (null, null, null, false); }
        Rebuild();
        Fill();
    }

    /// <summary>Reads again what is open, as far as it was read. The old rows stay until the new ones come.</summary>
    public void Refresh()
    {
        Halt();
        void Old(Node n) { (n.Stale, n.Failure) = (n.Kids is not null, null); foreach (var kid in n.Kids ?? []) { Old(kid); } }
        foreach (var site in _sites) { Old(site); }
        Rebuild();
        Fill();
    }

    /// <summary>Marks the page that is shown in the drawer, where the tree has it.</summary>
    public void Mark(Guid? page) => _page.Mark(page);

    /// <summary>An entry is known to be like this now, as after a save.</summary>
    public void Learn(EntryDetail now)
    {
        var found = false;
        void Look(Node n)
        {
            if (n.Page is { } p && p.Id == now.Id && (p.Locale is null || now.Locale is null || p.Locale == now.Locale))
            {
                // The table's words and the tree's differ for a page that was never published.
                var status = now.Status switch { "draft" or "unpublished" => "unpublished", "published" or "changed" => now.Status, _ => p.Status };
                (n.Page, found) = (p with { Title = now.Title, Status = status }, true);
            }
            foreach (var kid in n.Kids ?? []) { Look(kid); }
        }
        foreach (var site in _sites) { Look(site); }
        if (found) { Rebuild(); }
    }

    // Reading.

    private void Halt()
    {
        _reads.Cancel();
        (_reads, _turns) = (new(), new(AtOnce));
        void Stop(Node n) { n.Reading = false; foreach (var kid in n.Kids ?? []) { Stop(kid); } }
        foreach (var site in _sites) { Stop(site); }
    }

    /// <summary>Starts reading each branch in sight that is open and isn't read, or is old.</summary>
    private void Fill()
    {
        if (!_active || _read is null) { return; }
        List<Node> lacking = [];
        void Look(Node n)
        {
            if (!n.Open || !n.CanOpen) { return; }
            if ((n.Kids is null || n.Stale) && !n.Reading && n.Failure is null) { lacking.Add(n); }
            foreach (var kid in n.Kids ?? []) { Look(kid); }
        }
        foreach (var site in _sites) { Look(site); }
        foreach (var n in lacking) { _ = ReadAsync(n, null, Math.Max(n.Kids?.Count ?? 0, _wished.GetValueOrDefault(n.Key))); }
        if (lacking.Count > 0) { Rebuild(); }
    }

    /// <param name="after">Where to go on, or null to read the branch from its start.</param>
    /// <param name="want">How many pages were read before.</param>
    private async Task ReadAsync(Node n, string? after, int want)
    {
        var (read, changeset, ct, turns) = (_read!, _changeset, _reads.Token, _turns);
        n.Reading = true;
        try
        {
            var (site, parent) = n.Key;
            var (pages, next) = await Task.Run(async () =>
            {
                await turns.WaitAsync(ct);
                try
                {
                    var (all, seen, from) = (new List<PageNode>(), new HashSet<Guid>(), after);
                    while (true)
                    {
                        var branch = await read(site, parent, from, ct, changeset);
                        ct.ThrowIfCancellationRequested();
                        var before = all.Count;
                        all.AddRange(branch.Pages.Where(p => seen.Add(p.Id)));
                        from = branch.Next;
                        if (from is null || all.Count >= want || all.Count == before) { return (all, from); }
                    }
                }
                finally { turns.Release(); }
            }, ct);
            if (ct.IsCancellationRequested) { return; }
            Take(n, pages, after is not null);
            (n.Reading, n.Stale, n.Next) = (false, false, next);
        }
        catch (Exception e)
        {
            if (ct.IsCancellationRequested) { return; }
            n.Reading = false;
            var known = e as DevToolsException ?? new(Failure.Unexpected, e.Message);
            if (known.Failure == Failure.NotSignedIn) { SignedOut?.Invoke(known); return; }
            if (known.ChangesetGone && changeset is { } gone) { Rebuild(); ChangesetGone?.Invoke(gone); return; }
            n.Failure = known;
        }
        Rebuild();
        Fill();
        Answered?.Invoke();
    }

    /// <summary>Puts the pages of an answer in the branch. One that was there keeps what is open below it.</summary>
    private void Take(Node n, List<PageNode> pages, bool more)
    {
        var old = (n.Kids ?? []).ToDictionary(k => k.Page!.Id);
        List<Node> kids = more ? [.. n.Kids ?? []] : [];
        foreach (var page in pages)
        {
            if (old.TryGetValue(page.Id, out var kid))
            {
                // The host moved it to a later page while the branch was read.
                if (more) { kid.Page = page; continue; }
                (kid.Page, kid.At) = (page, kids.Count);
                if (!page.HasChildren) { (kid.Open, kid.Kids, kid.Next, kid.Failure, kid.Stale) = (false, null, null, null, false); }
            }
            else { kid = new Node(n.Site, null, page, n, kids.Count); kid.Open = page.HasChildren && _wished.ContainsKey(kid.Key); }
            kids.Add(kid);
        }
        n.Kids = kids;
    }

    private void More(Node n) { if (n is { Reading: false, Next: { } next }) { n.Failure = null; _ = ReadAsync(n, next, 0); Rebuild(); } }

    private void Again(Node n)
    {
        n.Failure = null;
        if (n.Kids is null || n.Stale) { Fill(); } else { More(n); }
    }

    private void Turn(Node n)
    {
        if (!n.CanOpen) { return; }
        n.Open = !n.Open;
        // What failed is tried again when it is opened again.
        if (n is { Open: true, Kids: null }) { n.Failure = null; }
        _wished.Remove(n.Key);
        Rebuild();
        Fill();
    }

    // Rows.

    private void Rebuild()
    {
        List<Row> rows = [];
        void Add(Node n, int level)
        {
            rows.Add(new(n, Kind.Node, level));
            if (!n.Open || !n.CanOpen) { return; }
            foreach (var kid in n.Kids ?? []) { Add(kid, level + 1); }
            if (n.Failure is not null) { rows.Add(new(n, Kind.Failed, level + 1)); }
            else if (n.Kids is null) { rows.Add(new(n, Kind.Reading, level + 1)); }
            else if (n.Next is not null) { rows.Add(new(n, Kind.More, level + 1)); }
            else if (n.Kids.Count == 0) { rows.Add(new(n, Kind.None, level + 1)); }
        }
        foreach (var site in _sites) { Add(site, 0); }
        _page.Set(rows);
    }

    private void ScrolledTo()
    {
        _syncing = true;
        (_bar.ViewportSize, _bar.LargeChange, _bar.SmallChange, _bar.Maximum, _bar.Value, _bar.IsVisible) = (_page.Bounds.Height, _page.Bounds.Height, Page.Tall, _page.Most, _page.Y, _page.Most > 0);
        _syncing = false;
    }

    protected override Size ArrangeOverride(Size size)
    {
        _page.Arrange(new Rect(size));
        _bar.Arrange(new Rect(size.Width - 12, 0, 12, size.Height));
        return size;
    }

    /// <summary>A site, or a page in it. It stays the same one when its branch is read again.</summary>
    private sealed class Node(string site, string? label, PageNode? page, Node? above, int at)
    {
        public string Site => site;
        public PageNode? Page { get; set; } = page;
        public Node? Above => above;
        /// <summary>Its place among those beside it.</summary>
        public int At { get; set; } = at;
        public bool Open { get; set; }
        /// <summary>Null until they are read.</summary>
        public List<Node>? Kids { get; set; }
        public string? Next { get; set; }
        public bool Reading { get; set; }
        /// <summary>Whether what was read is from before a refresh.</summary>
        public bool Stale { get; set; }
        public DevToolsException? Failure { get; set; }
        public (string, Guid?) Key => (site, Page?.Id);
        public bool CanOpen => Page is null || Page.HasChildren;
        public string Title => (Page is null ? label : Page.Title)?.ReplaceLineEndings(" ").Trim() is { Length: > 0 } text ? text : Page is null ? site : "No title";
    }

    /// <summary>What a row is: a site or a page, or what there is to say of the branch of one.</summary>
    private enum Kind { Node, Reading, More, None, Failed }

    private readonly record struct Row(Node Owner, Kind Kind, int Level);

    private sealed class Page : Control
    {
        public const double Tall = 22;
        private const double Top = 4, Step = 14, Side = 12, Arrow = 16;
        private static readonly Typeface Sans = new(Ui.Sans), Strong = new(Ui.Sans, weight: FontWeight.Medium);
        private readonly PageList _list;
        private readonly Dictionary<int, CellText> _texts = [];
        // A failure's text has as many lines as it needs.
        private readonly Dictionary<Node, TextLayout> _wrapped = [];
        private List<Row> _rows = [];
        private double[] _tops = [Top];
        private int _at = -1, _hover = -1;
        private Guid? _marked;
        private double _wide;
        private bool _none = true;

        public double Y { get; private set; }
        public double Most => Math.Max(0, _tops[^1] + 8 - Bounds.Height);
        public IReadOnlyList<Row> Rows => _rows;
        public int At => _at;
        public int Kept => _texts.Count;
        public Row? Current => _at >= 0 && _at < _rows.Count ? _rows[_at] : null;
        public Point MiddleOf(int row) => new(Left(_rows[row]) + Arrow + 8, _tops[row] - Y + Tall / 2);
        public Point ArrowOf(int row) => new(Left(_rows[row]) + 6, _tops[row] - Y + Tall / 2);

        public Page(PageList list) { _list = list; (Focusable, ClipToBounds, Cursor) = (true, true, Ui.Hand); Name_(); }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); Ui.Changed += Recolour; }
        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); Ui.Changed -= Recolour; Forget(); }
        // Shaped text keeps the ink it was made with.
        private void Recolour() { Forget(); Measure_(); InvalidateVisual(); }
        private void Forget()
        {
            foreach (var t in _texts.Values) { t.Dispose(); }
            foreach (var t in _wrapped.Values) { t.Dispose(); }
            _texts.Clear();
            _wrapped.Clear();
        }

        public void Start(bool none) { (_rows, _at, _hover, Y, _none) = ([], -1, -1, 0, none); _list.Rebuild(); }

        public void Set(List<Row> rows)
        {
            var before = Current;
            _rows = rows;
            _hover = -1;
            Forget();
            Measure_();
            if (_list._wishedAt is { } wished && rows.FindIndex(r => r.Kind == Kind.Node && r.Owner.Key == wished) is >= 0 and var there)
            {
                // The rows between may still be on their way, but this one is known by now.
                (_at, _list._wishedAt) = (there, null);
                Reveal();
            }
            else if (before is { } row)
            {
                var same = rows.FindIndex(r => r.Kind == row.Kind && r.Owner == row.Owner);
                if (same < 0 && row.Kind == Kind.Node)
                {
                    // It is gone, or its branch was closed.
                    for (var above = row.Owner.Above; above is not null && same < 0; above = above.Above) { var a = above; same = rows.FindIndex(r => r.Kind == Kind.Node && r.Owner == a); }
                }
                // What took the place of "Read more" or "Reading" is the first of the new pages.
                _at = same >= 0 ? same : Math.Clamp(_at, 0, Math.Max(0, rows.Count - 1));
            }
            if (rows.Count == 0) { _at = -1; } else if (_at < 0 && IsFocused) { _at = 0; }
            ScrollTo(Y);
            Name_();
        }

        /// <summary>Where each row begins. All but the failures are as tall as each other.</summary>
        private void Measure_()
        {
            _tops = new double[_rows.Count + 1];
            var top = Top;
            for (var i = 0; i < _rows.Count; i++)
            {
                _tops[i] = top;
                top += _rows[i].Kind == Kind.Failed ? Wrapped(_rows[i]).Height + 6 + Tall : Tall;
            }
            _tops[^1] = top;
        }

        public void Mark(Guid? page) { if (page == _marked) { return; } _marked = page; Forget(); Name_(); InvalidateVisual(); }

        // Words.

        private static string Why(Node n)
        {
            var e = n.Failure!;
            var text = e.Hint is { } hint && hint != e.Message ? $"{e.Message} {hint}" : e.Message;
            return n.Kids is null ? text : n.Stale ? $"Not read again, so these are from before. {text}" : $"The next pages can't be read. {text}";
        }

        private static string Text(Row row) => row.Kind switch
        {
            Kind.Node => row.Owner.Title,
            Kind.Reading => "Reading",
            Kind.More => row.Owner.Reading && !row.Owner.Stale ? "Reading more" : $"Read more, {row.Owner.Kids!.Count:N0} so far",
            Kind.None => row.Owner.Page is null ? "This site has no pages" : "No pages below",
            _ => Why(row.Owner),
        };

        /// <summary>All that a row shows, in words.</summary>
        public static string Words(Row row)
        {
            if (row.Kind == Kind.Failed) { return $"{Text(row)} Try again"; }
            if (row.Kind != Kind.Node) { return Text(row); }
            var n = row.Owner;
            List<string> parts = [n.Title];
            if (n.Page is { } page) { parts.Add(page.Type); if (page.Status is "changed" or "unpublished") { parts.Add(page.Status); } } else { parts.Add("site"); }
            if (n.CanOpen) { parts.Add(n.Open ? "open" : "closed"); }
            return string.Join(", ", parts);
        }

        private void Name_()
        {
            var name = _rows.Count == 0 ? _none ? "Pages" : "This host has no sites" : Current is not { } row ? "Pages" : Words(row);
            if (Current is { Kind: Kind.Node } on)
            {
                var beside = on.Owner.Above is { } above ? above.Kids! : _list._sites;
                name += $", level {on.Level + 1}, {on.Owner.At + 1:N0} of {beside.Count:N0}{(on.Owner.Above?.Next is null ? "" : " so far")}{(on.Owner.Page?.Id is { } id && id == _marked ? ", in the drawer" : "")}";
            }
            AutomationProperties.SetName(this, name);
        }

        // Places.

        public void ScrollTo(double y) { Y = Math.Clamp(y, 0, Most); InvalidateVisual(); _list.ScrolledTo(); }

        private void Reveal()
        {
            if (_at < 0) { return; }
            if (_tops[_at] < Y + 4) { ScrollTo(_tops[_at] - 4); } else if (_tops[_at + 1] > Y + Bounds.Height) { ScrollTo(Math.Min(_tops[_at] - 4, _tops[_at + 1] + 4 - Bounds.Height)); } else { ScrollTo(Y); }
        }

        private void Select(int at)
        {
            if (_rows.Count == 0) { return; }
            _at = Math.Clamp(at, 0, _rows.Count - 1);
            // The person has gone on, so nothing takes them back.
            _list._wishedAt = null;
            Name_();
            Reveal();
        }

        /// <summary>Deep levels are only a little further in, or no room would be left for their titles.</summary>
        private static double Left(Row row) => Side + Math.Min(row.Level, 6) * Step + Math.Max(0, row.Level - 6) * 3;

        private int RowAt(double y)
        {
            var at = Array.BinarySearch(_tops, y + Y);
            at = at >= 0 ? at : ~at - 1;
            return at >= 0 && at < _rows.Count ? at : -1;
        }

        protected override Size ArrangeOverride(Size size)
        {
            if (size.Width != _wide) { _wide = size.Width; Forget(); Measure_(); }
            Avalonia.Threading.Dispatcher.UIThread.Post(() => ScrollTo(Y));
            return size;
        }

        // Drawing.

        private double Right => (_wide > 0 ? _wide : 216) - Side - 6;

        // A host that can't show pages, or has none here, is no trouble.
        private static IBrush InkOf(Node n) => n.Failure!.Failure == Failure.NotFound ? Ui.Ink2 : Ui.Bad;

        private TextLayout Wrapped(Row row) => _wrapped.TryGetValue(row.Owner, out var known) ? known : _wrapped[row.Owner] =
            new(Text(row), Sans, 12, InkOf(row.Owner), textWrapping: TextWrapping.Wrap, textTrimming: TextTrimming.CharacterEllipsis, maxWidth: Math.Max(60, Right - Left(row) - 4), maxLines: 8);

        private CellText Line(int i, string text, double size, double max, IBrush ink, bool strong = false)
        {
            if (_texts.TryGetValue(i, out var known)) { return known; }
            // Rows that went out of sight are forgotten now and then.
            if (_texts.Count > 300) { foreach (var t in _texts.Values) { t.Dispose(); } _texts.Clear(); }
            return _texts[i] = new CellText(text, strong ? Strong : Sans, size, Math.Max(20, max), ink, even: false);
        }

        public override void Render(DrawingContext c)
        {
            c.FillRectangle(Ui.Raised, new Rect(Bounds.Size));
            if (_rows.Count == 0) { if (!_none) { Line(0, "This host has no sites", 13, Right - Side, Ui.Ink3).Draw(c, Ui.Ink3, new Point(Side + 3, Top + 4)); } return; }
            var arrow = new Pen(Ui.Ink3, 1.4, lineCap: PenLineCap.Round);
            for (var i = Math.Max(0, RowAt(0)); i < _rows.Count; i++)
            {
                var (row, y) = (_rows[i], Math.Round(_tops[i] - Y));
                if (y > Bounds.Height) { break; }
                var (n, left, tall) = (row.Owner, Left(row), _tops[i + 1] - _tops[i]);
                var on = row.Kind == Kind.Node && n.Page?.Id is { } id && id == _marked;
                var box = new Rect(6, y, Math.Max(0, Right + 4), tall);
                if (on || i == _hover) { c.DrawRectangle(on ? Ui.Soft : Ui.Hover, null, box, 4, 4); }
                if (i == _at && IsFocused) { c.DrawRectangle(null, new Pen(Ui.Accent, 1.5), box.Deflate(.75), 4, 4); }
                if (row.Kind == Kind.Failed)
                {
                    Wrapped(row).Draw(c, new Point(left + 4, y + 3));
                    Line(i, "Try again", 12, 100, Ui.Accent).Draw(c, Ui.Accent, new Point(left + 4, y + tall - Tall + 1));
                    continue;
                }
                if (row.Kind != Kind.Node)
                {
                    var tone = row.Kind == Kind.More ? Ui.Accent : Ui.Ink3;
                    Line(i, Text(row), 12.5, Right - left - Arrow, tone).Draw(c, tone, new Point(left + Arrow, y + 3));
                    continue;
                }
                if (n.CanOpen)
                {
                    var (x, middle) = (left + 5.5, y + Tall / 2);
                    if (n.Open) { c.DrawLine(arrow, new(x - 3, middle - 1.5), new(x, middle + 1.5)); c.DrawLine(arrow, new(x, middle + 1.5), new(x + 3, middle - 1.5)); }
                    else { c.DrawLine(arrow, new(x - 1.5, middle - 3), new(x + 1.5, middle)); c.DrawLine(arrow, new(x + 1.5, middle), new(x - 1.5, middle + 3)); }
                }
                var dot = n.Page?.Status is "changed" or "unpublished";
                var ink = on ? Ui.SoftInk : Ui.Ink;
                Line(i, n.Title, 13, Right - left - Arrow - (dot ? 16 : 2), ink, on).Draw(c, ink, new Point(left + Arrow, y + 3));
                if (!dot) { continue; }
                var at = new Point(Right - 4, y + Tall / 2);
                if (n.Page!.Unpublished) { c.DrawEllipse(null, new Pen(Ui.Ink2, 1.4), at, 2.8, 2.8); } else { c.DrawEllipse(Ui.Warn, null, at, 3.5, 3.5); }
            }
        }

        // The pointer.

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            var at = RowAt(e.GetPosition(this).Y);
            if (at == _hover) { return; }
            _hover = at;
            Cursor = at < 0 || _rows[at].Kind is Kind.None or Kind.Reading ? Cursor.Default : Ui.Hand;
            // A title that is cut can be read whole here, and the dot is said in words.
            ToolTip.SetTip(this, at < 0 || _rows[at] is not { Kind: Kind.Node, Owner: { Page: { } page } n } ? null : $"{n.Title}\n{page.Type}{(page.Status is "changed" ? ", has changes that aren't published" : page.Unpublished ? ", isn't published" : "")}");
            ToolTip.SetPlacement(this, PlacementMode.Pointer);
            InvalidateVisual();
        }
        protected override void OnPointerExited(PointerEventArgs e) { base.OnPointerExited(e); _hover = -1; InvalidateVisual(); }
        protected override void OnPointerWheelChanged(PointerWheelEventArgs e) { base.OnPointerWheelChanged(e); ScrollTo(Y - e.Delta.Y * 60); e.Handled = true; }
        protected override void OnGotFocus(FocusChangedEventArgs e) { base.OnGotFocus(e); if (_at < 0 && _rows.Count > 0) { _at = 0; Name_(); } InvalidateVisual(); }
        protected override void OnLostFocus(FocusChangedEventArgs e) { base.OnLostFocus(e); InvalidateVisual(); }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) { return; }
            e.Handled = true;
            Focus(NavigationMethod.Pointer);
            var p = e.GetPosition(this);
            if (RowAt(p.Y) is not (>= 0 and var at)) { return; }
            Select(at);
            // The arrow is small, so all that is left of the title counts as it.
            if (_rows[at] is { Kind: Kind.Node, Owner: { Page: not null, CanOpen: true } n } row && p.X < Left(row) + Arrow) { _list.Turn(n); } else { Do(false); }
        }

        /// <summary>What Enter and a click do with the row.</summary>
        private void Do(bool key)
        {
            if (Current is not { } row) { return; }
            switch (row.Kind)
            {
                case Kind.Node when row.Owner.Page is { } page: _list.Opened?.Invoke(page, key); break;
                case Kind.Node: _list.Turn(row.Owner); break;
                case Kind.More: _list.More(row.Owner); break;
                case Kind.Failed: _list.Again(row.Owner); break;
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyModifiers != KeyModifiers.None) { return; }
            var page = Math.Max(1, (int)(Bounds.Height / Tall) - 1);
            switch (e.Key)
            {
                case Key.Down: Select(_at + 1); break;
                case Key.Up: Select(Math.Max(0, _at - 1)); break;
                case Key.PageDown: Select(_at + page); break;
                case Key.PageUp: Select(_at - page); break;
                case Key.Home: Select(0); break;
                case Key.End: Select(_rows.Count - 1); break;
                case Key.Right when Current is { Kind: Kind.Node, Owner: { CanOpen: true } n }: if (n.Open) { Select(_at + 1); } else { _list.Turn(n); } break;
                case Key.Left when Current is { Kind: Kind.Node, Owner: { CanOpen: true, Open: true } n }: _list.Turn(n); break;
                case Key.Left when Current is { } row:
                    // What is said of a branch belongs to the page that it is of.
                    var above = row.Kind == Kind.Node ? row.Owner.Above : row.Owner;
                    if (above is not null) { Select(_rows.FindIndex(r => r.Kind == Kind.Node && r.Owner == above)); }
                    break;
                case Key.Right: break;
                case Key.Enter or Key.Space: Do(true); break;
                case Key.Escape: _list.Left?.Invoke(); break;
                default: return;
            }
            e.Handled = true;
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);
        private sealed class Peer(Page owner) : ControlAutomationPeer(owner), IInvokeProvider
        {
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Tree;
            public void Invoke() => owner.Do(true);
        }
    }
}
