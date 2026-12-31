using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>An operation with its form: what it does, the input, and the button that goes on. The button stays in sight, however long the form is.</summary>
public sealed class FormPage : UserPanel
{
    private readonly Work _work;
    private readonly IFormHelp _help;
    private readonly ScrollViewer _scroll;
    private readonly Tap _go, _list, _fieldsTap, _jsonTap;
    private readonly Tap? _examples;
    private readonly Tap _back, _stop;
    private readonly TextBlock _words = Ui.Text("", 12.5, Ui.Ink3, wrap: true);
    private readonly Decorator _problem = new();
    private readonly Action _signIn;

    public FormView Fields { get; }
    public string Words => _words.Text ?? "";
    private bool Reads => _work.Operation.Effect == Core.Effect.Read;
    private bool Saves => _work.Operation.GivesFile;
    private bool Uploads => _work.Operation.Name == HostFiles.Upload;
    private string Go => Saves ? "Save as" : Reads ? "Read" : "Check";

    /// <param name="stop">Ends the waiting for a check.</param>
    /// <param name="list">Goes back to the list, which has no room beside this page in a narrow window.</param>
    public FormPage(Work work, IFormHelp help, Action go, Action stop, Action list, Action signIn)
    {
        (_work, _help, _signIn) = (work, help, signIn);
        var o = work.Operation;
        Fields = new(work.Draft, help);
        _list = new(Ui.Across(4, Ui.Icon(Ui.Left, Ui.Ink2, 13), Ui.Text("Operations", 12.5, Ui.Ink2)), list, "Back to the operations", new(6, 2));
        _examples = o.Examples.Count == 0 ? null : new Tap(Ui.Across(4, Ui.Text("Examples", 12.5, Ui.Accent), Ui.Icon("M4,6 L8,10.5 L12,6", Ui.Accent, 11)), ShowExamples, "Examples", new(7, 2));
        if (_examples is not null) { ToolTip.SetTip(_examples, Ui.Keys("Fill in an example (Ctrl+T)")); }
        _fieldsTap = Side("Fields", () => { if (work.Draft.Text is not null) { Turn(); } });
        _jsonTap = Side("JSON", () => { if (work.Draft.Text is null) { Turn(); } });
        ToolTip.SetTip(_jsonTap, Ui.Keys("The whole input as JSON, or back in fields (Ctrl+J)"));
        _back = new(Ui.Text("Bring back what was here", 12.5, Ui.Accent), () => { work.Draft.BringBack(); Fields.Build(); help.Edited(); }, "Bring back what was here", new(7, 2));

        var tools = Ui.Across(2);
        if (_examples is not null) { tools.Children.Add(_examples); }
        tools.Children.Add(new Border { Child = Ui.Across(1, _fieldsTap, _jsonTap), Margin = new(6, 0, 0, 0) });
        var bar = Ui.Box(Ui.Cells("Auto,*,Auto", "Auto", _list.At(), Row(_back).At(1), tools.At(2)), Ui.Raised, new(10, 3), new(0, 0, 0, 1));
        bar.MinHeight = 32;

        var head = Ui.Down(4, new WrapPanel { ItemSpacing = 10, Children = { Ui.Selectable(o.Name, 17, Ui.Ink, mono: true), ReviewView.Effects(o) } }, Ui.Selectable(o.Summary, 13.5, Ui.Ink2));
        ((SelectableTextBlock)((WrapPanel)head.Children[0]).Children[0]).FontWeight = FontWeight.SemiBold;
        if (o.Layer == Layer.SharedUnlessNamed) { head.Children.Add(Ui.Text("Without a changeset, it writes in the shared draft.", 13, Ui.Ink2)); }
        head.MaxWidth = 720;
        head.HorizontalAlignment = HorizontalAlignment.Left;
        _scroll = Ui.Scroll(Ui.Down(16, head, Fields), new(20, 14, 24, 24));

        _go = Ui.Button(Go, go, true);
        ToolTip.SetTip(_go, Ui.Keys($"{Go} (Ctrl+Enter)"));
        _stop = Ui.Button("Stop", stop);
        AutomationProperties.SetLiveSetting(_words, AutomationLiveSetting.Polite);
        var foot = Ui.Down(8, _problem, Ui.Cells("Auto,Auto,*", "Auto", _go.At(), _stop.Margin(0).At(1), _words.Margin(12).At(2)));
        Content = o.Blocked is { } why ? Ui.Cells("*", "Auto,*", bar.At(), Ui.Scroll(Ui.Down(16, head_(head), Blocked(why)), new(20, 14, 24, 24)).At(0, 1))
            : Ui.Cells("*", "Auto,*,Auto", bar.At(), _scroll.At(0, 1), Ui.Box(foot, Ui.Raised, new(20, 9, 16, 9), new(0, 1, 0, 0)).At(0, 2));
        if (o.Blocked is not null) { tools.IsVisible = false; }
        Tell();

        Control head_(Control c) { ((Panel)c.Parent!).Children.Remove(c); return c; }
        static Control Row(Control c) { c.HorizontalAlignment = HorizontalAlignment.Left; return c; }
        static Tap Side(string name, Action run)
        {
            var tap = new Tap(Ui.Text(name, 12.5), run, $"The input: {name}", new(8, 2));
            AutomationProperties.SetControlTypeOverride(tap, AutomationControlType.TabItem);
            return tap;
        }
    }

