using Aronia.DevTools.Demo;
using Avalonia.Input;
using Xunit;
using static Aronia.DevTools.Checks.EditChecks;
using static Aronia.DevTools.Checks.NewChecks;

namespace Aronia.DevTools.Checks;

/// <summary>Pictures of a new entry and a new language, in artifacts/editing.</summary>
public class NewShots
{
    private static string Name(string what, int width, bool dark) => $"new-{what}-{width}{(dark ? "-dark" : "")}";

    private static async Task Fill(Bed bed)
    {
        await List(bed);
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        await bed.Type("Lanterns along the quay all winter");
        await bed.Press(PhysicalKey.Enter);
        await bed.Click(bed.Button("kind: choose"));
        await bed.Type("guide");
        await bed.Press(PhysicalKey.Enter);
        Form(bed).Editor("words")!.Text.Text = "840";
        await bed.Settle();
    }

    [Theory]
    [InlineData(1280, false), InlineData(1280, true), InlineData(760, false), InlineData(760, true)]
    public Task Entry(int width, bool dark) => EditShots.Run(Name("entry", width, dark), Fill, width: width, dark: dark);

    [Theory]
    [InlineData(1280, false), InlineData(1280, true), InlineData(760, false), InlineData(760, true)]
    public async Task With_a_file(int width, bool dark)
    {
        var folder = Directory.CreateTempSubdirectory("devtools-files-").FullName;
        try
        {
            await EditShots.Run(Name("file", width, dark), async bed =>
            {
                await UploadChecks.Review(bed, UploadChecks.Picture(folder, "quay-at-dusk.png"));
                await UploadChecks.Send(bed);
                await UploadChecks.Filled(bed);
                await bed.Type("The quay at dusk, with its lanterns lit");
            }, width: width, dark: dark);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task With_another_file()
    {
        var folder = Directory.CreateTempSubdirectory("devtools-files-").FullName;
        try
        {
            await EditShots.Run(Name("files", 760, false), async bed =>
            {
                foreach (var name in (string[])["quay-at-dusk.png", "greenhouse-in-the-early-morning-light.png"])
                {
                    await UploadChecks.Review(bed, UploadChecks.Picture(folder, name, name.Length));
                    await UploadChecks.Send(bed);
                    await UploadChecks.Filled(bed);
                }
            }, width: 760);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData(1280, false), InlineData(760, true)]
    public Task Without_its_file(int width, bool dark) => EditShots.Run(Name("nofile", width, dark), async bed =>
    {
        await List(bed, "image");
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
    }, width: width, dark: dark);

    [Theory]
    [InlineData(1280, false), InlineData(760, true)]
    public Task Missing(int width, bool dark) => EditShots.Run(Name("missing", width, dark), async bed =>
    {
        await List(bed);
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await Agreed(bed);
        await bed.Press(PhysicalKey.Escape);
    }, width: width, dark: dark);

    [Theory]
    [InlineData(1280, false), InlineData(760, true)]
    public Task Refused(int width, bool dark) => EditShots.Run(Name("refused", width, dark), async bed =>
    {
        await List(bed, "docPage");
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
    }, width: width, dark: dark);

    [Theory]
    [InlineData(1280, false), InlineData(760, true)]
    public Task Reviewing(int width, bool dark) => EditShots.Run(Name("review", width, dark), async bed =>
    {
        await Fill(bed);
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await Agreed(bed);
    }, width: width, dark: dark);

    [Theory]
    [InlineData(1280, false), InlineData(760, true)]
    public Task Done(int width, bool dark) => EditShots.Run(Name("done", width, dark), async bed =>
    {
        await Fill(bed);
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await Agreed(bed);
        await bed.Press(PhysicalKey.Enter);
        await Made(bed);
    }, width: width, dark: dark);

    [Theory]
    [InlineData(1280, false), InlineData(1280, true), InlineData(760, false), InlineData(760, true)]
    public Task Language(int width, bool dark) => EditShots.Run(Name("language", width, dark), async bed =>
    {
        await English(bed);
        await bed.Click(bed.Button("Add a language"));
        await bed.Until(() => bed.Texts(Form(bed)).Contains("en: "), "the text to translate");
        Form(bed).Editor("heading")!.Enter();
        await bed.Type("Lykter langs kaien hele vinteren");
    }, width: width, dark: dark);

    [Theory]
    [InlineData(1280, false), InlineData(760, true)]
    public Task Language_done(int width, bool dark) => EditShots.Run(Name("language-done", width, dark), async bed =>
    {
        await English(bed);
        await bed.Click(bed.Button("Add a language"));
        Form(bed).Editor("heading")!.Enter();
        await bed.Type("Lykter langs kaien hele vinteren");
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await Agreed(bed);
        await bed.Press(PhysicalKey.Enter);
        await Made(bed);
    }, width: width, dark: dark);

    [Fact]
    public Task On_production() => EditShots.Run(Name("production", 1280, false), async bed =>
    {
        await List(bed);
        Last(bed);
        await Fill(bed);
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await bed.Until(() => Card(bed)?.Chosen is not null, "the card");
        await bed.Type("production");
        await Agree(bed);
        await bed.Until(() => Call(bed).Review?.Name_ is not null, "the review");
        Call(bed).Review!.Name_!.Focus();
        await bed.Type("production");
        await Agreed(bed);
    }, DemoEnvironments.Production);
}
