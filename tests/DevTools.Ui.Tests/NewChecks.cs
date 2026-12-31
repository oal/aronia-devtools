using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia.Input;
using Avalonia.VisualTree;
using Xunit;
using static Aronia.DevTools.Checks.EditChecks;

namespace Aronia.DevTools.Checks;

/// <summary>Making an entry, and giving one a language.</summary>
public class NewChecks
{
    internal static NewPage Form(Bed bed) => bed.Place.New ?? throw new Xunit.Sdk.XunitException("The form isn't open.");
    internal static ReviewedCall Call(Bed bed) => bed.Place.Reviewing;
    private static string? Field(Bed bed, string key) => bed.Drawer.Pane?.Detail?.Fields.FirstOrDefault(f => f.Key == key)?.Text;

    internal static async Task List(Bed bed, string query = "article")
    {
        await bed.Ready();
        Saves(bed).Surprises = false;
        await bed.Go(query);
        bed.Grid.Focus();
    }

    internal static async Task Agreed(Bed bed)
    {
        await bed.Until(() => Call(bed).Review is not null, "the review. The form says: " + bed.Place.New?.Said);
        await bed.Until(() => Call(bed).Review!.Agree is { Allowed: true, Opacity: 1 }, "the button");
    }

    internal static Task Made(Bed bed) => bed.Until(() => bed.Place.New is null && !bed.Place.Busy && bed.Drawer.Pane?.Detail is not null, "what was made. The page says: " + Call(bed).Outcome?.Heading);

    [Fact]
    public Task A_new_entry_with_the_keyboard_alone() => TestApp.Run(async bed =>
    {
        await List(bed);
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        // The first thing that is needed has the keyboard.
        await bed.Type("Lanterns along the quay");
        await bed.Press(PhysicalKey.Enter);
        Assert.True(Form(bed).Editor("kind")!.IsKeyboardFocusWithin);
        await bed.Press(PhysicalKey.Enter, Bed.Ctrl);
        await Agreed(bed);
        Assert.Contains("Create article", bed.Texts(Call(bed).Review!));
        Assert.Contains("DevTools edits", bed.Texts(Call(bed).Review!));
        Assert.False(bed.Window.Overlays.Open);
        await bed.Press(PhysicalKey.Enter);
        await Made(bed);
        Assert.Equal("Lanterns along the quay", bed.Drawer.Pane!.Detail!.Title);
        // What was left out has what the model says, and wasn't sent as null.
        Assert.Contains("Overview", Field(bed, "body"));
        // The drawer follows the list again as soon as that has the entry, which may be a moment later.
        await bed.Until(() => bed.Drawer.Heading == "Entry", "the entry in the list");
        Assert.Equal("Lanterns along the quay", bed.Place.Table!.Title(bed.Grid.SelectedEntry));
        Assert.StartsWith("Changeset: DevTools edits", bed.Find("Changeset: ") is { } tap ? Avalonia.Automation.AutomationProperties.GetName(tap) : "");
        // And it can be edited as any other.
        Assert.True(bed.Drawer.Pane.IsKeyboardFocusWithin);
    });

    [Fact]
    public Task What_is_missing_is_told_at_its_field_and_can_be_filled_in() => TestApp.Run(async bed =>
    {
        await List(bed);
        await bed.Click(bed.Button("New entry of this type"));
        await bed.Click(bed.Button("Review"));
        await Agreed(bed);
        Assert.Contains("The host warns of 1 thing", bed.Texts(Call(bed).Review!));
        await bed.Click(bed.Button("Change the input"));
        Assert.Equal("'heading' is required to publish", Form(bed).Note("heading"));
        Assert.True(Form(bed).Editor("heading")!.IsKeyboardFocusWithin);
        await bed.Type("Lanterns");
        Assert.Equal("", Form(bed).Note("heading"));
        await bed.Click(bed.Button("Review"));
        await Agreed(bed);
        Assert.DoesNotContain("The host warns", bed.Texts(Call(bed).Review!));
        await bed.Click(Call(bed).Review!.Agree);
        await Made(bed);
        Assert.Equal("Lanterns", Field(bed, "heading"));
        // Two checks of the entry and one of the changeset, which is made once.
        Assert.Equal(1, bed.Pace.Asked.Count(a => a == "run:changesets.create"));
    });

