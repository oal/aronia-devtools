using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia.Input;
using Xunit;
using static Aronia.DevTools.Checks.BulkChecks;
using static Aronia.DevTools.Checks.EditChecks;

namespace Aronia.DevTools.Checks;

/// <summary>Pictures of setting a field in many entries, in artifacts/editing.</summary>
public class BulkShots
{
    /// <summary>Picks twelve articles, two of them by themselves, and writes a new value for the kind.</summary>
    private static async Task Pick(Bed bed)
    {
        await List(bed);
        await bed.Press(PhysicalKey.ArrowDown);
        while (bed.Grid.SelectedColumn!.Key != "kind") { await bed.Press(PhysicalKey.ArrowRight); }
        await bed.Press(PhysicalKey.ArrowDown, Bed.Shift, 5);
        await bed.Press(PhysicalKey.Space, Bed.Ctrl);
        await bed.Press(PhysicalKey.ArrowDown, times: 2);
        await bed.Press(PhysicalKey.Space, Bed.Ctrl);
        await bed.Press(PhysicalKey.F2);
        Bulk(bed).Editor!.Text.Text = "guide";
        await bed.Settle();
    }

    [Theory]
    [InlineData(1280, false), InlineData(1280, true), InlineData(760, false), InlineData(760, true)]
    public Task Panel(int width, bool dark) => EditShots.Run($"bulk-panel-{width}{(dark ? "-dark" : "")}", Pick, width: width, dark: dark);

    [Fact]
    public Task Panel_below() => EditShots.Run("bulk-below-1280", async bed => { bed.Window.Settings.DrawerRight = false; await Pick(bed); });

    [Theory]
    [InlineData(1280, false), InlineData(1280, true), InlineData(760, false), InlineData(760, true)]
    public Task Reviewing(int width, bool dark) => EditShots.Run($"bulk-review-{width}{(dark ? "-dark" : "")}", async bed =>
    {
        await Pick(bed);
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await Agreed(bed);
    }, width: width, dark: dark);

    [Theory]
    [InlineData(1280, false), InlineData(760, true)]
    public Task Taking_out(int width, bool dark) => EditShots.Run($"bulk-takeout-{width}{(dark ? "-dark" : "")}", async bed =>
    {
        await Pick(bed);
        Saves(bed).RefuseEntry = bed.Place.Table!.Id(bed.Grid.Picked()[2]);
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await BulkChecks.Reviewed(bed);
    }, width: width, dark: dark);

    [Theory]
    [InlineData(1280, false), InlineData(760, true)]
    public Task On_production(int width, bool dark) => EditShots.Run($"bulk-production-{width}{(dark ? "-dark" : "")}", async bed =>
    {
        await List(bed);
        Last(bed);
        await Pick(bed);
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await bed.Until(() => Card(bed)?.Chosen is not null, "the card");
        await bed.Type("production");
        await Agree(bed);
        await BulkChecks.Reviewed(bed);
        if (bed.Find("Take ") is { } take) { await bed.Click(take); }
        await BulkChecks.Reviewed(bed);
        Call(bed).Review!.Name_!.Focus();
        await bed.Type("production");
        await Agreed(bed);
    }, DemoEnvironments.Production, width, dark: dark);

    [Theory]
    [InlineData(1280, false), InlineData(760, true)]
    public Task Two_hundred(int width, bool dark) => EditShots.Run($"bulk-many-{width}{(dark ? "-dark" : "")}", async bed =>
    {
        await List(bed);
        await Field(bed, "kind", 200);
        Bulk(bed).Editor!.Text.Text = "guide";
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await Agreed(bed);
    }, width: width, dark: dark);

    [Fact]
    public Task Done() => EditShots.Run("bulk-done-1280", async bed =>
    {
        await Pick(bed);
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await Agreed(bed);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Bulk(bed).Said.Contains("is set") && !bed.Place.Busy, "the list");
    });
}
