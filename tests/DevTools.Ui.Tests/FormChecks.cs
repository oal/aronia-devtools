using System.Text.Json;
using Aronia.DevTools.Core;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>A form by itself: each kind of input, the states of a value, and the input as JSON.</summary>
public class FormChecks
{
    private static Operation One(params Input[] inputs) => new("things.make", "Makes a thing.", Core.Effect.Write, inputs);
    private static Input Of(InputKind kind) => new("value", kind, false) { Nullable = true };

    /// <summary>A form in a window of its own, with real keys and clicks.</summary>
    private sealed class Sheet_(Bed bed, Operation operation, string json = "{}")
    {
        public Draft Draft { get; } = new(operation);
        public FormView View = null!;
        private readonly Window _window = new() { Width = 800, Height = 900 };
        public async Task<Sheet_> Show()
        {
            Draft.Take(json);
            _window.Content = View = new(Draft, bed.Ops);
            _window.Show();
            await bed.Settle();
            return this;
        }
        public void Close() => _window.Close();
        public string Json => Compact(Draft.Json);
        private IEnumerable<Control> All => View.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible);
        private static string Name(Control c) => AutomationProperties.GetName(c) ?? "";
        public Tap Tap(string name) => All.OfType<Tap>().FirstOrDefault(t => Name(t).StartsWith(name, StringComparison.Ordinal)) ?? throw new Xunit.Sdk.XunitException($"No '{name}' among: {string.Join(", ", All.OfType<Tap>().Select(Name))}");
        public bool Has(string name) => All.OfType<Tap>().Any(t => Name(t).StartsWith(name, StringComparison.Ordinal));
        public TextBox Box(string name) => All.OfType<TextBox>().First(t => Name(t) == name);
        public async Task Press(string name) { Tap(name).Run(); await bed.Settle(); }
        /// <summary>Chooses from the menu or the list that a press opened over the main window.</summary>
        public async Task Choose(string name) { await bed.Click(bed.Button(name)); }
        public async Task Type(string name, string text)
        {
            Box(name).Focus();
            Box(name).SelectAll();
            foreach (var c in text) { _window.KeyTextInput(c.ToString()); }
            await bed.Settle();
        }
        public string Texts => bed.Texts(View);
    }

    private static string Compact(string json) 
    {
        using var document = JsonDocument.Parse(json);
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes)) { document.RootElement.WriteTo(writer); }
        return System.Text.Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static Task On(Operation operation, Func<Bed, Sheet_, Task> check, string json = "{}") => TestApp.Run(async bed =>
    {
        await bed.Operations();
        var form = await new Sheet_(bed, operation, json).Show();
        try { await check(bed, form); } finally { form.Close(); }
    });

    [Theory]
    [InlineData(InputKind.Text, "A \"word\"", "\"A \\u0022word\\u0022\"", null)]
    [InlineData(InputKind.Integer, "25", "25", "2.5")]
    [InlineData(InputKind.Number, "0.75", "0.75", "0,75")]
    [InlineData(InputKind.Time, "2027-06-01", "\"2027-06-01T00:00:00Z\"", "soon")]
    [InlineData(InputKind.Id, "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "\"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90\"", null)]
    [InlineData(InputKind.Entry, "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "\"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90\"", null)]
    [InlineData(InputKind.Type, "unlisted", "\"unlisted\"", null)]
    [InlineData(InputKind.Site, "main", "\"main\"", null)]
    [InlineData(InputKind.Locale, "nn", "\"nn\"", null)]
    [InlineData(InputKind.Changeset, "cs-1", "\"cs-1\"", null)]
    [InlineData(InputKind.Json, "[1,{\"a\":null}]", "[1,{\"a\":null}]", "[1,")]
    public Task Every_kind_that_is_typed_gives_its_value(InputKind kind, string text, string value, string? unreadable) => On(One(Of(kind)), async (_, form) =>
    {
        Assert.Equal("{}", form.Json);
        await form.Press("Fill in value");
        Assert.Equal("{}", form.Json);
        await form.Type("value", text);
        Assert.Empty(form.Draft.Errors);
        Assert.Equal($$"""{"value":{{value}}}""", form.Json);
        if (unreadable is null) { return; }
        await form.Type("value", unreadable);
        // What can't be read stops the call. The value from before isn't sent in its place.
        Assert.Equal("/value", Assert.Single(form.Draft.Stops).Pointer);
        Assert.Contains(form.Draft.Stops[0].Message, form.Texts);
        Assert.Equal(unreadable, form.Box("value").Text);
    });

    [Fact]
    public Task A_switch_and_choices_are_buttons_and_none_is_chosen_while_it_is_left_out() => On(
        One(new Input("on", InputKind.Switch, true), new Input("take", InputKind.Choice, true) { Choices = [new("mine", "\"mine\""), new("2", "2")] }), async (_, form) =>
    {
        Assert.All((string[])["on: false", "on: true", "take: mine", "take: 2"], n => Assert.False(form.Tap(n).On));
        await form.Press("on: false");
        await form.Press("take: 2");
        Assert.Equal("""{"on":false,"take":2}""", form.Json);
        Assert.True(form.Tap("on: false").On);
        Assert.False(form.Tap("on: true").On);
    });

    [Fact]
    public Task Many_choices_are_a_list_to_search() => On(
        One(new Input("job", InputKind.Choice, true) { Choices = [.. Enumerable.Range(1, 9).Select(i => new Core.Choice($"job-{i}", $"\"job-{i}\""))] }), async (bed, form) =>
    {
        await form.Press("job: not filled in. Choose");
        await bed.Type("7");
        await bed.Press(PhysicalKey.Enter);
        Assert.Equal("""{"job":"job-7"}""", form.Json);
    });

    [Fact]
    public Task Left_out_null_and_an_empty_text_are_three_things() => On(One(Of(InputKind.Text)), async (_, form) =>
    {
        Assert.True(form.Has("Fill in value"));
        await form.Press("Fill in value");
        Assert.Equal("{}", form.Json);
        Assert.Equal("left out", form.Box("value").PlaceholderText);
        Assert.StartsWith("value: left out", AutomationProperties.GetName(form.Tap("value: ")));

        await form.Press("value: left out");
        await form.Choose("Empty text");
        Assert.Equal("""{"value":""}""", form.Json);
        Assert.Equal("empty text", form.Box("value").PlaceholderText);

        await form.Press("value: empty text");
        await form.Choose("null");
        Assert.Equal("""{"value":null}""", form.Json);
        Assert.Contains("is sent as the value", form.Texts);

        await form.Press("Leave out value");
        Assert.Equal("{}", form.Json);
        Assert.True(form.Has("Fill in value"));
    });

    [Fact]
    public Task Null_is_only_offered_where_the_host_takes_it() => On(One(new Input("value", InputKind.Text, false)), async (bed, form) =>
    {
        await form.Press("Fill in value");
        await form.Press("value: left out");
        Assert.Null(bed.Find("null"));
        Assert.NotNull(bed.Find("Empty text"));
        bed.Window.Overlays.Close();
    });

    [Fact]
    public Task A_list_takes_items_and_waits_for_each_to_be_filled_in() => On(One(new Input("types", InputKind.Type, false) { Many = true }), async (_, form) =>
    {
        await form.Press("Fill in types");
        await form.Press("Add to types");
        Assert.Equal("/types/0", Assert.Single(form.Draft.Stops).Pointer);
        await form.Type("types 1", "article");
        await form.Press("Add to types");
        await form.Type("types 2", "event");
        await form.Press("Add to types");
        await form.Type("types 3", "letter");
        Assert.Equal("""{"types":["article","event","letter"]}""", form.Json);
        await form.Press("Remove types 2");
        Assert.Equal("""{"types":["article","letter"]}""", form.Json);
        await form.Press("Remove types 1");
        await form.Press("Remove types 1");
        // The last item is gone, and the list is still there.
        Assert.Equal("""{"types":[]}""", form.Json);
    });

    [Fact]
    public Task Objects_nest_and_an_error_shows_at_the_innermost_field() => On(
        One(new Input("rows", InputKind.Object, true) { Many = true, Fields = [new("name", InputKind.Text, true), new("size", InputKind.Integer, false)] }), async (_, form) =>
    {
        await form.Press("Add to rows");
        await form.Type("name", "first");
        await form.Press("Fill in size");
        await form.Type("size", "3");
        Assert.Equal("""{"rows":[{"name":"first","size":3}]}""", form.Json);
        form.Draft.Found([new("/rows/0/size", "Too small."), new("/elsewhere", "No such thing.")]);
        form.View.Build();
        Assert.Contains("Too small.", form.Texts);
        Assert.Contains("/elsewhere: No such thing.", form.Texts);
        // The host's word is about the old value.
        await form.Type("size", "30");
        Assert.DoesNotContain("Too small.", form.Texts);
    });

    [Fact]
    public Task A_value_of_another_kind_than_the_form_has_is_kept_and_edited_as_JSON() => On(One(Of(InputKind.Integer)), async (_, form) =>
    {
        Assert.Equal("""{"value":{"a":[1]},"other":1.10}""", form.Json);
        Assert.Contains("\"a\"", form.Box("value").Text);
        Assert.Equal("1.10", form.Box("other").Text);
        await form.Type("other", "2");
        Assert.Equal("""{"value":{"a":[1]},"other":2}""", form.Json);
    }, """{"value":{"a":[1]},"other":1.10}""");

    [Theory]
    [InlineData("""{"value":1.0,"big":12345678901234567890123,"text":"a\u0001æ","none":null,"list":[],"deep":{"b":1,"a":{}}}""")]
    [InlineData("""{"list":[null,"",{"x":null}],"value":1e3}""")]
    public Task JSON_and_back_loses_nothing(string json) => On(One(Of(InputKind.Number), new Input("list", InputKind.Text, false) { Many = true }), (_, form) =>
    {
        var before = form.Json;
        Assert.Null(form.Draft.ToText());
        Assert.Null(form.Draft.ToFields());
        form.View.Build();
        Assert.Equal(before, form.Json);
        // The operation's own inputs come first. Otherwise the text is the same, each number as it was written.
        using var was = JsonDocument.Parse(Compact(json));
        using var now = JsonDocument.Parse(form.Json);
        Assert.Equal(was.RootElement.EnumerateObject().Select(p => p.ToString()).Order(), now.RootElement.EnumerateObject().Select(p => p.ToString()).Order());
        return Task.CompletedTask;
    }, json);

    [Theory, InlineData("""{"value":1,"value":2}"""), InlineData("[1]"), InlineData("{")]
    public Task A_text_that_would_lose_something_stays_a_text(string text) => On(One(Of(InputKind.Integer)), (_, form) =>
    {
        form.Draft.ToText();
        form.Draft.Write(text);
        Assert.NotNull(form.Draft.ToFields());
        Assert.Equal(text, form.Draft.Text);
        Assert.NotEmpty(form.Draft.Stops);
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_number_that_cannot_be_read_does_not_get_lost_in_JSON() => On(One(Of(InputKind.Integer)), async (_, form) =>
    {
        await form.Press("Fill in value");
        await form.Type("value", "2x");
        Assert.Equal("/value", form.Draft.ToText()!.Pointer);
        Assert.Null(form.Draft.Text);
    });

    [Fact]
    public Task Values_are_suggested_and_others_are_taken() => On(One(Of(InputKind.Type), new Input("changeset", InputKind.Changeset, false)), async (bed, form) =>
    {
        await form.Press("Fill in value");
        await form.Press("Choose value");
        await bed.Type("artic");
        await bed.Press(PhysicalKey.Enter);
        Assert.Equal("""{"value":"article"}""", form.Json);
        await form.Press("Choose value");
        await bed.Type("something-else");
        Assert.NotNull(bed.Find("Use \"something-else\""));
        await bed.Press(PhysicalKey.Enter);
        Assert.Equal("""{"value":"something-else"}""", form.Json);
        await form.Press("Fill in changeset");
        await form.Press("Choose changeset");
        await bed.Until(() => bed.Find("Spring programme") is not null, "the changesets");
        await bed.Press(PhysicalKey.Escape);
    });

    [Fact]
    public Task A_time_can_be_chosen_from_now() => On(One(Of(InputKind.Time)), async (bed, form) =>
    {
        await form.Press("Fill in value");
        await form.Press("Choose value");
        await form.Choose("In a week");
        var at = DateTimeOffset.Parse(form.Box("value").Text!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(at - DateTimeOffset.UtcNow, TimeSpan.FromDays(6.9), TimeSpan.FromDays(7.1));
        Assert.Contains("is sent, which is", form.Texts);
    });

    [Fact]
    public Task Where_it_writes_is_one_choice_and_never_both() => On(
        One(new Input("changeset", InputKind.Changeset, false), new Input("target", InputKind.Choice, false) { Choices = [new("shared", "\"shared\"")] }) with { Layer = Layer.Named }, async (_, form) =>
    {
        Assert.Equal("Choose where it writes.", Assert.Single(form.Draft.Stops).Message);
        await form.Press("Where it writes: The shared draft");
        Assert.Equal("""{"target":"shared"}""", form.Json);
        await form.Press("Where it writes: A changeset");
        Assert.NotEmpty(form.Draft.Stops);
        await form.Type("changeset", "cs-1000");
        Assert.Equal("""{"changeset":"cs-1000"}""", form.Json);
        await form.Press("Where it writes: The shared draft");
        Assert.Equal("""{"target":"shared"}""", form.Json);
    });
}
