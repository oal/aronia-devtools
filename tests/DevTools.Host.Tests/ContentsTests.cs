using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public sealed class ContentsTests
{
    private const string Publish = """{"items":[{"name":"changesets.publish","effect":"publish","scope":"content:publish","dryRun":true,"http":{"method":"POST","path":"/api/authoring/v1/changesets/{changeset}/publish"},"input":{"type":"object","properties":{"changeset":{"type":"string","format":"uuid"}}}}]}""";
    private const string Diff = """{"entries":[{"entry":"{ID}","type":"article","title":"Winter","action":"update","fields":[{"key":"heading","locale":"en","published":"Old","draft":"New"}]}],"total":2,"next":{NEXT}}""";

    private static FakeHandler Host(string? next, bool refused = false) => PlaceSample.Host(request =>
    {
        var path = request.RequestUri!.AbsolutePath["/api/authoring/v1/".Length..];
        var changeset = $"changesets/{PlaceSample.ChangesetId}";
        if (path == changeset + "/publish")
        {
            var answer = Reply.Json("""{"entries":[{"entry":"e1","type":"article"}],"warnings":[{"message":"Look"}],"dryRun":true}""");
            answer.Headers.Add("Aronia-Dry-Run", "true");
            return answer;
        }
        return path switch
        {
            "operations" => Reply.Json(Publish),
            "access" => Reply.Json("""{"scopes":["*"],"operations":["changesets.publish"]}"""),
            _ when path == changeset => Reply.Json($$"""{"id":"{{PlaceSample.ChangesetId}}","title":"Winter","state":"open","entries":[],"review":{},"sites":[]}"""),
            _ when path == changeset + "/diff" => refused
                ? PlaceSample.Refused("missingPermission", "Cannot read this diff", "Ask the owner")
                : Reply.Json(Diff.Replace("{ID}", PlaceSample.EntryId, StringComparison.Ordinal).Replace("{NEXT}", next is null ? "null" : $"\"{next}\"", StringComparison.Ordinal)),
            _ => null,
        };
    });

    private static async Task<IReadOnlyList<Section>> SectionsAsync(FakeHandler handler)
    {
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var review = await workspace.CheckAsync(new OperationCall("changesets.publish", $$"""{"changeset":"{{PlaceSample.ChangesetId}}"}"""), CancellationToken.None);
        return review.Preview.Sections;
    }

    [Fact(Timeout = 20000)]
    public async Task APublishShowsWhatItsChangesetChangesAfterTheWarnings()
    {
        var sections = await SectionsAsync(Host(null));
        Assert.Equal(["warnings", "diff", "entries"], sections.Select(s => s.Key));
        Assert.Single(Assert.IsType<ChangesSection>(sections[1]).Changes);
        Assert.Null(sections[1].Note);
    }

    [Fact(Timeout = 20000)]
    public async Task ItSaysWhenThereAreMoreChangesThanItShows()
    {
        var changes = (await SectionsAsync(Host("more")))[1];
        Assert.Null(changes.Next);
        Assert.Contains("Only the first 1", changes.Note, StringComparison.Ordinal);
        Assert.Equal(Tone.Attention, changes.NoteTone);
    }

    [Fact(Timeout = 20000)]
    public async Task ItSaysWhenTheChangesCannotBeRead()
    {
        var changes = (await SectionsAsync(Host(null, refused: true)))[1];
        Assert.Equal(Tone.Bad, changes.NoteTone);
        Assert.Contains("Cannot read this diff", changes.Note, StringComparison.Ordinal);
    }
}
