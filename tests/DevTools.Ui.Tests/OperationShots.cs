using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia.Input;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>Pictures of the operations with made-up content, in artifacts/shots, to be looked at.</summary>
public class OperationShots
{
    private static Settings Themed(bool dark) { var s = Settings.Load(null); s.Theme = dark ? ThemeChoice.Dark : ThemeChoice.Light; return s; }
    private static string End(int width, bool dark) => $"-{width}{(dark ? "-dark" : "")}";

    [Theory, InlineData(1440, 900, false), InlineData(1440, 900, true), InlineData(1024, 700, false), InlineData(760, 480, false), InlineData(760, 480, true)]
    public Task TheForm(int width, int height, bool dark) => TestApp.Run(async bed =>
    {
        var end = End(width, dark);
        await bed.Operations();
        await bed.Shot("op-list" + end);
        await bed.Press(PhysicalKey.K, Bed.Ctrl);
        await bed.Type("publish");
        await bed.Shot("op-filter" + end);
        await bed.Press(PhysicalKey.A, Bed.Ctrl);
        await bed.Press(PhysicalKey.Backspace);
        await bed.Form("entries.create", "{}");
        await bed.Shot("op-form" + end);
        await bed.Form("entries.create", """{"type":"article","site":"main","locale":"en","parent":null,"fields":{"heading":"Hello","summary":""},"changeset":"cs-1000","publishedAt":"2027-06-01T00:00:00Z"}""");
        await bed.Shot("op-form-filled" + end);
        await bed.Form("drafts.resolveConflicts", bed.Ops.All.First(o => o.Name == "drafts.resolveConflicts").Examples[0].Json);
        await bed.Shot("op-form-nested" + end);
        await bed.Press(PhysicalKey.J, Bed.Ctrl);
        await bed.Shot("op-form-json" + end);
        await bed.Press(PhysicalKey.J, Bed.Ctrl);
        await bed.Form("entries.find", """{"type":["article","nothing"],"status":"draft","deleted":false,"limit":500}""", go: false);
        await bed.Check();
        await bed.Until(() => bed.Ops.Work!.Problem is not null, "the errors");
        await bed.Shot("op-errors" + end);
        await bed.Form("jobs.run", """{"job":"search-index","input":{"limit":500,"minScore":0.75,"types":["article"]}}""");
        await bed.Rest(300);
        await bed.Shot("op-form-job" + end);
        await bed.Form("changesets.approve", "{}");
        await bed.Shot("op-blocked" + end);
        await bed.Form("entries.find", """{"type":["article"],"limit":20}""");
        await bed.Until(() => bed.Ops.Outcome is not null, "the answer");
        await bed.Shot("op-read" + end);
        await bed.Press(PhysicalKey.P, Bed.Ctrl);
        await bed.Type("changesets.");
        await bed.Shot("op-palette" + end);
        await bed.Press(PhysicalKey.Escape);
    }, settings: Themed(dark), size: (width, height));

    private const string Update = """{"entry":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90","locale":"en","set":{"heading":"Hello","summary":"What is new this spring"},"baseRevision":999,"target":"shared"}""";

    [Theory, InlineData(1440, 900, false, "local"), InlineData(1440, 900, true, "local"), InlineData(1440, 900, false, "production"), InlineData(1440, 900, true, "production"), InlineData(760, 480, false, "production"), InlineData(760, 480, true, "local"), InlineData(1024, 700, false, "staging")]
    public Task TheReview(int width, int height, bool dark, string environment) => TestApp.Run(async bed =>
    {
        var end = $"-{environment}{End(width, dark)}";
        await bed.Operations();
        await bed.Reviewed("entries.update", Update);
        await bed.Rest(800);
        await bed.Shot("op-review" + end);
        await bed.Form("jobs.run", """{"job":"search-index","input":{"limit":500}}""");
        await bed.Check();
        await bed.Until(() => bed.Ops.Review is not null, "the review");
        await bed.Rest(800);
        await bed.Press(PhysicalKey.Enter);
        await bed.Shot(environment == "local" ? "op-run" + end : "op-review-job" + end);
        await bed.Reviewed("system.reset", "{}");
        await bed.Rest(800);
        await bed.Shot("op-review-delete" + end);
    }, settings: Themed(dark), environment: environment switch { "local" => DemoEnvironments.Local, "production" => DemoEnvironments.Production, _ => DemoEnvironments.Staging }, size: (width, height));

    [Theory, InlineData(1440, 900, false), InlineData(1440, 900, true), InlineData(760, 480, false)]
    public Task TheOutcomes(int width, int height, bool dark) => TestApp.Run(async bed =>
    {
        var end = End(width, dark);
        await bed.Operations();
        foreach (var (name, operation, json) in ((string, string, string)[])[
            ("done", "changesets.create", """{"title":"Spring campaign","description":"Landing page and articles"}"""),
            ("secret", "tokens.create", """{"name":"Import script","scopes":["content:read","content:write"],"expiresAt":"2027-06-01T00:00:00Z"}"""),
            ("refused", "entries.update", Update),
            ("stale", "changesets.publish", """{"changeset":"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01","contentHash":"sha256:stale"}"""),
            ("unknown", "tokens.create", """{"name":"Lost answer"}""")])
        {
            await bed.Reviewed(operation, json);
            await bed.Rest(720);
            await bed.Click(bed.Ops.Review!.Agree);
            await bed.Until(() => bed.Ops.Outcome is not null, name);
            await bed.Rest(720);
            await bed.Shot($"op-{name}{end}");
            // Another call of the same operation doesn't take the place of a secret that nobody copied.
            if (bed.Ops.Outcome!.Secret is not null) { await bed.Click(bed.Button("Copy the secret")); }
        }
        // The same review again finds that the host had done it.
        await bed.Click(bed.Ops.Outcome!.Again!);
        await bed.Until(() => bed.Ops.Outcome is { Again: null }, "the second answer");
        await bed.Shot("op-repeated" + end);
        await bed.Form("schema.apply", """{"allowDestructive":true,"plan":"sha256:no-dry-run"}""");
        await bed.Check();
        await bed.Until(() => bed.Ops.Outcome is not null, "the check that may have run");
        await bed.Shot("op-may-have-run" + end);
        await bed.Open("Changesets");
        bed.List.Grid.Select(1);
        await bed.Record();
        await bed.Press(PhysicalKey.A, Bed.Ctrl | Bed.Shift);
        await bed.Shot("op-actions" + end);
    }, settings: Themed(dark), size: (width, height));
}
