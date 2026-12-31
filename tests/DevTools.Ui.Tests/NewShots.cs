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
        await Agreed(bed);
    }, DemoEnvironments.Production);
}
