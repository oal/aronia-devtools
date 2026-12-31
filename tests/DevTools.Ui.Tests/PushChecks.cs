using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia.Input;
using Avalonia.VisualTree;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>A push between two environments of the demo, whose own code reads and writes them.</summary>
public class PushChecks
{
    /// <summary>Counts the sources and the sign-ins.</summary>
    internal sealed class Sources(DemoEnvironments inner) : IEnvironments
    {
        private int _opened;
        public List<string> SignIns { get; } = [];
        /// <summary>Refuses the next source that is asked for.</summary>
        public DevToolsException? Refuse { get; set; }
        public int Opened => _opened;
        public int Open => inner.OpenSources;
        public Task<IReadOnlyList<EnvironmentRef>> ListAsync(string? projectFolder, CancellationToken ct) => inner.ListAsync(projectFolder, ct);
        public Task<IWorkspace> OpenAsync(EnvironmentRef environment, CancellationToken ct) => inner.OpenAsync(environment, ct);
        public Task SignInAsync(EnvironmentRef environment, bool admin, CancellationToken ct) { SignIns.Add(environment.Name); return inner.SignInAsync(environment, admin, ct); }
        public async Task<ISource> SourceAsync(EnvironmentRef environment, CancellationToken ct)
        {
            if (Refuse is { } e) { Refuse = null; throw e; }
            var source = await inner.SourceAsync(environment, ct);
            Interlocked.Increment(ref _opened);
            return source;
        }
    }

    private static readonly EnvironmentRef Local = new("local", DemoEnvironments.Local, "example", true), Staging = new("staging", DemoEnvironments.Staging, "example", true);

    private static Task Run(Func<Bed, Sources, Task> check, Uri? to = null, bool restored = false)
    {
        var pace = new HeldPace();
        var sources = new Sources(new DemoEnvironments(pace, 3000, false) { RestoredAt = restored ? DemoEnvironments.Staging : null });
        return TestApp.Run(async bed => { await bed.Ready(); await check(bed, sources); }, pace, environment: to, environments: sources);
    }

