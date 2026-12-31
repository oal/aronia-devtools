using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>The operations from the list to what came of them: nothing is sent that a person didn't agree to, and every outcome says what it is.</summary>
public class OperationChecks
{
    private const string Create = """{"title":"Spring campaign","description":"Landing page and articles"}""";
    private const string Token = """{"name":"Import script","scopes":["content:read","content:write"],"expiresAt":"2027-06-01T00:00:00Z"}""";
    private const string Old = """{"entry":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90","locale":"en","set":{"heading":"Hello"},"baseRevision":999,"target":"shared"}""";
    private const string Stale = """{"changeset":"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01","contentHash":"sha256:stale"}""";
    private const string Lost = """{"name":"Lost answer"}""";
    private static int Runs(Bed bed) => bed.Pace.Count("run");

    private static async Task Agree(Bed bed)
    {
        await bed.Rest(750);
        await bed.Click(bed.Ops.Review!.Agree);
        await bed.Until(() => bed.Ops.Outcome is not null, "the outcome");
    }

    // The list.

    [Fact]
    public Task The_list_is_grouped_and_found_by_typing() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        Assert.Equal(bed.Ops.All.Count, bed.Ops.List.Shown.Count);
        await bed.Press(PhysicalKey.K, Bed.Ctrl);
        await bed.Type("publish");
        // Those that have it in the name come before those that only mention it.
        Assert.Equal(["changesets.publish", "entries.publish"], bed.Ops.List.Shown.Take(2).Select(o => o.Name));
        Assert.Contains(bed.Ops.List.Shown, o => o.Name == "entries.delete");
        await bed.Press(PhysicalKey.Enter);
        Assert.Equal("changesets.publish", bed.Ops.Work!.Operation.Name);
        Assert.Equal(0, bed.Pace.Count("check"));
    });

    [Fact]
    public Task An_operation_marked_before_the_list_is_laid_out_is_in_sight_after_it() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        var list = new OperationList();
        list.Show(bed.Ops.All, []);
        list.Mark("changesets.publish");
        var window = new Window { Width = 400, Height = 300, Content = list };
        window.Show();
        await bed.Settle(6);
        Assert.InRange(list.RowTop("changesets.publish"), 0, list.Bounds.Height - 44);
        window.Close();
    });

    [Fact]
    public Task Arrows_go_through_the_list_and_its_name_says_where() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Press(PhysicalKey.K, Bed.Ctrl);
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Press(PhysicalKey.End);
        var last = bed.Ops.List.Shown[^1];
        Assert.Equal(last, bed.Ops.List.Selected);
        Assert.StartsWith(last.Name, AutomationProperties.GetName(bed.Ops.List.Surface));
        await bed.Until(() => bed.Ops.Work?.Operation == last, "the form beside it");
        Assert.True(bed.Ops.List.Surface.IsFocused);
        await bed.Press(PhysicalKey.Enter);
        Assert.False(bed.Ops.List.Surface.IsFocused);
    });

    [Fact]
    public Task Operations_that_cannot_be_read_say_so_and_can_be_read_again()
    {
        var pace = new HeldPace();
        pace.Throw["operations"] = new DevToolsException(Failure.Unreachable, "The host doesn't answer.");
        return TestApp.Run(async bed =>
        {
            await bed.Ready();
            await bed.Press(PhysicalKey.Digit0, Bed.Alt);
            await bed.Until(() => bed.Ops.Notice?.Heading == "The operations can't be read", "the notice");
            pace.Throw.Clear();
            await bed.Click(bed.Button("Try again"));
            await bed.Until(() => bed.Ops.All.Count > 0, "the operations");
        }, pace);
    }

    [Fact]
    public Task A_blocked_operation_says_why_and_offers_admin_rights_only_where_they_help() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Form("changesets.approve", "{}");
        Assert.Contains("admin rights", bed.Texts(bed.Ops.Form!));
        Assert.Null(bed.Find("Check"));
        await bed.Click(bed.Button("Sign in with admin rights"));
        Assert.True(bed.Window.Overlays.Open);
        await bed.Press(PhysicalKey.Escape);
        await bed.Form("forms.list", "{}");
        Assert.Null(bed.Find("Sign in with admin rights"));
        await bed.Check();
        Assert.Equal(0, bed.Pace.Count("check") + bed.Pace.Count("read"));
    });

    [Fact]
    public Task Every_operation_is_in_the_palette() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Press(PhysicalKey.P, Bed.Ctrl);
        await bed.Until(() => bed.Pace.Count("operations") == 1, "the question");
        await bed.Settle(5);
        await bed.Type("webhooks.test");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Ops.Work?.Operation.Name == "webhooks.test", "the operation");
        Assert.Equal(1, bed.Pace.Count("operations"));
        Assert.Equal(0, bed.Pace.Count("check"));
    });

    // Reading.

    [Fact]
    public Task What_only_reads_runs_at_once_and_gives_its_pages() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Form("entries.find", """{"type":["article"],"limit":20}""");
        await bed.Until(() => bed.Ops.Outcome is not null, "the answer");
        await bed.Click(bed.Button("Next page"));
        await bed.Until(() => bed.Pace.Count("read") == 2 && bed.Ops.Outcome is not null, "the next page");
        await bed.Click(bed.Button("Change the input"));
        Assert.Contains("\"cursor\"", bed.Ops.Work!.Draft.Json);
        Assert.Equal(0, bed.Pace.Count("check") + Runs(bed));
    });

    [Fact]
    public Task What_lacks_something_required_waits_for_it() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Form("entries.get", "{}");
        Assert.NotNull(bed.Ops.Form);
        Assert.Equal(0, bed.Pace.Count("read"));
        await bed.Check();
        Assert.Contains("to correct", bed.Ops.Form!.Words);
        Assert.Equal(0, bed.Pace.Count("read"));
        Assert.IsType<TextBox>(TopLevel.GetTopLevel(bed.Ops.View)!.FocusManager!.GetFocusedElement());
    });

    // The form.

    [Fact]
    public Task An_empty_form_starts_at_the_first_required_field() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Form("entries.create", "{}");
        await bed.Type("article");
        Assert.Equal("article", bed.Ops.Work!.Draft.Get(["type"])!.Value.GetString());
    });

    [Fact]
    public Task An_error_from_the_host_shows_at_its_field_and_the_input_is_kept() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Form("entries.find", """{"type":["article","nothing"]}""", go: false);
        await bed.Check();
        await bed.Until(() => bed.Ops.Work!.Problem is not null, "the errors");
        Assert.Contains("There is no content type 'nothing'", bed.Texts(bed.Ops.Form!.Fields));
        // The keyboard is in the field it is about.
        await bed.Press(PhysicalKey.A, Bed.Ctrl);
        await bed.Type("event");
        Assert.DoesNotContain("There is no content type", bed.Texts(bed.Ops.Form!.Fields));
        await bed.Check();
        await bed.Until(() => bed.Ops.Outcome is not null, "the answer");
    });

    [Fact]
    public Task What_is_typed_survives_another_place_another_operation_and_a_failed_check()
    {
        var pace = new HeldPace();
        return TestApp.Run(async bed =>
        {
            await bed.Operations();
            await bed.Form("changesets.create", "{}");
            await bed.Type("Half a ti");
            await bed.Press(PhysicalKey.Digit1, Bed.Alt);
            Assert.NotEqual(bed.Ops, bed.Window.Place);
            await bed.Press(PhysicalKey.Digit0, Bed.Alt);
            bed.Ops.Open(bed.Ops.All.First(o => o.Name == "entries.get"));
            bed.Ops.Open(bed.Ops.All.First(o => o.Name == "changesets.create"));
            await bed.Settle();
            Assert.Equal("Half a ti", bed.Ops.Work!.Draft.Get(["title"])!.Value.GetString());
            pace.Throw["check"] = new DevToolsException(Failure.Unreachable, "The host doesn't answer.");
            await bed.Check();
            await bed.Until(() => bed.Ops.Work!.Problem is not null, "the problem");
            Assert.Contains("The host doesn't answer.", bed.Texts(bed.Ops.Form!));
            Assert.Equal("Half a ti", bed.Ops.Work!.Draft.Get(["title"])!.Value.GetString());
        }, pace);
    }

    [Fact]
    public Task The_picker_fills_an_entry_in_and_leaves_the_rest_of_the_form() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Form("entries.update", """{"locale":"nb"}""");
        await bed.Press(PhysicalKey.ArrowDown);
        Assert.True(bed.Window.Overlays.Open);
        await bed.Press(PhysicalKey.Escape);
        Assert.Null(bed.Ops.Work!.Draft.Get(["entry"]));
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Type("ferry");
        await bed.Until(() => bed.Pace.Count("find") > 0, "the search");
        await bed.Rest(200);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Ops.Work!.Draft.Get(["entry"]) is not null, "the entry");
        Assert.True(Guid.TryParse(bed.Ops.Work!.Draft.Get(["entry"])!.Value.GetString(), out _));
        Assert.Equal("nb", bed.Ops.Work!.Draft.Get(["locale"])!.Value.GetString());
    });

    [Fact]
    public Task A_job_gets_its_own_fields_once_it_is_chosen() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Form("jobs.run", "{}");
        Assert.DoesNotContain("/input/limit", bed.Ops.Form!.Fields.Shown);
        await bed.Form("jobs.run", """{"job":"search-index","input":{}}""");
        await bed.Until(() => bed.Ops.Form!.Fields.Shown.Contains("/input/limit"), "the job's fields");
    });

    [Fact]
    public Task An_example_fills_the_form_and_what_was_there_can_come_back() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Form("changesets.create", """{"title":"Mine"}""");
        Assert.All((string[])["Ctrl+E", "Ctrl+T"], key => Assert.Single(bed.Window.Commands, c => c.Keys == key));
        await bed.Press(PhysicalKey.T, Bed.Ctrl);
        await bed.Press(PhysicalKey.Enter);
        Assert.NotEqual("Mine", bed.Ops.Work!.Draft.Get(["title"])?.GetString());
        await bed.Click(bed.Button("Bring back what was here"));
        Assert.Equal("Mine", bed.Ops.Work!.Draft.Get(["title"])!.Value.GetString());
    });

    [Fact]
    public Task The_input_can_be_written_as_JSON() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Form("changesets.create", """{"title":"Mine"}""");
        await bed.Press(PhysicalKey.J, Bed.Ctrl);
        await bed.Press(PhysicalKey.A, Bed.Ctrl);
        await bed.Type("""{"title":"By hand"}""");
        await bed.Check();
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        Assert.Contains("By hand", bed.Ops.Work!.Review!.Call.Json);
    });

    [Fact]
    public Task Signing_in_again_brings_the_form_back() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Form("changesets.create", "{}");
        await bed.Type("Kept");
        bed.Window.SignIn();
        await bed.Until(() => bed.Window.Place == bed.Ops && bed.Ops.Work is not null, "the form");
        Assert.Equal("Kept", bed.Ops.Work!.Draft.Get(["title"])!.Value.GetString());
    });

    // Agreeing.

    [Fact]
    public Task Enter_agrees_on_this_machine_but_not_the_one_that_was_pressed_for_the_form() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Reviewed("changesets.create", Create);
        Assert.Equal(Consent.Enter, bed.Ops.Review!.Review.Consent);
        await bed.Press(PhysicalKey.Enter, times: 3);
        Assert.Equal(0, Runs(bed));
        await bed.Rest(750);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Ops.Outcome is not null, "the outcome");
        Assert.Equal(1, Runs(bed));
    });

    [Fact]
    public Task A_key_that_is_held_down_never_agrees() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Form("changesets.create", Create);
        bed.Window.KeyPressQwerty(PhysicalKey.Enter, Bed.Ctrl);
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        await bed.Rest(750);
        // The same key goes on repeating, without Ctrl by now.
        for (var i = 0; i < 5; i++) { bed.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None); await bed.Settle(); }
        bed.Ops.Review!.Agree.Focus();
        bed.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await bed.Settle();
        Assert.Equal(0, Runs(bed));
        bed.Window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Runs(bed) == 1, "the call");
    });

    [Fact]
    public Task Going_to_the_button_with_Tab_does_not_make_it_wait_again() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Reviewed("changesets.create", Create);
        await bed.Rest(750);
        for (var i = 0; i < 20 && !bed.Ops.Review!.Agree.IsFocused; i++) { await bed.Press(PhysicalKey.Tab); }
        Assert.True(bed.Ops.Review!.Agree.IsFocused);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Runs(bed) == 1, "the call", 1);
    });

    [Fact]
    public Task A_double_click_never_agrees() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Reviewed("changesets.create", Create);
        var agree = bed.Ops.Review!.Agree;
        // At once, as the rest of the click that asked for the check.
        await bed.Click(agree, 10, 10, times: 2);
        Assert.Equal(0, Runs(bed));
        // Pressed before the button counts, and let go after.
        var at = agree.TranslatePoint(new Point(10, 10), bed.Window)!.Value;
        bed.Window.MouseDown(at, MouseButton.Left);
        await bed.Rest(750);
        bed.Window.MouseUp(at, MouseButton.Left);
        await bed.Settle();
        Assert.Equal(0, Runs(bed));
        // Pressed elsewhere, and let go on it.
        bed.Window.MouseDown(at + new Point(0, -200), MouseButton.Left);
        bed.Window.MouseUp(at, MouseButton.Left);
        await bed.Settle();
        Assert.Equal(0, Runs(bed));
    });

    [Fact]
    public Task Agreeing_twice_sends_once()
    {
        var pace = new HeldPace { Hold = { "run" } };
        return TestApp.Run(async bed =>
        {
            await bed.Operations();
            await bed.Reviewed("changesets.create", Create);
            await bed.Rest(750);
            var agree = bed.Ops.Review!.Agree;
            await bed.Click(agree, 10, 10, times: 2);
            Assert.Equal(Stage.Sending, bed.Ops.Work!.Stage);
            Assert.Contains("can't be taken back", bed.Texts(bed.Ops.View));
            await bed.Press(PhysicalKey.Enter);
            Assert.Equal(1, Runs(bed));
            pace.Release("run");
            await bed.Until(() => bed.Ops.Outcome is not null, "the outcome");
            Assert.Equal(1, Runs(bed));
        }, pace);
    }

    [Theory, InlineData("local", "system.reset", "{}"), InlineData("staging", "changesets.create", Create)]
    public Task Only_a_click_agrees_to_a_delete_and_on_another_machine(string environment, string operation, string json) => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Reviewed(operation, json);
        Assert.Equal(Consent.Click, bed.Ops.Review!.Review.Consent);
        await bed.Rest(750);
        await bed.Press(PhysicalKey.Enter);
        bed.Ops.Review!.Agree.Focus();
        await bed.Press(PhysicalKey.Enter);
        await bed.Press(PhysicalKey.Space);
        Assert.Equal(0, Runs(bed));
        Assert.Contains("No key agrees", bed.Ops.Review!.Why);
        await bed.Click(bed.Ops.Review!.Agree);
        await bed.Until(() => Runs(bed) == 1, "the call");
    }, environment: environment == "local" ? DemoEnvironments.Local : DemoEnvironments.Staging);

    [Fact]
    public Task Production_wants_its_name_typed_and_then_a_click() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Reviewed("changesets.create", Create);
        var review = bed.Ops.Review!;
        Assert.Equal(Consent.Name, review.Review.Consent);
        await bed.Rest(750);
        await bed.Click(review.Agree);
        Assert.Contains("Type production first", review.Why);
        // The press that did nothing puts the keyboard where the name goes.
        await bed.Type("Production");
        // Clicks that come closer than this are one double click.
        await bed.Rest(600);
        await bed.Click(review.Agree);
        Assert.Equal(0, Runs(bed));
        await bed.Press(PhysicalKey.A, Bed.Ctrl);
        await bed.Type("production");
        await bed.Press(PhysicalKey.Enter);
        Assert.Equal(0, Runs(bed));
        await bed.Rest(600);
        await bed.Click(review.Agree);
        await bed.Until(() => bed.Ops.Outcome is not null, "the outcome");
        Assert.Equal("Done", bed.Ops.Outcome!.Heading);
    }, environment: DemoEnvironments.Production);

    [Theory, InlineData("production", true), InlineData("staging", false), InlineData("development", false), InlineData("qa", true), InlineData("", true)]
    public void A_kind_that_is_not_known_looks_like_production(string kind, bool production) =>
        Assert.Equal(production, Danger.Of(kind, new("local", new("https://admin.example.com/"), null, true)).Production);

    // The review.

    [Fact]
    public Task The_review_says_where_what_and_what_it_cannot_show() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Reviewed("entries.update", Old);
        var texts = bed.Texts(bed.Ops.Review!);
        var order = ((string[])["local", "entries.update", "Where it writes", "In the shared draft", "What changes"]).Select(t => texts.IndexOf(t, StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.Order(), order);
        await bed.Reviewed("jobs.run", """{"job":"search-index","input":{"limit":5}}""");
        Assert.Contains("What the check can't show", bed.Texts(bed.Ops.Review!));
    });

    [Fact]
    public Task Going_back_to_the_input_ends_the_review() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Reviewed("changesets.create", Create);
        await bed.Press(PhysicalKey.Escape);
        Assert.NotNull(bed.Ops.Form);
        Assert.Null(bed.Ops.Work!.Review);
        Assert.Contains("Spring campaign", bed.Ops.Work.Draft.Json);
        await bed.Check();
        await bed.Until(() => bed.Ops.Review is not null, "a new review");
        Assert.Equal(2, bed.Pace.Count("check"));
    });

    [Fact]
    public Task Another_environment_ends_the_review() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Reviewed("changesets.create", Create);
        bed.Ops.Enter(bed.Window.Workspace);
        await bed.Until(() => bed.Ops.All.Count > 0, "the operations");
        Assert.Null(bed.Ops.Review);
        Assert.Null(bed.Ops.Work);
    });

    [Fact]
    public Task An_edit_while_it_is_checked_drops_the_answer()
    {
        var pace = new HeldPace { Hold = { "check" } };
        return TestApp.Run(async bed =>
        {
            await bed.Operations();
            await bed.Form("changesets.create", "{}");
            await bed.Type("One");
            await bed.Check();
            await bed.Until(() => pace.Held == 1, "the check");
            await bed.Type(" more");
            pace.Release();
            await bed.Rest(100);
            Assert.NotNull(bed.Ops.Form);
            Assert.Null(bed.Ops.Work!.Review);
        }, pace);
    }

    [Fact]
    public Task A_review_that_runs_out_cannot_be_agreed_to()
    {
        var clock = new Ahead();
        ReviewView.Clock = clock;
        return TestApp.Run(async bed =>
        {
            try
            {
                await bed.Operations();
                await bed.Reviewed("changesets.create", Create);
                Assert.Contains("more minutes", bed.Ops.Review!.Left);
                clock.By = TimeSpan.FromMinutes(9.5);
                await bed.Until(() => bed.Ops.Review!.Left.Contains("seconds"), "the last seconds");
                clock.By = TimeSpan.FromMinutes(11);
                await bed.Until(() => bed.Ops.Review!.RanOut, "the end");
                await bed.Press(PhysicalKey.Enter);
                Assert.Equal(0, Runs(bed));
                Assert.False(bed.Ops.Review!.Agree.IsVisible);
                await bed.Click(bed.Button("Check again"));
                await bed.Until(() => bed.Pace.Count("check") == 2, "the new check");
            }
            finally { ReviewView.Clock = TimeProvider.System; }
        });
    }

    private sealed class Ahead : TimeProvider { public TimeSpan By; public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + By; }

    // What came of it.

    [Fact]
    public Task Done_shows_the_answer_and_makes_other_places_read_again() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Open("Changesets");
        var before = bed.Pace.Count("listing");
        await bed.Operations();
        await bed.Reviewed("changesets.create", Create);
        await Agree(bed);
        Assert.Equal("Done", bed.Ops.Outcome!.Heading);
        Assert.Contains("Spring campaign", bed.Texts(bed.Ops.Outcome!));
        Assert.Equal(before, bed.Pace.Count("listing"));
        await bed.Open("Changesets");
        await bed.Until(() => bed.Pace.Count("listing") > before, "the list to be read again");
    });

    [Fact]
    public Task A_run_that_goes_on_can_be_followed() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Reviewed("jobs.run", """{"job":"search-index","input":{"limit":500}}""");
        await Agree(bed);
        Assert.Equal("The host has started it", bed.Ops.Outcome!.Heading);
        await bed.Click(bed.Button("See how it goes"));
        await bed.Until(() => bed.Window.Place is ListingPlace { Listing.Key: "jobs" }, "the jobs");
    });

    [Fact]
    public Task A_secret_is_shown_once_and_is_not_lost_by_one_key() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Reviewed("tokens.create", Token);
        Assert.DoesNotContain("aru_demo_0", bed.Texts(bed.Ops.Review!));
        await Agree(bed);
        var secret = bed.Ops.Outcome!.Secret;
        Assert.NotNull(secret);
        Assert.Contains("This is shown once.", bed.Texts(bed.Ops.Outcome!));
        await bed.Press(PhysicalKey.Escape);
        Assert.Equal(secret, bed.Ops.Outcome?.Secret);
        Assert.Contains("You haven't copied the secret", bed.Texts(bed.Ops.Outcome!));
        await bed.Click(bed.Button("Copy the secret"));
        Assert.Equal(secret, bed.Clipboard);
        await bed.Press(PhysicalKey.Escape);
        Assert.NotNull(bed.Ops.Form);
    });

    [Fact]
    public Task A_refusal_says_that_nothing_changed_and_shows_at_the_field() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Reviewed("entries.update", Old);
        await Agree(bed);
        Assert.Equal("The host refused, and nothing was changed", bed.Ops.Outcome!.Heading);
        await bed.Click(bed.Button("Change the input"));
        Assert.Contains("The draft is at revision 8", bed.Texts(bed.Ops.Form!.Fields));
    });

    [Fact]
    public Task A_stale_review_is_checked_again_with_the_same_input() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Reviewed("changesets.publish", Stale);
        await Agree(bed);
        Assert.Equal("The review no longer holds, and nothing was changed", bed.Ops.Outcome!.Heading);
        await bed.Rest(750);
        await bed.Click(bed.Ops.Outcome!.Again!);
        await bed.Until(() => bed.Ops.Review is not null, "the new review");
        Assert.Contains("sha256:stale", bed.Ops.Review!.Review.Call.Json);
        Assert.Equal(1, Runs(bed));
    });

    [Fact]
    public Task An_answer_that_never_came_is_asked_for_with_the_same_review() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Reviewed("tokens.create", Lost);
        await Agree(bed);
        Assert.Equal("It may have been carried out", bed.Ops.Outcome!.Heading);
        // The click that agreed doesn't ask again too.
        await bed.Click(bed.Ops.Outcome!.Again!);
        Assert.Equal(1, Runs(bed));
        await bed.Rest(750);
        await bed.Click(bed.Ops.Outcome!.Again!);
        await bed.Until(() => bed.Ops.Outcome?.Heading == "It was already done", "the second answer");
        Assert.Null(bed.Ops.Outcome!.Secret);
        Assert.Equal(1, bed.Pace.Count("check"));
        Assert.False(bed.Ops.Work!.Doubt);
    });

    [Fact]
    public Task A_new_review_after_a_lost_answer_warns_that_it_may_do_the_work_twice() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Reviewed("tokens.create", Lost);
        Assert.DoesNotContain("had no answer", bed.Texts(bed.Ops.Review!));
        await Agree(bed);
        await bed.Click(bed.Button("Back to the input"));
        await bed.Check();
        await bed.Until(() => bed.Ops.Review is not null, "the new review");
        Assert.Contains("had no answer", bed.Texts(bed.Ops.Review!));
    });

    [Fact]
    public Task Waiting_can_stop_and_the_call_may_still_have_been_carried_out()
    {
        var pace = new HeldPace { Hold = { "run" } };
        return TestApp.Run(async bed =>
        {
            await bed.Operations();
            await bed.Reviewed("changesets.create", Create);
            await bed.Rest(750);
            await bed.Click(bed.Ops.Review!.Agree);
            await bed.Click(bed.Button("Stop waiting"));
            pace.Release();
            await bed.Until(() => bed.Ops.Outcome is not null, "the outcome");
            Assert.Equal("It may have been carried out", bed.Ops.Outcome!.Heading);
        }, pace);
    }

    [Fact]
    public Task A_check_that_may_have_run_says_so_and_gives_no_review() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Form("schema.apply", """{"allowDestructive":true,"plan":"sha256:no-dry-run"}""");
        await bed.Check();
        await bed.Until(() => bed.Ops.Outcome is not null, "the outcome");
        Assert.Equal("The check may itself have been carried out", bed.Ops.Outcome!.Heading);
        Assert.Null(bed.Ops.Outcome!.Again);
        Assert.Null(bed.Ops.Work!.Review);
        Assert.Equal(0, Runs(bed));
    });

    // Elsewhere.

    [Fact]
    public Task An_action_on_a_record_opens_the_form_and_checks_nothing() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Open("Changesets");
        bed.List.Grid.Select(1);
        await bed.Record();
        await bed.Press(PhysicalKey.A, Bed.Ctrl | Bed.Shift);
        await bed.Until(() => bed.Window.Place == bed.Ops && bed.Ops.Work?.Operation.Name == "changesets.publish", "the form");
        Assert.NotNull(bed.Ops.Work!.Draft.Get(["changeset"]));
        Assert.Equal(0, bed.Pace.Count("check"));
    });

    [Fact]
    public Task In_a_narrow_window_the_list_and_the_form_take_turns() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        await bed.Form("changesets.create", "{}");
        Assert.True(bed.Ops.Folded);
        Assert.False(bed.Ops.List.IsEffectivelyVisible);
        await bed.Press(PhysicalKey.Escape);
        Assert.True(bed.Ops.List.IsEffectivelyVisible);
        Assert.Equal("changesets.create", bed.Ops.List.Selected?.Name);
        await bed.Press(PhysicalKey.Enter);
        Assert.False(bed.Ops.List.IsEffectivelyVisible);
    }, size: (760, 480));

    // Pulling from another environment.

    private const string Pull = "sync.pull";

    /// <summary>
    /// The demo's workspace with the progress of a pull handed on, which <see cref="DemoWorkspace"/> leaves out. Only what the operations need is here.
    /// </summary>
    private sealed class Stepping(IWorkspace inner, HeldPace pace) : IWorkspace
    {
        private readonly DemoOperations _all = new(inner.Environment, inner.EnvironmentKind, new DemoContent(), pace.Wait);
        /// <summary>Takes the place of what the host answers a reading with.</summary>
        public Func<RecordDetail>? Read { get; init; }
        public EnvironmentRef Environment => inner.Environment;
        public string EnvironmentKind => inner.EnvironmentKind;
        public string HostVersion => inner.HostVersion;
        public string Actor => inner.Actor;
        public IReadOnlyList<string> Locales => inner.Locales;
        public IReadOnlyList<TypeInfo> Types => inner.Types;
        public IReadOnlyList<Site> Sites => inner.Sites;
        public (int Requests, double LastMilliseconds) Traffic => inner.Traffic;
        public Task<ITable> OpenAsync(string type, string? locale, CancellationToken ct, Guid? changeset = null) => inner.OpenAsync(type, locale, ct, changeset);
        public Task RefreshAsync(ITable table, CancellationToken ct) => inner.RefreshAsync(table, ct);
        public Task<EntryDetail> GetAsync(Guid id, string? locale, CancellationToken ct, Guid? changeset = null) => inner.GetAsync(id, locale, ct, changeset);
        public Task<IReadOnlyList<Incoming>> ReferencesAsync(Guid id, CancellationToken ct, Guid? changeset = null) => inner.ReferencesAsync(id, ct, changeset);
        public Task<IReadOnlyList<HistoryItem>> HistoryAsync(Guid id, CancellationToken ct) => inner.HistoryAsync(id, ct);
        public Task<FoundEntries> FindAsync(string text, string? type, string? after, CancellationToken ct) => _all.FindAsync(text, type, after, ct);
        public Task<IReadOnlyList<Operation>> OperationsAsync(CancellationToken ct) => _all.ListAsync(ct);
        public Task<Operation> OperationAsync(OperationCall call, CancellationToken ct) => _all.OperationAsync(call, ct);
        public Task<RecordDetail> ReadAsync(OperationCall call, CancellationToken ct) => Read is { } read ? Task.FromResult(read()) : _all.ReadAsync(call, ct);
        public Task<Review> CheckAsync(OperationCall call, CancellationToken ct) => _all.CheckAsync(call, ct);
        public Task<Outcome> RunAsync(Review review, string? typedName, CancellationToken ct, IProgress<string>? progress = null) => _all.RunAsync(review, typedName, ct, progress);
        public void Dispose() { }
    }

    private static async Task Step(Bed bed, Func<RecordDetail>? read = null)
    {
        await bed.Operations();
        bed.Ops.Enter(new Stepping(bed.Window.Workspace!, bed.Pace) { Read = read });
        await bed.Until(() => bed.Ops.All.Count > 0, "the operations");
    }

    private static void AskToPull(Bed bed) => bed.Window.Run("Pull content from another environment");

    [Fact]
    public Task A_pull_is_offered_in_every_place() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        foreach (var go in (Func<Task>[])[() => Task.CompletedTask, () => bed.Open("Jobs"), () => bed.Press(PhysicalKey.P, Bed.Alt)])
        {
            await go();
            var from = bed.Window.Place;
            AskToPull(bed);
            await bed.Until(() => bed.Window.Place == bed.Ops && bed.Ops.Work?.Operation.Name == Pull, "the form");
            await bed.Click(bed.Button("Back to the place before"));
            Assert.Same(from, bed.Window.Place);
        }
    });

    [Fact]
    public Task The_only_source_is_filled_in_and_goes_on_to_its_review() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        AskToPull(bed);
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        Assert.Equal((Pull, """{"source":"staging"}"""), (bed.Ops.Work!.Operation.Name, bed.Ops.Work.Draft.Json));
        Assert.Equal(0, Runs(bed));
    });

    [Fact]
    public Task Several_sources_are_choices_and_stay_so()
    {
        var pace = new HeldPace();
        return TestApp.Run(async bed =>
        {
            await bed.Operations();
            AskToPull(bed);
            await bed.Until(() => bed.Ops.Work?.Operation.Name == Pull, "the form");
            Assert.Null(bed.Ops.Work!.Draft.Get(["source"]));
            await bed.Click(bed.Button("source: archive"));
            Assert.Equal("archive", bed.Ops.Work.Draft.Get(["source"])!.Value.GetString());
            // The host is asked for the operation again when what it requires is another.
            await bed.Until(() => bed.Pace.Count("operation") > 0, "the operation");
            await bed.Rest(100);
            Assert.NotNull(bed.Find("source: production"));
        }, pace, environment: DemoEnvironments.Staging, environments: new DemoEnvironments(pace, 3000) { RestoredAt = null });
    }

    [Fact]
    public Task A_host_without_a_source_names_the_setting() => TestApp.Run(async bed =>
    {
        await bed.Operations();
        AskToPull(bed);
        await bed.Until(() => bed.Texts(bed.Window).Contains("Aronia:Sync:Sources", StringComparison.Ordinal), "the setting's name");
        Assert.NotEqual(Pull, bed.Ops.Work?.Operation.Name);
    }, environment: DemoEnvironments.Production);

    [Fact]
    public Task Sources_that_cannot_be_read_still_give_the_form() => TestApp.Run(async bed =>
    {
        await Step(bed, () => throw new DevToolsException(Failure.Refused, "Not for you."));
        AskToPull(bed);
        await bed.Until(() => bed.Ops.Work?.Operation.Name == Pull, "the form");
        Assert.Contains("Not for you.", bed.Texts(bed.Window));
    });

    [Fact]
    public Task A_pull_says_which_way_it_goes_and_how_far_it_is()
    {
        var pace = new HeldPace { Hold = { "run" } };
        return TestApp.Run(async bed =>
        {
            await Step(bed);
            await bed.Reviewed(Pull, """{"source":"staging"}""");
            Assert.Contains("Pull from staging into local", bed.Texts(bed.Ops.View));
            Assert.Contains("Only the first page was tried.", bed.Texts(bed.Ops.Review!));
            await bed.Rest(750);
            await bed.Click(bed.Ops.Review!.Agree);
            await bed.Until(() => pace.Held == 1, "the first step");
            Assert.Contains("Pull from staging into local", bed.Texts(bed.Ops.View));
            pace.Release("run");
            await bed.Until(() => bed.Texts(bed.Ops.View).Contains("Step 1: 22 changes written, 0 conflicts", StringComparison.Ordinal), "the first sentence");
            for (var step = 2; step <= 5; step++) { await bed.Until(() => pace.Held == 1, $"step {step}"); pace.Release("run"); }
            await bed.Until(() => bed.Ops.Outcome is not null, "the outcome");
            Assert.Equal("Done", bed.Ops.Outcome!.Heading);
            Assert.DoesNotContain("Pull from staging into local", bed.Texts(bed.Ops.View));
            Assert.Equal(5, Runs(bed));
            await bed.Form("changesets.create", Create);
            Assert.DoesNotContain("Pull from", bed.Texts(bed.Ops.View));
        }, pace);
    }

    [Fact]
    public Task Stop_ends_a_pull_after_the_step_that_is_on_its_way()
    {
        var pace = new HeldPace { Hold = { "run" } };
        return TestApp.Run(async bed =>
        {
            await Step(bed);
            await bed.Reviewed(Pull, """{"source":"staging","reset":true}""");
            await bed.Rest(750);
            await bed.Click(bed.Ops.Review!.Agree);
            await bed.Until(() => pace.Held == 1, "the first step");
            Assert.Null(bed.Find("Stop waiting"));
            // A double click only stops it.
            await bed.Click(bed.Button("Stop"), 10, 10, times: 2);
            Assert.NotNull(bed.Find("Stop waiting"));
            pace.Release("run");
            await bed.Until(() => bed.Ops.Outcome is not null, "the outcome");
            Assert.Equal("The pull isn't finished", bed.Ops.Outcome!.Heading);
            Assert.Contains("Stopped before the end. Pull again to go on.", bed.Ops.Outcome.Said);
            Assert.Equal(1, Runs(bed));
            // With reset still there, pulling again would start over.
            Assert.Equal("""{"source":"staging"}""", bed.Ops.Work!.Draft.Json);
        }, pace);
    }

    [Fact]
    public Task No_longer_waiting_for_a_step_leaves_it_to_be_asked_for()
    {
        var pace = new HeldPace { Hold = { "run" } };
        return TestApp.Run(async bed =>
        {
            await Step(bed);
            await bed.Reviewed(Pull, """{"source":"staging"}""");
            await bed.Rest(750);
            await bed.Click(bed.Ops.Review!.Agree);
            await bed.Until(() => pace.Held == 1, "the first step");
            await bed.Click(bed.Button("Stop"));
            await bed.Click(bed.Button("Stop waiting"));
            pace.Release("run");
            await bed.Until(() => bed.Ops.Outcome is not null, "the outcome");
            Assert.Equal("It may have been carried out", bed.Ops.Outcome!.Heading);
            Assert.NotNull(bed.Ops.Work!.Review);
        }, pace);
    }

    [Theory, InlineData("refused", "The pull stopped before the end", "2 steps were done. The source refused"), InlineData("needs-confirmation", "The pull isn't finished", "The content is in a changeset here. Check again to publish it.")]
    public Task A_pull_that_ends_early_never_says_that_nothing_changed(string source, string heading, string said) => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Open("Changesets");
        var before = bed.Pace.Count("listing");
        await Step(bed);
        await bed.Reviewed(Pull, $$"""{"source":"{{source}}","reset":true}""");
        await Agree(bed);
        Assert.Equal(heading, bed.Ops.Outcome!.Heading);
        Assert.Contains(said, bed.Ops.Outcome.Said);
        Assert.DoesNotContain("nothing was changed", bed.Texts(bed.Ops.View));
        Assert.DoesNotContain("reset", bed.Ops.Work!.Draft.Json);
        // Other places read again, because the steps before were done.
        await bed.Open("Changesets");
        await bed.Until(() => bed.Pace.Count("listing") > before, "the list to be read again");
    });

    [Fact]
    public Task A_step_without_an_answer_is_asked_for_and_the_pull_goes_on() => TestApp.Run(async bed =>
    {
        await Step(bed);
        await bed.Reviewed(Pull, """{"source":"lost-answer"}""");
        await Agree(bed);
        Assert.Equal("It may have been carried out", bed.Ops.Outcome!.Heading);
        Assert.Contains("2 steps were done.", bed.Ops.Outcome.Said);
        await bed.Rest(750);
        await bed.Click(bed.Ops.Outcome!.Again!);
        await bed.Until(() => bed.Ops.Outcome?.Heading == "Done", "the end");
        Assert.Equal(1, bed.Pace.Count("check"));
        Assert.Equal(6, Runs(bed));
    });

    [Fact]
    public Task A_pull_that_waits_for_approval_leads_to_the_page() => TestApp.Run(async bed =>
    {
        await Step(bed);
        await bed.Reviewed(Pull, """{"source":"production"}""");
        await Agree(bed);
        Assert.Equal("The pull isn't finished", bed.Ops.Outcome!.Heading);
        Assert.Contains("before someone approves it", bed.Ops.Outcome.Said);
        Assert.NotNull(bed.Find("Approve in admin"));
    }, environment: DemoEnvironments.Staging);

    [Fact]
    public Task Fetching_files_agrees_by_Enter_and_says_which_file_did_not_come() => TestApp.Run(async bed =>
    {
        await Step(bed);
        await bed.Reviewed(FetchFiles.Name, "{}");
        var review = bed.Texts(bed.Ops.Review!);
        Assert.Contains("Among the host's files. No entry is changed.", review);
        Assert.Contains("Only the first page is listed. 48 files are still at a source", review);
        await bed.Rest(750);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Ops.Outcome is not null, "the outcome");
        Assert.Equal("Not every file was fetched", bed.Ops.Outcome!.Heading);
        Assert.Contains("1 file couldn't be fetched", bed.Ops.Outcome.Said);
        Assert.Equal(3, Runs(bed));
        Assert.Equal("{}", bed.Ops.Work!.Draft.Json);
    });

    [Fact]
    public Task With_no_file_at_a_source_there_is_nothing_to_agree_to() => TestApp.Run(async bed =>
    {
        await Step(bed);
        await bed.Reviewed(FetchFiles.Name, "{}");
        Assert.Contains("No file is still at a source.", bed.Texts(bed.Ops.Review!));
        Assert.Equal(0, Runs(bed));
    }, environment: DemoEnvironments.Staging);

    [Fact]
    public Task No_key_adopts_a_database() => TestApp.Run(async bed =>
    {
        await Step(bed);
        await bed.Reviewed(Adopt.Name, "{}");
        await bed.Rest(750);
        await bed.Press(PhysicalKey.Enter);
        Assert.Contains("No key agrees to this.", bed.Texts(bed.Ops.Review!));
        Assert.Equal(0, Runs(bed));
    }, environment: DemoEnvironments.Staging);
}