    [Fact]
    public Task An_error_of_the_host_stands_at_its_field() => TestApp.Run(async bed =>
    {
        await List(bed, "menu");
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await bed.Until(() => Form(bed).Said.Length > 0, "the refusal");
        Assert.Equal("Required to create the entry", Form(bed).Editor("key")!.Error);
        Assert.True(Form(bed).Editor("key")!.IsKeyboardFocusWithin);
        await bed.Type("side");
        Assert.Equal("", Form(bed).Editor("key")!.Error);
        // A place that is needed isn't sent without.
        await bed.Go("docPage");
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        var checks = bed.Pace.Count("check");
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        Assert.Equal("Choose a parent first.", Form(bed).Editor("parent")!.Error);
        Assert.Equal(checks, bed.Pace.Count("check"));
        await bed.Go("landingPage");
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        Assert.Equal("Choose a site first.", Form(bed).Editor("site")!.Error);
    });

    [Fact]
    public Task What_is_written_stays_until_it_is_made_or_thrown_away() => TestApp.Run(async bed =>
    {
        await List(bed);
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        await bed.Type("Lanterns");
        await bed.Press(PhysicalKey.Escape);
        Assert.Null(bed.Place.New);
        Assert.True(bed.Grid.IsFocused);
        await bed.Go("author");
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        Assert.Equal("New author", Form(bed).Title);
        await bed.Go("article");
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        Assert.Equal("Lanterns", Form(bed).Editor("heading")!.Text.Text);
        // A form that says nothing isn't asked about.
        Assert.Equal(["New article"], bed.Place.Editing.Written);
        bed.Window.Close();
        await bed.Until(() => bed.Window.Overlays.Open, "the question");
        Assert.True(bed.Window.IsVisible);
        await bed.Press(PhysicalKey.Escape);
        await bed.Click(bed.Button("Start over"));
        await bed.Click(bed.Button("Discard"));
        Assert.Empty(bed.Place.Editing.Written);
        Assert.True(Form(bed).Editor("heading")!.IsKeyboardFocusWithin);
        // An emptied text says nothing either.
        await bed.Type("a");
        await bed.Press(PhysicalKey.Backspace);
        Assert.Empty(bed.Place.Editing.Written);
    });

    [Fact]
    public Task One_that_the_query_leaves_out_stays_in_the_drawer() => TestApp.Run(async bed =>
    {
        await List(bed, "article status:published");
        var rows = bed.Place.Summary;
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        await bed.Type("Lanterns");
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await Agreed(bed);
        await bed.Press(PhysicalKey.Enter);
        await Made(bed);
        Assert.Equal("Lanterns", bed.Drawer.Pane!.Detail!.Title);
        Assert.Equal("New entry, which the query leaves out", bed.Drawer.Heading);
        Assert.Equal("article status:published", bed.Line.Text.Trim());
        // The next one goes into the same changeset, and the list has both.
        await bed.Go("article");
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        await bed.Type("Nets");
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await Agreed(bed);
        await bed.Press(PhysicalKey.Enter);
        await Made(bed);
        Assert.Equal("Nets", bed.Place.Table!.Title(bed.Grid.SelectedEntry));
        Assert.Equal(1, bed.Pace.Asked.Count(a => a == "run:changesets.create"));
        Assert.StartsWith("3,002 ", bed.Place.Summary);
    });

