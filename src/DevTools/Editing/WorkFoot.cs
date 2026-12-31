using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>The line under something that a person fills in: how it stands, and what can be done now.</summary>
public sealed class WorkFoot : UserPanel
{
    private readonly Border _box = Ui.Box(null, Ui.Raised, new(16, 7), new(0, 1, 0, 0));
    private WrapPanel _line = new();
    private string? _drawn;

    public WorkFoot() { AutomationProperties.SetLiveSetting(_box, AutomationLiveSetting.Polite); Content = _box; }

    /// <summary>Takes the keyboard when the last button goes.</summary>
    public Action? Else { get; init; }

    /// <returns>Whether it is another line than before.</returns>
    public bool Say(string text, Tone tone, IReadOnlyList<(string Label, Action Run, bool Primary)> buttons)
    {
        // The same words don't make it again, or a button would lose the focus.
        var drawn = $"{text}|{tone}|{string.Join('|', buttons.Select(b => b.Label))}";
        if (drawn == _drawn) { return false; }
        _drawn = drawn;
        var inside = IsKeyboardFocusWithin;
        _line = new() { ItemSpacing = 8, LineSpacing = 6 };
        foreach (var (label, run, primary) in buttons) { _line.Children.Add(Ui.Button(label, run, primary)); }
        var said = Ui.Text(text, 13, tone switch { Tone.Bad => Ui.Bad, Tone.Plain => Ui.Ink2, _ => Ui.Ink }, tone == Tone.Plain ? FontWeight.Normal : FontWeight.Medium, wrap: true);
        Control telling = said;
        if (Ui.Sign(tone, 15) is { } sign) { sign.VerticalAlignment = VerticalAlignment.Top; telling = Ui.Cells("Auto,*", "Auto", sign.Margin(0, 1, 8).At(), said.At(1)); }
        telling.VerticalAlignment = VerticalAlignment.Center;
        _box.Child = buttons.Count == 0 ? telling : Ui.Down(7, telling, _line);
        if (inside && !Enter()) { Else?.Invoke(); }
        return true;
    }

    /// <summary>To its first button. False when there is none.</summary>
    public bool Enter() => _line.Children.FirstOrDefault()?.Focus(NavigationMethod.Directional) == true;
}
