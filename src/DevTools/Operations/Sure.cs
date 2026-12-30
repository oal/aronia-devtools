using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;

namespace Aronia.DevTools;

/// <summary>
/// Tells whether a key or a click was meant for what is on the screen. A review shows when the host answers, which may be in the middle of a double click or while
/// a key still is down, so nothing counts until it has been in sight for a moment.
/// </summary>
public sealed class Guard(Func<bool> repeats)
{
    /// <summary>Longer than a double click, and than it takes to see that the page is another one.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(700);
    private long _since = Stopwatch.GetTimestamp();

    /// <summary>The page came in sight, or the keyboard came into it from elsewhere.</summary>
    public event Action? Started;

    public void Start() { _since = Stopwatch.GetTimestamp(); Started?.Invoke(); }
    public bool Ready => Stopwatch.GetElapsedTime(_since) >= Pause;

    /// <summary>Whether a key that comes now is a new press. One that is held down since before gives more of the same.</summary>
    public bool Fresh => Ready && !repeats();
}

/// <summary>
/// The button that sends a call. It takes a whole click of its own, pressed and let go on it, and never the second one of a double click. Whether a key does it too
/// is for the review to say. A screen reader's own way to press a button counts as a click, or a person who can't see the pointer could agree to nothing.
/// </summary>
public sealed class SureButton : Border
{
    private readonly Guard _guard;
    private readonly Action _run;
    private readonly Action<string> _refused;
    private readonly bool _keys;
    private readonly IBrush _rest, _ink;
    private readonly DispatcherTimer _ready;
    private bool _over, _down, _ring;

    /// <summary>What must be done first, or null when nothing stands in the way.</summary>
    public Func<string?> Missing { get; init; } = () => null;

    /// <param name="keys">Whether Enter and Space press it.</param>
    /// <param name="alarm">It changes production.</param>
    /// <param name="refused">Gets a sentence that says why a press did nothing.</param>
    public SureButton(string label, Guard guard, bool keys, bool alarm, Action run, Action<string> refused)
    {
        (_guard, _keys, _run, _refused) = (guard, keys, run, refused);
        (_rest, _ink) = alarm ? (Ui.Bad, Ui.OnAccent) : (Ui.Accent, Ui.OnAccent);
        Child = Ui.Text(label, 13.5, _ink, FontWeight.SemiBold);
        (Padding, CornerRadius, BorderThickness, Focusable, Cursor) = (new(16, 7), new(5), new(1), true, Ui.Hand);
        AutomationProperties.SetName(this, label);
        _ready = new(Guard.Pause + TimeSpan.FromMilliseconds(20), DispatcherPriority.Normal, (_, _) => { _ready!.Stop(); Tell(); });
        _ready.Stop();
        guard.Started += () => { _down = false; _ready.Stop(); if (TopLevel.GetTopLevel(this) is not null) { _ready.Start(); } Tell(); };
        Tell();
    }

    public bool Allowed => _guard.Ready && Missing() is null;

    /// <summary>Shows whether it can be pressed now.</summary>
    public void Tell()
    {
        Background = _over && Allowed && _rest == Ui.Accent ? Ui.SoftInk : _rest;
        Opacity = Allowed ? 1 : .45;
        BorderBrush = _ring ? Ui.Ink : _rest;
        BoxShadow = _ring ? new BoxShadows(new BoxShadow { Spread = 2, Color = Ui.Accent.Color }) : default;
    }

    /// <summary>For a review whose Enter was pressed elsewhere on its page. The page has asked the guard itself.</summary>
    public void Agreed() => _run();

    private void Press()
    {
        if (!_guard.Ready) { return; }
        if (Missing() is { } missing) { _refused(missing); return; }
        _run();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); _ready.Start(); }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); _ready.Stop(); _down = false; }
    protected override void OnPointerEntered(PointerEventArgs e) { base.OnPointerEntered(e); _over = true; Tell(); }
    protected override void OnPointerExited(PointerEventArgs e) { base.OnPointerExited(e); _over = false; Tell(); }
    protected override void OnGotFocus(FocusChangedEventArgs e) { base.OnGotFocus(e); _ring = e.NavigationMethod != NavigationMethod.Pointer; Tell(); }
    protected override void OnLostFocus(FocusChangedEventArgs e) { base.OnLostFocus(e); _ring = false; Tell(); }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) { return; }
        e.Handled = true;
        _down = e.ClickCount == 1 && _guard.Ready;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        var pressed = _down && e.InitialPressMouseButton == MouseButton.Left && new Rect(Bounds.Size).Contains(e.GetPosition(this));
        _down = false;
        if (pressed) { e.Handled = true; Press(); }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is not (Key.Enter or Key.Space) || e.KeyModifiers != KeyModifiers.None) { return; }
        e.Handled = true;
        if (!_guard.Fresh) { return; }
        if (_keys) { Press(); } else { _refused("No key agrees to this. Click the button."); }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);
    private sealed class Peer(SureButton owner) : ControlAutomationPeer(owner), IInvokeProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;
        protected override bool IsContentElementCore() => true;
        protected override bool IsControlElementCore() => true;
        public void Invoke() => owner.Press();
    }
}