    /// <summary>Opens the first article that has English only.</summary>
    internal static async Task English(Bed bed, string query = "article locales:en has:publishedOn")
    {
        await List(bed, query);
        var table = bed.Place.Table!;
        var locales = table.Columns.First(c => c.Key == "locales");
        while (locales.Text(bed.Grid.SelectedEntry) != "en") { await bed.Press(PhysicalKey.ArrowDown); }
        await bed.Press(PhysicalKey.Space);
        await bed.Until(() => bed.Drawer.Pane?.Detail is not null, "the entry");
    }

    [Fact]
    public Task A_language_with_the_mouse_alone() => TestApp.Run(async bed =>
    {
        await English(bed);
        var before = bed.Drawer.Pane!.Detail!;
        await bed.Click(bed.Button("Add a language"));
        Assert.StartsWith("New language for ", Form(bed).Title);
        Assert.Equal("nb", Form(bed).Editor("locale")!.Text.Text);
        // Only what a language has of its own is there, with what stands in the other one.
        Assert.Null(Form(bed).Editor("kind"));
        await bed.Until(() => bed.Texts(Form(bed)).Contains("en: " + before.Title), "the text to translate");
        await bed.Click(Form(bed).Editor("heading")!.First!);
        await bed.Type("Lykter langs kaien");
        await bed.Click(bed.Button("Review"));
        await Agreed(bed);
        await bed.Click(Call(bed).Review!.Agree);
        await Made(bed);
        var now = bed.Drawer.Pane!.Detail!;
        Assert.Equal((before.Id, "nb", "Lykter langs kaien"), (now.Id, now.Locale, now.Title));
        Assert.Equal(["en", "nb"], now.Locales);
        Assert.Equal("Entry, in nb", bed.Drawer.Heading);
        Assert.Null(bed.Find("Add a language"));
        // The other language is as it was.
        Assert.StartsWith(before.Title!, bed.Place.Table!.Title(bed.Grid.SelectedEntry));
        Assert.Equal(before.Id, bed.Place.Table.Id(bed.Grid.SelectedEntry));
    });

    private static int Added(Bed bed) => bed.Pace.Asked.Count(a => a.StartsWith("run:changesets.addEntry", StringComparison.Ordinal));

    [Fact]
    public Task An_entry_that_only_the_shared_draft_has_comes_along() => TestApp.Run(async bed =>
    {
        await English(bed, "article status:draft locales:en");
        await bed.Click(bed.Button("Add a language"));
        Form(bed).Editor("heading")!.Enter();
        await bed.Type("Lykter langs kaien");
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await Agreed(bed);
        Assert.Equal(1, Added(bed));
        await bed.Press(PhysicalKey.Enter);
        await Made(bed);
        Assert.Equal(("nb", "Lykter langs kaien"), (bed.Drawer.Pane!.Detail!.Locale, bed.Drawer.Pane.Detail.Title));
        Assert.Equal(["en", "nb"], bed.Drawer.Pane.Detail.Locales);
    });

    [Fact]
    public Task Elsewhere_the_person_adds_that_entry() => TestApp.Run(async bed =>
    {
        await English(bed, "article status:draft locales:en");
        var (view, table) = (Sets(bed).View(Last(bed).Id), bed.Place.Table!);
        while (table.Columns.First(c => c.Key == "locales").Text(bed.Grid.SelectedEntry) != "en" || !OnlyShared()) { await bed.Press(PhysicalKey.ArrowDown); }
        bool OnlyShared() { var (type, row) = ((DemoWorkspace)bed.Window.Workspace!).Content.Find(table.Id(bed.Grid.SelectedEntry)); return view.FromSharedDraft(type, row); }
        await Read(bed);
        await bed.Click(bed.Button("Add a language"));
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await bed.Until(() => Card(bed)?.Chosen is not null, "the card");
        await Agree(bed);
        await bed.Until(() => bed.Find("Add it and review") is not null, "the offer. The form says: " + bed.Place.New?.Said);
        Assert.Equal(0, Added(bed));
        await bed.Click(bed.Button("Add it and review"));
        await Agreed(bed);
        Assert.Equal(1, Added(bed));
    }, environment: DemoEnvironments.Staging);

