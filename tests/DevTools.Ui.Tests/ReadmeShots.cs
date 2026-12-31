using Aronia.DevTools.Demo;
using Avalonia.Headless;
using Avalonia.Input;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>The README's pictures, at double resolution, in artifacts/readme. Copy them to docs/images when they should change.</summary>
public class ReadmeShots
{
    private static Settings Themed(bool dark) { var s = Settings.Load(null); s.Theme = dark ? ThemeChoice.Dark : ThemeChoice.Light; return s; }
    private static Task Shot(Bed bed, string name, bool dark) { bed.Window.SetRenderScaling(2); return bed.Shot(name + (dark ? "-dark" : ""), "readme"); }

    [Theory, InlineData(false), InlineData(true)]
    public Task Content(bool dark) => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Go("article status:changed words>1000 library sort:-words");
        bed.Grid.Select(3, 3);
        await bed.Press(PhysicalKey.Space);
        await bed.Until(() => bed.Drawer.Pane?.Detail is not null && !bed.Texts(bed.Drawer).Split('\n').Contains("Reading"), "the whole entry");
        await Shot(bed, "content", dark);
    }, settings: Themed(dark), size: (1440, 900));

    [Theory, InlineData(false), InlineData(true)]
    public Task Changeset(bool dark) => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Open("Changesets");
        bed.List.Grid.Focus();
        bed.List.Grid.Select(0);
        await bed.Record();
        await Shot(bed, "changeset", dark);
    }, settings: Themed(dark), size: (1440, 900));

    [Theory, InlineData(false), InlineData(true)]
    public Task Review(bool dark) => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Reviewed("entries.update", """{"entry":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90","locale":"en","set":{"heading":"Hello","summary":"What is new this spring"},"baseRevision":999,"target":"shared"}""");
        await bed.Rest(800);
        await Shot(bed, "review", dark);
    }, settings: Themed(dark), environment: DemoEnvironments.Production, size: (1440, 900));
}
