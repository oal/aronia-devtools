using Aronia.DevTools.Demo;
using Avalonia.Headless;
using Avalonia.Input;
using Xunit;
using static Aronia.DevTools.Checks.EditChecks;

namespace Aronia.DevTools.Checks;

/// <summary>Pictures of files, in artifacts/files.</summary>
public sealed class UploadShots : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("devtools-files-").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    [Theory]
    [InlineData(1280, false), InlineData(1280, true), InlineData(760, false), InlineData(760, true)]
    public Task All(int width, bool dark)
    {
        var settings = Settings.Load(null);
        (settings.Theme, settings.DrawerRight) = (dark ? ThemeChoice.Dark : ThemeChoice.Light, true);
        return TestApp.Run(async bed =>
        {
            async Task Shot(string name) { bed.Window.MouseMove(new Avalonia.Point(1, 1)); await bed.Shot($"{name}-{width}{(dark ? "-dark" : "")}", "files"); }
            await UploadChecks.Review(bed, UploadChecks.Picture(_folder, "quay-at-dusk.png"));
            await bed.Rest(750);
            await Shot("review");
            bed.Pace.Hold.Add("upload:quay-at-dusk.png:3");
            await UploadChecks.Send(bed);
            await bed.Until(() => UploadChecks.Page(bed).Contains("24 kB of"), "the progress");
            await Shot("sending");
            bed.Window.Close();
            await bed.Until(() => bed.Window.Overlays.Open, "the question");
            await Shot("leaving");
            await bed.Click(bed.Button("Wait"));
            await Shot("leaving-waits");
            await bed.Click(bed.Button("Stay"));
            bed.Pace.Hold.Clear();
            bed.Pace.Release();
            await bed.Until(() => bed.Ops.Work?.Operation.Name == "entries.create", "the form");
            await Shot("new-entry");
            await UploadChecks.Review(bed, UploadChecks.Picture(_folder, "known.png", 1));
            await Shot("known");
            await UploadChecks.Review(bed, UploadChecks.Picture(_folder, "breaks.png", 2));
            await UploadChecks.Send(bed);
            await bed.Until(() => bed.Ops.Outcome is not null, "the outcome");
            await Shot("broken");
            await UploadChecks.Review(bed, UploadChecks.Picture(_folder, "lost.png", 3));
            await UploadChecks.Send(bed);
            await bed.Until(() => bed.Ops.Outcome?.Again is not null, "the way to ask");
            await Shot("lost");
            await bed.Press(PhysicalKey.Digit1, Bed.Alt);
            await Open(bed, "image status:published");
            await Edit(bed, "blob");
            await Shot("replace");
            bed.Window.PickFile = () => Task.FromResult<string?>(UploadChecks.Picture(_folder, "greenhouse.png", 4));
            await bed.Press(PhysicalKey.Enter);
            await bed.Until(() => bed.Ops.Review is not null, "the review");
            await bed.Rest(750);
            await Shot("replace-review");
            await UploadChecks.Send(bed);
            await bed.Until(() => bed.Window.Place == bed.Place && Pane(bed).Editor?.Text.IsChanged == true, "the entry");
            await Shot("replaced");
            await bed.Form("uploads.file", """{"sha256":"5e1f00d5"}""");
            await Shot("save-as");
            bed.Window.PickSave = _ => Task.FromResult<string?>(Path.Combine(_folder, "saved.png"));
            await bed.Click(bed.Button("Save as"));
            await bed.Until(() => bed.Ops.Outcome is not null, "the outcome");
            await Shot("saved");
        }, settings: settings, size: (width, 800));
    }
}
