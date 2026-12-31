using Aronia.DevTools.Demo;
using Avalonia.Input;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>Pictures of content shown as a changeset has it, in artifacts/changesets, to be looked at.</summary>
public class ChangesetShots
{
    private const string Folder = "changesets";
    private static Settings Themed(bool dark) { var s = Settings.Load(null); s.Theme = dark ? ThemeChoice.Dark : ThemeChoice.Light; return s; }

    [Theory, InlineData(1280, 800, false), InlineData(1280, 800, true), InlineData(760, 600, false), InlineData(760, 600, true)]
    public Task Reading(int width, int height, bool dark) => TestApp.Run(async bed =>
    {
        var end = $"-{width}{(dark ? "-dark" : "")}";
        var changesets = bed.Window.Changesets;
        await bed.Ready();
        var demo = ((DemoWorkspace)bed.Window.Workspace!).Changesets;
        await bed.Until(() => changesets.Can, "whether it can be done");
        async Task Use(int i)
        {
            changesets.Use(demo.List().Items.Single(c => c.Id == DemoChangesets.IdOf(i)));
            await bed.Until(() => bed.Place.Table is not null && !bed.Place.Busy && changesets.Current?.Entries is not null, "the content through it");
        }
        async Task Entry(string mark)
        {
            bed.Grid.Select(Enumerable.Range(0, bed.Grid.Count).First(v => bed.Grid.Mark!(bed.Grid.EntryAt(v)).Text == mark), 0);
            if (!bed.Place.DrawerOpen) { await bed.Press(PhysicalKey.Space); }
            await bed.Until(() => bed.Drawer.Pane?.Detail?.Id == bed.Place.Table!.Id(bed.Grid.SelectedEntry), "the entry");
        }
        await bed.Shot("none" + end, Folder);
        await Use(2);
        changesets.Leave();
        await bed.Press(PhysicalKey.E, Bed.Ctrl);
        await bed.Until(() => bed.Texts(bed.Window.Overlays).Contains("under way", StringComparison.Ordinal), "the changesets");
        await bed.Shot("choose" + end, Folder);
        await bed.Press(PhysicalKey.Escape);
        await Use(0);
        await bed.Shot("grid" + end, Folder);
        await Entry("changed here");
        await bed.Shot("changed" + end, Folder);
        await Entry("shared draft");
        await bed.Shot("shared" + end, Folder);
        await Entry("unpublished here");
        await bed.Shot("unpublished" + end, Folder);
        demo.Since[DemoChangesets.IdOf(0)] = "published";
        changesets.Check(TimeSpan.Zero);
        await bed.Until(() => changesets.Current is null && !bed.Place.Busy, "the end");
        await bed.Shot("ended" + end, Folder);
        await Use(9);
        await bed.Shot("long" + end, Folder);
    }, settings: Themed(dark), size: (width, height));
}
