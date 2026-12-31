using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia.Input;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>Pictures of the pages in the sidebar, in artifacts/between, to be looked at.</summary>
public class PageShots
{
    private const string Folder = "between";
    private static Settings Themed(bool dark) { var s = Settings.Load(null); s.Theme = dark ? ThemeChoice.Dark : ThemeChoice.Light; s.Host(DemoEnvironments.Local).Pages = true; return s; }

    [Theory, InlineData(1280, 800, false), InlineData(1280, 800, true), InlineData(760, 600, false), InlineData(760, 600, true)]
    public Task Pages(int width, int height, bool dark) => TestApp.Run(async bed =>
    {
        var end = $"-{width}{(dark ? "-dark" : "")}";
        var pages = bed.Place.Pages;
        await bed.Ready();
        await bed.Press(PhysicalKey.P, Bed.Ctrl | Bed.Shift);
        await bed.Press(PhysicalKey.ArrowRight);
        await bed.Until(() => !pages.Reading && pages.Rows.Count > 3, "the pages");
        await bed.Press(PhysicalKey.ArrowRight, times: 1);
        await bed.Press(PhysicalKey.ArrowRight);
        await bed.Until(() => !pages.Reading, "a branch");
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Drawer.Pane?.Detail is not null, "the page");
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Shot("pages-tree" + end, Folder);
        await bed.Press(PhysicalKey.End);
        await bed.Shot("pages-more" + end, Folder);
        await bed.Press(PhysicalKey.ArrowLeft);

        // Each thing that a branch may say, and a tree of many levels.
        pages.Enter([new("empty", "No pages here"), new("old", "An older host"), new("down", "One that fails"), new("slow", "One that is slow"), new("deep", "Many levels")], async (site, parent, _, ct, _) =>
        {
            if (site == "empty") { return new PageBranch([], null); }
            if (site == "old") { throw new DevToolsException(Failure.NotFound, "This host doesn't have sites.tree, so it can't show a page tree.", "A newer version of Aronia can."); }
            if (site == "down") { throw new DevToolsException(Failure.Unreachable, "No answer from www.example.com."); }
            if (site == "slow") { await Task.Delay(Timeout.Infinite, ct); }
            var level = parent is { } p ? BitConverter.ToInt32(p.ToByteArray(), 0) : 0;
            return new PageBranch([new(new Guid(level + 1, 0, 0, new byte[8]), $"Level {level + 1} of the harbour series", "article", level % 3 == 1 ? "changed" : level % 3 == 2 ? "unpublished" : "published", level < 19)], null);
        });
        pages.Surface.Focus();
        foreach (var _ in Enumerable.Range(0, 4))
        {
            await bed.Press(PhysicalKey.ArrowRight);
            await bed.Rest(40);
            await bed.Press(PhysicalKey.ArrowDown, times: 2);
        }
        for (var i = 0; i < 40; i++) { await bed.Press(PhysicalKey.ArrowRight); await bed.Rest(15); }
        await bed.Shot("pages-deep" + end, Folder);
        await bed.Press(PhysicalKey.Home);
        await bed.Shot("pages-words" + end, Folder);
    }, settings: Themed(dark), size: (width, height));
}
