using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Aronia.DevTools;

/// <summary>
/// One line of text, cut to a width. Text that the monospaced font covers becomes a glyph run without shaping; anything else (other scripts, emoji) falls back to a TextLayout with its font fallback.
/// </summary>
public sealed class CellText : IDisposable
{
    private readonly GlyphRun? _run;
    private readonly TextLayout? _layout;
    private readonly int _count;
    private readonly bool _cut;
    private readonly double _advance;
    public double Width { get; }
    public double Height { get; }

    /// <param name="ink">Only the fallback needs it here. The glyph run takes its ink when it is drawn.</param>
    /// <param name="even">Whether every letter of the font is as wide as the next. Other fonts are shaped.</param>
    public CellText(string text, Typeface typeface, double size, double max, IBrush ink, bool even = true)
    {
        var face = typeface.GlyphTypeface;
        var scale = size / face.Metrics.DesignEmHeight;
        Height = Math.Ceiling(face.Metrics.LineSpacing * scale);
        // A field may hold a whole article. No character is narrower than 2 pixels, so the rest can't show.
        if (max < 10_000 && text.Length > max / 2 + 2)
        {
            var end = (int)(max / 2) + 2;
            text = text[..(char.IsHighSurrogate(text[end - 1]) ? end - 1 : end)];
        }
        if (!even)
        {
            _layout = new TextLayout(text, typeface, size, ink, textTrimming: TextTrimming.CharacterEllipsis, maxWidth: Math.Max(1, max), maxLines: 1);
            Width = _layout.WidthIncludingTrailingWhitespace;
            return;
        }
        // Every letter is as wide as the next, so a glyph is its number alone.
        var advance = Advance(face, scale);
        var room = (int)((max + 0.01) / advance);
        var cut = text.Length > room;
        var count = cut ? Math.Max(1, room) : text.Length;
        var glyphs = new ushort[count];
        for (var i = 0; i < count; i++)
        {
            var c = cut && i == count - 1 ? '…' : text[i];
            // Combining marks, joiners and surrogates need shaping even when the font has them.
            if ((c > 0x2FF && c is not (>= '\u2010' and <= '\u2027')) || !face.CharacterToGlyphMap.TryGetGlyph(c, out glyphs[i]) || glyphs[i] == 0) { glyphs = null; break; }
        }
        if (glyphs is null)
        {
            _layout = new TextLayout(text, typeface, size, ink, textTrimming: TextTrimming.CharacterEllipsis, maxWidth: Math.Max(1, max), maxLines: 1);
            (Width, Height) = (_layout.WidthIncludingTrailingWhitespace, _layout.Height);
            return;
        }
        (_count, _cut, _advance, Width) = (count, cut, advance, count * advance);
        if (count > 0) { _run = new GlyphRun(face, size, text.AsMemory(0, count), new Glyphs(glyphs, advance), new Point(0, Math.Round(-face.Metrics.Ascent * scale))); }
    }

    private static double Advance(GlyphTypeface face, double scale) => face.CharacterToGlyphMap.TryGetGlyph('m', out var m) && face.TryGetHorizontalGlyphAdvance(m, out var wide) ? wide * scale : 8;

    /// <summary>What Avalonia asks for of each glyph, made when it asks. Its own array takes 40 bytes a letter.</summary>
    private sealed class Glyphs(ushort[] numbers, double advance) : IReadOnlyList<GlyphInfo>
    {
        public GlyphInfo this[int i] => new(numbers[i], i, advance);
        public int Count => numbers.Length;
        public IEnumerator<GlyphInfo> GetEnumerator() { for (var i = 0; i < numbers.Length; i++) { yield return this[i]; } }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public void Draw(DrawingContext c, IBrush ink, Point at)
    {
        if (_run is null && _layout is null) { return; }
        using (c.PushTransform(Matrix.CreateTranslation(at.X, at.Y)))
        {
            if (_run is not null) { c.DrawGlyphRun(ink, _run); } else { _layout!.Draw(c, default); }
        }
    }

    /// <summary>Where a stretch of the text is, for marking a match (null: cut off).</summary>
    public (double X, double Width)? Range(int start, int length)
    {
        if (_layout is not null) { return _layout.HitTestTextRange(start, length).Select(r => ((double, double)?)(r.X, r.Width)).FirstOrDefault(); }
        // The last letter of a cut text is the dots.
        var end = Math.Min(start + length, _cut ? _count - 1 : _count);
        return start >= end ? null : (start * _advance, (end - start) * _advance);
    }

    public void Dispose() { _run?.Dispose(); _layout?.Dispose(); }
}
