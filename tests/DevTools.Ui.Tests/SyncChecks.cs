using System.Reflection;
using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia.Automation;
using Avalonia.Input;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>The place Sync, and its pull, its fetching of files and its adoption. The strip is in <see cref="FrameChecks"/>.</summary>
public class SyncChecks
{
    private const string PullOff = "Pulling is off until the database is adopted.";

    private static DemoEnvironments Hosts(HeldPace pace, Uri? restored) => new(pace, 3000, false) { RestoredAt = restored };

    private static async Task Choose(Bed bed, string action)
    {
        await bed.Click(bed.Button("Actions"));
        await bed.Click(bed.Button(action));
    }

    private static async Task Row(Bed bed, string environment)
    {
        bed.List.Grid.Select(Enumerable.Range(0, bed.List.Grid.Count).First(v => bed.List.Table!.Title(bed.List.Grid.EntryAt(v)) == environment), 0);
        await bed.Record();
    }

    private static Task Review(Bed bed) => bed.Until(() => bed.Window.Place == bed.Ops && bed.Ops.Review is not null, "the review");

    private static async Task Agree(Bed bed)
    {
        await bed.Rest(750);
        await bed.Click(bed.Ops.Review!.Agree);
        await bed.Until(() => bed.Ops.Outcome is not null, "the outcome");
    }

