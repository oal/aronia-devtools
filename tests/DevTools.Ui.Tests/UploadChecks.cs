using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia.Input;
using Avalonia.Platform.Storage;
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
        await bed.Until(() => bed.Ops.Work?.Operation.Name == "entries.create", "the form of the entry");
        var json = bed.Ops.Work!.Draft.Json;
        Assert.Contains("\"image\"", json);
        Assert.Contains("\"blob\"", json);
        Assert.Contains("\"quay.png\"", json);
        Assert.Equal(4, Sent(bed));
    });

    [Fact]
    public Task A_file_that_is_there_is_used_without_sending_it() => TestApp.Run(async bed =>
    {
        await Review(bed, Picture("known.png"));
        Assert.Contains("already there, as an-older-name.png", Page(bed));
        Assert.False(bed.Ops.Review!.Agree.IsVisible);
        await bed.Click(bed.Button("New Image"));
        await bed.Until(() => bed.Ops.Work?.Operation.Name == "entries.create", "the form of the entry");
        Assert.Contains("an-older-name.png", bed.Ops.Work!.Draft.Json);
        Assert.Equal(0, Sent(bed));
    });

    [Fact]
    public Task The_same_file_again_is_known() => TestApp.Run(async bed =>
    {
        var path = Picture("again.png");
        await Review(bed, path);
        await Send(bed);
        await bed.Until(() => bed.Ops.Work?.Operation.Name == "entries.create", "the form of the entry");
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
        await bed.Until(() => bed.Ops.Work?.Operation.Name == "entries.create", "the form of the entry");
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
        await bed.Until(() => bed.Ops.Work?.Operation.Name == "entries.create", "the form of the entry");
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

    [Fact]
    public async Task The_path_isnt_kept_in_settings()
    {
        var kept = Path.Combine(_folder, "settings.json");
        await TestApp.Run(async bed =>
        {
            await Review(bed, Picture("secret-plan.png"));
            await Send(bed);
            await bed.Until(() => bed.Ops.Work?.Operation.Name == "entries.create", "the form of the entry");
        }, settings: Settings.Load(kept));
        foreach (var file in Directory.GetFiles(_folder, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".png", StringComparison.Ordinal))) { Assert.DoesNotContain("secret-plan", File.ReadAllText(file)); }
    }
}