    private Control Blocked(string why)
    {
        var words = Ui.Down(8, Ui.Text("It can't be run from here", 14, weight: FontWeight.SemiBold), Ui.Selectable(why, 13.5, Ui.Ink));
        if (_work.Operation.NeedsAdmin) { words.Children.Add(Ui.Across(8, Ui.Button("Sign in with admin rights", _signIn, true))); }
        return new Border { Child = words, Background = Ui.WarnSoft, CornerRadius = new(6), Padding = new(14, 10), MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Left };
    }

    public void Lay(bool narrow) => _list.IsVisible = narrow;

    /// <summary>To what is still to fill in, or to the button when nothing is.</summary>
    public void Enter()
    {
        if (_work.Operation.Blocked is not null) { (Stops.In(this).FirstOrDefault() ?? this).Focus(NavigationMethod.Directional); return; }
        if (_work.Draft.Errors.Count > 0 && _work.Draft.Tried) { Fields.GoWrong(); return; }
        if (!Fields.GoMissing()) { _go.Focus(NavigationMethod.Directional); }
    }

    /// <summary>Says how far it has come, and what stands in the way.</summary>
    public void Tell()
    {
        var checking = _work.Stage == Stage.Checking;
        (_go.IsVisible, _stop.IsVisible) = (!checking, checking);
        var wrong = _work.Draft.Tried ? _work.Draft.Errors.Count : 0;
        _words.Text = checking ? _work.Progress is { } progress ? progress : Saves ? "Asking the host for the file" : Uploads ? "Reading the file" : Reads ? "Reading" : "Checking. The host tries it without changing anything."
            : wrong > 0 ? $"{wrong:N0} {(wrong == 1 ? "thing" : "things")} to correct."
            : Saves ? "The host is asked for the file, and then you choose where to save it." : Uploads ? "The file is read here, and the host is asked whether it has it. You decide after that."
            : Reads ? "It only reads, and changes nothing." : "The host tries it without changing anything. You decide after that.";
        _words.Foreground = wrong > 0 && !checking ? Ui.Bad : Ui.Ink3;
        _back.IsVisible = _work.Draft.Before is not null;
        foreach (var (tap, on) in ((Tap, bool)[])[(_fieldsTap, _work.Draft.Text is null), (_jsonTap, _work.Draft.Text is not null)]) { tap.On = on; AutomationProperties.SetItemStatus(tap, on ? "selected" : ""); }
        _problem.Child = Problem();
        _problem.IsVisible = _problem.Child is not null;
    }

    private Control? Problem()
    {
        var stack = Ui.Down(6);
        if (_work.Doubt) { stack.Children.Add(Line(Tone.Attention, "An earlier call may have been carried out. Look at the content before you run it again.")); }
        if (_work.Problem is { } p)
        {
            // What is told at the fields isn't told twice.
            stack.Children.Add(Line(Tone.Bad, p.Hint is { } hint && hint != p.Message && p.Errors.Count == 0 ? $"{p.Message}\n{hint}" : p.Message));
            if (p.NeedsAdmin) { stack.Children.Add(Ui.Across(8, Ui.Button("Sign in with admin rights", _signIn))); }
        }
        return stack.Children.Count > 0 ? stack : null;
        static Control Line(Tone tone, string text) { var sign = Ui.Sign(tone, 14)!; sign.VerticalAlignment = VerticalAlignment.Top; return Ui.Cells("Auto,*", "Auto", sign.Margin(0, 2, 7).At(), Ui.Selectable(text, 13, Ui.Of(tone)).At(1)); }
    }

    /// <summary>Fields or JSON. A text that the other one can't hold keeps it where it is, with the reason.</summary>
    public void Turn()
    {
        var draft = _work.Draft;
        var stopped = draft.Text is null ? draft.ToText() : draft.ToFields();
        if (stopped is not null)
        {
            Fields.Tell();
            Fields.Go(stopped.Pointer);
            _words.Text = draft.Text is null ? "Mend or empty this field first, or what is typed there would be lost." : "Mend the JSON first, or what is typed would be lost.";
            _words.Foreground = Ui.Bad;
            return;
        }
        Fields.Build();
        Tell();
        _help.Edited();
        Fields.UpdateLayout();
        if (draft.Text is not null) { Fields.GoMissing(); } else { _fieldsTap.Focus(NavigationMethod.Directional); }
    }

    public void ShowExamples()
    {
        if (_examples is null) { return; }
        Menu.Show(_help.Overlays, _examples, "Examples", _work.Operation.Examples.Select(e => new Menu.Item(e.Summary, () => { _work.Draft.Fill(e.Json); Fields.Build(); _help.Edited(); Enter(); })));
    }
}
