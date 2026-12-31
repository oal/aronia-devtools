using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Xunit;
using static Aronia.DevTools.Checks.EditChecks;

namespace Aronia.DevTools.Checks;

/// <summary>Files, from choosing one to the entry that has it, and files that a host gives. The made-up host reads them from the disk, and sends nothing.</summary>
public sealed class UploadChecks : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("devtools-files-").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    internal static string Picture(string folder, string name, int salt = 0)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0d, 0x0a, 0x1a, 0x0a, (byte)salt, .. new byte[48_000]]);
        return path;
    }
    private string Picture(string name, int salt = 0) => Picture(_folder, name, salt);

    internal static async Task Review(Bed bed, string path)
    {
        await bed.Ready();
        bed.Window.PickFile = () => Task.FromResult<string?>(path);
        await bed.Click(bed.Button("Upload a file"));
        await bed.Until(() => bed.Ops.Review is not null, "the review");
    }

    internal static async Task Send(Bed bed) { await bed.Rest(750); await bed.Click(bed.Ops.Review!.Agree); }
    internal static string Page(Bed bed) => bed.Texts(bed.Ops.View);
    /// <summary>The form of the new entry is open, and has the file.</summary>
    internal static Task Filled(Bed bed) => bed.Until(() => bed.Window.Place == bed.Place && bed.Place.New?.Editor("blob")?.Text.Text is not null, "the form of the entry");
    private static string InForm(Bed bed) => bed.Texts(NewChecks.Form(bed).Editor("blob")!);
    private static string Said(Bed bed) => bed.Texts(bed.Window);
    private static int Sent(Bed bed) => bed.Pace.Count("upload");

    [Fact]
    public Task A_picture_becomes_a_new_entry() => TestApp.Run(async bed =>
    {
        await Review(bed, Picture("quay.png"));
        var page = Page(bed);
        foreach (var told in (string[])["quay.png", "48 kB", "image/png", "not yet", "local", "after a day", "No entry has it before you put it in one."]) { Assert.Contains(told, page); }
        // Neither the folder nor a dry run is spoken of as something that was sent.
        Assert.DoesNotContain(_folder, page);
        Assert.DoesNotContain("The input that is sent", page);
        Assert.Equal((0, 0), (Sent(bed), bed.Pace.Count("check")));
        await Send(bed);
        await Filled(bed);
        Assert.Contains("quay.png", InForm(bed));
        Assert.Equal(4, Sent(bed));
        // What is left to fill in has the keyboard, and the entry is made as any other.
        Assert.True(NewChecks.Form(bed).Editor("alt")!.IsKeyboardFocusWithin);
        await bed.Type("The quay at dusk");
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await NewChecks.Agreed(bed);
        await bed.Press(PhysicalKey.Enter);
        await NewChecks.Made(bed);
        Assert.Equal(("image", "The quay at dusk"), (bed.Drawer.Pane!.Detail!.Type, bed.Drawer.Pane.Detail.Title));
        Assert.Contains("quay.png", Value(bed, "blob"));
    });

    [Fact]
    public Task A_file_that_is_there_is_used_without_sending_it() => TestApp.Run(async bed =>
    {
        await Review(bed, Picture("known.png"));
        Assert.Contains("already there, as an-older-name.png", Page(bed));
        Assert.False(bed.Ops.Review!.Agree.IsVisible);
        await bed.Click(bed.Button("New Image"));
        await Filled(bed);
        Assert.Contains("an-older-name.png", InForm(bed));
        Assert.Equal(0, Sent(bed));
    });

    [Fact]
    public Task New_for_a_type_with_a_file_asks_for_it_in_the_form() => TestApp.Run(async bed =>
    {
        await NewChecks.List(bed, "image");
        bed.Window.PickFile = () => Task.FromResult<string?>(Picture("quay.png"));
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        Assert.Contains("No file yet", InForm(bed));
        // The file comes first, and Enter chooses it.
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        Assert.Contains("The file goes into its form", Page(bed));
        await Send(bed);
        await Filled(bed);
        Assert.Contains("quay.png is chosen. Fill in the rest.", Said(bed));
        Assert.True(NewChecks.Form(bed).Editor("alt")!.IsKeyboardFocusWithin);
        await bed.Type("The quay at dusk");
        // Another file takes its place, and what was written stays.
        bed.Window.PickFile = () => Task.FromResult<string?>(Picture("known.png", 1));
        await bed.Click(bed.Button("blob: Replace file"));
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        await bed.Click(bed.Button("Use this file"));
        await Filled(bed);
        Assert.Contains("an-older-name.png", InForm(bed));
        Assert.Equal("The quay at dusk", NewChecks.Form(bed).Editor("alt")!.Text.Text);
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await NewChecks.Agreed(bed);
        await bed.Click(bed.Place.Reviewing.Review!.Agree);
        await NewChecks.Made(bed);
        Assert.Contains("an-older-name.png", Value(bed, "blob"));
        Assert.Equal("The quay at dusk", bed.Place.Table!.Title(bed.Grid.SelectedEntry));
    });

    [Fact]
    public Task A_file_never_changes_a_form_that_was_begun_with_another() => TestApp.Run(async bed =>
    {
        await Review(bed, Picture("one.png"));
        await Send(bed);
        await Filled(bed);
        await bed.Type("The first");
        await Review(bed, Picture("two.png", 2));
        await Send(bed);
        await bed.Until(() => NewChecks.Form(bed).Said.Contains("begun with one.png"), "the question");
        Assert.Contains("one.png", InForm(bed));
        await bed.Click(bed.Button("Use two.png here"));
        Assert.Contains("two.png", InForm(bed));
        Assert.Equal("The first", NewChecks.Form(bed).Editor("alt")!.Text.Text);

        await Review(bed, Picture("three.png", 3));
        await Send(bed);
        await bed.Until(() => NewChecks.Form(bed).Said.Contains("begun with two.png"), "the question");
        await bed.Click(bed.Button("Start over with three.png"));
        Assert.Contains("three.png", InForm(bed));
        Assert.Null(NewChecks.Form(bed).Editor("alt")!.Text.Text);

        // A form without a file takes it, with what is written there.
        await bed.Click(bed.Button("Start over"));
        NewChecks.Form(bed).Editor("alt")!.Text.Text = "Written first";
        await bed.Press(PhysicalKey.Escape);
        await Review(bed, Picture("four.png", 4));
        await Send(bed);
        await Filled(bed);
        Assert.Contains("four.png is in the form that you had begun", Said(bed));
        Assert.Equal("Written first", NewChecks.Form(bed).Editor("alt")!.Text.Text);
    });

    [Fact]
    public Task A_form_gets_its_file_wherever_the_person_has_gone() => TestApp.Run(async bed =>
    {
        await NewChecks.List(bed, "image");
        bed.Window.PickFile = () => Task.FromResult<string?>(Picture("late.png"));
        bed.Pace.Hold.Add("upload:late.png:3");
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        await Send(bed);
        await bed.Until(() => bed.Pace.Held == 1, "the sending");
        await bed.Press(PhysicalKey.ArrowLeft, Bed.Alt);
        await bed.Press(PhysicalKey.Escape);
        await bed.Go("article");
        bed.Pace.Hold.Clear();
        bed.Pace.Release();
        await bed.Until(() => Said(bed).Contains("\"New\" in the list of image opens its form"), "the word");
        Assert.Null(bed.Place.New);
        await bed.Go("image");
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        Assert.Contains("late.png", InForm(bed));
    });

    [Fact]
    public Task The_same_file_again_is_known() => TestApp.Run(async bed =>
    {
        var path = Picture("again.png");
        await Review(bed, path);
        await Send(bed);
        await Filled(bed);
        await Review(bed, path);
        Assert.Contains("already there", Page(bed));
    });

    [Theory]
    [InlineData("refused.png", "at most 25 MB"), InlineData("breaks.png", "The host has kept nothing")]
    public Task A_failure_says_what_the_host_has(string name, string why) => TestApp.Run(async bed =>
    {
        await Review(bed, Picture(name));
        await Send(bed);
        await bed.Until(() => bed.Ops.Outcome is not null, "the outcome");
        Assert.Contains($"{name} wasn't uploaded", Page(bed));
        Assert.Contains(why, Page(bed));
        await bed.Click(bed.Button("Check again"));
        await bed.Until(() => bed.Ops.Review is not null, "another review");
    });

    [Fact]
    public Task A_lost_answer_is_never_done_and_is_asked_for() => TestApp.Run(async bed =>
    {
        await Review(bed, Picture("lost.png"));
        await Send(bed);
        await bed.Until(() => bed.Ops.Outcome?.Again is not null, "the way to ask");
        Assert.DoesNotContain("is uploaded", Page(bed));
        var sent = Sent(bed);
        await bed.Rest(750);
        await bed.Click(bed.Ops.Outcome!.Again!);
        await Filled(bed);
        Assert.Equal(sent, Sent(bed));
    });

    [Fact]
    public Task Stop_goes_back_to_the_review_which_still_holds() => TestApp.Run(async bed =>
    {
        bed.Pace.Hold.Add("upload:stop.png:3");
        await Review(bed, Picture("stop.png"));
        await Send(bed);
        await bed.Until(() => Page(bed).Contains("24 kB of 48 kB is sent"), "the progress");
        await bed.Click(bed.Button("Stop"));
        bed.Pace.Hold.Clear();
        bed.Pace.Release();
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        Assert.Contains("the host has kept nothing", Said(bed));
        await Send(bed);
        await Filled(bed);
    });

    [Fact]
    public Task A_file_that_changed_isnt_the_reviewed_one() => TestApp.Run(async bed =>
    {
        var path = Picture("changes.png");
        await Review(bed, path);
        Picture("changes.png", 1);
        await Send(bed);
        await bed.Until(() => bed.Ops.Outcome is not null, "the outcome");
        Assert.Contains("The file has changed since it was checked", Page(bed));
        Assert.DoesNotContain("is uploaded", Page(bed));
    });

    [Fact]
    public Task A_dropped_file_is_checked_and_a_folder_is_a_project() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        var file = await bed.Window.StorageProvider.TryGetFileFromPathAsync(new Uri(Picture("dropped.png")));
        bed.Window.Drop(file, more: true);
        await bed.Settle();
        Assert.Contains("one file or folder at a time", Said(bed));
        Assert.NotEqual(bed.Ops, bed.Window.Place);
        bed.Window.Drop(file);
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        Assert.Contains("dropped.png", Page(bed));
        Assert.Equal(0, Sent(bed));
    });

    [Theory]
    [InlineData("empty.png"), InlineData("missing.png"), InlineData("folder")]
    public Task What_cant_be_sent_is_told_in_the_form(string name) => TestApp.Run(async bed =>
    {
        var path = Path.Combine(_folder, name);
        if (name == "empty.png") { File.WriteAllBytes(path, []); }
        if (name == "folder") { Directory.CreateDirectory(path); }
        await bed.Ready();
        bed.Window.Upload(path);
        await bed.Until(() => bed.Ops.Work is { Stage: Stage.Input, Problem: not null }, "the problem");
        Assert.DoesNotContain(_folder, bed.Ops.Work!.Problem!.Message);
        Assert.Equal(0, Sent(bed));
    });

    [Fact]
    public Task Replace_file_is_a_draft_that_is_saved_as_any_other() => TestApp.Run(async bed =>
    {
        await Open(bed, "image status:published");
        var id = Pane(bed).Detail!.Id;
        bed.Window.PickFile = () => Task.FromResult<string?>(Picture("new-quay.png"));
        await Edit(bed, "blob");
        Assert.Contains(".jpg", Shown(bed, "blob"));
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        Assert.Contains("To replace the file of", Page(bed));
        await Send(bed);
        await bed.Until(() => bed.Window.Place == bed.Place && Pane(bed).Editor?.Text.IsChanged == true, "the entry");
        Assert.Equal(id, Pane(bed).Detail!.Id);
        Assert.Contains("new-quay.png", Shown(bed, "blob"));
        Assert.Contains("Not saved: blob", Bar(bed));
        Assert.DoesNotContain("new-quay.png", Value(bed, "blob"));
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await Saved(bed);
        Assert.Contains("new-quay.png", Value(bed, "blob"));
    });

    [Fact]
    public Task A_known_file_replaces_too_and_another_kind_doesnt() => TestApp.Run(async bed =>
    {
        var text = Path.Combine(_folder, "notes.txt");
        File.WriteAllText(text, "Not a picture");
        await Open(bed, "image status:published");
        bed.Window.PickFile = () => Task.FromResult<string?>(text);
        await Edit(bed, "blob");
        await bed.Click(bed.Button("blob: Replace file"));
        await bed.Until(() => bed.Ops.Work?.Problem is not null, "the problem");
        Assert.Contains("takes an image", bed.Ops.Work!.Problem!.Message);
        // The field still waits for its file.
        bed.Window.Upload(Picture("known.png"), bed.Ops.Work.Use);
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        await bed.Click(bed.Button("Use this file"));
        await bed.Until(() => bed.Window.Place == bed.Place, "the entry");
        await bed.Until(() => Shown(bed, "blob").Contains("an-older-name.png"), "the file");
        Assert.Equal(0, Sent(bed));
    });

    [Fact]
    public Task Save_as_asks_where_and_leaves_what_nobody_agreed_to_replace() => TestApp.Run(async bed =>
    {
        const string Input = """{"sha256":"abcd"}""";
        string? to = null, offered = null;
        await bed.Ready();
        bed.Window.PickSave = name => { offered = name; return Task.FromResult(to); };
        await bed.Form("uploads.file", Input);
        // Opening it doesn't fetch anything by itself.
        Assert.Equal(0, bed.Pace.Count("file"));
        await bed.Click(bed.Button("Save as"));
        await bed.Until(() => offered is not null && bed.Ops.Work!.Stage == Stage.Input, "the question");
        Assert.Equal("picture.png", offered);
        Assert.Empty(Directory.GetFiles(_folder));

        to = Path.Combine(_folder, "mine.png");
        bed.Pace.Hold.Add("file:save");
        await bed.Click(bed.Button("Save as"));
        await bed.Until(() => bed.Pace.Held == 1, "the saving");
        // Somebody puts a file there after the person was asked.
        File.WriteAllText(to, "Mine");
        bed.Pace.Hold.Clear();
        bed.Pace.Release();
        await bed.Until(() => bed.Ops.Work!.Problem is not null, "the refusal");
        Assert.Equal("Mine", File.ReadAllText(to));
        Assert.Single(Directory.GetFiles(_folder));

        await bed.Click(bed.Button("Save as"));
        await bed.Until(() => bed.Ops.Outcome is not null, "the outcome");
        Assert.Contains("mine.png is saved", Page(bed));
        Assert.DoesNotContain(_folder, Page(bed));
        Assert.Equal(0x89, File.ReadAllBytes(to)[0]);
        Assert.Single(Directory.GetFiles(_folder));
    });

    [Fact]
    public Task Stopping_a_save_leaves_nothing() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        bed.Window.PickSave = _ => Task.FromResult<string?>(Path.Combine(_folder, "half.png"));
        await bed.Form("uploads.file", """{"sha256":"abcd"}""");
        bed.Pace.Hold.Add("file:save");
        await bed.Click(bed.Button("Save as"));
        await bed.Until(() => bed.Pace.Held == 1, "the saving");
        await bed.Click(bed.Button("Stop"));
        bed.Pace.Release();
        await bed.Until(() => bed.Ops.Work!.Stage == Stage.Input, "the form");
        Assert.Empty(Directory.GetFiles(_folder));
    });

    private static string Sha(string path) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public Task The_file_that_is_there_already_changes_nothing() => TestApp.Run(async bed =>
    {
        await Open(bed, "image status:published");
        var path = Picture("known.png");
        await Edit(bed, "blob");
        Pane(bed).Editor!.Text.Text = "{\"sha256\":\"" + Sha(path) + "\",\"name\":\"mine.png\",\"focalPoint\":{\"x\":0.2,\"y\":0.3}}";
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await Saved(bed);
        bed.Window.PickFile = () => Task.FromResult<string?>(path);
        await Edit(bed, "blob");
        await bed.Click(bed.Button("blob: Replace file"));
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        await bed.Click(bed.Button("Use this file"));
        await bed.Until(() => bed.Window.Place == bed.Place, "the entry");
        // Its name and what is in focus are kept, and there is nothing to save.
        Assert.False(Pane(bed).Editor?.Text.IsChanged ?? false);
        Assert.Contains("focalPoint", Value(bed, "blob"));
        Assert.Contains("has this file already", Said(bed));
        Assert.DoesNotContain("Not saved", Bar(bed));

        // What is written about it and not saved yet is kept too.
        Pane(bed).Editor!.Text.Text = Pane(bed).Editor!.Text.Text!.Replace("0.2", "0.9");
        await bed.Click(bed.Button("blob: Replace file"));
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        await bed.Click(bed.Button("Use this file"));
        await bed.Until(() => bed.Window.Place == bed.Place, "the entry");
        Assert.Contains("0.9", Pane(bed).Editor!.Text.Text);
        Assert.True(Pane(bed).Editor!.Text.IsChanged);
    });

    [Fact]
    public Task A_file_for_an_entry_comes_to_it_through_whatever_was_chosen_meanwhile() => TestApp.Run(async bed =>
    {
        await Open(bed, "image status:published");
        var (id, title) = (Pane(bed).Detail!.Id, Pane(bed).Detail!.Title!);
        bed.Window.PickFile = () => Task.FromResult<string?>(Picture("late.png"));
        await Edit(bed, "blob");
        bed.Pace.Hold.Add("upload:late.png:3");
        await bed.Click(bed.Button("blob: Replace file"));
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        await Send(bed);
        await bed.Until(() => bed.Pace.Held == 1, "the sending");
        // The person goes on: another entry, another changeset, and the drawer closed.
        await bed.Press(PhysicalKey.ArrowLeft, Bed.Alt);
        await bed.Until(() => bed.Window.Place == bed.Place, "the content");
        bed.Window.Changesets.Use(Sets(bed).List().Items[0]);
        await bed.Answered();
        bed.Grid.Select(3);
        await bed.Until(() => Pane(bed).Detail?.Id == bed.Drawer.Current?.Id && Pane(bed).Detail!.Id != id, "another entry");
        var other = Pane(bed).Detail!.Id;
        bed.Pace.Hold.Clear();
        bed.Pace.Release();
        await bed.Until(() => bed.Find("1 entry not saved") is not null, "the draft");
        Assert.Equal(other, Pane(bed).Detail!.Id);
        Assert.DoesNotContain("late.png", Shown(bed, "blob"));
        Assert.Null(Pane(bed).Edit);
        await bed.Click(bed.Find("1 entry not saved")!);
        await bed.Until(() => Pane(bed).Detail?.Id == id, "the entry");
        Assert.Equal(title, Pane(bed).Detail!.Title);
        Assert.Contains("late.png", Shown(bed, "blob"));
        Assert.DoesNotContain("late.png", Value(bed, "blob"));
    });

    [Fact]
    public Task Another_environment_never_gets_the_file_or_the_draft() => TestApp.Run(async bed =>
    {
        await Open(bed, "image status:published");
        bed.Window.PickFile = () => Task.FromResult<string?>(Picture("late.png"));
        await Edit(bed, "blob");
        bed.Pace.Hold.Add("upload:late.png:3");
        await bed.Click(bed.Button("blob: Replace file"));
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        await Send(bed);
        await bed.Until(() => bed.Pace.Held == 1, "the sending");
        bed.Window.Open(Staging);
        await Asked(bed, "late.png");
        await bed.Click(bed.Button("Stop the upload"));
        // A stop that takes long doesn't hold the window.
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "staging", "the other host");
        bed.Pace.Hold.Clear();
        bed.Pace.Release();
        await bed.Settle(10);
        Assert.Null(bed.Find("1 entry not saved"));
        Assert.DoesNotContain("late.png is", Said(bed));
        Assert.Equal(3, Sent(bed));
    });

    [Fact]
    public Task A_dropped_file_goes_to_the_field_that_waits_for_one() => TestApp.Run(async bed =>
    {
        await Open(bed, "image status:published");
        var asked = new TaskCompletionSource<string?>();
        bed.Window.PickFile = () => asked.Task;
        await Edit(bed, "blob");
        await bed.Click(bed.Button("blob: Replace file"));
        async Task Drop(string path) => bed.Window.Drop(await bed.Window.StorageProvider.TryGetFileFromPathAsync(new Uri(path)));

        // While the system's dialog is open. What is chosen there afterwards is late.
        await Drop(Picture("dropped.png"));
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        Assert.Contains("To replace the file of", Page(bed));
        asked.SetResult(Picture("chosen.png", 1));
        await bed.Settle(10);
        Assert.Contains("dropped.png", Page(bed));

        // While a file that was chosen is shown, and after one that didn't fit.
        var text = Path.Combine(_folder, "notes.txt");
        File.WriteAllText(text, "Not a picture");
        await Drop(text);
        await bed.Until(() => bed.Ops.Work?.Problem is not null, "the problem");
        Assert.Contains("takes an image", bed.Ops.Work!.Problem!.Message);
        await Drop(Picture("better.png", 2));
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        await Send(bed);
        await bed.Until(() => bed.Window.Place == bed.Place && Shown(bed, "blob").Contains("better.png"), "the entry");

        // Nothing waits any more.
        await Drop(Picture("other.png", 3));
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        Assert.DoesNotContain("To replace the file of", Page(bed));
    });

    [Fact]
    public Task A_drop_somewhere_else_isnt_for_a_field_that_was_left() => TestApp.Run(async bed =>
    {
        await Open(bed, "image status:published");
        bed.Window.PickFile = () => Task.FromResult<string?>(Picture("first.png"));
        await Edit(bed, "blob");
        await bed.Click(bed.Button("blob: Replace file"));
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        await bed.Press(PhysicalKey.Digit1, Bed.Alt);
        bed.Window.Drop(await bed.Window.StorageProvider.TryGetFileFromPathAsync(new Uri(Picture("second.png", 1))));
        await bed.Until(() => bed.Window.Place == bed.Ops && bed.Ops.Review is not null && Page(bed).Contains("second.png"), "the review");
        Assert.DoesNotContain("To replace the file of", Page(bed));
    });

    // Leaving while a file is sent.

    private static readonly EnvironmentRef Staging = new("staging", DemoEnvironments.Staging, null, true);

    /// <summary>Holds a file in the middle of its sending.</summary>
    private async Task Sending(Bed bed, string name)
    {
        bed.Pace.Hold.Add($"upload:{name}:3");
        await Review(bed, Picture(name));
        await Send(bed);
        await bed.Until(() => bed.Pace.Held == 1, "the sending");
    }
    private static void Release(Bed bed) { bed.Pace.Hold.Clear(); bed.Pace.Release(); }
    private static Task Asked(Bed bed, string name) => bed.Until(() => bed.Texts(bed.Window.Overlays).Contains($"{name} is still being sent to local"), "the question");

    [Theory, InlineData(true), InlineData(false)]
    public Task Staying_leaves_the_upload_alone(bool closes) => TestApp.Run(async bed =>
    {
        await Sending(bed, "stays.png");
        if (closes) { bed.Window.Close(); } else { bed.Window.Open(Staging); }
        await Asked(bed, "stays.png");
        await bed.Press(PhysicalKey.Escape);
        Assert.False(bed.Window.Overlays.Open);
        // Asked again, and answered with the button.
        if (closes) { bed.Window.Close(); } else { bed.Window.Open(Staging); }
        await Asked(bed, "stays.png");
        await bed.Click(bed.Button("Stay"));
        Assert.True(bed.Window.IsVisible);
        Assert.Equal("local", bed.Window.Workspace!.Environment.Name);
        Release(bed);
        await bed.Until(() => bed.Ops.Work?.Operation.Name == "entries.create", "the form of the entry");
    });

    [Fact]
    public Task Stopping_the_upload_closes_the_window() => TestApp.Run(async bed =>
    {
        await Sending(bed, "stops.png");
        bed.Window.Close();
        await Asked(bed, "stops.png");
        await bed.Click(bed.Button("Stop the upload"));
        Release(bed);
        await bed.Until(() => !bed.Window.IsVisible, "the end");
        Assert.Equal(3, Sent(bed));
    });

    [Fact]
    public Task Waiting_goes_on_when_the_file_is_there() => TestApp.Run(async bed =>
    {
        await Sending(bed, "waits.png");
        bed.Window.Close();
        await Asked(bed, "waits.png");
        Assert.Contains("24 kB of 48 kB is sent", bed.Texts(bed.Window.Overlays));
        await bed.Click(bed.Button("Wait"));
        await bed.Settle(10);
        Assert.True(bed.Window.IsVisible);
        Release(bed);
        await bed.Until(() => !bed.Window.IsVisible, "the end");
        Assert.Equal(4, Sent(bed));
    });

    [Fact]
    public Task Waiting_for_what_fails_stays_and_shows_it() => TestApp.Run(async bed =>
    {
        await Sending(bed, "refused.png");
        await bed.Press(PhysicalKey.Digit1, Bed.Alt);
        bed.Window.Open(Staging);
        await Asked(bed, "refused.png");
        await bed.Click(bed.Button("Wait"));
        Release(bed);
        await bed.Until(() => bed.Window.Place == bed.Ops && bed.Ops.Outcome is not null, "the outcome");
        Assert.Contains("refused.png wasn't uploaded", Page(bed));
        Assert.False(bed.Window.Overlays.Open);
        Assert.Equal("local", bed.Window.Workspace!.Environment.Name);
    });

    [Fact]
    public Task A_question_without_an_answer_doesnt_close_the_window() => TestApp.Run(async bed =>
    {
        await Sending(bed, "quick.png");
        bed.Window.Close();
        await Asked(bed, "quick.png");
        Release(bed);
        await bed.Until(() => bed.Ops.Outcome is not null && !bed.Window.Overlays.Open, "the outcome");
        Assert.True(bed.Window.IsVisible);
        Assert.Contains("quick.png is uploaded", Page(bed));
    });

    [Fact]
    public Task A_file_that_came_for_a_field_is_asked_about_as_text() => TestApp.Run(async bed =>
    {
        await Open(bed, "image status:published");
        bed.Window.PickFile = () => Task.FromResult<string?>(Picture("field.png"));
        await Edit(bed, "blob");
        bed.Pace.Hold.Add("upload:field.png:3");
        await bed.Click(bed.Button("blob: Replace file"));
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        await Send(bed);
        await bed.Until(() => bed.Pace.Held == 1, "the sending");
        bed.Window.Close();
        await Asked(bed, "field.png");
        await bed.Click(bed.Button("Wait"));
        Release(bed);
        await bed.Until(() => bed.Texts(bed.Window.Overlays).Contains("This isn't saved"), "the question about the text. It shows: " + bed.Window.Message);
        Assert.True(bed.Window.IsVisible);
        // The window closes on the press, so there is none to let the mouse go in.
        bed.Window.Overlays.GetVisualDescendants().OfType<Tap>().First(t => Avalonia.Automation.AutomationProperties.GetName(t) == "Discard").Run();
        await bed.Until(() => !bed.Window.IsVisible, "the end");
    });

    [Fact]
    public Task Another_environment_says_what_became_of_the_file() => TestApp.Run(async bed =>
    {
        await Sending(bed, "leaves.png");
        bed.Window.Open(Staging);
        await Asked(bed, "leaves.png");
        await bed.Click(bed.Button("Stop the upload"));
        Release(bed);
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "staging", "the other host");
        Assert.Contains("leaves.png wasn't sent to its end, so local has kept nothing of it.", Said(bed));
        Assert.DoesNotContain("may have been carried out", Said(bed));
    });

    /// <summary>A host that ends the sign-in leaves no room for a question.</summary>
    [Theory, InlineData("ended.png", "wasn't sent to its end, so local has kept nothing of it."), InlineData("ended-lost.png", "may be uploaded to local.")]
    public Task Being_signed_out_says_what_became_of_the_file(string name, string said) => TestApp.Run(async bed =>
    {
        // The second one is stopped where its first answer was lost.
        if (name.Contains("lost"))
        {
            await Review(bed, Picture(name));
            await Send(bed);
            await bed.Until(() => bed.Ops.Outcome?.Again is not null, "the way to ask");
            bed.Pace.Hold.Add($"file:{name}");
            await bed.Rest(750);
            await bed.Click(bed.Ops.Outcome!.Again!);
            await bed.Until(() => bed.Pace.Held == 1, "the asking");
        }
        else { await Sending(bed, name); }
        bed.Window.SignedOut(new DevToolsException(Failure.NotSignedIn, "The host asks who you are."));
        Assert.DoesNotContain("may have been carried out", Said(bed));
        Release(bed);
        await bed.Until(() => Said(bed).Contains($"{name} {said}"), "the word. It says: " + bed.Window.Message);
    });

    [Fact]
    public Task What_is_dropped_at_a_bad_time_does_no_harm() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        async Task<IStorageFile?> At(string path) => await bed.Window.StorageProvider.TryGetFileFromPathAsync(new Uri(path));
        var (one, two) = (await At(Picture("one.png")), await At(Picture("two.png", 2)));
        // A text or an address isn't a file.
        bed.Window.Drop(null);
        Assert.Contains("Drop a file here", Said(bed));
        await bed.Press(PhysicalKey.P, Bed.Ctrl);
        Assert.True(bed.Window.Overlays.Open);
        bed.Window.Drop(one);
        await bed.Settle();
        Assert.True(bed.Window.Overlays.Open);
        Assert.NotEqual(bed.Ops, bed.Window.Place);
        await bed.Press(PhysicalKey.Escape);

        bed.Pace.Hold.Add("upload:one.png:3");
        bed.Window.Drop(one);
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        await Send(bed);
        await bed.Until(() => bed.Pace.Held == 1, "the sending");
        bed.Window.Drop(two);
        await bed.Until(() => Said(bed).Contains("Another file is still being sent"), "the word");
        bed.Pace.Hold.Clear();
        bed.Pace.Release();
        await Filled(bed);
        Assert.Contains("one.png", InForm(bed));
        Assert.DoesNotContain("two.png", string.Join('\n', bed.Pace.Asked));

        var link = Path.Combine(_folder, "link.png");
        File.CreateSymbolicLink(link, Path.Combine(_folder, "two.png"));
        bed.Window.Drop(await At(link));
        await bed.Until(() => bed.Ops.Work is { Problem: not null, Operation.Name: "uploads.create" }, "the refusal");
        Assert.Contains("a link", bed.Ops.Work!.Problem!.Message);
    });

    /// <summary>Windows has names with half a surrogate pair, which JSON can't hold.</summary>
    [Fact]
    public Task A_name_that_isnt_text_is_told_in_the_form() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Operations();
        await bed.Ops.UploadAsync(Path.Combine(_folder, "a\uD800b.png"));
        Assert.Equal(0, Sent(bed));
        Assert.NotNull(bed.Ops.Work!.Problem);
    });

    [Theory]
    [InlineData(1280, 800), InlineData(720, 620)]
    public Task A_long_and_odd_name_leaves_the_buttons_in_reach(int width, int height) => TestApp.Run(async bed =>
    {
        await Review(bed, Picture(new string('W', 240) + ".png"));
        var agree = bed.Ops.Review!.Agree;
        var at = agree.TranslatePoint(new(0, 0), bed.Window)!.Value;
        Assert.InRange(at.X, 0, width - agree.Bounds.Width);
        Assert.InRange(at.Y, 0, height - agree.Bounds.Height);
        await Send(bed);
        await Filled(bed);
        // No text is wider than the window.
        foreach (var text in bed.Window.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().Where(t => t.IsEffectivelyVisible && t.Text?.Contains("WWWWWWWW") == true))
        {
            Assert.True(text.Bounds.Width <= width, text.Text);
        }
    }, size: (width, height));

    [Fact]
    public async Task The_path_isnt_kept_in_settings()
    {
        var kept = Path.Combine(_folder, "settings.json");
        await TestApp.Run(async bed =>
        {
            await Review(bed, Picture("secret-plan.png"));
            await Send(bed);
            await Filled(bed);
        }, settings: Settings.Load(kept));
        foreach (var file in Directory.GetFiles(_folder, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".png", StringComparison.Ordinal))) { Assert.DoesNotContain("secret-plan", File.ReadAllText(file)); }
    }
}
