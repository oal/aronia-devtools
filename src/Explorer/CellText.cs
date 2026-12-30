using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Aronia.Explorer;

/// <summary>
/// One line of a cell, cut to a width. Text the font covers becomes a glyph run straight from the advances, without
/// shaping (so no kerning); anything else (other scripts, emoji) falls back to a TextLayout with its font fallback.
/// </summary>
public sealed class CellText : IDisposable
{
    private readonly GlyphRun? _run;
    private readonly TextLayout? _layout;
    private readonly GlyphInfo[]? _glyphs;
    public double Width { get; }
    public double Height { get; }

    public CellText(string text, Typeface typeface, double size, double max)
    {
        var face = typeface.GlyphTypeface;
        var scale = size / face.Metrics.DesignEmHeight;
        Height = Math.Ceiling(face.Metrics.LineSpacing * scale);
        var glyphs = new GlyphInfo[text.Length];
        double x = 0, dots = Advance(face, '…', scale, out var dot);
        var (fits, atFit) = (0, 0.0);
        for (var i = 0; i < text.Length; i++)
        {
            // Combining marks, joiners and surrogates need shaping even when the font has them.
            if (text[i] > 0x2FF && text[i] is not (>= '\u2010' and <= '\u2027')) { glyphs = null; break; }
            var advance = Advance(face, text[i], scale, out var glyph);
            if (glyph == 0) { glyphs = null; break; }
            if (x + advance > max)
            {
                glyphs = [.. glyphs.AsSpan(0, fits), new GlyphInfo(dot, fits, dots)];
                text = string.Concat(text.AsSpan(0, fits), "…");
                x = atFit + dots;
                break;
            }
            glyphs[i] = new GlyphInfo(glyph, i, advance);
            x += advance;
            if (x + dots <= max) { (fits, atFit) = (i + 1, x); }
        }
        if (glyphs is null)
        {
            _layout = new TextLayout(text, typeface, size, Ui.Ink, textTrimming: TextTrimming.CharacterEllipsis, maxWidth: Math.Max(1, max), maxLines: 1);
            (Width, Height) = (_layout.WidthIncludingTrailingWhitespace, _layout.Height);
            return;
        }
        _glyphs = glyphs;
        Width = x;
        if (glyphs.Length > 0) { _run = new GlyphRun(face, size, text.AsMemory(), glyphs, new Point(0, Math.Round(-face.Metrics.Ascent * scale))); }
    }

    private static double Advance(GlyphTypeface face, char c, double scale, out ushort glyph)
    {
        if (!face.CharacterToGlyphMap.TryGetGlyph(c, out glyph) || !face.TryGetHorizontalGlyphAdvance(glyph, out var advance)) { glyph = 0; return 0; }
        return advance * scale;
    }

    public void Draw(DrawingContext c, IBrush ink, Point at)
    {
        using (c.PushTransform(Matrix.CreateTranslation(at.X, at.Y)))
        {
            if (_run is not null) { c.DrawGlyphRun(ink, _run); } else { _layout?.Draw(c, default); }
        }
    }

    /// <summary>Where a stretch of the text is, for marking a match (null: cut off).</summary>
    public (double X, double Width)? Range(int start, int length)
    {
        if (_glyphs is null) { return _layout!.HitTestTextRange(start, length).Select(r => ((double, double)?)(r.X, r.Width)).FirstOrDefault(); }
        double x = 0, from = 0;
        if (start >= _glyphs.Length) { return null; }
        for (var i = 0; i < _glyphs.Length && i < start + length; i++) { if (i == start) { from = x; } x += _glyphs[i].GlyphAdvance; }
        return (from, x - from);
    }

    public void Dispose() { _run?.Dispose(); _layout?.Dispose(); }
}
