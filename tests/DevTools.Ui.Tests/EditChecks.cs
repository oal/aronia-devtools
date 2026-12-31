using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>Editing in the drawer, as a person does it: with the keyboard alone, and with the mouse alone.</summary>
public class EditChecks
{
    internal static EntryPane Pane(Bed bed) => bed.Drawer.Pane!;
    internal static DemoSaves Saves(Bed bed) => ((DemoWorkspace)bed.Window.Workspace!).Saves;
    internal static DemoChangesets Sets(Bed bed) => ((DemoWorkspace)bed.Window.Workspace!).Changesets;
    internal static Task Read(Bed bed) => bed.Until(() => bed.Drawer.Pane?.Detail is { } d && d.Id == bed.Drawer.Current?.Id, "the entry");
    internal static FieldRow Row(Bed bed, string key) => Pane(bed).Rows.OfType<FieldRow>().First(r => r.Key == key);
    internal static string Shown(Bed bed, string key) => bed.Texts(Row(bed, key));
    internal static string Bar(Bed bed) => Pane(bed).Bar.IsVisible ? bed.Texts(Pane(bed).Bar) : "";
    internal static string? Value(Bed bed, string key) => Pane(bed).Detail!.Fields.First(f => f.Key == key).Raw;

    /// <summary>Opens the first published article that nothing goes wrong with, or what a query gives.</summary>
    internal static async Task Open(Bed bed, string query = "article status:published")
    {
        await bed.Ready();
        Saves(bed).Surprises = false;
        if (query.Length > 0) { await bed.Go(query); }
        bed.Grid.Focus();
        if (!bed.Place.DrawerOpen) { await bed.Press(PhysicalKey.Space); }
        await Read(bed);
    }

