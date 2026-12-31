using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>What a person can do with what they read, as the host side offers it: an operation's form filled in, or a page of the host.</summary>
public static class Actions
{
    private static string Name(DetailAction action) => action.Off is not null ? action.Label + ", off now" : action is PageAction ? action.Label + ", in the browser" : action.Label;

    private static void Do(IFrame frame, DetailAction action)
    {
        if (action.Off is { } off) { frame.Say(off); return; }
        switch (action)
        {
            case OperationAction { Call: { Operation: SyncPull.Name or FetchFiles.Name or Adopt.Name } call }: frame.Sync(call); break;
            case OperationAction o: frame.Run(o.Call); break;
            case PushAction p: frame.Push(p.Here); break;
            case PageAction p: frame.Browse(p.Page); break;
        }
    }

    /// <summary>One button for all of them, or the action itself when there is only one, so that they have room in a narrow drawer. Null when there are none.</summary>
    public static Tap? Button(IFrame frame, IReadOnlyList<DetailAction> actions)
    {
        if (actions.Count == 0) { return null; }
        var label = actions.Count == 1 ? Name(actions[0]) : "Actions";
        Tap? tap = null;
        var text = Ui.Text(label, 12.5, Ui.Accent, Avalonia.Media.FontWeight.Medium);
        tap = new(actions.Count == 1 ? text : Ui.Across(4, text, Ui.Icon("M4,6 L8,10.5 L12,6", Ui.Accent, 11)), () => { if (actions.Count == 1) { Do(frame, actions[0]); } else { Show(frame, tap!, actions); } }, label, new(7, 2)) { Edge = Ui.LineStrong };
        ToolTip.SetTip(tap, Ui.Keys($"{label} (Ctrl+Shift+A)"));
        return tap;
    }

    /// <summary>For the keyboard, which reaches them wherever it is.</summary>
    /// <param name="near">What the button is in.</param>
    public static void Show(IFrame frame, Control near, IReadOnlyList<DetailAction> actions)
    {
        if (actions.Count == 1) { Do(frame, actions[0]); return; }
        var anchor = near.GetVisualDescendants().OfType<Tap>().FirstOrDefault(t => AutomationProperties.GetName(t) == "Actions") ?? near;
        Menu.Show(frame.Overlays, anchor, "Actions", actions.Select(a => new Menu.Item(Name(a), () => Do(frame, a))));
    }
}
