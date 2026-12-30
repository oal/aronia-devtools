using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace Aronia.DevTools;

/// <summary>
/// Templates for the few templated controls this app uses. They replace the Fluent theme, which cost more memory and
/// start time than everything else here together.
/// </summary>
public static class Theme
{
    public static void Install(Application app)
    {
        void Add<T>(Func<T, INameScope, Control> build, params Setter[] more) where T : TemplatedControl
        {
            var theme = new ControlTheme(typeof(T)) { Setters = { new Setter(TemplatedControl.TemplateProperty, new FuncControlTemplate<T>(build)) } };
            foreach (var s in more) { theme.Setters.Add(s); }
            app.Resources[typeof(T)] = theme;
        }

        Add<Window>((_, scope) => new Panel
        {
            Children =
            {
                new Border { [!Border.BackgroundProperty] = new TemplateBinding(TemplatedControl.BackgroundProperty) },
                // The window finds it by this name, and has nowhere to put a tip or a menu without it when the platform has no windows for them.
                new VisualLayerManager { Name = "PART_VisualLayerManager", Child = Content(scope) }.RegisterInNameScope(scope),
            },
        }, new Setter(TemplatedControl.FontFamilyProperty, Ui.Sans), new Setter(TemplatedControl.FontSizeProperty, 13.0), new Setter(TemplatedControl.ForegroundProperty, Ui.Ink));
        Add<PopupRoot>((_, scope) => new VisualLayerManager { Child = Content(scope) }, new Setter(TemplatedControl.FontFamilyProperty, Ui.Sans), new Setter(TopLevel.BackgroundProperty, Brushes.Transparent));
        Add<OverlayPopupHost>((_, scope) => new VisualLayerManager { Child = Content(scope) });
        Add<ToolTip>((_, scope) => new Border
        {
            Child = Content(scope), Background = Ui.Surface, BorderBrush = Ui.LineStrong, BorderThickness = new(1), CornerRadius = new(4), Padding = new(7, 3), MaxWidth = 420,
        }, new Setter(TemplatedControl.FontSizeProperty, 12.0), new Setter(TemplatedControl.ForegroundProperty, Ui.Ink), new Setter(TemplatedControl.FontFamilyProperty, Ui.Sans));
        Add<TextBox>(TextBoxTemplate);
        Add<ScrollBar>(ScrollBarTemplate);
        Add<Thumb>((_, _) => new Border { [!Border.BackgroundProperty] = new TemplateBinding(TemplatedControl.BackgroundProperty), CornerRadius = new(3), Margin = new(3) }, new Setter(TemplatedControl.BackgroundProperty, Ui.Thumb));
        Add<ScrollViewer>(ScrollViewerTemplate);
    }

    private static ContentPresenter Content(INameScope scope) => new ContentPresenter
    {
        Name = "PART_ContentPresenter",
        [!ContentPresenter.ContentProperty] = new TemplateBinding(ContentControl.ContentProperty),
        [!ContentPresenter.ContentTemplateProperty] = new TemplateBinding(ContentControl.ContentTemplateProperty),
    }.RegisterInNameScope(scope);

