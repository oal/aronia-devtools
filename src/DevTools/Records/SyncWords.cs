using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>What Sync has that the other lists don't: a drawer that opens with the place, and its own words when there is nothing to list.</summary>
public static class SyncWords
{
    public const string Key = "sync";

    /// <summary>Open whenever the place is shown first, whatever was closed elsewhere. Its side and its size are those of the other lists.</summary>
    public sealed class Drawer(IDrawerState others) : IDrawerState
    {
        public bool Open { get; set; } = true;
        public bool Right { get => others.Right; set => others.Right = value; }
        public double Height { get => others.Height; set => others.Height = value; }
        public double Width { get => others.Width; set => others.Width = value; }
    }

    /// <summary>The host is older than its list of sources. That is no failure, and trying again wouldn't help.</summary>
    public static Notice Missing(IFrame frame, bool restored) => new("This host can't list its sync", "A newer version of Aronia can.",
        restored ? [Ui.Button("Adopt the database", () => frame.Sync(new(Adopt.Name, "{}")))] : []);

    public static Notice Empty() => new("Nothing is synced here",
        "This environment pulls from no other, and none has pushed here. The host's setting Aronia:Sync:Sources names the environments it can pull from.");

    /// <summary>The line under the top bar while the database is a copy that nobody has adopted. Null when it isn't one.</summary>
    public static string? Strip(IWorkspace? workspace)
    {
        if (workspace is not { Restored: true }) { return null; }
        // A name with a line break would look like a line of the window.
        var from = workspace.RestoredFrom?.ReplaceLineEndings(" ").Trim() is { Length: > 0 } name ? name : "another environment";
        return RestoredMode.Quiet(true, workspace.EnvironmentKind)
            ? $"This database was restored from {from}. Jobs, webhooks and email are off until it is adopted."
            : $"This database was restored from {from} and isn't adopted yet. Jobs, webhooks and email stay on, since this is a production host.";
    }
}
