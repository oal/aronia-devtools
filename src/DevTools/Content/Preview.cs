using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>A small picture of a file that an entry has. The pane keeps it while the rows around it are made again, and has it read when the selection rests.</summary>
public sealed class Preview(StoredFile file)
{
    private Decorator? _place;
    private string _field = "";
    private CancellationToken? _asked;
    private bool _gone;

    /// <summary>What a picture may be in pixels, or a small file could take all the memory. The width is the one that is asked for, and the height is for long, narrow ones.</summary>
    private const int MostWidth = 640, MostHeight = 8192;

    public Bitmap? Picture { get; private set; }
    /// <summary>Why there is no picture.</summary>
    public string? Problem { get; private set; }

    /// <summary>A control with what there is now, which gets the picture when it comes.</summary>
    public Control Show(string field)
    {
        _field = field;
        // The one from before may still be on the screen, and has lost its place to this one.
        _place = new Decorator { Margin = new(0, 4, 0, 0) };
        Draw();
        return _place;
    }

    /// <summary>Reads the picture, unless it is here or on its way. An answer that nobody waits for any more is dropped.</summary>
    public async Task LoadAsync(Func<string, CancellationToken, Task<byte[]>> read, CancellationToken ct)
    {
        if (Picture is not null || Problem is not null || _asked == ct || _gone) { return; }
        _asked = ct;
        Bitmap? picture = null;
        try
        {
            var bytes = await read(file.Sha256, ct);
            picture = await Task.Run(() => Decode(bytes), ct);
            if (!ct.IsCancellationRequested && Picture is null && !_gone) { (Picture, picture) = (picture, null); }
        }
        catch (Exception e)
        {
            if (!ct.IsCancellationRequested) { Problem = $"The preview couldn't be read. {e.Message}"; }
        }
        picture?.Dispose();
        if (!ct.IsCancellationRequested) { Draw(); }
    }

    /// <summary>Stops waiting for the picture, when the entry that it belongs to couldn't be read.</summary>
    public void GiveUp()
    {
        if (Picture is not null || Problem is not null) { return; }
        Problem = "The preview wasn't read, because the entry couldn't be.";
        Draw();
    }

    private static Bitmap Decode(byte[] bytes)
    {
        // Its size is in the first bytes, and nothing is unpacked to read it.
        using (var head = SkiaSharp.SKCodec.Create(new MemoryStream(bytes)))
        {
            if (head is { Info: var info } && (info.Width > MostWidth || info.Height > MostHeight))
            {
                throw new DevToolsException(Failure.Unexpected, $"The host's picture is larger than was asked for: {info.Width} by {info.Height} pixels.");
            }
        }
        try { return new Bitmap(new MemoryStream(bytes)); }
        catch (Exception e) { throw new DevToolsException(Failure.Unexpected, "The host's picture is damaged, or of a kind that can't be shown here.", inner: e); }
    }

    /// <summary>Gives the picture's memory back. Nothing may draw it after this.</summary>
    public void Unload()
    {
        if (_place is not null) { _place.Child = null; }
        Picture?.Dispose();
        (Picture, _place, _gone) = (null, null, true);
    }

    private void Draw()
    {
        if (_place is null) { return; }
        _place.Child = Problem is not null ? Ui.Text(Problem, 12.5, Ui.Ink3, wrap: true) : new Drawn(Picture, file, _field);
    }

    /// <summary>The picture, or an empty space of the size it will have, so that the fields under it stay where they are.</summary>
    private sealed class Drawn : Control
    {
        private const double MaxWidth_ = 320, MaxHeight_ = 220;
        private readonly Bitmap? _picture;
        private readonly Size _size;

        public Drawn(Bitmap? picture, StoredFile file, string field)
        {
            _picture = picture;
            _size = file is { Width: > 0, Height: > 0 } ? new(file.Width, file.Height) : picture is not null ? new(picture.PixelSize.Width, picture.PixelSize.Height) : new(MaxWidth_, 180);
            (HorizontalAlignment, VerticalAlignment) = (HorizontalAlignment.Left, VerticalAlignment.Top);
            RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
            AutomationProperties.SetName(this, picture is null ? $"The preview of {field} is being read" : $"Preview of {field}");
            AutomationProperties.SetControlTypeOverride(this, AutomationControlType.Image);
        }

        /// <summary>As large as there is room for, and never larger than the file's own picture.</summary>
        protected override Size MeasureOverride(Size room)
        {
            var scale = Math.Min(1, Math.Min(Math.Min(MaxWidth_, room.Width) / _size.Width, MaxHeight_ / _size.Height));
            return new(Math.Max(1, _size.Width * scale), Math.Max(1, _size.Height * scale));
        }

        public override void Render(DrawingContext to)
        {
            var all = new Rect(Bounds.Size);
            // It is also the ground of what is transparent.
            to.FillRectangle(Ui.Sunken, all);
            if (_picture is null) { return; }
            // A photo that is stored on its side has its width and height the other way around.
            var (w, h) = (_picture.PixelSize.Width, _picture.PixelSize.Height);
            var scale = Math.Min(all.Width / w, all.Height / h);
            to.DrawImage(_picture, new Rect(0, 0, _picture.Size.Width, _picture.Size.Height), all.CenterRect(new Rect(0, 0, w * scale, h * scale)));
        }
    }
}
