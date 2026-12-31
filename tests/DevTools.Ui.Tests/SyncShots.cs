using Aronia.DevTools.Demo;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>Pictures of Sync and of a restored database, in artifacts/between, to be looked at.</summary>
public class SyncShots
{
    private const string Folder = "between";

    [Theory, InlineData(1280, 800, false), InlineData(1280, 800, true), InlineData(760, 600, false), InlineData(760, 600, true)]
    public Task Restored(int width, int height, bool dark) => TestApp.Run(async bed =>
    {
        var end = $"-{width}{(dark ? "-dark" : "")}";
        await bed.Ready();
        await bed.Shot("sync-strip" + end, Folder);
        await bed.Open("Sync");
        await bed.Shot("sync-about" + end, Folder);
        await bed.Click(bed.Button("Actions"));
        await bed.Shot("sync-actions" + end, Folder);
        await bed.Click(bed.Button("Adopt database"));
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        await bed.Rest(750);
        await bed.Shot("sync-adopt" + end, Folder);
        await bed.Click(bed.Ops.Review!.Agree);
        await bed.Until(() => bed.Ops.Outcome is not null, "the outcome");
        await bed.Shot("sync-adopted" + end, Folder);
        await bed.Click(bed.Button("Back to the place before"));
        await bed.Until(() => !bed.List.Reading, "the list");
        await bed.Shot("sync-own" + end, Folder);
        bed.Window.Run("Adopt the database");
        await bed.Until(() => bed.Ops.Review?.Review.NothingToDo is not null, "nothing to do");
        await bed.Rest(750);
        await bed.Shot("sync-nothing" + end, Folder);
    }, settings: Themed(dark), environment: DemoEnvironments.Staging, size: (width, height));

    [Theory, InlineData(1280, 800, false), InlineData(1280, 800, true), InlineData(760, 600, false), InlineData(760, 600, true)]
    public Task Production(int width, int height, bool dark)
    {
        var pace = new HeldPace { Throw = { ["listing:sync"] = new Core.DevToolsException(Core.Failure.NotFound, "This host doesn't have sync.sources.") } };
        return TestApp.Run(async bed =>
        {
            await bed.Ready();
            await bed.Open("Sync");
            await bed.Shot($"sync-production-{width}{(dark ? "-dark" : "")}", Folder);
        }, pace, settings: Themed(dark), environment: DemoEnvironments.Production, size: (width, height), environments: new DemoEnvironments(pace, 3000, false) { RestoredAt = DemoEnvironments.Production });
    }

    private static Settings Themed(bool dark) { var s = Settings.Load(null); s.Theme = dark ? ThemeChoice.Dark : ThemeChoice.Light; return s; }
}
