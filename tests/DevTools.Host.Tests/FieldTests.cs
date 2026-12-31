#pragma warning disable xUnit1051
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

/// <summary>One field in many entries (docs/plan.md, "One field in many entries"): what is checked, what the review says, and all the ways to write over something that nobody was shown.</summary>
public class FieldTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly Guid Spring = FieldHost.Spring;
    private static FieldEdit Words(int n) => new("words", n.ToString(System.Globalization.CultureInfo.InvariantCulture));
    private static Guid[] Ids(params int[] n) => [.. n.Select(FieldHost.Id)];

    private sealed record Bed(FieldHost Host, Workspace W, EditTarget Target, ITable Table) : IDisposable
    {
        public Task<Review> Check(FieldEdit edit, params int[] n) => W.CheckFieldAsync(Target, Table, Ids(n), edit, None);
        public Task<Outcome> Run(Review review, string? name = null) => W.RunAsync(review, name, None);
        public void Dispose() => W.Dispose();
    }

    private static async Task<Bed> Open(FieldHost host, string type = "note", string? locale = "en", bool changeset = true, string? name = null)
    {
        var w = await host.OpenAsync();
        var table = await w.OpenAsync(type, locale, None, changeset ? Spring : null);
        await Sample.WaitCompleteAsync(table);
        var target = await w.EditAsync(changeset ? Spring : null, name, None);
        host.Reads.Clear();
        return new(host, w, target, table);
    }

    private static FieldHost Notes(params int[] words)
    {
        var host = new FieldHost();
        foreach (var (count, i) in words.Select((c, i) => (c, i))) { host.Note(i + 1, $"Note {i + 1}", count); }
        return host;
    }

    private static IReadOnlyList<Change> Listed(Review review, string key = "entries") => review.Preview.Sections.OfType<ChangesSection>().FirstOrDefault(s => s.Key == key)?.Changes ?? [];
    private static IEnumerable<string?> Notes(Review review, string title) => review.Preview.Sections.OfType<ChangesSection>().SelectMany(s => s.Changes).Where(c => c.Title == title).SelectMany(c => c.Notes).Select(n => n.Text);
    private static JsonObject Plan(FieldHost.Call call) => (JsonObject)call.Body["plan"]!;

    // The check and the review.

    [Fact]
    public async Task Of_many_old_values_the_most_common_are_counted()
    {
        using var b = await Open(Notes([.. Enumerable.Range(1, 12), 12]));
        var review = await b.Check(Words(70), [.. Enumerable.Range(1, 13)]);
        var from = Assert.IsType<RecordsSection>(review.Preview.Sections.Single(s => s.Key == "from"));
        Assert.Equal((8, 12), (from.Records.Count, from.Total));
        Assert.Equal(("12", "2"), (from.Records[0].Cells[0].Text, from.Records[0].Cells[1].Text));
        Assert.Equal(13, Listed(review).Count);
    }

    [Fact]
    public async Task One_plan_sets_the_field_where_it_differs_and_nothing_is_written_before_a_person_agrees()
    {
        using var b = await Open(Notes(1, 2, 7, 1));
        var review = await b.Check(Words(7), 1, 2, 3, 4);
        Assert.Empty(b.Host.Real);
        var plan = Plan(Assert.Single(b.Host.Dry));
        Assert.Equal(["version", "changeset", "steps", "publish"], plan.Select(p => p.Key));
        Assert.False((bool)plan["publish"]!);
        Assert.Equal(Spring.ToString(), (string?)plan["changeset"]!["id"]);
        Assert.Equal([1, 2, 4], plan["steps"]!.AsArray().Select(s => Array.IndexOf(Ids(1, 2, 3, 4), Guid.Parse((string)s!["set"]!)) + 1));
        Assert.All(plan["steps"]!.AsArray(), s => Assert.Equal(["set", "fields"], ((JsonObject)s!).Select(p => p.Key)));

        Assert.Equal((new Destination(Spring, "Spring"), Consent.Enter, null, 0), (review.Destination, review.Consent, review.NothingToDo, review.TakeOut.Count));
        Assert.Equal([("Note 1", "1", "7"), ("Note 2", "2", "7"), ("Note 4", "1", "7")], Listed(review).Select(c => (c.Title, c.Fields[0].Published, c.Fields[0].Draft)));
        Assert.Equal(new EntryTarget(new(FieldHost.Id(1), "note", "Note 1"), null, Spring.ToString()), Listed(review)[0].Target);
        var from = Assert.IsType<RecordsSection>(review.Preview.Sections.Single(s => s.Key == "from"));
        Assert.Equal([("1", "2"), ("2", "1")], from.Records.Select(r => (r.Cells[0].Text, r.Cells[1].Text)));
        // What sums it up comes before the entries, and is shown so in a review too.
        Assert.True(review.Preview.Ordered);
        Assert.Equal(["from", "entries"], review.Preview.Sections.Select(s => s.Key));
        Assert.Contains(review.Preview.Facts, f => f is { Label: "Entries that change", Value.Text: "3" });
        Assert.Contains(review.Preview.Facts, f => f is { Label: "Entries that have it already", Value.Text: "1" });
        Assert.Contains(review.NotShown, s => s.Contains("short gap", StringComparison.Ordinal));
        Assert.Contains("The heading is short.", Notes(review, "Note 1"));

        Assert.IsType<Outcome.Done>(await b.Run(review));
        var sent = Assert.Single(b.Host.Real);
        Assert.True(JsonNode.DeepEquals(b.Host.Dry[0].Body, sent.Body));
        Assert.Equal(["7", "7", "7", "7"], Enumerable.Range(1, 4).Select(n => b.Host.Value(n, "words")));
        Assert.IsType<Outcome.Done>(await b.Run(review));
        Assert.Single(b.Host.Real);
    }

    [Fact]
    public async Task Nothing_is_tried_or_sent_when_every_entry_has_the_value()
    {
        using var b = await Open(Notes(7, 7));
        var review = await b.Check(Words(7), 1, 2);
        Assert.Equal("Every chosen entry has this value already.", review.NothingToDo);
        Assert.IsType<Outcome.Refused>(await b.Run(review));
        Assert.Empty(b.Host.Calls);
    }

    [Fact]
    public async Task None_and_501_are_refused_without_a_request_and_500_go_in_one_plan()
    {
        var host = Notes([.. Enumerable.Repeat(1, 501)]);
        using var b = await Open(host);
        Assert.Equal("Choose at least one entry.", (await Assert.ThrowsAsync<DevToolsException>(() => b.Check(Words(2)))).Message);
        Assert.Contains("At most 500", (await Assert.ThrowsAsync<DevToolsException>(() => b.Check(Words(2), [.. Enumerable.Range(1, 501)]))).Message);
        Assert.Empty(host.Reads);
        var review = await b.Check(Words(2), [.. Enumerable.Range(1, 500), 1, 2]);
        Assert.Equal(500, Listed(review).Count);
        Assert.IsType<Outcome.Done>(await b.Run(review));
        Assert.Equal(500, Plan(Assert.Single(host.Real))["steps"]!.AsArray().Count);
        Assert.Single(host.Dry);
        Assert.Equal(("2", "1"), (host.Value(500, "words"), host.Value(501, "words")));
    }

    [Fact]
    public async Task References_lists_and_null_are_compared_as_what_they_are()
    {
        var host = Notes(1, 2, 3);
        var (ada, eve) = (FieldHost.Id(90), FieldHost.Id(91));
        host.Note(90, "Ada"); host.Note(91, "Eve");
        JsonObject Stub(Guid id, string title) => new() { ["id"] = id, ["type"] = "note", ["sys"] = new JsonObject { ["title"] = title } };
        host.Items[FieldHost.Id(1)].Parts[""].Live!["author"] = Stub(ada, "Ada");
        host.Items[FieldHost.Id(2)].Parts[""].Live!["author"] = Stub(eve, "Eve");
        host.Items[FieldHost.Id(1)].Parts[""].Live!["tags"] = new JsonArray("a", "b");
        using var b = await Open(host);
        var review = await b.Check(new("author", $"\"{ada}\""), 1, 2, 3);
        Assert.Equal([("Note 2", "Eve", "Ada"), ("Note 3", null, "Ada")], Listed(review).Select(c => (c.Title, c.Fields[0].Published, c.Fields[0].Draft)));
        // The title that the host adds to a reference isn't a change.
        host.Items[FieldHost.Id(2)].Parts[""].Live!["author"] = Stub(eve, "Eve Moe");
        Assert.IsType<Outcome.Done>(await b.Run(review));
        Assert.Equal(["Note 1"], Listed(await b.Check(new("tags", "null"), 1, 2, 3)).Select(c => c.Title));
        Assert.Equal(["Note 2", "Note 3"], Listed(await b.Check(new("tags", """[ "a", "\u0062" ]"""), 1, 2, 3)).Select(c => c.Title));
        Assert.Equal(["Note 1", "Note 2", "Note 3"], Listed(await b.Check(new("words", "null"), 1, 2, 3)).Select(c => c.Title));
    }

    [Theory]
    [InlineData("body", "null")]
    [InlineData("data", "null")]
    [InlineData("fixed", "\"x\"")]
    [InlineData("a.b", "\"x\"")]
    [InlineData("words.x", "1")]
    [InlineData("nothing", "1")]
    [InlineData("heading", "{\"$markdown\":\"x\"}")]
    [InlineData("author", "{\"$asset\":\"x.png\"}")]
    [InlineData("more", "[{\"id\":\"x\",\"sys\":{\"$key\":\"x\"}}]")]
    [InlineData("heading", "{\"a\":1,\"a\":2}")]
    [InlineData("heading", "\"\\ud800\"")]
    [InlineData("heading", "\"x\",\"publish\":true")]
    [InlineData("heading", "")]
    [InlineData("words", """{"a":1}""")]
    public async Task What_the_host_would_read_as_something_else_is_refused_without_a_request(string key, string json)
    {
        using var b = await Open(Notes(1));
        Assert.Equal(Failure.Refused, (await Assert.ThrowsAsync<DevToolsException>(() => b.Check(new(key, json), 1))).Failure);
        Assert.Empty(b.Host.Reads);
        Assert.Empty(b.Host.Calls);
    }

    [Fact]
    public async Task A_large_number_keeps_every_digit()
    {
        using var b = await Open(Notes(1));
        const string Large = "12345678901234567890.12345678901234567890";
        var review = await b.Check(new("words", Large), 1);
        Assert.Contains(Large, review.Call.Json, StringComparison.Ordinal);
        Assert.Equal(Large, Listed(review)[0].Fields[0].Draft);
    }

    [Fact]
    public async Task The_review_names_entries_that_changed_since_the_list_and_those_that_someone_has_open()
    {
        var host = Notes(1, 1, 1, 1);
        using var b = await Open(host);
        host.Put(2, "words", 5);
        string Lease(string id, string name, string layer) => $$"""[{"locale":null,"layer":{{layer}},"actor":{"kind":"user","id":"{{id}}"},"name":"{{name}}","since":"2026-01-01T00:00:00Z","expiresAt":"2026-01-01T00:02:00Z"}]""";
        host.Items[FieldHost.Id(1)].Leases = Lease("u2", "Eve", $"\"{Spring}\"");
        host.Items[FieldHost.Id(3)].Leases = Lease("u1", "Ada", $"\"{Spring}\"");
        host.Items[FieldHost.Id(4)].Leases = Lease("u2", "Eve", "null");
        var review = await b.Check(Words(9), 1, 2, 3, 4);
        Assert.Contains("Eve has it open.", Notes(review, "Note 1"));
        Assert.Contains("It has changed since the list was read. It was 1 there.", Notes(review, "Note 2"));
        Assert.Equal("5", Listed(review)[1].Fields[0].Published);
        Assert.Contains("You have it open in the admin.", Notes(review, "Note 3"));
        Assert.Empty(Notes(review, "Note 4"));
        Assert.Contains(review.Preview.Facts, f => f is { Label: "Changed since the list was read", Value.Text: "1" });
        Assert.Contains(review.Preview.Facts, f => f is { Label: "Open in the admin", Value.Text: "2" });
    }

    [Fact]
    public async Task An_entry_that_the_host_refuses_is_named_and_nothing_can_be_run_until_it_is_taken_out()
    {
        var host = Notes(1, 1, 1);
        host.Items[FieldHost.Id(2)].TakenDown = true;
        using var b = await Open(host);
        var review = await b.Check(Words(9), 1, 2, 3);
        Assert.Equal(Ids(2), review.TakeOut);
        Assert.NotNull(review.NothingToDo);
        var named = Assert.Single(Listed(review, "takeOut"));
        Assert.Equal(("Note 2", "The changeset deletes the entry, so it can't also draft it.", Tone.Bad), (named.Title, named.Notes[0].Text, named.Notes[0].Tone));
        Assert.IsType<Outcome.Refused>(await b.Run(review));
        Assert.Empty(host.Real);
        var without = await b.Check(Words(9), 1, 3);
        Assert.IsType<Outcome.Done>(await b.Run(without));
        Assert.Equal(("9", "1", "9"), (host.Value(1, "words"), host.Value(2, "words"), host.Value(3, "words")));
        Assert.Equal(Ids(1), (await b.Check(Words(-1), 1)).TakeOut);
    }

    [Fact]
    public async Task Each_entry_is_counted_once()
    {
        var host = Notes(-1, 2, 3);
        host.Items[FieldHost.Id(3)].TakenDown = true;
        host.Note(4, "Note 4", null);
        host.Note(5, "Note 5", 5);
        FieldHost.Unpublish(host.Items[FieldHost.Id(5)]);
        using var b = await Open(host);
        string? Count(Review r, string label) => r.Preview.Facts.FirstOrDefault(f => f.Label == label)?.Value.Text;
        // One has the value, the host refuses one, and one changes.
        var review = await b.Check(Words(2), 1, 2, 3);
        Assert.Equal(("1", "1", "1"), (Count(review, "Entries that change"), Count(review, "Entries that have it already"), Count(review, "Entries that can't be part of it")));
        Assert.Equal(["Note 1"], Listed(review).Select(c => c.Title));
        // The host would leave the shared draft out.
        review = await b.Check(new("words", "null"), 1, 4, 5);
        Assert.Equal(("1", "1", "1"), (Count(review, "Entries that change"), Count(review, "Entries that have it already"), Count(review, "Entries that can't be part of it")));
    }

    [Fact]
    public async Task Entries_that_are_gone_are_named_before_anything_is_tried()
    {
        var host = Notes(1, 1);
        using var b = await Open(host);
        host.Items[FieldHost.Id(2)].Gone = true;
        var review = await b.Check(Words(9), 1, 2);
        Assert.Equal(Ids(2), review.TakeOut);
        Assert.Equal("Note 2", Assert.Single(Listed(review, "takeOut")).Title);
        Assert.Empty(host.Calls);
    }

    [Fact]
    public async Task A_refusal_of_the_whole_plan_is_no_entrys_fault()
    {
        using var b = await Open(Notes(1));
        b.Host.Before = _ => Reply.Usage("The plan has 1 steps, more than the dry-run limit (0), so it applies in chunks and can't be dry-run.");
        Assert.Contains("dry-run limit", (await Assert.ThrowsAsync<DevToolsException>(() => b.Check(Words(9), 1))).Message);
        Assert.Empty(b.Host.Real);
    }

    [Fact]
    public async Task An_answer_that_doesnt_fit_the_plan_gives_no_review()
    {
        using var b = await Open(Notes(1, 1));
        Action<JsonObject>[] wrong =
        [
            a => a["steps"] = new JsonArray(), a => a["published"] = true, a => a["changeset"] = Guid.NewGuid(), a => a["steps"]![1]!["entry"] = FieldHost.Id(9), a => a["steps"]![0]!["outcome"] = "created",
            a => a.Remove("steps"), a => a["warnings"] = new JsonArray(new JsonObject { ["code"] = "notDryRun", ["message"] = "Not tried." }),
        ];
        foreach (var change in wrong)
        {
            b.Host.Answer = change;
            await Assert.ThrowsAsync<DevToolsException>(() => b.Check(Words(9), 1, 2));
        }
        b.Host.Answer = null;
        b.Host.SaysDry = false;
        Assert.True((await Assert.ThrowsAsync<DevToolsException>(() => b.Check(Words(9), 1, 2))).MayHaveRun);
        Assert.Empty(b.Host.Real);
    }

    [Theory]
    [InlineData("publish", false, "")]
    [InlineData("write", true, "")]
    [InlineData("write", false, "plans.apply")]
    public async Task A_host_whose_plans_do_more_or_dont_exist_is_refused(string effect, bool destructive, string without)
    {
        var host = Notes(1);
        (host.PlanEffect, host.PlanDestructive, host.Without) = (effect, destructive, without);
        using var b = await Open(host);
        Assert.Equal(Failure.Refused, (await Assert.ThrowsAsync<DevToolsException>(() => b.Check(Words(9), 1))).Failure);
        Assert.Empty(host.Calls);
    }

    // Between the review and the call.

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Nothing_is_sent_when_the_field_changed_in_any_chosen_entry(int changed)
    {
        using var b = await Open(Notes(1, 1, 9));
        var review = await b.Check(Words(9), 1, 2, 3);
        b.Host.Put(changed, "words", 4);
        var stale = Assert.IsType<Outcome.Stale>(await b.Run(review));
        Assert.Contains($"Note {changed}", stale.Message);
        Assert.Contains("Nothing was sent", stale.Message);
        Assert.Empty(b.Host.Real);
        Assert.IsType<Outcome.Stale>(await b.Run(review));
        Assert.Empty(b.Host.Real);
    }

    [Fact]
    public async Task Another_field_that_changed_stands_beside_the_new_value()
    {
        using var b = await Open(Notes(1, 1));
        var review = await b.Check(Words(9), 1, 2);
        b.Host.Put(1, "heading", "Theirs");
        Assert.IsType<Outcome.Done>(await b.Run(review));
        Assert.Equal(("\"Theirs\"", "9"), (b.Host.Value(1, "heading"), b.Host.Value(1, "words")));
    }

    [Fact]
    public async Task Nothing_is_sent_when_an_entry_is_gone_or_a_published_value_changed_or_the_changeset_closed()
    {
        Action<FieldHost>[] changes = [h => h.Items[FieldHost.Id(1)].Gone = true, h => h.Items[FieldHost.Id(1)].Parts[""].Live!["words"] = 3, h => h.Changesets[Spring].State = "published", h => h.Changesets[Spring].State = "in_review", h => h.Changesets.Remove(Spring)];
        foreach (var change in changes)
        {
            using var b = await Open(Notes(1, 1));
            var review = await b.Check(Words(9), 1, 2);
            lock (b.Host) { change(b.Host); }
            Assert.IsType<Outcome.Stale>(await b.Run(review));
            Assert.Empty(b.Host.Real);
        }
    }

    [Fact]
    public async Task An_empty_field_isnt_mistaken_for_one_that_cant_be_read_any_more()
    {
        var host = Notes(1);
        host.Note(2, "Note 2", null);
        using var b = await Open(host);
        var review = await b.Check(Words(9), 2);
        host.Withheld = "words";
        Assert.Contains("Note 2", Assert.IsType<Outcome.Stale>(await b.Run(review)).Message);
        Assert.Empty(host.Real);
    }

    [Fact]
    public async Task A_change_while_the_entries_are_read_is_seen()
    {
        using var b = await Open(Notes(1, 1, 1));
        b.Host.Put(1, "heading", "In the changeset");
        var review = await b.Check(Words(9), 1, 2, 3);
        var left = 1;
        // The first entry is saved after it was read, while the others are read.
        b.Host.Reading = path => { if (path.StartsWith("changesets/", StringComparison.Ordinal) && left-- == 0) { b.Host.Put(1, "words", 4); } };
        Assert.IsType<Outcome.Stale>(await b.Run(review));
        Assert.Empty(b.Host.Real);
    }

    [Fact]
    public async Task A_change_while_the_host_asks_to_wait_is_seen()
    {
        using var b = await Open(Notes(1, 1));
        var review = await b.Check(Words(9), 1, 2);
        var busy = true;
        b.Host.Before = _ => busy ? Reply.Json("""{"type":"urn:aronia:problem:rateLimited","status":429,"reason":"rateLimited","detail":"Wait."}""", 429) : null;
        b.Host.Waiting = () => { busy = false; b.Host.Put(2, "words", 4); return Task.CompletedTask; };
        Assert.Contains("Note 2", Assert.IsType<Outcome.Stale>(await b.Run(review)).Message);
        Assert.Single(b.Host.Real);
        Assert.Equal("1", b.Host.Value(1, "words"));
    }

    [Fact]
    public async Task A_review_that_became_too_old_sends_nothing()
    {
        using var b = await Open(Notes(1));
        var review = await b.Check(Words(9), 1);
        b.Host.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.IsType<Outcome.Stale>(await b.Run(review));
        review = await b.Check(Words(9), 1);
        // The reading itself may take long.
        b.Host.Reading = _ => { b.Host.Clock.Advance(TimeSpan.FromMinutes(11)); };
        Assert.IsType<Outcome.Stale>(await b.Run(review));
        Assert.Empty(b.Host.Real);
    }

    [Fact]
    public async Task When_the_entries_cant_be_read_again_nothing_is_sent()
    {
        using var b = await Open(Notes(1));
        var review = await b.Check(Words(9), 1);
        b.Host.Reading = _ => throw new HttpRequestException(HttpRequestError.ConnectionError, "x", new SocketException((int)SocketError.ConnectionRefused));
        Assert.IsType<Outcome.Refused>(await b.Run(review));
        Assert.Empty(b.Host.Real);
    }

    // A lost answer.

    [Fact]
    public async Task A_lost_answer_is_asked_for_with_the_same_key_and_nothing_is_done_twice()
    {
        using var b = await Open(Notes(1, 1));
        var review = await b.Check(Words(9), 1, 2);
        b.Host.Lose = c => !c.Dry;
        Assert.IsType<Outcome.Unknown>(await b.Run(review));
        b.Host.Lose = _ => false;
        // Someone goes on from there. The answer to the first call is still the answer, and theirs stays.
        b.Host.Put(1, "words", 12);
        Assert.IsType<Outcome.Done>(await b.Run(review));
        Assert.Single(b.Host.Real.Select(c => c.Key).Distinct());
        Assert.Equal(("12", "9"), (b.Host.Value(1, "words"), b.Host.Value(2, "words")));
    }

    [Fact]
    public async Task A_call_that_never_arrived_isnt_carried_out_later_over_a_change()
    {
        using var b = await Open(Notes(1, 1));
        var review = await b.Check(Words(9), 1, 2);
        b.Host.Before = _ => throw new HttpRequestException("reset");
        Assert.IsType<Outcome.Unknown>(await b.Run(review));
        b.Host.Before = null;
        b.Host.Put(1, "words", 4);
        Assert.IsType<Outcome.Unknown>(await b.Run(review));
        Assert.Equal(("4", "1"), (b.Host.Value(1, "words"), b.Host.Value(2, "words")));
        // Changed back, it is as the person saw it, and goes.
        b.Host.Put(1, "words", 1);
        Assert.IsType<Outcome.Done>(await b.Run(review));
        Assert.Equal(("9", "9"), (b.Host.Value(1, "words"), b.Host.Value(2, "words")));
    }

    [Fact]
    public async Task A_token_of_the_hosts_doesnt_carry_it_out_over_a_change_either()
    {
        using var b = await Open(Notes(1));
        b.Host.Gives = "arc_given";
        var review = await b.Check(Words(9), 1);
        b.Host.Before = _ => throw new HttpRequestException("reset");
        Assert.IsType<Outcome.Unknown>(await b.Run(review));
        b.Host.Before = null;
        b.Host.Put(1, "words", 4);
        Assert.IsType<Outcome.Unknown>(await b.Run(review));
        Assert.Equal("4", b.Host.Value(1, "words"));
    }

    [Fact]
    public async Task The_second_sending_after_a_broken_connection_looks_first_too()
    {
        using var b = await Open(Notes(1, 1));
        var review = await b.Check(Words(9), 1, 2);
        var broken = false;
        b.Host.Before = _ => { if (broken) { return null; } broken = true; b.Host.Put(1, "words", 4); throw new HttpRequestException("reset"); };
        Assert.IsType<Outcome.Unknown>(await b.Run(review));
        Assert.Equal(("4", "1"), (b.Host.Value(1, "words"), b.Host.Value(2, "words")));
    }

    [Fact]
    public async Task An_old_review_without_an_answer_is_asked_about_and_never_carried_out()
    {
        using var b = await Open(Notes(1));
        var review = await b.Check(Words(9), 1);
        b.Host.Before = _ => throw new HttpRequestException("reset");
        Assert.IsType<Outcome.Unknown>(await b.Run(review));
        b.Host.Before = null;
        b.Host.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.IsType<Outcome.Unknown>(await b.Run(review));
        Assert.Equal("1", b.Host.Value(1, "words"));
        b.Host.Clock.Advance(TimeSpan.FromHours(23));
        var sent = b.Host.Real.Count;
        Assert.IsType<Outcome.Unknown>(await b.Run(review));
        Assert.Equal(sent, b.Host.Real.Count);
    }

    [Fact]
    public async Task Two_clicks_send_one_call()
    {
        using var b = await Open(Notes(1, 1));
        var review = await b.Check(Words(9), 1, 2);
        var both = await Task.WhenAll(b.Run(review), b.Run(review));
        Assert.All(both, o => Assert.IsType<Outcome.Done>(o));
        Assert.Single(b.Host.Real);
    }

    // Shared drafts, parts and languages.

    [Fact]
    public async Task A_shared_draft_of_a_type_without_languages_comes_along_and_the_review_says_so()
    {
        var host = Notes(1, 5);
        FieldHost.Unpublish(host.Items[FieldHost.Id(2)]);
        using var b = await Open(host);
        var review = await b.Check(Words(9), 1, 2);
        Assert.Equal("5", Listed(review)[1].Fields[0].Published);
        Assert.Contains(Notes(review, "Note 2"), n => n!.Contains("shared draft is added", StringComparison.Ordinal));
        Assert.IsType<Outcome.Done>(await b.Run(review));
        Assert.Equal(("9", "\"Note 2\""), (host.Value(2, "words"), host.Value(2, "heading")));
        Assert.Equal(5, (int)host.Items[FieldHost.Id(2)].Parts[""].Shared!["words"]!);
    }

    [Fact]
    public async Task All_of_a_shared_draft_that_comes_along_must_be_as_it_was()
    {
        var host = Notes(1);
        FieldHost.Unpublish(host.Items[FieldHost.Id(1)]);
        using var b = await Open(host);
        var review = await b.Check(Words(9), 1);
        var part = host.Items[FieldHost.Id(1)].Parts[""];
        (part.Shared!["heading"], part.SharedRevision) = ("Other", 6);
        Assert.IsType<Outcome.Stale>(await b.Run(review));
        Assert.Empty(host.Real);
    }

    [Fact]
    public async Task A_shared_draft_that_was_added_or_published_meanwhile_ends_the_review()
    {
        foreach (var publish in new[] { true, false })
        {
            var host = Notes(5);
            var part = host.Items[FieldHost.Id(1)].Parts[""];
            FieldHost.Unpublish(host.Items[FieldHost.Id(1)]);
            using var b = await Open(host);
            var review = await b.Check(Words(9), 1);
            if (publish) { (part.Live, part.Shared) = (part.Shared, null); }
            else { part.Own[Spring] = (new() { ["heading"] = "Another", ["words"] = 5 }, 3); }
            Assert.IsType<Outcome.Stale>(await b.Run(review));
            Assert.Empty(host.Real);
        }
    }

    [Fact]
    public async Task A_shared_draft_isnt_left_out_silently_when_the_new_value_is_what_an_empty_changeset_shows()
    {
        var host = Notes(5);
        FieldHost.Unpublish(host.Items[FieldHost.Id(1)]);
        using var b = await Open(host);
        var review = await b.Check(new("words", "null"), 1);
        Assert.Equal(Ids(1), review.TakeOut);
        Assert.IsType<Outcome.Refused>(await b.Run(review));
        Assert.Empty(host.Real);
    }

    [Fact]
    public async Task An_entry_with_languages_that_the_changeset_lacks_whole_must_be_added_first()
    {
        var host = new FieldHost();
        FieldHost.Unpublish(host.Article(1, "One", "en"));
        host.Article(2, "Two", "en");
        using var b = await Open(host, "article");
        foreach (var edit in new[] { new FieldEdit("heading", "\"X\""), Words(9) })
        {
            var review = await b.Check(edit, 1, 2);
            Assert.Equal(Ids(1), review.TakeOut);
            Assert.Contains("Add it to the changeset", Assert.Single(Notes(review, "One"))!);
        }
        Assert.Empty(host.Calls);
    }

    [Fact]
    public async Task A_part_that_is_missing_comes_from_the_shared_draft_and_one_that_is_there_is_shown_as_the_changeset_has_it()
    {
        var host = new FieldHost();
        var (fields, language) = (host.Article(1, "One", "en"), host.Article(2, "Two", "en"));
        FieldHost.Unpublish(fields); FieldHost.Unpublish(language);
        // The first is in the changeset with only the fields that all languages share, and the second with only its language.
        fields.Parts[""].Own[Spring] = (new() { ["words"] = 40 }, 11);
        language.Parts["en"].Own[Spring] = (new() { ["heading"] = "Own" }, 11);
        using var b = await Open(host, "article");
        var words = await b.Check(Words(9), 1, 2);
        Assert.Equal([("One", "40"), ("Own", "1")], Listed(words).Select(c => (c.Title, c.Fields[0].Published)));
        Assert.DoesNotContain(Notes(words, "One"), n => n!.Contains("shared draft", StringComparison.Ordinal));
        Assert.Contains(Notes(words, "Own"), n => n!.Contains("shared draft is added", StringComparison.Ordinal));
        var heading = await b.Check(new("heading", "\"X\""), 1, 2);
        Assert.Equal(["One", "Own"], Listed(heading).Select(c => c.Fields[0].Published));
        Assert.IsType<Outcome.Done>(await b.Run(heading));
        Assert.Equal(("\"X\"", "\"X\""), (host.Value(1, "heading"), host.Value(2, "heading")));
    }

    [Fact]
    public async Task A_language_is_never_made_and_a_field_that_all_share_needs_none()
    {
        var host = new FieldHost();
        host.Article(1, "One", "en", "nb");
        host.Article(2, "Two", "en");
        using var b = await Open(host, "article", "nb");
        var heading = await b.Check(new("heading", "\"X\""), 1, 2);
        Assert.Equal(Ids(2), heading.TakeOut);
        Assert.Contains("has no nb", Listed(heading, "takeOut")[0].Notes[0].Text);
        heading = await b.Check(new("heading", "\"X\""), 1);
        Assert.Equal("nb", (string?)Plan(b.Host.Dry[^1])["steps"]![0]!["locale"]);
        Assert.Contains(heading.Preview.Facts, f => f is { Label: "Language", Value.Text: "nb" });
        var words = await b.Check(Words(9), 1, 2);
        Assert.Empty(words.TakeOut);
        Assert.All(Plan(b.Host.Dry[^1])["steps"]!.AsArray(), s => Assert.False(((JsonObject)s!).ContainsKey("locale")));
        Assert.Contains(words.Preview.Facts, f => f.Label == "Language" && f.Value.Text!.StartsWith("All languages", StringComparison.Ordinal));
        Assert.IsType<Outcome.Done>(await b.Run(words));
        Assert.Equal("9", host.Value(1, "words", locale: "en"));
        Assert.False(host.Items[FieldHost.Id(2)].Parts.ContainsKey("nb"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_entry_without_a_title_in_the_language_is_called_what_it_is_called_in_another(bool changeset)
    {
        var host = new FieldHost();
        host.Article(1, "Hei", "nb");
        host.Article(2, "Uten navn", "nb").Parts["en"] = new() { Live = new() { ["heading"] = null } };
        using var b = await Open(host, "article", changeset: changeset);
        var words = await b.Check(Words(9), 1, 2);
        Assert.Equal(["Hei", "Uten navn"], Listed(words).Select(c => c.Title));
        var heading = await b.Check(new("heading", "\"X\""), 1, 2);
        Assert.Equal(["Hei"], Listed(heading, "takeOut").Select(c => c.Title));
    }

    [Fact]
    public async Task An_entry_without_a_title_anywhere_is_told_from_others_by_its_id()
    {
        var host = Notes(1, 1);
        foreach (var item in host.Items.Values) { item.Parts[""].Live!["heading"] = null; }
        using var b = await Open(host);
        Assert.Equal(Ids(1, 2).Select(id => $"(untitled) {id}"), Listed(await b.Check(Words(9), 1, 2)).Select(c => c.Title));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_entry_of_a_site_without_the_language_is_named_and_doesnt_end_the_check(bool published)
    {
        var host = new FieldHost();
        host.Article(1, "One", "en", "nb");
        var other = host.Article(2, "Two", "en");
        if (!published) { FieldHost.Unpublish(other); }
        host.Lacking[FieldHost.Id(2)] = "nb";
        using var b = await Open(host, "article", "nb");
        var review = await b.Check(new("heading", "\"X\""), 1, 2);
        Assert.Equal(Ids(2), review.TakeOut);
        var named = Assert.Single(Listed(review, "takeOut"));
        Assert.Equal("Two", named.Title);
        Assert.Contains("site locales", named.Notes[0].Text);
    }

    [Fact]
    public async Task Without_a_changeset_a_field_that_all_languages_share_needs_only_one_that_is_published()
    {
        var host = new FieldHost();
        host.Article(1, "One", "nb").Parts["en"] = new() { Shared = new() { ["heading"] = "Draft" } };
        FieldHost.Unpublish(host.Article(2, "Two", "en", "nb"));
        // Live in one, with a shared draft that has another value.
        var third = host.Article(3, "Three", "nb");
        third.Parts["en"] = new() { Shared = new() { ["heading"] = "Draft" } };
        third.Parts[""].Shared = new() { ["words"] = 4 };
        using var b = await Open(host, "article", changeset: false);
        Assert.Equal(Ids(2, 3), (await b.Check(Words(9), 1, 2, 3)).TakeOut);
        var review = await b.Check(Words(9), 1);
        Assert.Empty(review.TakeOut);
        Assert.Equal("1", Listed(review)[0].Fields[0].Published);
        Assert.IsType<Outcome.Done>(await b.Run(review));
        Assert.Equal("9", host.Value(1, "words", b.Target.Changeset!.Id));
        Assert.Empty(host.Items[FieldHost.Id(1)].Parts["en"].Own);
    }

    // Without a changeset, on this machine.

    [Fact]
    public async Task Without_a_changeset_the_plan_makes_it_so_nothing_is_written_before_the_review()
    {
        using var b = await Open(Notes(1, 1), changeset: false);
        var review = await b.Check(Words(9), 1, 2);
        Assert.Empty(b.Host.Real);
        Assert.Single(b.Host.Changesets);
        Assert.Equal(new Destination(null, EditTarget.NewTitle) { Makes = true }, review.Destination);
        Assert.Equal(["title"], ((JsonObject)Plan(b.Host.Dry[0])["changeset"]!).Select(p => p.Key));
        Assert.Null(b.Target.Changeset);
        Assert.IsType<Outcome.Done>(await b.Run(review));
        var made = b.Target.Changeset!;
        Assert.Equal((EditTarget.NewTitle, "9"), (made.Title, b.Host.Value(2, "words", made.Id)));
        Assert.Equal(new Destination(made.Id, EditTarget.NewTitle), (await b.Check(Words(8), 1)).Destination);
        Assert.Equal(2, b.Host.Changesets.Count);
    }

    [Fact]
    public async Task Ones_own_open_changeset_is_found_and_one_that_was_made_meanwhile_ends_the_review()
    {
        using var b = await Open(Notes(1, 1), changeset: false);
        var review = await b.Check(Words(9), 1);
        var own = b.Host.Make(EditTarget.NewTitle);
        Assert.IsType<Outcome.Stale>(await b.Run(review));
        Assert.Empty(b.Host.Real);
        review = await b.Check(Words(9), 1);
        Assert.Equal(own, review.Destination!.Changeset);
        Assert.IsType<Outcome.Done>(await b.Run(review));
        Assert.Equal(2, b.Host.Changesets.Count);
    }

    [Fact]
    public async Task A_published_entry_whose_shared_draft_changes_the_field_isnt_shown_as_a_new_changeset_would_have_it()
    {
        var host = Notes(1, 1, 5);
        host.Items[FieldHost.Id(1)].Parts[""].Shared = new() { ["heading"] = "Note 1", ["words"] = 3 };
        host.Items[FieldHost.Id(2)].Parts[""].Shared = new() { ["heading"] = "Note 2, new", ["words"] = 1 };
        FieldHost.Unpublish(host.Items[FieldHost.Id(3)]);
        using var b = await Open(host, changeset: false);
        Assert.Equal(Ids(1), (await b.Check(Words(9), 1, 2, 3)).TakeOut);
        var review = await b.Check(Words(9), 2, 3);
        Assert.Equal(["1", "5"], Listed(review).Select(c => c.Fields[0].Published));
        Assert.IsType<Outcome.Done>(await b.Run(review));
    }

    [Fact]
    public async Task Without_a_changeset_an_unpublished_entry_with_languages_cant_be_part_of_it()
    {
        var host = new FieldHost();
        FieldHost.Unpublish(host.Article(1, "One", "en", "nb"));
        using var b = await Open(host, "article", changeset: false);
        foreach (var edit in new[] { new FieldEdit("heading", "\"X\""), Words(9) }) { Assert.Equal(Ids(1), (await b.Check(edit, 1)).TakeOut); }
        Assert.Empty(host.Calls);
    }

    [Fact]
    public async Task While_the_answer_about_a_changeset_that_a_plan_makes_is_lost_no_other_is_made()
    {
        using var b = await Open(Notes(1, 1), changeset: false);
        var read = await b.W.GetAsync(FieldHost.Id(2), "en", None);
        var review = await b.Check(Words(9), 1);
        b.Host.Before = c => c.Path == "plans/apply" ? throw new HttpRequestException("reset") : null;
        Assert.IsType<Outcome.Unknown>(await b.Run(review));
        b.Host.Before = null;
        Assert.IsType<SaveOutcome.Refused>(await b.W.SaveAsync(b.Target, new(read, [Words(3)]), None));
        await Assert.ThrowsAsync<DevToolsException>(() => b.Check(Words(8), 2));
        Assert.Single(b.Host.Changesets);
        Assert.IsType<Outcome.Done>(await b.Run(review));
        Assert.IsType<SaveOutcome.Saved>(await b.W.SaveAsync(b.Target, new(read, [Words(3)]), None));
        Assert.Equal(2, b.Host.Changesets.Count);
    }

    [Fact]
    public async Task A_save_goes_on_when_the_plan_that_was_to_make_the_changeset_never_arrived()
    {
        using var b = await Open(Notes(1, 1), changeset: false);
        var read = await b.W.GetAsync(FieldHost.Id(2), "en", None);
        var review = await b.Check(Words(9), 1);
        b.Host.Before = c => c.Path == "plans/apply" ? throw new HttpRequestException("reset") : null;
        Assert.IsType<Outcome.Unknown>(await b.Run(review));
        b.Host.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.IsType<SaveOutcome.Saved>(await b.W.SaveAsync(b.Target, new(read, [Words(3)]), None));
    }

    [Fact]
    public async Task An_entry_whose_save_has_no_answer_waits_for_that_one()
    {
        using var b = await Open(Notes(1, 1));
        var read = await b.W.GetAsync(FieldHost.Id(1), "en", None, Spring);
        var review = await b.Check(Words(9), 1, 2);
        b.Host.Before = c => c.Method == "PATCH" ? throw new HttpRequestException("reset") : null;
        Assert.IsType<SaveOutcome.Unknown>(await b.W.SaveAsync(b.Target, new(read, [Words(3)]), None));
        Assert.IsType<Outcome.Stale>(await b.Run(review));
        Assert.Contains("no answer", (await Assert.ThrowsAsync<DevToolsException>(() => b.Check(Words(9), 1, 2))).Message);
        Assert.DoesNotContain(b.Host.Real, c => c.Path == "plans/apply");
    }

    // Who may, and where.

    [Theory]
    [InlineData("production", "https://cms.example.com/", Consent.Name)]
    [InlineData("staging", "https://cms.example.com/", Consent.Click)]
    [InlineData("development", "http://localhost:5000/", Consent.Enter)]
    public async Task The_plans_table_says_who_is_asked(string kind, string url, Consent consent)
    {
        var host = Notes(1);
        (host.Kind, host.Url) = (kind, url);
        using var b = await Open(host, name: "main");
        var review = await b.Check(Words(9), 1);
        Assert.Equal(consent, review.Consent);
        if (consent == Consent.Name)
        {
            Assert.IsType<Outcome.Refused>(await b.Run(review));
            Assert.IsType<Outcome.Refused>(await b.Run(review, "Main"));
            Assert.Empty(host.Real);
        }
        Assert.IsType<Outcome.Done>(await b.Run(review, "main"));
    }

    [Fact]
    public async Task Leave_that_ended_and_targets_and_tables_of_others_write_nothing()
    {
        var host = Notes(1);
        (host.Kind, host.Url) = ("staging", "https://cms.example.com/");
        using var b = await Open(host);
        var review = await b.Check(Words(9), 1);
        var later = await b.W.EditAsync(Spring, null, None);
        Assert.IsType<Outcome.Stale>(await b.Run(review));
        await Assert.ThrowsAsync<DevToolsException>(() => b.Check(Words(9), 1));
        host.Clock.Advance(TimeSpan.FromHours(2));
        await Assert.ThrowsAsync<DevToolsException>(() => b.W.CheckFieldAsync(later, b.Table, Ids(1), Words(9), None));

        using var other = await Open(host);
        await Assert.ThrowsAsync<ArgumentException>(() => b.W.CheckFieldAsync(other.Target, b.Table, Ids(1), Words(9), None));
        await Assert.ThrowsAsync<ArgumentException>(() => other.W.CheckFieldAsync(other.Target, b.Table, Ids(1), Words(9), None));
        await Assert.ThrowsAsync<ArgumentException>(() => other.W.RunAsync(review, null, None));
        Assert.Empty(host.Real);
    }

    [Fact]
    public async Task A_field_that_the_host_withholds_isnt_written_over()
    {
        using var b = await Open(Notes(1));
        b.Host.Withheld = "words";
        var review = await b.Check(Words(9), 1);
        Assert.Equal(Ids(1), review.TakeOut);
        Assert.Contains("doesn't show you", Assert.Single(Notes(review, "Note 1"))!);
        Assert.Empty(b.Host.Calls);
    }

    [Fact]
    public async Task An_entry_of_another_type_is_refused()
    {
        var host = Notes(1);
        host.Article(2, "Two", "en");
        using var b = await Open(host);
        Assert.Equal(Ids(2), (await b.Check(Words(9), 1, 2)).TakeOut);
        Assert.Empty(host.Calls);
    }

    [Fact]
    public async Task Stopping_before_it_is_sent_sends_nothing_and_the_review_still_holds()
    {
        using var b = await Open(Notes(1));
        var review = await b.Check(Words(9), 1);
        using var stop = new CancellationTokenSource();
        b.Host.Reading = _ => stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b.W.RunAsync(review, null, stop.Token));
        Assert.Empty(b.Host.Real);
        b.Host.Reading = null;
        Assert.IsType<Outcome.Done>(await b.Run(review));
    }

    [Fact]
    public async Task Stopping_while_the_host_asks_to_wait_leaves_nothing_in_doubt()
    {
        using var b = await Open(Notes(1, 1), changeset: false);
        var read = await b.W.GetAsync(FieldHost.Id(2), "en", None);
        var review = await b.Check(Words(9), 1);
        using var stop = new CancellationTokenSource();
        b.Host.Before = _ => Reply.Json("""{"type":"urn:aronia:problem:rateLimited","status":429,"reason":"rateLimited","detail":"Wait."}""", 429);
        b.Host.Waiting = () => { stop.Cancel(); return Task.FromCanceled(stop.Token); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b.W.RunAsync(review, null, stop.Token));
        (b.Host.Before, b.Host.Waiting) = (null, null);
        // The host refused the call, so it holds no save back.
        Assert.IsType<SaveOutcome.Saved>(await b.W.SaveAsync(b.Target, new(read, [Words(3)]), None));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stopping_while_asking_again_doesnt_say_that_nothing_was_sent(bool atOnce)
    {
        using var b = await Open(Notes(1));
        var review = await b.Check(Words(9), 1);
        b.Host.Lose = c => !c.Dry;
        Assert.IsType<Outcome.Unknown>(await b.Run(review));
        b.Host.Lose = _ => false;
        using var stop = new CancellationTokenSource();
        if (atOnce) { stop.Cancel(); }
        b.Host.Reading = _ => stop.Cancel();
        Assert.IsType<Outcome.Unknown>(await b.W.RunAsync(review, null, stop.Token));
        b.Host.Reading = null;
        Assert.IsType<Outcome.Done>(await b.Run(review));
        Assert.Single(b.Host.Real.Select(c => c.Key).Distinct());
    }

    [Fact]
    public async Task A_rate_limit_in_the_middle_of_the_reading_is_waited_for()
    {
        using var b = await Open(Notes([.. Enumerable.Repeat(1, 40)]));
        var (reads, waits) = (0, 0);
        b.Host.Limit = () => ++reads is 20 or 60;
        b.Host.Waiting = () => { Interlocked.Increment(ref waits); return Task.CompletedTask; };
        var review = await b.Check(Words(9), [.. Enumerable.Range(1, 40)]);
        Assert.Equal((40, 0), (Listed(review).Count, review.TakeOut.Count));
        Assert.IsType<Outcome.Done>(await b.Run(review));
        Assert.Equal(2, waits);
        Assert.Single(b.Host.Real);
    }

    [Fact]
    public async Task A_very_large_value_is_refused_before_it_is_sent_when_the_plan_would_be_too_large()
    {
        using var b = await Open(Notes([.. Enumerable.Repeat(1, 40)]));
        var text = new FieldEdit("heading", $"\"{new string('x', 1_000_000)}\"");
        Assert.Contains("30 MB", (await Assert.ThrowsAsync<DevToolsException>(() => b.Check(text, [.. Enumerable.Range(1, 40)]))).Message);
        Assert.Empty(b.Host.Calls);
        var review = await b.Check(text, 1, 2);
        Assert.All(Listed(review), c => Assert.True(c.Fields[0].Draft!.Length < 3000));
        Assert.IsType<Outcome.Done>(await b.Run(review));
        Assert.Equal(1_000_002, b.Host.Value(2, "heading").Length);
    }
}
