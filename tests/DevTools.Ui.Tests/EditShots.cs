using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Xunit;
using static Aronia.DevTools.Checks.EditChecks;

namespace Aronia.DevTools.Checks;

/// <summary>Pictures of editing, in artifacts/editing.</summary>
public class EditShots
{
    internal static Task Run(string name, Func<Bed, Task> go, Uri? environment = null, int width = 1280, int height = 800, bool dark = false) => TestApp.Run(async bed =>
    {
        await go(bed);
        bed.Window.MouseMove(new Avalonia.Point(1, 1));
        await bed.Shot(name, "editing");
    }, settings: Look(dark), environment: environment, size: (width, height));

    private static Settings Look(bool dark) { var s = Settings.Load(null); (s.Theme, s.DrawerRight) = (dark ? ThemeChoice.Dark : ThemeChoice.Light, true); return s; }

    [Theory]
    [InlineData(1280, false), InlineData(1280, true), InlineData(760, false), InlineData(760, true)]
    public Task Text(int width, bool dark) => Run($"text-{width}{(dark ? "-dark" : "")}", async bed =>
    {
        await Open(bed);
        await Edit(bed, "heading");
        await Over(bed, "The harbour library opens its reading room at night");
    }, width: width, dark: dark);

    [Theory]
    [InlineData(1280, false), InlineData(1280, true), InlineData(760, false), InlineData(760, true)]
    public Task Markdown(int width, bool dark) => Run($"markdown-{width}{(dark ? "-dark" : "")}", async bed =>
    {
        await Open(bed);
        await Edit(bed, "body");
        await Over(bed, "## At night\n\nThe **harbour library** is open until two.\n\n- Bring a lamp\n- Bring a friend\n\n<div>A note</div>");
    }, width: width, dark: dark);

    [Theory]
    [InlineData(1280, false), InlineData(1280, true), InlineData(760, false), InlineData(760, true)]
    public Task Conflict(int width, bool dark) => Run($"conflict-{width}{(dark ? "-dark" : "")}", async bed =>
    {
        await Open(bed);
        await Edit(bed, "heading");
        await Over(bed, "The harbour library opens at night");
        await Meet(bed, "heading", "\"The harbour library opens in spring\"");
    }, width: width, dark: dark);

    [Theory]
    [InlineData(1280, false), InlineData(1280, true), InlineData(760, false), InlineData(760, true)]
    public Task Agreement(int width, bool dark) => Run($"agreement-{width}{(dark ? "-dark" : "")}", async bed =>
    {
        await Open(bed);
        Last(bed);
        Pane(bed).EnterField("heading", edit: true);
        await bed.Until(() => Card(bed) is { Chosen: not null }, "the card");
        await bed.Type("product");
    }, DemoEnvironments.Production, width, dark: dark);

    [Theory]
    [InlineData(1280, false), InlineData(1280, true), InlineData(760, false), InlineData(760, true)]
    public Task Leaving(int width, bool dark) => Run($"leaving-{width}{(dark ? "-dark" : "")}", async bed =>
    {
        await Open(bed);
        await Edit(bed, "heading");
        await Over(bed, "The harbour library opens at night");
        await bed.Press(PhysicalKey.Escape, times: 2);
        await bed.Press(PhysicalKey.ArrowDown);
        await Read(bed);
        await Edit(bed, "kind");
        await bed.Press(PhysicalKey.ArrowRight);
        await bed.Press(PhysicalKey.Space);
        await bed.Press(PhysicalKey.Escape);
        bed.Window.Close();
        await bed.Until(() => bed.Find("Stay") is not null, "the question");
    }, width: width, dark: dark);

    [Theory]
    [InlineData(1280, false), InlineData(760, true)]
    public Task Saved_and_below(int width, bool dark) => Run($"saved-{width}{(dark ? "-dark" : "")}", async bed =>
    {
        bed.Window.Settings.DrawerRight = false;
        await Open(bed);
        await Edit(bed, "heading");
        await Over(bed, "The harbour library opens at night");
        await bed.Press(PhysicalKey.Enter);
        await Saved(bed);
        await bed.Answered();
    }, width: width, dark: dark);

    [Theory]
    [InlineData("keywords", false), InlineData("place", false), InlineData("welcome", true), InlineData("launchedAt", true), InlineData("price", false)]
    public Task Kinds(string key, bool dark) => Run($"kind-{key}{(dark ? "-dark" : "")}", async bed =>
    {
        await Open(bed, "siteSettings");
        foreach (var no in (string[])["entries", "legal"]) { Pane(bed).EnterField(no, edit: true); await bed.Settle(); }
        await Edit(bed, key);
    }, height: 900, dark: dark);

    [Theory]
    [InlineData("tags", false), InlineData("author", true), InlineData("kind", false), InlineData("publishedOn", false)]
    public Task Kinds_of_an_article(string key, bool dark) => Run($"kind-{key}{(dark ? "-dark" : "")}", async bed =>
    {
        await Open(bed, $"article id:{Tagged(bed)}");
        await Edit(bed, key);
    }, height: 900, dark: dark);

    private static Guid Tagged(Bed bed) { var c = new DemoContent(3000); return c["article"].Id(Enumerable.Range(0, 3000).First(r => c["article"].Find("tags")!.Refs(r).Count == 3 && r % 10 == 3)); }

    [Fact]
    public Task Lost() => Run("lost", async bed =>
    {
        await Open(bed);
        Saves(bed).LoseNext = true;
        await Edit(bed, "heading");
        await Over(bed, "The harbour library opens at night");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Find("Ask again") is not null, "the lost answer");
    });
}