    private static Control TextBoxTemplate(TextBox box, INameScope scope)
    {
        var text = new TextPresenter
        {
            Name = "PART_TextPresenter",
            [!TextPresenter.TextProperty] = new TemplateBinding(TextBox.TextProperty) { Mode = BindingMode.TwoWay },
            [!TextPresenter.CaretIndexProperty] = new TemplateBinding(TextBox.CaretIndexProperty) { Mode = BindingMode.TwoWay },
            [!TextPresenter.SelectionStartProperty] = new TemplateBinding(TextBox.SelectionStartProperty) { Mode = BindingMode.TwoWay },
            [!TextPresenter.SelectionEndProperty] = new TemplateBinding(TextBox.SelectionEndProperty) { Mode = BindingMode.TwoWay },
            [!TextPresenter.CaretBrushProperty] = new TemplateBinding(TextBox.CaretBrushProperty),
            [!TextPresenter.SelectionBrushProperty] = new TemplateBinding(TextBox.SelectionBrushProperty),
            [!TextPresenter.TextWrappingProperty] = new TemplateBinding(TextBox.TextWrappingProperty),
            [!Layoutable.VerticalAlignmentProperty] = new TemplateBinding(TextBox.VerticalContentAlignmentProperty),
        }.RegisterInNameScope(scope);
        var hint = Ui.Text(null, 13, Ui.Ink3);
        hint.IsHitTestVisible = false;
        (hint.Text, hint.FontSize, hint.FontFamily) = (box.PlaceholderText, box.FontSize, box.FontFamily);
        hint.VerticalAlignment = box.VerticalContentAlignment;
        void Hint() => (hint.IsVisible, hint.Text) = (string.IsNullOrEmpty(box.Text), box.PlaceholderText);
        box.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty || e.Property == TextBox.PlaceholderTextProperty) { Hint(); } };
        Hint();
        var scroll = new ScrollViewer
        {
            Name = "PART_ScrollViewer", Content = new Panel { Children = { hint, text } },
            // Lines only wrap when the text gets the width of the box.
            HorizontalScrollBarVisibility = box.TextWrapping == TextWrapping.Wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalContentAlignment = box.VerticalContentAlignment,
        }.RegisterInNameScope(scope);
        return new Border { Child = scroll, Background = Brushes.Transparent, [!Decorator.PaddingProperty] = new TemplateBinding(TemplatedControl.PaddingProperty) };
    }

    private static Control ScrollBarTemplate(ScrollBar bar, INameScope scope)
    {
        var thumb = new Thumb();
        thumb.PointerEntered += (_, _) => thumb.Background = Ui.Ink3;
        thumb.PointerExited += (_, _) => thumb.Background = Ui.Thumb;
        var track = new Track
        {
            Name = "PART_Track", Thumb = thumb,
            [!Track.MinimumProperty] = new TemplateBinding(RangeBase.MinimumProperty),
            [!Track.MaximumProperty] = new TemplateBinding(RangeBase.MaximumProperty),
            [!Track.ValueProperty] = new TemplateBinding(RangeBase.ValueProperty) { Mode = BindingMode.TwoWay },
            [!Track.ViewportSizeProperty] = new TemplateBinding(ScrollBar.ViewportSizeProperty),
            [!Track.OrientationProperty] = new TemplateBinding(ScrollBar.OrientationProperty),
        }.RegisterInNameScope(scope);
        void Turn()
        {
            var vertical = bar.Orientation == Orientation.Vertical;
            track.IsDirectionReversed = vertical;
            (thumb.MinHeight, thumb.MinWidth) = vertical ? (28, 12) : (12, 28);
        }
        bar.PropertyChanged += (_, e) => { if (e.Property == ScrollBar.OrientationProperty) { Turn(); } };
        Turn();
        // A press on the track goes a page towards it.
        var ground = new Border { Child = track, Background = Brushes.Transparent, MinWidth = 12, MinHeight = 12 };
        ground.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (thumb.IsPointerOver) { return; }
            var (p, vertical) = (e.GetPosition(thumb), bar.Orientation == Orientation.Vertical);
            bar.Value = Math.Clamp(bar.Value + ((vertical ? p.Y : p.X) < 0 ? -1 : 1) * bar.LargeChange, bar.Minimum, bar.Maximum);
            e.Handled = true;
        });
        return ground;
    }

    private static Control ScrollViewerTemplate(ScrollViewer viewer, INameScope scope)
    {
        var content = new ScrollContentPresenter
        {
            Name = "PART_ContentPresenter",
            [!ContentPresenter.ContentProperty] = new TemplateBinding(ContentControl.ContentProperty),
            [!ContentPresenter.PaddingProperty] = new TemplateBinding(TemplatedControl.PaddingProperty),
            [!ContentPresenter.VerticalContentAlignmentProperty] = new TemplateBinding(ContentControl.VerticalContentAlignmentProperty),
        }.RegisterInNameScope(scope);
        Grid.SetColumnSpan(content, 2);
        Grid.SetRowSpan(content, 2);
        ScrollBar Bar(string name, Orientation o) => new ScrollBar { Name = name, Orientation = o, AllowAutoHide = false }.RegisterInNameScope(scope);
        return Ui.Cells("*,Auto", "*,Auto", content, Bar("PART_VerticalScrollBar", Orientation.Vertical).At(1), Bar("PART_HorizontalScrollBar", Orientation.Horizontal).At(0, 1));
    }
}
