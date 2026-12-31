using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia.Input;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>Pictures of a push, in artifacts/between, to be looked at.</summary>
public class PushShots
{
    private static Task Run(int width, int height, bool dark, Uri to, Func<Bed, Func<string, Task>, PushChecks.Sources, Task> shots)
    {
        var settings = Settings.Load(null);
        settings.Theme = dark ? ThemeChoice.Dark : ThemeChoice.Light;
        var pace = new HeldPace();
        var sources = new PushChecks.Sources(new DemoEnvironments(pace, 3000, false) { RestoredAt = null });
        return TestApp.Run(async bed =>
        {
            await bed.Ready();
            await shots(bed, name => bed.Shot($"push-{name}-{width}{(dark ? "-dark" : "")}", "between"), sources);
        }, pace, settings, to, (width, height), sources);
    }

    private static void Release(Bed bed) { bed.Pace.Hold.Clear(); bed.Pace.Release(); }

    [Theory, InlineData(1280, 800, false), InlineData(1280, 800, true), InlineData(760, 600, false), InlineData(760, 600, true)]
    public Task Development(int width, int height, bool dark) => Run(width, height, dark, DemoEnvironments.Local, async (bed, shot, _) =>
    {
        await bed.Open("Sync");
        await bed.Click(bed.Button("Actions"));
        await shot("actions");
        await bed.Press(PhysicalKey.Escape);
        bed.Window.Run(PushAction.From);
        await bed.Rest(50);
        await shot("choice");
        bed.Pace.Hold.Add("push");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Pace.Held > 0, "the check");
        await shot("check");
        await bed.Click(bed.Button("Stop"));
        await shot("check-stopped");
        Release(bed);
        await bed.Click(bed.Button("Check again"));
        await PushChecks.Reviewed(bed);
        await bed.Rest(750);
        await shot("review-development");
        await bed.Click(bed.Button("Take staging's version"));
        await bed.Until(() => bed.Window.Pushing.Review?.Review.Push!.Choice.Theirs == true, "the second review");
        await bed.Rest(750);
        await shot("review-theirs");
        bed.Pace.Hold.Add("push:sync/push");
        await PushChecks.Agree(bed);
        await bed.Until(() => bed.Pace.Held > 0, "the first page");
        bed.Pace.Release();
        await bed.Until(() => bed.Pace.Held > 0, "the second page");
        await shot("run");
        await bed.Click(bed.Button("Stop"));
        await shot("run-stopping");
        bed.Window.Close();
        await bed.Rest(50);
        await shot("leave");
        await bed.Click(bed.Button("Stay"));
        Release(bed);
        await PushChecks.Ended(bed);
        await shot("outcome-stopped");
        await bed.Click(bed.Button("Check again"));
        await PushChecks.Reviewed(bed);
        await PushChecks.Agree(bed);
        await PushChecks.Ended(bed);
        await shot("outcome");
        await bed.Click(bed.Button("Back to Sync"));
        await PushChecks.Choose(bed, "staging");
        await PushChecks.Reviewed(bed);
        await shot("review-nothing");
    });

    [Theory, InlineData(1280, 800, false), InlineData(1280, 800, true), InlineData(760, 600, false), InlineData(760, 600, true)]
    public Task Approval(int width, int height, bool dark) => Run(width, height, dark, DemoEnvironments.Staging, async (bed, shot, sources) =>
    {
        await PushChecks.Choose(bed, "local");
        await PushChecks.Reviewed(bed);
        await bed.Rest(750);
        await shot("review-approval");
        await PushChecks.Agree(bed);
        await PushChecks.Ended(bed);
        await shot("outcome-approval");
        await bed.Click(bed.Button("Back to Sync"));
        await PushChecks.Choose(bed, "local");
        await PushChecks.Reviewed(bed);
        await shot("review-waits");
        sources.Refuse = new(Failure.NotSignedIn, "The host asks who you are.", "Sign in with the account you use in its admin.");
        await PushChecks.Choose(bed, "local");
        await PushChecks.Ended(bed);
        await shot("sign-in");
        await PushChecks.Choose(bed, "production");
        await PushChecks.Ended(bed);
        await shot("refused");
    });

    [Theory, InlineData(1280, 800, false), InlineData(1280, 800, true), InlineData(760, 600, false), InlineData(760, 600, true)]
    public Task Production(int width, int height, bool dark) => Run(width, height, dark, DemoEnvironments.Production, async (bed, shot, _) =>
    {
        await PushChecks.Choose(bed, "staging");
        await PushChecks.Reviewed(bed);
        await bed.Rest(750);
        await shot("review-production");
        bed.Window.Pushing.Review!.Name_!.Focus();
        await bed.Type("production");
        await bed.Rest(750);
        await bed.Click(bed.Window.Pushing.Review!.Agree);
        await PushChecks.Ended(bed);
        await shot("outcome-unknown");
        await PushChecks.Choose(bed, "local");
        await PushChecks.Ended(bed);
        await shot("refused-host");
    });
}