    [Fact]
    public Task A_language_can_start_as_a_copy() => TestApp.Run(async bed =>
    {
        await English(bed);
        var before = bed.Drawer.Pane!.Detail!;
        await bed.Click(bed.Button("Add a language"));
        await bed.Click(bed.Button("start with: a copy of en"));
        Assert.Contains("copied from en", bed.Texts(Form(bed)));
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await Agreed(bed);
        await bed.Press(PhysicalKey.Enter);
        await Made(bed);
        Assert.Equal(("nb", before.Title), (bed.Drawer.Pane!.Detail!.Locale, bed.Drawer.Pane.Detail.Title));
    });

    [Fact]
    public Task A_check_can_be_stopped_and_a_lost_answer_asked_for() => TestApp.Run(async bed =>
    {
        await List(bed);
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        await bed.Type("Lanterns");
        bed.Pace.Hold.Add("check:entries.create");
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await bed.Until(() => bed.Pace.Held == 1, "the check");
        await bed.Press(PhysicalKey.Escape);
        Assert.Equal("Stopped. Nothing was changed.", Form(bed).Said);
        bed.Pace.Hold.Clear();
        bed.Pace.Release();
        // The answer about the entry is lost.
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await Agreed(bed);
        bed.Pace.Throw["run:entries.create"] = new InvalidOperationException("The connection closed.");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Call(bed).Outcome is not null, "the outcome");
        bed.Pace.Throw.Clear();
        await bed.Press(PhysicalKey.Escape);
        Assert.Contains("had no answer", bed.Texts(Form(bed)));
        // Another form waits for it.
        await bed.Press(PhysicalKey.Escape);
        await bed.Go("author");
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        Assert.Equal("New article", Form(bed).Title);
        await bed.Click(bed.Button("Ask again"));
        await Made(bed);
        Assert.Equal("Lanterns", bed.Drawer.Pane!.Detail!.Title);
    });

    [Fact]
    public Task The_answer_about_the_changeset_can_be_lost_too() => TestApp.Run(async bed =>
    {
        await List(bed);
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        await bed.Type("Lanterns");
        bed.Pace.Throw["run:changesets.create"] = new DevToolsException(Failure.Unreachable, "No answer.");
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await bed.Until(() => Form(bed).Said.Length > 0, "the failure");
        bed.Pace.Throw.Clear();
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await Agreed(bed);
        Assert.Equal(1, bed.Pace.Asked.Count(a => a == "check:changesets.create"));
        Assert.Equal(1, ((DemoWorkspace)bed.Window.Workspace!).Changesets.List().Items.Count(c => c is { Mine: true, Title: EditTarget.NewTitle }));
    });

    [Fact]
    public Task On_production_the_review_asks_for_the_name_too() => TestApp.Run(async bed =>
    {
        await List(bed);
        Last(bed);
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        await bed.Type("Lanterns");
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await bed.Until(() => Card(bed)?.Chosen is not null, "the card");
        await bed.Type("production");
        await Agree(bed);
        await bed.Until(() => Call(bed).Review?.Name_ is not null, "the review");
        Call(bed).Review!.Name_!.Focus();
        await bed.Type("production");
        await Agreed(bed);
        // No key does it here.
        await bed.Press(PhysicalKey.Enter);
        Assert.Equal(0, bed.Pace.Asked.Count(a => a == "run:entries.create"));
        await bed.Click(Call(bed).Review!.Agree);
        await Made(bed);
        Assert.Equal("Lanterns", bed.Drawer.Pane!.Detail!.Title);
        Assert.Equal("Lanterns", bed.Place.Table!.Title(bed.Grid.SelectedEntry));
    }, environment: DemoEnvironments.Production);
}
