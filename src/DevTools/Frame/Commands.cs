using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Aronia.DevTools;

/// <summary>
/// Something a person can do. The palette lists the ones that can run now, and the shortcuts overlay the ones with keys.
/// </summary>
/// <param name="Keys">Shortcuts as they are shown, such as <c>Ctrl+L</c>, with commas between them. Ctrl is Cmd on macOS.</param>
/// <param name="Run">Null for keys that a control handles itself, which are only listed.</param>
public sealed record Command(string Group, string Title, string? Keys, Action? Run, Func<bool>? When = null)
{
    private readonly List<(Key Key, KeyModifiers Modifiers)> _gestures = Run is null || Keys is null ? [] : [.. Keys.Split(", ").Where(k => k != "?").Select(Parse)];

    public bool CanRun => Run is not null && (When?.Invoke() ?? true);
    public bool Matches(KeyEventArgs e) => _gestures.Contains((e.Key, e.KeyModifiers));

    private static (Key, KeyModifiers) Parse(string keys)
    {
        var modifiers = KeyModifiers.None;
        var parts = keys.Split('+');
        foreach (var part in parts[..^1]) { modifiers |= part switch { "Ctrl" => Ui.Command, "Shift" => KeyModifiers.Shift, _ => KeyModifiers.Alt }; }
        var last = parts[^1];
        return (last.Length == 1 && char.IsDigit(last[0]) ? Key.D0 + (last[0] - '0') : Enum.Parse<Key>(last), modifiers);
    }
}

/// <summary>The command that finds an entry from anywhere in the window.</summary>
public static class FindEntryCommand
{
    public const string Keys = "Ctrl+F";

    public static Command Create(Action show, Func<bool> can) => new("Window", "Find an entry", Keys, show, can);
}

/// <summary>All shortcuts, drawn from the commands.</summary>
public static class Shortcuts
{
    public static Control Card(IEnumerable<Command> commands, Action close)
    {
        var groups = commands.Where(c => c.Keys is not null).GroupBy(c => c.Group).ToList();
        // Two columns, filled so that they come out about as long.
        StackPanel[] columns = [new() { Spacing = 14 }, new() { Spacing = 14 }];
        int[] rows = [0, 0];
        foreach (var group in groups)
        {
            var list = new StackPanel { Spacing = 3, Children = { Ui.Text(group.Key, 13, weight: FontWeight.SemiBold).Margin(0, 0, 0, 3) } };
            foreach (var c in group)
            {
                var keys = Ui.Text(Ui.Keys(c.Keys!).Replace(", ", "  or  "), 12, Ui.Ink2, mono: true);
                keys.HorizontalAlignment = HorizontalAlignment.Right;
                list.Children.Add(Ui.Cells("*,Auto", "Auto", Ui.Text(c.Title, 13, Ui.Ink2).At(), keys.Margin(12).At(1)));
            }
            var to = rows[0] <= rows[1] ? 0 : 1;
            rows[to] += group.Count() + 2;
            columns[to].Children.Add(list);
        }
        var head = Ui.Cells("*,Auto", "Auto", Ui.Text("Keyboard shortcuts", 16, weight: FontWeight.SemiBold).At(), Ui.IconButton(Ui.Cross, "Close", close, "Escape").At(1));
        var body = Ui.Cells("*,32,*", "Auto", columns[0].At(), columns[1].At(2));
        return Overlays.Card(Ui.Cells("*", "Auto,*", head.Margin(20, 14, 14, 8).At(), Ui.Scroll(body, new(20, 4, 20, 20)).At(0, 1)), 880).Named("Keyboard shortcuts");
    }
}