    [Fact]
    public Task Sync_opens_about_the_list_whatever_the_other_lists_have() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Open("Jobs");
        await bed.Press(PhysicalKey.Escape);
        Assert.False(bed.Window.Settings.Records.Open);
        await bed.Open("Sync");
        Assert.True(bed.List.Drawer is { IsEffectivelyVisible: true, OnAbout: true });
        Assert.Contains("This database came from production", bed.Texts(bed.List.Drawer));
        // Closed, it stays closed, and the other lists aren't told.
        await bed.Press(PhysicalKey.Escape);
        Assert.False(bed.List.Drawer.IsEffectivelyVisible);
        await bed.Press(PhysicalKey.Digit0, Bed.Ctrl);
        Assert.True(bed.List.Drawer.IsEffectivelyVisible);
        Assert.False(bed.Window.Settings.Records.Open);
    }, environment: DemoEnvironments.Staging);

    [Fact]
    public Task Sync_is_in_the_palette() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Press(PhysicalKey.P, Bed.Ctrl);
        await bed.Type("go to sync");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Window.Place is ListingPlace { Listing.Key: "sync", Reading: false }, "Sync");
    });

    [Fact]
    public Task Columns_get_room_for_longer_values_when_the_list_is_read_again() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Open("Sync");
        // The first answer has no times yet, as before the first pull. The next is the demo's own.
        var (grid, usual) = (bed.List.Grid, bed.List.Grid.WidthOf("lastSyncedAt"));
        var early = DispatchProxy.Create<IWorkspace, EarlyList>();
        ((EarlyList)(object)early).Inner = bed.Window.Workspace!;
        bed.List.Enter(early);
        await bed.Until(() => !bed.List.Reading && bed.List.Table is not null, "the early list");
        Assert.True(grid.WidthOf("lastSyncedAt") < usual);
        grid.Select(0, 0);
        grid.Fit("how");
        var chosen = grid.WidthOf("how");
        await bed.Press(PhysicalKey.F5);
        await bed.Until(() => bed.Window.Message == "Refreshed", "the refresh");
        Assert.Equal((usual, chosen), (grid.WidthOf("lastSyncedAt"), grid.WidthOf("how")));
    }, environment: DemoEnvironments.Staging);

    [Theory, InlineData(false), InlineData(true)]
    public Task A_host_without_the_list_says_so_and_can_still_be_adopted(bool restored)
    {
        var pace = new HeldPace { Throw = { ["listing:sync"] = new DevToolsException(Failure.NotFound, "This host doesn't have sync.sources.") } };
        return TestApp.Run(async bed =>
        {
            await bed.Ready();
            await bed.Open("Sync");
            Assert.Equal("This host can't list its sync", bed.List.Notice?.Heading);
            Assert.Null(bed.Find("Try again"));
            if (!restored) { Assert.Null(bed.Find("Adopt the database")); return; }
            await bed.Click(bed.Button("Adopt the database"));
            await Review(bed);
        }, pace, environment: restored ? DemoEnvironments.Staging : DemoEnvironments.Local);
    }

    [Fact]
    public Task What_is_off_is_shown_and_says_why() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Open("Sync");
        await Choose(bed, "Pull, off now");
        Assert.Equal(PullOff, bed.Window.Message);
        await Row(bed, "production");
        await Choose(bed, "Fetch files from here, off now");
        Assert.Equal("Fetching files is off until the database is adopted.", bed.Window.Message);
        bed.Window.Run("Pull content from another environment");
        await bed.Settle();
        Assert.Equal(PullOff, bed.Window.Message);
        Assert.IsType<ListingPlace>(bed.Window.Place);
        Assert.Equal(0, bed.Pace.Count("check"));
    }, environment: DemoEnvironments.Staging);

    [Fact]
    public Task Adopting_says_what_is_lost_and_then_everything_is_right() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Open("Sync");
        await Choose(bed, "Adopt database");
        await Review(bed);
        var said = bed.Ops.Review!.Review.Preview.Facts[0].Value.Text!;
        Assert.Contains("everyone else that came with the copy are revoked", said, StringComparison.Ordinal);
        Assert.Contains("Webhooks made through the API are turned off, deliveries that wait are dropped", said, StringComparison.Ordinal);
        Assert.Contains(said, bed.Texts(bed.Ops.Review));
        Assert.NotNull(bed.Find("This database was restored from production."));
        await Agree(bed);
        await bed.Until(() => bed.Find("This database was restored") is null, "the strip to go");
        Assert.Equal(1, bed.Pace.Asked.Count(a => a == "run:environment.adopt"));

        await bed.Click(bed.Button("Back to the place before"));
        await bed.Until(() => bed.List is { Reading: false } && !bed.Texts(bed.List.Drawer).Contains("came from production", StringComparison.Ordinal), "the list after it");
        await Choose(bed, "Pull");
        await bed.Until(() => bed.Ops.Work?.Operation.Name == SyncPull.Name && bed.Window.Place == bed.Ops, "the pull");
    }, environment: DemoEnvironments.Staging);

    [Fact]
    public Task A_database_of_the_hosts_own_has_nothing_to_adopt() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        bed.Window.Run("Adopt the database");
        await Review(bed);
        Assert.Contains("This database is local's own already. There is nothing to adopt.", bed.Texts(bed.Ops.Review!));
        Assert.False(bed.Ops.Review!.Agree.IsVisible);
    });

    [Fact]
    public Task A_row_pulls_and_fetches_from_its_own_source() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Open("Sync");
        await Row(bed, "staging");
        await Choose(bed, "Pull from here");
        await Review(bed);
        Assert.Equal((SyncPull.Name, """{"source":"staging"}"""), (bed.Ops.Review!.Review.Call.Operation, bed.Ops.Review.Review.Call.Json));
        await bed.Click(bed.Button("Back to the place before"));
        await Choose(bed, "Fetch files from here");
        await bed.Until(() => bed.Ops.Review?.Review.Call.Operation == FetchFiles.Name, "the other review");
        Assert.Equal("""{"source":"staging"}""", bed.Ops.Review!.Review.Call.Json);
        await bed.Click(bed.Button("Back to the place before"));
        // An environment that pushes here has nothing to be asked for.
        await Row(bed, "production");
        Assert.Null(bed.Find("Actions"));
        Assert.Equal(0, bed.Pace.Count("run"));
    });

    [Fact]
    public Task The_list_is_read_again_after_a_pull_even_when_it_was_being_read()
    {
        var pace = new HeldPace();
        return TestApp.Run(async bed =>
        {
            await bed.Ready();
            await bed.Open("Sync");
            await Choose(bed, "Pull");
            await Review(bed);
            await Agree(bed);
            Assert.Equal(1, pace.Asked.Count(a => a == "listing:sync"));
            pace.Hold.Add("listing:sync");
            await bed.Click(bed.Button("Back to the place before"));
            await bed.Until(() => pace.Asked.Count(a => a == "listing:sync") == 2, "the list again");
            // Something else is written before that answer comes.
            bed.Window.Written();
            pace.Hold.Clear();
            pace.Release();
            await bed.Until(() => pace.Asked.Count(a => a == "listing:sync") == 3 && !bed.List.Reading, "the list once more");
            Assert.DoesNotContain(pace.Asked, a => a.StartsWith("status:", StringComparison.Ordinal));
        }, pace);
    }

    [Fact]
    public Task The_palette_fetches_files_before_the_operations_are_read()
    {
        var pace = new HeldPace { Hold = { "operations" } };
        return TestApp.Run(async bed =>
        {
            await bed.Ready();
            bed.Window.Run("Fetch files from the sources");
            await bed.Settle();
            pace.Hold.Clear();
            pace.Release();
            await Review(bed);
            Assert.Equal(FetchFiles.Name, bed.Ops.Review!.Review.Call.Operation);
        }, pace);
    }

    [Fact]
    public Task A_production_host_that_was_restored_can_pull_and_loses_nothing()
    {
        var pace = new HeldPace();
        return TestApp.Run(async bed =>
        {
            await bed.Ready();
            await bed.Open("Sync");
            await Choose(bed, "Adopt database");
            await Review(bed);
            Assert.StartsWith("Nothing. This is a production host", bed.Ops.Review!.Review.Preview.Facts[0].Value.Text, StringComparison.Ordinal);
            bed.Window.Run("Fetch files from the sources");
            await bed.Until(() => bed.Ops.Work?.Operation.Name == FetchFiles.Name, "the files");
        }, pace, environment: DemoEnvironments.Production, environments: Hosts(pace, DemoEnvironments.Production));
    }

    /// <summary>The demo's workspace, whose first list has nothing but the names.</summary>
    public class EarlyList : DispatchProxy
    {
        public IWorkspace Inner { get; set; } = null!;
        private bool _asked;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var answer = method!.Invoke(Inner, args);
            if (method.Name != nameof(IWorkspace.ListAsync) || _asked) { return answer; }
            _asked = true;
            return Emptied((Task<RecordList>)answer!);
        }

        private static async Task<RecordList> Emptied(Task<RecordList> list)
        {
            var read = await list;
            return read with { Records = [.. read.Records.Select(r => r with { Cells = [r.Cells[0], .. r.Cells.Skip(1).Select(_ => new Value(null))] })] };
        }
    }
}