    internal static async Task Edit(Bed bed, string key)
    {
        Pane(bed).EnterField(key);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Pane(bed).Editor?.Text.Field.Key == key, $"the editor of {key}");
    }

    internal static AgreeCard? Card(Bed bed) => bed.Window.Overlays.GetVisualDescendants().OfType<AgreeCard>().FirstOrDefault();
    /// <summary>Agrees on the card, which takes no click in the first moment.</summary>
    internal static async Task Agree(Bed bed) { await bed.Until(() => Card(bed)?.Agree.Allowed == true, "the button"); await bed.Click(Card(bed)!.Agree); }

    /// <summary>Makes an open changeset the one that was used here last.</summary>
    internal static ChangesetChoice Last(Bed bed)
    {
        var last = Sets(bed).List().Items.First(c => c.State == "open");
        bed.Window.Settings.Host(bed.Window.Workspace!.Environment.Url).Changeset = last.Id.ToString();
        return last;
    }

    internal static async Task Over(Bed bed, string text) { await bed.Press(PhysicalKey.A, Bed.Ctrl); await bed.Type(text); }
    internal static Task Saved(Bed bed) => bed.Until(() => Bar(bed).StartsWith("Saved in"), "the save. The bar says: " + Bar(bed));

    /// <summary>Saves over a value that a colleague saves at the same time.</summary>
    internal static async Task Meet(Bed bed, string key, string theirs)
    {
        // The changeset has to be there for a colleague to write in it.
        var set = bed.Window.Changesets.Current?.Id ?? Sets(bed).Make().Id;
        Sets(bed).View(set).Save(Pane(bed).Detail!.Id, key, theirs);
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await bed.Until(() => bed.Find("Keep theirs") is not null, "the conflict. The bar says: " + Bar(bed));
    }

    [Fact]
    public Task With_the_keyboard_alone() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        Saves(bed).Surprises = false;
        await bed.Go("article status:published");
        bed.Grid.Focus();
        await bed.Press(PhysicalKey.Enter);
        await Read(bed);
        await bed.Press(PhysicalKey.Enter);
        Assert.Equal("heading", Pane(bed).FocusedField);
        await bed.Press(PhysicalKey.Enter);
        Assert.Equal("heading", Pane(bed).Editor?.Text.Field.Key);
        await Over(bed, "Written here");
        Assert.Contains("Not saved: heading", Bar(bed));
        Assert.Equal(0, bed.Pace.Count("save"));
        var (tables, lists) = (bed.Pace.Count("table"), bed.Pace.Count("refresh"));
        await bed.Press(PhysicalKey.Enter);
        await Saved(bed);

        // No card and no question, and the header has the changeset that was made.
        Assert.False(bed.Window.Overlays.Open);
        Assert.Equal(EditTarget.NewTitle, bed.Window.Changesets.CurrentName);
        Assert.Equal($"Saved in {EditTarget.NewTitle}.\nUndo", Bar(bed));
        Assert.Equal("\"Written here\"", Value(bed, "heading"));
        Assert.Null(Pane(bed).Editor);
        await bed.Answered();
        Assert.Equal("heading", Pane(bed).FocusedField);
        // The first save goes over to the changeset's own list. The next one reads no list.
        Assert.Equal(tables + 1, bed.Pace.Count("table"));

        await bed.Press(PhysicalKey.Enter);
        await Over(bed, "Written again");
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await bed.Until(() => Value(bed, "heading") == "\"Written again\"", "the second save");
        Assert.Equal((tables + 1, lists), (bed.Pace.Count("table"), bed.Pace.Count("refresh")));
        var table = bed.Place.Table!;
        Assert.Equal("Written again", table.Title(table.RowOf(Pane(bed).Detail!.Id)!.Value));

        // Undo is the next stop after the fields, and leaves the entry as it was before.
        bed.Button("Undo").Focus(NavigationMethod.Tab);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Bar(bed).Contains("are back"), "the undo");
        Assert.Equal("\"Written here\"", Value(bed, "heading"));
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Bar(bed).Contains("again."), "the redo");
        Assert.Equal("\"Written again\"", Value(bed, "heading"));
    });

    [Fact]
    public Task With_the_mouse_alone() => TestApp.Run(async bed =>
    {
        await Open(bed);
        var row = Row(bed, "heading");
        await bed.Click(row, 170, 12);
        Assert.Equal("heading", Pane(bed).Editor?.Text.Field.Key);
        await Over(bed, "From the mouse");
        await bed.Click(bed.Button("Save in "));
        await Saved(bed);
        Assert.Equal("\"From the mouse\"", Value(bed, "heading"));
        await bed.Answered();
        // Text can still be selected without the editor opening.
        await bed.Drag(Row(bed, "heading"), new(130, 12), new(210, 12));
        Assert.Null(Pane(bed).Editor);
        // A reference in a field is followed, and beside it the field is edited.
        var link = Row(bed, "author").GetVisualDescendants().OfType<Tap>().First();
        await bed.Click(link);
        Assert.Equal(2, bed.Drawer.Trail.Count);
        await bed.Click(bed.Button("Undo"));
    });

    [Fact]
    public Task Nothing_is_sent_by_leaving_a_field_and_the_text_stays() => TestApp.Run(async bed =>
    {
        await Open(bed);
        var first = Pane(bed).Detail!.Id;
        await Edit(bed, "heading");
        await Over(bed, "Half a");
        await bed.Press(PhysicalKey.Escape);
        Assert.Null(Pane(bed).Editor);
        Assert.Equal("heading", Pane(bed).FocusedField);
        Assert.Contains("Not saved\nDiscard\nHalf a", Shown(bed, "heading"));
        await bed.Press(PhysicalKey.Escape);
        Assert.True(bed.Grid.IsFocused);
        await bed.Press(PhysicalKey.ArrowDown);
        await Read(bed);
        Assert.Equal("", Bar(bed));
        Assert.NotNull(bed.Find("1 entry not saved"));
        await bed.Press(PhysicalKey.ArrowUp);
        await Read(bed);
        Assert.Contains("Half a", Shown(bed, "heading"));
        await bed.Press(PhysicalKey.ArrowDown, times: 5);
        await bed.Click(bed.Button("1 entry not saved"));
        await Read(bed);
        Assert.Equal(first, Pane(bed).Detail!.Id);
        await Edit(bed, "heading");
        Assert.Equal("Half a", Pane(bed).Editor!.Text.Text);
        Assert.Equal(0, bed.Pace.Count("save"));
        await bed.Click(bed.Button("Discard"));
        Assert.Null(bed.Find("1 entry not saved"));
        Assert.Equal("", Bar(bed));
    });

    [Fact]
    public Task F2_edits_the_field_of_the_selected_column() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Go("article status:published");
        bed.Grid.Focus();
        await bed.Press(PhysicalKey.ArrowRight, times: 2);
        var key = bed.Grid.SelectedColumn!.Key;
        await bed.Press(PhysicalKey.F2);
        await bed.Until(() => bed.Drawer.Pane?.Editor?.Text.Field.Key == key, "the editor of " + key);
        await bed.Press(PhysicalKey.Escape, times: 2);
        await bed.Press(PhysicalKey.End);
        await bed.Press(PhysicalKey.F2);
        Assert.Contains("isn't a field that can be edited", bed.Window.Message);
    });

    [Fact]
    public Task A_conflict_shows_all_three_and_the_person_chooses() => TestApp.Run(async bed =>
    {
        await Open(bed);
        await Edit(bed, "heading");
        await Over(bed, "Mine");
        await Meet(bed, "heading", "\"Theirs\"");
        Assert.Matches("When you opened it\n.+\nNow\nTheirs\nYours\nMine\n", Shown(bed, "heading") + "\n");
        // One more Enter makes no choice.
        Assert.Equal("heading", Pane(bed).FocusedField);
        await bed.Press(PhysicalKey.Enter);
        Assert.NotNull(bed.Find("Keep theirs"));
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Press(PhysicalKey.Enter);
        Assert.Equal(("\"Theirs\"", ""), (Value(bed, "heading"), Bar(bed)));

        await Edit(bed, "heading");
        Assert.Equal("Theirs", Pane(bed).Editor!.Text.Text);
        await Over(bed, "Mine");
        await Meet(bed, "heading", "\"Theirs again\"");
        await bed.Click(bed.Button("Edit mine"));
        await bed.Until(() => Pane(bed).Editor is not null, "the editor");
        Assert.Equal("Mine", Pane(bed).Editor!.Text.Text);
        Assert.Equal("\"Theirs again\"", Value(bed, "heading"));

        await Meet(bed, "heading", "\"Theirs a third time\"");
        await bed.Click(bed.Button("Use mine"));
        await Saved(bed);
        Assert.Equal("\"Mine\"", Value(bed, "heading"));
        // An edit of another field doesn't stand in the way.
        await Edit(bed, "heading");
        await Over(bed, "Mine too");
        Sets(bed).View(bed.Window.Changesets.Current!.Id).Save(Pane(bed).Detail!.Id, "words", "7");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Value(bed, "heading") == "\"Mine too\"", "the save");
        Assert.Equal("7", Value(bed, "words"));
    });

    [Fact]
    public Task A_lost_answer_is_asked_for_again() => TestApp.Run(async bed =>
    {
        await Open(bed);
        foreach (var arrived in (bool[])[true, false])
        {
            Saves(bed).LoseNext = arrived;
            await Edit(bed, "heading");
            await Over(bed, $"Lost {arrived}");
            await bed.Press(PhysicalKey.Enter);
            await bed.Until(() => bed.Find("Ask again") is not null, "the lost answer");
            Assert.Contains("may have been saved", Bar(bed));
            Assert.NotNull(bed.Find("1 entry not saved"));
            // The text is still there, and nothing else is sent before the answer is known.
            Assert.Equal($"Lost {arrived}", Pane(bed).Editor?.Text.Text);
            await bed.Press(PhysicalKey.Enter);
            Assert.Contains("Ask again first", Bar(bed));
            await bed.Click(bed.Button("Ask again"));
            await Saved(bed);
            Assert.Equal($"\"Lost {arrived}\"", Value(bed, "heading"));
            await bed.Answered();
        }
    });

    [Fact]
    public Task A_refusal_stands_at_its_field_until_the_text_changes() => TestApp.Run(async bed =>
    {
        await Open(bed);
        await Edit(bed, "words");
        await Over(bed, "many");
        await bed.Press(PhysicalKey.Enter);
        Assert.Equal(0, bed.Pace.Count("save"));
        Assert.Contains("Nothing was saved", Bar(bed));
        Assert.NotEqual("", Pane(bed).Editor!.Error);
        await Over(bed, "12");
        Assert.Equal("", Pane(bed).Editor!.Error);
        Saves(bed).RefuseNext = new(Failure.Refused, "The host refused the values.") { Errors = [new("/set/words", "Must be at least 100.")] };
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Bar(bed).Contains("refused"), "the refusal");
        Assert.Equal("Must be at least 100.", Pane(bed).Editor!.Error);
        await bed.Press(PhysicalKey.Escape);
        Assert.Contains("Must be at least 100.", Shown(bed, "words"));
        await Edit(bed, "words");
        await Over(bed, "120");
        await bed.Press(PhysicalKey.Enter);
        await Saved(bed);
        Assert.Equal("120", Value(bed, "words"));
    });

    [Theory]
    [InlineData("address", "new-town", "\"new-town\"", false), InlineData("opensAt", "10:15:00", "\"10:15:00\"", false), InlineData("launchedAt", "2027-01-02T03:04:05Z", "\"2027-01-02T03:04:05Z\"", false)]
    [InlineData("price", "19.90", "\"19.90\"", false), InlineData("place", "{\"lat\":60,\"lng\":5}", "{\"lat\":60,\"lng\":5}", true)]
    [InlineData("welcome", "{\"type\":\"doc\",\"content\":[]}", "{\"type\":\"doc\",\"content\":[]}", true)]
    public Task Each_kind_of_text_is_saved_as_what_it_is(string key, string typed, string json, bool ctrl) => TestApp.Run(async bed =>
    {
        await Open(bed, "siteSettings");
        await Edit(bed, key);
        await Over(bed, typed);
        Assert.Equal("", Pane(bed).Editor!.Error);
        if (ctrl) { await bed.Press(PhysicalKey.S, Bed.Ctrl); } else { await bed.Press(PhysicalKey.Enter); }
        await Saved(bed);
        Assert.Equal(json, Value(bed, key));
        await bed.Answered();
        // Null is another choice than an empty text.
        await Edit(bed, key);
        await bed.Click(bed.Button($"Set {key} to null"));
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await bed.Until(() => Value(bed, key) == "null", "null");
    });

    [Fact]
    public Task Lists_choices_and_references_with_keys() => TestApp.Run(async bed =>
    {
        await Open(bed, "siteSettings");
        await Edit(bed, "keywords");
        await Over(bed, "quay");
        await bed.Click(bed.Button("Move keywords 1 down"));
        await bed.Click(bed.Button("Remove keywords 3"));
        await bed.Click(bed.Button("Add an item"));
        await bed.Type("boats");
        await bed.Press(PhysicalKey.Enter);
        await Saved(bed);
        Assert.Equal("""["library","quay","boats"]""", Value(bed, "keywords"));

        await Open(bed, "landingPage showInMenu:false");
        await Edit(bed, "showInMenu");
        await bed.Press(PhysicalKey.ArrowRight);
        await bed.Press(PhysicalKey.Space);
        Assert.Contains("Not saved: showInMenu", Bar(bed));
        await bed.Press(PhysicalKey.Enter);
        await Saved(bed);
        Assert.Equal("true", Value(bed, "showInMenu"));

        await Open(bed, "article status:published has:author");
        await Edit(bed, "kind");
        await bed.Press(PhysicalKey.Enter);
        await bed.Type("interv");
        await bed.Press(PhysicalKey.Enter);
        Assert.False(bed.Window.Overlays.Open);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Value(bed, "kind") == "\"interview\"", "the choice");
        await bed.Answered();

        var before = Value(bed, "author");
        await Edit(bed, "author");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Window.Overlays.Open, "the picker");
        await bed.Type("Priya");
        await bed.Until(() => bed.Texts(bed.Window.Overlays).Contains("Priya N"), "the authors");
        Assert.DoesNotContain("article", bed.Texts(bed.Window.Overlays));
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => !bed.Window.Overlays.Open, "the choice");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Value(bed, "author") != before && Pane(bed).Editor is null, "the author");
        Assert.StartsWith("Priya", Pane(bed).Detail!.Fields.First(f => f.Key == "author").Refs[0].Title);
    });

    [Fact]
    public Task Markdown_is_saved_as_a_document_and_its_notes_are_seen_first() => TestApp.Run(async bed =>
    {
        await Open(bed, "article status:published has:body");
        await Edit(bed, "body");
        Assert.False(Pane(bed).Editor!.Text.AsJson);
        await Over(bed, "Some **bold** words\n\n<div>raw</div>");
        Assert.Contains("HTML", Assert.Single(Pane(bed).Editor!.Notes));
        Assert.Contains("HTML", Bar(bed));
        // Enter is a new line here.
        await bed.Press(PhysicalKey.Enter);
        Assert.NotNull(Pane(bed).Editor);
        await Over(bed, "Some **bold** words");
        Assert.Empty(Pane(bed).Editor!.Notes);
        Assert.DoesNotContain("HTML", Bar(bed));
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await Saved(bed);
        Assert.Contains("\"type\":\"doc\"", Value(bed, "body"));
        Assert.Equal("Some **bold** words", Pane(bed).Detail!.Fields.First(f => f.Key == "body").Markdown?.Text?.Trim());
    });

    [Fact]
    public Task What_cannot_be_edited_says_why() => TestApp.Run(async bed =>
    {
        await Open(bed, "siteSettings");
        foreach (var (key, why) in ((string, string)[])[("entries", "computed"), ("legal", "characters")])
        {
            Pane(bed).EnterField(key);
            await bed.Press(PhysicalKey.Enter);
            Assert.Null(Pane(bed).Editor);
            Assert.Contains(why, Shown(bed, key), StringComparison.OrdinalIgnoreCase);
        }
        await Edit(bed, "welcome");
        Assert.True(Pane(bed).Editor!.Text.AsJson);
        Assert.Contains("edited as JSON", Shown(bed, "welcome"));
    });

    [Fact]
    public Task An_editor_survives_a_refresh_and_what_it_began_from() => TestApp.Run(async bed =>
    {
        await Open(bed);
        await Edit(bed, "heading");
        await Over(bed, "Mine");
        await bed.Press(PhysicalKey.Enter);
        await Saved(bed);
        await bed.Answered();
        await Edit(bed, "heading");
        await bed.Press(PhysicalKey.End);
        await bed.Type(" and more");
        var editor = Pane(bed).Editor;
        Sets(bed).View(bed.Window.Changesets.Current!.Id).Save(Pane(bed).Detail!.Id, "heading", "\"Theirs\"");
        await bed.Press(PhysicalKey.F5);
        await bed.Until(() => Value(bed, "heading") == "\"Theirs\"", "the refresh");
        Assert.Same(editor, Pane(bed).Editor);
        Assert.True(editor!.IsKeyboardFocusWithin);
        await bed.Type("!");
        Assert.Equal("Mine and more!", editor.Text.Text);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Find("Keep theirs") is not null, "the conflict");
    });

    [Fact]
    public Task Two_fields_are_saved_in_one_call() => TestApp.Run(async bed =>
    {
        await Open(bed);
        await Edit(bed, "heading");
        await Over(bed, "One");
        await Edit(bed, "words");
        Assert.Contains("Not saved\nDiscard\nOne", Shown(bed, "heading"));
        await Over(bed, "900");
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await Saved(bed);
        Assert.Equal((1, "\"One\"", "900"), (bed.Pace.Count("save"), Value(bed, "heading"), Value(bed, "words")));
    });

    [Fact]
    public Task Text_that_is_typed_while_a_save_is_on_its_way_stays() => TestApp.Run(async bed =>
    {
        await Open(bed);
        await Edit(bed, "heading");
        await Over(bed, "First");
        bed.Pace.Hold.Add("save");
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await bed.Until(() => bed.Pace.Held > 0, "the save");
        Assert.Contains("Saving in", Bar(bed));
        await bed.Type(" and second");
        bed.Pace.Hold.Clear();
        bed.Pace.Release();
        await bed.Until(() => Value(bed, "heading") == "\"First\"", "the save");
        await bed.Until(() => Pane(bed).Edit is { Saving: false }, "the end");
        Assert.Equal("First and second", Pane(bed).Edit!.Texts["heading"].Text);
        Assert.Contains("Not saved", Bar(bed) + Shown(bed, "heading"));
    });

    [Fact]
    public Task Leaving_asks_and_all_three_answers_hold() => TestApp.Run(async bed =>
    {
        await Open(bed);
        await Edit(bed, "heading");
        await Over(bed, "Kept");
        bed.Window.Close();
        await bed.Settle();
        Assert.Contains("This isn't saved", bed.Texts(bed.Window.Overlays));
        await bed.Press(PhysicalKey.Escape);
        Assert.True(bed.Window.IsVisible);
        Assert.Equal("Kept", Pane(bed).Edit!.Texts["heading"].Text);

        // Another changeset, and staying.
        bed.Window.Changesets.Use(Sets(bed).List().Items[0]);
        await bed.Answered();
        bed.Window.Changesets.LeaveAsked();
        await bed.Until(() => bed.Find("Stay") is not null, "the question");
        await bed.Click(bed.Button("Stay"));
        Assert.NotNull(bed.Window.Changesets.Current);

        // The same host again keeps it without a question, and another host asks.
        bed.Window.Open(bed.Window.Workspace!.Environment);
        await bed.Until(() => bed.Window.Workspace is not null && !bed.Place.Busy, "the same host");
        Assert.NotNull(bed.Find("1 entry not saved"));
        bed.Window.Open(new("staging", DemoEnvironments.Staging, null, true));
        // The drawer behind the card has a Save and a Discard of its own, and a click there means to stay.
        Tap? Discard() => bed.Window.Overlays.GetVisualDescendants().OfType<Tap>().FirstOrDefault(t => Avalonia.Automation.AutomationProperties.GetName(t) == "Discard");
        await bed.Until(() => Discard() is not null, "the question");
        await bed.Click(Discard()!);
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "staging", "the other host");
        Assert.Null(bed.Find("1 entry not saved"));
    });

    [Fact]
    public Task Leaving_can_save_and_then_goes_on() => TestApp.Run(async bed =>
    {
        await Open(bed);
        var (workspace, id) = (bed.Window.Workspace!, Pane(bed).Detail!.Id);
        await Edit(bed, "heading");
        await Over(bed, "Saved on the way out");
        bed.Window.Open(new("staging", DemoEnvironments.Staging, null, true));
        await bed.Until(() => bed.Window.Overlays.Open, "the question");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "staging", "the other host");
        var made = ((DemoWorkspace)workspace).Changesets.List().Items.Single(c => c.Title == EditTarget.NewTitle);
        Assert.True(((DemoWorkspace)workspace).Changesets.View(made.Id).Has(id, "heading", out var json));
        Assert.Equal("\"Saved on the way out\"", json);
    });

    [Fact]
    public Task A_save_without_an_answer_holds_the_window_too() => TestApp.Run(async bed =>
    {
        await Open(bed);
        Saves(bed).LoseNext = true;
        await Edit(bed, "heading");
        await Over(bed, "Lost");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Find("Ask again") is not null, "the lost answer");
        bed.Window.Close();
        await bed.Settle();
        Assert.Contains("It isn't known whether the last save arrived", bed.Texts(bed.Window.Overlays));
        bed.Button("Save in").Run();
        await bed.Until(() => !bed.Window.IsVisible, "the window to close");
    });

    [Fact]
    public Task Production_asks_once_for_the_changeset_and_its_name() => TestApp.Run(async bed =>
    {
        await Open(bed);
        Last(bed);
        Pane(bed).EnterField("heading");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Card(bed) is { Chosen: not null }, "the card");
        var card = Card(bed)!;
        await bed.Rest(800);
        await bed.Click(card.Agree);
        Assert.Contains("Type production first", card.Why);
        // The next click must not be the second one of a double click.
        await bed.Rest(600);
        card.EnvironmentName!.Focus();
        await bed.Type("production");
        await bed.Until(() => card.Agree.Allowed, "the button");
        await bed.Press(PhysicalKey.Enter);
        Assert.NotNull(Card(bed));
        await Agree(bed);
        // The card goes, and the field that was meant is open.
        await bed.Until(() => Card(bed) is null && Pane(bed).Editor?.Text.Field.Key == "heading", "the editor");
        Assert.Equal(card.Chosen!.Id, bed.Window.Changesets.Current?.Id);
        await Over(bed, "On production");
        await bed.Press(PhysicalKey.Enter);
        await Saved(bed);
        await Edit(bed, "words");
        Assert.Null(Card(bed));
        await Over(bed, "300");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Value(bed, "words") == "300", "the second save");
        Assert.Equal(0, bed.Pace.Count("run"));
    }, environment: DemoEnvironments.Production);

    [Fact]
    public Task Elsewhere_a_new_changeset_is_made_and_an_entry_added_with_one_click() => TestApp.Run(async bed =>
    {
        await Open(bed, "article status:draft");
        Last(bed);
        Pane(bed).EnterField("heading", edit: true);
        await bed.Until(() => Card(bed) is { Chosen: not null }, "the card");
        await bed.Click(bed.Button("Choose another"));
        await bed.Press(PhysicalKey.Enter);
        var card = Card(bed)!;
        Assert.Null(card.Chosen);
        Assert.True(card.NewTitle.IsFocused);
        await bed.Type("Spring campaign");
        await Agree(bed);
        await bed.Until(() => Card(bed) is null, "the changeset");
        await bed.Until(() => bed.Window.Changesets.CurrentName == "Spring campaign", "the header");
        await bed.Answered();
        // One of them is only in the shared draft.
        var table = bed.Place.Table!;
        var row = Enumerable.Range(0, table.Count).First(r => table.FromSharedDraft(r));
        await bed.Go($"article id:{table.Id(row)}");
        await bed.Until(() => Pane(bed).Detail?.FromSharedDraft == true, "the entry");
        Pane(bed).EnterField("heading", edit: true);
        await bed.Until(() => bed.Find("Add to Spring campaign") is not null, "the way in");
        await bed.Click(bed.Button("Add to Spring campaign"));
        await bed.Until(() => Pane(bed).Detail is { FromSharedDraft: false }, "the entry in it");
        await Edit(bed, "heading");
        await Over(bed, "In the campaign");
        await bed.Press(PhysicalKey.Enter);
        await Saved(bed);
        Assert.Equal("\"In the campaign\"", Value(bed, "heading"));
    }, environment: DemoEnvironments.Staging);

    [Fact]
    public Task A_changeset_that_ends_keeps_the_text_and_asks_for_another() => TestApp.Run(async bed =>
    {
        await Open(bed);
        Last(bed);
        Pane(bed).EnterField("heading", edit: true);
        await bed.Until(() => Card(bed) is { Chosen: not null }, "the card");
        var first = Card(bed)!.Chosen!;
        await Agree(bed);
        await bed.Until(() => Pane(bed).Editor is not null, "the editor");
        await Over(bed, "Late");
        Sets(bed).Since[first.Id] = "published";
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Card(bed) is not null, "the card again");
        Assert.Contains("Your text is still here", bed.Texts(Card(bed)!));
        await bed.Until(() => bed.Texts(Card(bed)!).Contains("is made when you agree"), "a new one");
        await Agree(bed);
        await Saved(bed);
        Assert.Equal("\"Late\"", Value(bed, "heading"));
    }, environment: DemoEnvironments.Staging);

    [Fact]
    public Task A_language_that_the_entry_lacks_is_added_first() => TestApp.Run(async bed =>
    {
        await Open(bed, "article locales:en");
        await bed.Click(bed.Button("Locale"));
        await bed.Press(PhysicalKey.ArrowDown, times: 2);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Place.Table?.Locale == "nb" && !bed.Place.Busy, "the other language");
        bed.Grid.Focus();
        await bed.Until(() => Pane(bed).Detail?.Locale == "nb", "the entry");
        Pane(bed).EnterField("heading", edit: true);
        await bed.Until(() => bed.Find("Add nb") is not null, "the offer");
        Assert.Null(Pane(bed).Editor);
    });

    [Fact]
    public async Task Nothing_that_is_typed_reaches_the_settings()
    {
        var file = Path.Combine(Directory.CreateTempSubdirectory().FullName, "settings.json");
        await TestApp.Run(async bed =>
        {
            await Open(bed);
            await Edit(bed, "heading");
            await Over(bed, "A private sentence");
            await bed.Press(PhysicalKey.Enter);
            await Saved(bed);
            Assert.DoesNotContain("private sentence", bed.Window.Message);
            await Edit(bed, "words");
            await Over(bed, "424242");
            await bed.Press(PhysicalKey.Escape);
            bed.Window.Settings.Flush();
        }, settings: Settings.Load(file));
        var kept = await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken);
        Assert.Contains("article", kept);
        Assert.DoesNotContain("private sentence", kept);
        Assert.DoesNotContain("424242", kept);
    }

    /// <summary>A text box lays its whole text out for each key. What the editor does beside that must not be felt.</summary>
    [Fact]
    public Task Typing_in_a_long_text_takes_little_more_than_the_text_box_itself() => TestApp.Run(async bed =>
    {
        const int length = 60_000;
        var text = string.Concat(Enumerable.Repeat("The harbour library is **open** until two, and later on Fridays.\n\n", length / 66));
        await Open(bed, "article status:published has:body");
        await Edit(bed, "body");
        var editor = await Key((TextBox)Pane(bed).Editor!.First!);
        var plain = new TextBox { AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Width = 330, MaxHeight = 360 };
        bed.Window.Overlays.Show(plain);
        Assert.InRange(editor, 0, 2 * await Key(plain) + 40);

        async Task<double> Key(TextBox box)
        {
            (box.Text, box.CaretIndex) = (text, length / 2);
            box.Focus();
            await bed.Settle();
            var times = new List<double>();
            for (var i = 0; i < 7; i++)
            {
                var from = System.Diagnostics.Stopwatch.GetTimestamp();
                bed.Window.KeyTextInput("a");
                times.Add(System.Diagnostics.Stopwatch.GetElapsedTime(from).TotalMilliseconds);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            }
            return times.Order().ElementAt(3);
        }
    });
}
