using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>What `aronia doctor` found. A fix is a text to copy, and nothing here runs one.</summary>
public sealed class SetupView : UserPanel
{
    private readonly IProjects _projects;
    private readonly Action<string, string> _copy;
    private readonly TextBlock _about = Ui.Text("", 13, Ui.Ink2), _which = Ui.Text("", 13, Ui.Ink2);
    private readonly Sheet _sheet = new();
    private readonly Border _over = new() { Background = Ui.Surface };
    private readonly Tap _choose, _again;
    private Project? _project;
    private EnvironmentRef? _environment;
    private CancellationTokenSource _checking = new();

    /// <summary>What was checked and when, and the buttons to check again. The place puts it above the findings.</summary>
    public Control Tools { get; }
    public Sheet Sheet => _sheet;
    public SetupReport? Report { get; private set; }
    public string About => _about.Text ?? "";
    public Notice? Notice => _over.IsVisible ? _over.Child as Notice : null;
    public bool Checking { get; private set; }

    /// <param name="check">Asks for a check of an environment, or of the same one as before. The place first makes sure that the project's code may run.</param>
    public SetupView(IProjects projects, Action<EnvironmentRef?> check, Action<string, string> copy, Action<Control, IEnumerable<Menu.Item>> menu)
    {
        (_projects, _copy, _check) = (projects, copy, check);
        _choose = new(Ui.Across(5, _which, Ui.Icon("M4,6 L8,10.5 L12,6", Ui.Ink2, 12)), () => menu(_choose!, _project!.Environments.Select(e => new Menu.Item(e.Name, () => check(e), e == _environment))), "Environment to check", new(8, 3));
        _again = Ui.Button("Check again", () => check(null));
        AutomationProperties.SetLiveSetting(_about, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(_sheet, "Findings");
        Tools = Ui.Cells("*,Auto,Auto", "Auto", _about.At(), _choose.Margin(8).At(1), _again.Margin(6).At(2));
        Content = new Panel { Children = { _sheet, _over } };
    }

    private readonly Action<EnvironmentRef?> _check;

    /// <summary>Another project is open, or none, and what was found for the one before is dropped.</summary>
    public void Show(Project? project)
    {
        _checking.Cancel();
        (_checking, Checking, _project, _environment, Report) = (new(), false, project, null, null);
        // The one that `aronia dev` starts is what most checks are about.
        _environment = project?.Environments.FirstOrDefault(e => e.Url == project.Dev?.Address) ?? project?.Environments.FirstOrDefault();
        _sheet.Set([]);
        _about.Text = "";
        Cover(_environment is null ? new Notice("There is nothing to check", "This project's aronia.json names no environment.")
            : new Notice("The setup isn't checked yet", "The project's CLI looks at the folder and signs in to the environment as you. It changes nothing.", Ui.Button("Check the setup", () => _check(null), true)));
    }

    /// <summary>The project may have been read again. What was found stays, with the time it was found.</summary>
    public void Renew(Project project)
    {
        _project = project;
        _environment = project.Environments.FirstOrDefault(e => e.Name == _environment?.Name) ?? project.Environments.FirstOrDefault();
    }

    public async Task CheckAsync(EnvironmentRef? environment)
    {
        if (_project is not { } project || (environment ?? _environment) is not { } chosen) { return; }
        _checking.Cancel();
        var mine = _checking = new();
        (_environment, Checking, Report, _about.Text) = (chosen, true, null, "");
        Cover(new Notice($"Checking {chosen.Name}", null, Ui.Button("Cancel", () => { if (mine == _checking) { Show(project); } })));
        try
        {
            var report = await Task.Run(() => _projects.CheckSetupAsync(project, chosen, mine.Token), CancellationToken.None).WaitAsync(mine.Token);
            if (mine != _checking) { return; }
            (Report, Checking) = (report, false);
            _about.Text = $"Checked {chosen.Name} at {report.At.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)}{(report.ToolVersion is null ? "" : $" with aronia {report.ToolVersion}")}";
            var focused = _over.IsKeyboardFocusWithin;
            Cover(report.Findings.Count == 0 ? new Notice("Nothing was found", "The CLI reported no findings, not even good ones.") : null);
            _sheet.Set(report.Findings.Select(f => new Block(f.Fix is null ? 48 : 84, (_, _) => Row(f, chosen))));
            if (focused) { _sheet.Focus(NavigationMethod.Directional); }
        }
        catch (Exception e)
        {
            if (mine != _checking) { return; }
            Checking = false;
            var text = e is DevToolsException { Hint: { } hint } && hint != e.Message ? $"{e.Message}\n{hint}" : e.Message;
            Cover(new Notice($"{chosen.Name} can't be checked", text, Ui.Button("Try again", () => _check(chosen), true)));
        }
    }

    private void Cover(Notice? notice)
    {
        var focused = _over.IsKeyboardFocusWithin;
        (_over.Child, _over.IsVisible) = (notice, notice is not null);
        (_choose.IsVisible, _again.IsVisible) = (_project?.Environments.Count > 1 && !Checking, Report is not null);
        _which.Text = _environment?.Name;
        AutomationProperties.SetName(_choose, $"Environment to check: {_environment?.Name}");
        if (focused && notice is not null) { notice.UpdateLayout(); Stops.In(notice).FirstOrDefault()?.Focus(NavigationMethod.Directional); }
    }

    public void Enter()
    {
        if (_over.IsVisible) { Stops.In(_over).FirstOrDefault()?.Focus(NavigationMethod.Directional); } else { _sheet.Focus(NavigationMethod.Directional); }
    }

    private Control Row(Finding f, EnvironmentRef checkedOne)
    {
        var (sign, word) = f.Tone switch
        {
            FindingTone.Error => (Ui.Sign(Tone.Bad, 16)!, "Error"), FindingTone.Warning => (Ui.Sign(Tone.Attention, 16)!, "Warning"),
            FindingTone.Ok => (Ui.Sign(Tone.Good, 16)!, "In order"), _ => (Ui.Icon(Ui.Info, Ui.Ink3, 16), "Note"),
        };
        sign.VerticalAlignment = VerticalAlignment.Top;
        var about = f.Environment is null || f.Environment == checkedOne.Name || Uri.TryCreate(f.Environment, UriKind.Absolute, out var url) && url == checkedOne.Url ? f.Check : $"{f.Check}, {f.Environment}";
        var words = Ui.Down(3, Ui.Selectable(f.Message, 13.5), Ui.Text($"{word}, {about}", 12, Ui.Ink3));
        if (f.Fix is { Length: > 0 } fix)
        {
            var copy = Ui.Button("Copy", () => _copy(fix, "the fix")).Named($"Copy the fix: {fix}");
            copy.VerticalAlignment = VerticalAlignment.Top;
            words.Children.Add(Ui.Cells("*,Auto", "Auto", Ui.Selectable(fix, 12.5, Ui.Ink2, mono: true).At(), copy.Margin(10).At(1)).Margin(0, 4, 0, 0));
        }
        // Beside the bar of the sheet.
        return Ui.Box(Ui.Cells("Auto,*", "Auto", sign.Margin(0, 1, 10).At(), words.At(1)), padding: new(16, 9, 24, 9), border: new(0, 0, 0, 1)).Named($"{word}: {f.Message}");
    }
}