    private static PushPlace Place(Bed bed) => bed.Window.Pushing;
    private static string Page(Bed bed) => bed.Texts(Place(bed).View) + "\n" + string.Join('\n', Place(bed).View.GetVisualDescendants().OfType<Avalonia.Controls.SelectableTextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text));

    internal static async Task Choose(Bed bed, string name, bool here = true)
    {
        bed.Window.Run(here ? PushAction.From : PushAction.To);
        await bed.Settle();
        await bed.Type(name);
        await bed.Press(PhysicalKey.Enter);
    }
    internal static Task Reviewed(Bed bed) => bed.Until(() => Place(bed) is { Stage: Stage.Review, Review: not null }, "the review. It shows: " + Page(bed));
    internal static Task Ended(Bed bed) => bed.Until(() => Place(bed) is { Stage: Stage.Outcome, Outcome: not null }, "the outcome. It shows: " + Page(bed));
    private static async Task Review(Bed bed, string from) { await Choose(bed, from); await Reviewed(bed); }
    internal static async Task Agree(Bed bed)
    {
        await bed.Rest(750);
        await bed.Click(Place(bed).Review!.Agree);
    }

    // The choice.

    [Fact]
    public Task The_choice_has_the_others_of_the_project() => Run(async (bed, _) =>
    {
        bed.Window.Run(PushAction.From);
        await bed.Settle();
        var text = bed.Texts(bed.Window.Overlays);
        Assert.Contains("Push to local from", text);
        Assert.Contains("staging.example.com", text);
        Assert.Contains("production", text);
        Assert.DoesNotContain("partner", text);
        await bed.Press(PhysicalKey.Escape);
        Assert.Equal(bed.Place, bed.Window.Place);
    });

    [Fact]
    public Task The_actions_of_Sync_start_one() => Run(async (bed, _) =>
    {
        await bed.Open("Sync");
        await bed.Click(bed.Button("Actions"));
        await bed.Click(bed.Button(PushAction.From));
        Assert.Contains("Push to local from", bed.Texts(bed.Window.Overlays));
        await bed.Press(PhysicalKey.Enter);
        await Reviewed(bed);
        Assert.Equal("Sync", bed.Window.Place.Title);
        await bed.Click(bed.Button("Back to Sync"));
        Assert.IsType<ListingPlace>(bed.Window.Place);
    });

    [Fact]
    public Task A_restored_database_says_why_it_cant_push() => Run(async (bed, sources) =>
    {
        bed.Window.Run(PushAction.From);
        await bed.Settle();
        Assert.False(bed.Window.Overlays.Open);
        Assert.Contains("until the database is adopted", bed.Window.Message);
        Assert.Equal(0, sources.Opened);
    }, DemoEnvironments.Staging, restored: true);

    // The review.

    [Fact]
    public Task The_review_says_where_from_and_how_it_ends() => Run(async (bed, _) =>
    {
        await Review(bed, "staging");
        var text = Page(bed);
        foreach (var said in new[] { "Push from staging to local", "Where it comes from", "staging.example.com", "It is only read.", "Where it writes", "published at once" }) { Assert.Contains(said, text); }
        Assert.DoesNotContain("input that is sent", text);
        var entries = Place(bed).Review!.Review.Preview.Sections.OfType<RecordsSection>().Single(s => s.Key == PushReview.Entries);
        Assert.Single(entries.Records, r => r.Cells.Any(c => c.Text == "members"));
        Assert.NotNull(bed.Find("Take staging's version"));
        Assert.Equal("Push from staging to local - local - Aronia DevTools", bed.Window.Title);
    });

    [Fact]
    public Task No_key_agrees() => Run(async (bed, _) =>
    {
        await Review(bed, "staging");
        await bed.Rest(750);
        Place(bed).Review!.Agree.Focus();
        await bed.Press(PhysicalKey.Enter);
        await bed.Press(PhysicalKey.Space);
        await bed.Press(PhysicalKey.Enter, Bed.Ctrl);
        Assert.Equal(Stage.Review, Place(bed).Stage);
    });

    [Fact]
    public Task Taking_theirs_and_sending_all_make_new_checks() => Run(async (bed, sources) =>
    {
        await Review(bed, "staging");
        await bed.Click(bed.Button("Take staging's version"));
        await bed.Until(() => Place(bed).Review?.Review.Push!.Choice.Theirs == true, "the second review");
        Assert.Contains("Its version replaces", Page(bed));
        Assert.Null(bed.Find("Take staging's version"));
        Assert.Equal((2, 1), (sources.Opened, sources.Open));
        await Agree(bed);
        await Ended(bed);
        await bed.Click(bed.Button("Back to Sync"));
        await Review(bed, "staging");
        Assert.NotNull(Place(bed).Review!.Review.NothingToDo);
        Assert.Equal(0, sources.Open);
        await bed.Click(bed.Button("Send everything again"));
        await bed.Until(() => Place(bed).Review?.Review.Push!.Choice.Reset == true, "all of it");
        Assert.Null(Place(bed).Review!.Review.NothingToDo);
    });

    // The run and its outcomes.

    [Fact]
    public Task A_push_is_published_and_closes_its_source() => Run(async (bed, sources) =>
    {
        await Review(bed, "staging");
        Assert.Equal(1, sources.Open);
        await Agree(bed);
        await Ended(bed);
        Assert.Contains("Pushed to local, and published", Page(bed));
        Assert.Equal((1, 0), (sources.Opened, sources.Open));
    });

    [Fact]
    public Task A_push_that_waits_leads_to_its_approval() => Run(async (bed, _) =>
    {
        await Review(bed, "local");
        Assert.Contains("approv", Page(bed));
        await Agree(bed);
        await Ended(bed);
        Assert.Contains("The push waits for approval in staging", Page(bed));
        Assert.NotNull(bed.Find("Approve in admin"));
        Assert.NotNull(bed.Find("Show the changeset"));
    }, DemoEnvironments.Staging);

    [Fact]
    public Task Production_asks_for_its_name_and_a_lost_answer_is_asked_for_again() => Run(async (bed, sources) =>
    {
        await Review(bed, "staging");
        await Agree(bed);
        Assert.Equal(Stage.Review, Place(bed).Stage);
        Place(bed).Review!.Name_!.Focus();
        await bed.Type("production");
        await bed.Press(PhysicalKey.Enter);
        Assert.Equal(Stage.Review, Place(bed).Stage);
        await bed.Click(Place(bed).Review!.Agree);
        await Ended(bed);
        Assert.Contains("It may have been carried out", Page(bed));
        Assert.Equal(1, sources.Open);
        // It isn't lost by looking elsewhere.
        await bed.Press(PhysicalKey.Escape);
        Assert.IsType<ListingPlace>(bed.Window.Place);
        Assert.Equal(1, sources.Open);
        bed.Window.Run("Show the push");
        await bed.Rest(750);
        await bed.Click(Place(bed).Outcome!.Again!);
        await bed.Until(() => Page(bed).Contains("The push waits for approval in production"), "the answer");
        Assert.Equal((1, 0), (sources.Opened, sources.Open));
    }, DemoEnvironments.Production);

    [Fact]
    public Task Stopping_keeps_what_was_sent_and_the_next_one_goes_on() => Run(async (bed, sources) =>
    {
        await Sending(bed);
        await bed.Click(bed.Button("Stop"));
        Assert.NotNull(bed.Find("Stop waiting"));
        Release(bed);
        await Ended(bed);
        Assert.Contains("The push has published nothing", Page(bed));
        Assert.DoesNotContain("othing was changed", Page(bed));
        Assert.Equal(0, sources.Open);
        await bed.Click(bed.Button("Check again"));
        await Reviewed(bed);
        await Agree(bed);
        await Ended(bed);
        Assert.Contains("and published", Page(bed));
    });

    // What can't be checked.

    [Fact]
    public Task The_hosts_refusal_is_shown_with_its_hint() => Run(async (bed, sources) =>
    {
        await Choose(bed, "local");
        await Ended(bed);
        Assert.Contains("PushFrom doesn't list it", Page(bed));
        Assert.Contains("add the sender's name", Page(bed));
        Assert.Equal((1, 0), (sources.Opened, sources.Open));
    }, DemoEnvironments.Production);

    [Fact]
    public Task A_source_that_cant_be_used_says_why() => Run(async (bed, sources) =>
    {
        sources.Refuse = new(Failure.Refused, "ARONIA_TOKEN is set, and it is for one environment.", "Start the program without it.");
        await Choose(bed, "staging");
        await Ended(bed);
        Assert.Contains("ARONIA_TOKEN is set", Page(bed));
        Assert.Contains("Start the program without it.", Page(bed));
        Assert.Null(bed.Find("Sign in"));
        await bed.Click(bed.Button("Check again"));
        await Reviewed(bed);
    });

    [Fact]
    public Task A_sign_in_that_is_missing_is_for_the_source() => Run(async (bed, sources) =>
    {
        sources.Refuse = new(Failure.NotSignedIn, "The host asks who you are.");
        var workspace = bed.Window.Workspace;
        await Choose(bed, "staging");
        await Ended(bed);
        Assert.Contains("You are not signed in to staging", Page(bed));
        await bed.Click(bed.Button("Sign in to staging"));
        await Reviewed(bed);
        Assert.Equal(["staging"], sources.SignIns);
        Assert.Same(workspace, bed.Window.Workspace);
    });

    [Fact]
    public Task A_sign_in_can_be_cancelled() => Run(async (bed, sources) =>
    {
        sources.Refuse = new(Failure.NotSignedIn, "The host asks who you are.");
        await Choose(bed, "staging");
        await Ended(bed);
        bed.Pace.Hold.Add("signin");
        await bed.Click(bed.Button("Sign in to staging"));
        await bed.Click(bed.Button("Cancel"));
        Assert.Contains("The sign-in was cancelled.", Page(bed));
        Release(bed);
        await bed.Rest(50);
        Assert.Equal((Stage.Outcome, 0), (Place(bed).Stage, sources.Opened));
    });

    // The source is never open longer than its review can be run.

    [Fact]
    public Task Stopping_a_check_closes_the_source() => Run(async (bed, sources) =>
    {
        bed.Pace.Hold.Add("push");
        await Choose(bed, "staging");
        await bed.Until(() => bed.Pace.Held > 0, "the check");
        Assert.Equal(1, sources.Open);
        await bed.Click(bed.Button("Stop"));
        Assert.Equal(0, sources.Open);
        Assert.Contains("The check was stopped", Page(bed));
        Release(bed);
        await bed.Rest(50);
        Assert.Contains("The check was stopped", Page(bed));
    });

    [Fact]
    public Task A_source_that_comes_too_late_is_closed() => Run(async (bed, sources) =>
    {
        bed.Pace.Hold.Add("open:staging");
        await Choose(bed, "staging");
        await bed.Until(() => bed.Pace.Held == 1, "the source");
        await bed.Press(PhysicalKey.Escape);
        Assert.IsType<ListingPlace>(bed.Window.Place);
        Release(bed);
        await bed.Until(() => sources.Opened == 1, "the source");
        await bed.Rest(50);
        Assert.Equal(0, sources.Open);
    });

    [Theory, InlineData("back"), InlineData("another"), InlineData("again"), InlineData("switch"), InlineData("close")]
    public Task A_review_that_is_left_closes_its_source(string how) => Run(async (bed, sources) =>
    {
        await Review(bed, "staging");
        Assert.Equal(1, sources.Open);
        switch (how)
        {
            case "back": await bed.Click(bed.Button("Back to Sync")); break;
            case "another": await Choose(bed, "production"); await Ended(bed); break;
            case "again": await bed.Press(PhysicalKey.F5); await bed.Until(() => sources.Opened == 2 && Place(bed).Review is not null, "the next review"); break;
            case "switch": bed.Window.Open(Staging); await bed.Until(() => bed.Window.Workspace?.Environment.Name == "staging", "staging"); break;
            default: bed.Window.Close(); await bed.Settle(); break;
        }
        Assert.Equal(how == "again" ? 1 : 0, sources.Open);
    });

    // The open environment's own sign-in.

    private static readonly DevToolsException Lost = new(Failure.NotSignedIn, "The sign-in has ended.");

    [Fact]
    public Task A_check_goes_on_after_signing_in_to_where_it_goes() => Run(async (bed, sources) =>
    {
        bed.Pace.Throw["push:access"] = Lost;
        await Choose(bed, "staging");
        await bed.Until(() => bed.Window.State is not null, "the question to sign in");
        Assert.Contains("You are not signed in to local", bed.Texts(bed.Window));
        Assert.Equal(0, sources.Open);
        bed.Pace.Throw.Clear();
        await bed.Click(bed.Button("Sign in"));
        await Reviewed(bed);
        Assert.Equal(["local"], sources.SignIns);
        Assert.Equal(1, sources.Open);
    });

    [Fact]
    public Task A_push_that_was_under_way_doesnt_go_on_by_itself() => Run(async (bed, sources) =>
    {
        await Sending(bed);
        bed.Pace.Hold.Remove("push");
        bed.Pace.Throw["push:sync/push"] = Lost;
        Release(bed);
        await bed.Until(() => bed.Window.State is not null, "the question to sign in");
        Assert.Contains("wasn't finished", bed.Texts(bed.Window) + string.Join('\n', bed.Window.GetVisualDescendants().OfType<Avalonia.Controls.SelectableTextBlock>().Select(t => t.Text)));
        Assert.Equal(0, sources.Open);
        bed.Pace.Throw.Clear();
        await bed.Click(bed.Button("Sign in"));
        await bed.Until(() => bed.Window.Workspace is not null, "local");
        Assert.IsNotType<PushPlace>(bed.Window.Place);
    });

    // To another environment.

    [Fact]
    public Task Pushing_away_opens_the_other_one_and_leads_back() => Run(async (bed, _) =>
    {
        await Choose(bed, "staging", here: false);
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "staging", "staging");
        await Reviewed(bed);
        Assert.Contains("Push from local to staging", Page(bed));
        await bed.Click(bed.Button("Back to local"));
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "local" && bed.Window.Place is ListingPlace, "local");
    });

    [Fact]
    public Task A_push_away_that_is_cancelled_doesnt_come_later() => Run(async (bed, sources) =>
    {
        bed.Pace.Hold.Add("open:staging");
        await Choose(bed, "staging", here: false);
        await bed.Click(bed.Button("Cancel"));
        Release(bed);
        bed.Window.Open(Staging);
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "staging", "staging");
        Assert.IsNotType<PushPlace>(bed.Window.Place);
        Assert.Equal(0, sources.Opened);
    });

    // Leaving while it is sent.

    /// <summary>Holds the push at its first call after the check.</summary>
    private static async Task Sending(Bed bed)
    {
        await Review(bed, "staging");
        bed.Pace.Hold.Add("push");
        await Agree(bed);
        await bed.Until(() => bed.Pace.Held > 0 && Place(bed).Sending is not null, "the sending");
    }
    private static void Release(Bed bed) { bed.Pace.Hold.Clear(); bed.Pace.Release(); }
    private static Task Asked(Bed bed) => bed.Until(() => bed.Texts(bed.Window.Overlays).Contains("Push from staging to local is still running"), "the question");

    [Theory, InlineData(true), InlineData(false)]
    public Task Staying_leaves_the_push_alone(bool closes) => Run(async (bed, _) =>
    {
        await Sending(bed);
        if (closes) { bed.Window.Close(); } else { bed.Window.Open(Staging); }
        await Asked(bed);
        await bed.Click(bed.Button("Stay"));
        Release(bed);
        await Ended(bed);
        Assert.Contains("and published", Page(bed));
        Assert.True(bed.Window.IsVisible);
    });

    [Fact]
    public Task Waiting_closes_the_window_when_all_of_it_is_there() => Run(async (bed, sources) =>
    {
        await Sending(bed);
        bed.Window.Close();
        await Asked(bed);
        await bed.Click(bed.Button("Wait"));
        await bed.Settle(5);
        Assert.True(bed.Window.IsVisible);
        Release(bed);
        await bed.Until(() => !bed.Window.IsVisible, "the end");
        Assert.Equal(0, sources.Open);
    });

    [Fact]
    public Task Stopping_it_opens_the_other_environment_and_says_so() => Run(async (bed, sources) =>
    {
        await Sending(bed);
        bed.Window.Open(Staging);
        await Asked(bed);
        await bed.Click(bed.Button("Stop the push"));
        Release(bed);
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "staging", "staging");
        Assert.Contains("wasn't finished", bed.Window.Message);
        Assert.Equal(0, sources.Open);
    });

    [Fact]
    public Task Another_push_waits_for_the_one_that_runs() => Run(async (bed, sources) =>
    {
        await Sending(bed);
        await bed.Press(PhysicalKey.Digit1, Bed.Alt);
        bed.Window.Run(PushAction.From);
        await bed.Settle();
        Assert.Equal(Place(bed), bed.Window.Place);
        Assert.Contains("still running", bed.Window.Message);
        Release(bed);
        await Ended(bed);
        Assert.Equal(1, sources.Opened);
    });
}
