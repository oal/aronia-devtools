#pragma warning disable xUnit1051
using System.Text;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class ChangesetDetailTests
{
    private const string BeforeEn = "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6a01";
    private const string AfterEn = "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6a02";
    private const string AfterNb = "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6a03";
    private const string BeforeDe = "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6a04";
    private const string SecondEntry = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f99";
    private const string Author = "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6b01";
    private const string Tag = "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6b02";
    private const string Home = "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6b03";

    private static string PublishedChangeset(string entriesJson = "[]") => $$"""
        {
          "id": "{{PlaceSample.ChangesetId}}",
          "title": "Already published",
          "kind": "named",
          "state": "published",
          "owner": { "kind": "user", "id": "u1", "client": "aronia-cli", "name": "Ada" },
          "publishAt": null,
          "version": 5,
          "contentHash": "sha256:p",
          "createdAt": "2026-01-01T10:00:00Z",
          "updatedAt": "2026-01-02T10:00:00Z",
          "publishedAt": "2026-01-02T10:00:00Z",
          "failure": null,
          "entries": {{entriesJson}},
          "conflicts": 0,
          "review": { "requested": null, "approvals": [], "rejected": null, "approved": false, "approvalStale": false, "approvalPath": "/x" },
          "sites": ["main"]
        }
        """;

    [Fact(Timeout = 20000)]
    public async Task PublishedCompareShowsFieldChangesAcrossPartsAndIgnoresDerivedReferenceChanges()
    {
        var changeset = PublishedChangeset($$"""
            [
              {
                "id": "{{PlaceSample.EntryId}}",
                "type": "article",
                "title": "The title",
                "created": false,
                "parts": [],
                "changes": []
              }
            ]
            """);
        var comparePage1 = $$"""
            {
              "changeset": "{{PlaceSample.ChangesetId}}",
              "state": "published",
              "entries": [
                {
                  "entry": "{{PlaceSample.EntryId}}",
                  "type": "article",
                  "title": "The title",
                  "kind": "changed",
                  "parts": [
                    { "locale": "en", "before": "{{BeforeEn}}", "after": "{{AfterEn}}", "current": "{{AfterEn}}" },
                    { "locale": "nb", "before": null, "after": "{{AfterNb}}", "current": "{{AfterNb}}" },
                    { "locale": "de", "before": "{{BeforeDe}}", "after": null, "current": null }
                  ],
                  "pages": [
                    { "site": "main", "locale": "en", "path": "/news/story", "key": "a0", "previousPath": "/story" },
                    { "site": "main", "locale": "nb", "path": null, "key": null, "previousPath": "/nyheter/gammel" }
                  ],
                  "changedAgain": { "by": { "kind": "user", "id": "u2", "client": "aronia-cli", "name": "Grace" }, "at": "2026-02-01T10:00:00Z" },
                  "beforeMissing": false
                }
              ],
              "total": 2,
              "next": "compare-next",
              "publishedAt": "2026-01-02T10:00:00Z",
              "publishedBy": { "kind": "user", "id": "u1", "client": "aronia-cli", "name": "Ada" },
              "visibility": "current"
            }
            """;
        var comparePage2 = $$"""
            {
              "changeset": "{{PlaceSample.ChangesetId}}",
              "state": "published",
              "entries": [
                {
                  "entry": "{{SecondEntry}}",
                  "type": "article",
                  "title": "Second",
                  "kind": "created",
                  "parts": [
                    { "locale": "en", "before": null, "after": "{{AfterEn}}", "current": "{{AfterEn}}" }
                  ],
                  "pages": [],
                  "changedAgain": null,
                  "beforeMissing": false
                }
              ],
              "total": 2,
              "next": null,
              "publishedAt": "2026-01-02T10:00:00Z",
              "publishedBy": { "kind": "user", "id": "u1", "client": "aronia-cli", "name": "Ada" },
              "visibility": "current"
            }
            """;
        var beforeFields = $$"""
            {
              "heading": "Old",
              "summary": "Same",
              "author": { "id": "{{Author}}", "type": "author", "sys": { "title": "Ada", "url": "/authors/ada", "locale": "en" } },
              "tags": [{ "id": "{{Tag}}", "type": "tag", "sys": { "title": "One", "url": "/tags/one", "locale": "en" } }],
              "stats": { "z": 1, "a": 2 },
              "body": {
                "type": "doc",
                "attrs": { "schemaVersion": 1 },
                "content": [
                  {
                    "type": "paragraph",
                    "content": [
                      {
                        "type": "text",
                        "text": "Hello",
                        "marks": [
                          {
                            "type": "link",
                            "attrs": {
                              "kind": "internal",
                              "ref": { "id": "{{Home}}", "type": "page", "sys": { "title": "Home", "url": "/home", "locale": "en" } },
                              "query": "a=1",
                              "url": "/home?a=1",
                              "locale": "en"
                            }
                          }
                        ]
                      }
                    ]
                  }
                ]
              }
            }
            """;
        var afterFields = $$"""
            {
              "heading": "New",
              "summary": "Same",
              "author": { "id": "{{Author}}", "type": "author", "sys": { "title": "Ada Renamed", "url": "/authors/ada-new", "locale": "nb" } },
              "tags": [{ "id": "{{Tag}}", "type": "tag", "sys": { "title": "One Renamed", "url": "/tags/one-new", "locale": "en" } }],
              "stats": { "a": 2, "z": 1 },
              "body": {
                "type": "doc",
                "attrs": { "schemaVersion": 1 },
                "content": [
                  {
                    "type": "paragraph",
                    "content": [
                      {
                        "type": "text",
                        "text": "Hello",
                        "marks": [
                          {
                            "type": "link",
                            "attrs": {
                              "kind": "internal",
                              "ref": { "id": "{{Home}}", "type": "page", "sys": { "title": "Home renamed", "url": "/home-new", "locale": "en" } },
                              "query": "a=1",
                              "url": "/home-new?a=1",
                              "locale": "nb"
                            }
                          }
                        ]
                      }
                    ]
                  }
                ]
              }
            }
            """;
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = request.RequestUri.Query;
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}")
            {
                return Reply.Json(changeset);
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}/compare")
            {
                return Reply.Json(query.Contains("cursor=compare-next", StringComparison.Ordinal) ? comparePage2 : comparePage1);
            }
            if (path == $"/api/authoring/v1/entries/{PlaceSample.EntryId}/versions/{BeforeEn}")
            {
                return Reply.Json(PlaceSample.Version(PlaceSample.EntryId, BeforeEn, beforeFields));
            }
            if (path == $"/api/authoring/v1/entries/{PlaceSample.EntryId}/versions/{AfterEn}")
            {
                return Reply.Json(PlaceSample.Version(PlaceSample.EntryId, AfterEn, afterFields));
            }
            if (path == $"/api/authoring/v1/entries/{SecondEntry}/versions/{AfterEn}")
            {
                return Reply.Json(PlaceSample.Version(SecondEntry, AfterEn, """{"heading":"Fresh"}"""));
            }
            if (path == $"/api/authoring/v1/entries/{PlaceSample.EntryId}/versions/{AfterNb}")
            {
                return Reply.Json(PlaceSample.Version(PlaceSample.EntryId, AfterNb, """{"heading":"Hei"}"""));
            }
            if (path == $"/api/authoring/v1/entries/{PlaceSample.EntryId}/versions/{BeforeDe}")
            {
                return Reply.Json(PlaceSample.Version(PlaceSample.EntryId, BeforeDe, """{"heading":"Hallo"}"""));
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);

        var detail = await workspace.RecordAsync("changesets", PlaceSample.ChangesetId, CancellationToken.None);
        Assert.Equal(("published", Tone.Good), (detail.State?.Text, detail.State?.Tone));
        Assert.Single(PlaceSample.Section<RecordsSection>(detail, "entries").Records);
        var diff = PlaceSample.Section<ChangesSection>(detail, "diff");
        Assert.Equal("compare:compare-next", diff.Next);
        Assert.Equal(2, diff.Total);
        var change = Assert.Single(diff.Changes);
        Assert.Equal("The title", change.Title);
        Assert.Equal(("update", Tone.Plain), (change.Action.Text, change.Action.Tone));
        var target = Assert.IsType<EntryTarget>(change.Target);
        Assert.Equal(new EntryRef(Guid.Parse(PlaceSample.EntryId), "article", "The title"), target.Entry);

        Assert.Contains(change.Fields, f => f == new FieldChange("[en] heading", "Old", "New"));
        Assert.Contains(change.Fields, f => f == new FieldChange("[nb] heading", null, "Hei"));
        Assert.Contains(change.Fields, f => f == new FieldChange("[de] heading", "Hallo", null));
        Assert.DoesNotContain(change.Fields, f => f.Key.Contains("author", StringComparison.Ordinal));
        Assert.DoesNotContain(change.Fields, f => f.Key.Contains("tags", StringComparison.Ordinal));
        Assert.DoesNotContain(change.Fields, f => f.Key.Contains("stats", StringComparison.Ordinal));
        Assert.DoesNotContain(change.Fields, f => f.Key.Contains("body", StringComparison.Ordinal));

        Assert.Contains(change.Notes, n => n.Text!.Contains("Moved from /story to /news/story", StringComparison.Ordinal));
        Assert.Contains(change.Notes, n => n.Text!.Contains("Page taken down at /nyheter/gammel", StringComparison.Ordinal));
        Assert.Contains(change.Notes, n => n.Text!.Contains("Published again since by Grace", StringComparison.Ordinal));
        Assert.Contains(change.Notes, n => n.Text!.Contains("Unpublished [de]", StringComparison.Ordinal));

        var compareRequests = handler.Requests.Where(r => r.PathAndQuery.Contains("/compare?", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(compareRequests);
        Assert.All(compareRequests, r => Assert.Contains("limit=10", r.PathAndQuery, StringComparison.Ordinal));
        Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery.Contains("/diff", StringComparison.Ordinal));
        Assert.Equal(4, handler.Requests.Count(r => r.PathAndQuery.Contains("/versions/", StringComparison.Ordinal)));

        var more = await workspace.MoreAsync("changesets", PlaceSample.ChangesetId, "diff", diff.Next!, CancellationToken.None);
        var page2 = Assert.IsType<ChangesSection>(more);
        Assert.Equal("diff", page2.Key);
        Assert.Null(page2.Next);
        var second = Assert.Single(page2.Changes);
        Assert.Equal("Second", second.Title);
        Assert.Equal(("create", Tone.Good), (second.Action.Text, second.Action.Tone));
        Assert.Contains(second.Fields, f => f == new FieldChange("[en] heading", null, "Fresh"));
        Assert.Contains(handler.Requests, r => r.PathAndQuery.Contains("/compare?", StringComparison.Ordinal)
            && r.PathAndQuery.Contains("cursor=compare-next", StringComparison.Ordinal));
        Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery.Contains("/diff", StringComparison.Ordinal));
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact(Timeout = 20000)]
    public async Task PublishedCompareUsesPagesOfTenAndReadsAtMostSixVersionsAtOnce()
    {
        var compare = new StringBuilder();
        var changesetEntries = new List<string>();
        compare.Append("{\"changeset\":\"").Append(PlaceSample.ChangesetId).Append("\",\"state\":\"published\",\"entries\":[");
        var versionIndex = 0;
        var navigations = new List<string>();
        for (var i = 0; i < 10; i++)
        {
            var entry = new Guid(100 + i, 0, 0, new byte[8]).ToString();
            changesetEntries.Add($"{{\"id\":\"{entry}\",\"type\":\"article\",\"title\":\"Entry {i}\",\"created\":false,\"parts\":[],\"changes\":[]}}");
            if (i > 0)
            {
                compare.Append(',');
            }
            compare.Append("{\"entry\":\"").Append(entry).Append("\",\"type\":\"article\",\"title\":\"Entry ").Append(i).Append("\",\"kind\":\"changed\",\"parts\":[");
            for (var p = 0; p < 2; p++)
            {
                if (p > 0)
                {
                    compare.Append(',');
                }
                var before = new Guid(1000 + versionIndex++, 0, 0, new byte[8]).ToString();
                var after = new Guid(1000 + versionIndex++, 0, 0, new byte[8]).ToString();
                navigations.Add($"/api/authoring/v1/entries/{entry}/versions/{before}");
                navigations.Add($"/api/authoring/v1/entries/{entry}/versions/{after}");
                compare.Append($"{{\"locale\":\"{(p == 0 ? "en" : "nb")}\",\"before\":\"{before}\",\"after\":\"{after}\",\"current\":\"{after}\"}}");
            }
            compare.Append("],\"pages\":[],\"changedAgain\":null,\"beforeMissing\":false}");
        }
        compare.Append("],\"total\":10,\"next\":null,\"publishedAt\":\"2026-01-02T10:00:00Z\",\"publishedBy\":null,\"visibility\":\"current\"}");
        var versions = navigations.ToHashSet(StringComparer.Ordinal);
        var active = 0;
        var maxActive = 0;
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta")
            {
                return Reply.Json(PlaceSample.Meta());
            }
            if (path == "/api/authoring/v1/schema")
            {
                return Reply.Json(Sample.Schema(Sample.Type("article", "entry")));
            }
            if (path == "/api/authoring/v1/sites")
            {
                return Reply.Json(Sample.Sites("en,nb"));
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}")
            {
                return Reply.Json(PublishedChangeset("[" + string.Join(",", changesetEntries) + "]"));
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}/compare")
            {
                return Reply.Json(compare.ToString());
            }
            if (versions.Contains(path))
            {
                var now = Interlocked.Increment(ref active);
                int seen;
                do
                {
                    seen = Volatile.Read(ref maxActive);
                }
                while (Interlocked.CompareExchange(ref maxActive, Math.Max(seen, now), seen) != seen);
                try
                {
                    await Task.Delay(20, ct);
                    var parts = path.Split('/');
                    return Reply.Json(PlaceSample.Version(parts[5], parts[7], "{}"));
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            }
            return Reply.Problem(404, "not found");
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var beforeCount = handler.Requests.Count;
        var detail = await workspace.RecordAsync("changesets", PlaceSample.ChangesetId, CancellationToken.None);
        var made = handler.Requests.Count - beforeCount;
        var diff = PlaceSample.Section<ChangesSection>(detail, "diff");
        Assert.Equal(10, diff.Changes.Count);
        Assert.Equal(42, made);
        Assert.Equal(1, handler.Requests.Skip(beforeCount).Count(r => r.PathAndQuery.EndsWith($"/changesets/{PlaceSample.ChangesetId}", StringComparison.Ordinal)));
        Assert.Equal(1, handler.Requests.Skip(beforeCount).Count(r => r.PathAndQuery.Contains("/compare?", StringComparison.Ordinal)));
        Assert.Contains(handler.Requests.Skip(beforeCount), r => r.PathAndQuery.Contains("/compare?limit=10", StringComparison.Ordinal));
        Assert.Equal(40, handler.Requests.Skip(beforeCount).Count(r => r.PathAndQuery.Contains("/versions/", StringComparison.Ordinal)));
        Assert.Equal(40, handler.Requests.Skip(beforeCount).Where(r => r.PathAndQuery.Contains("/versions/", StringComparison.Ordinal)).Select(r => r.PathAndQuery).Distinct().Count());
        Assert.InRange(maxActive, 2, ChangesetListing.VersionConcurrency);
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact(Timeout = 20000)]
    public async Task PublishedCompareReadsEachVersionOnlyOnceInAPage()
    {
        var v1 = "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6c01";
        var v2 = "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6c02";
        var v3 = "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6c03";
        var compare = $$"""
            {
              "changeset": "{{PlaceSample.ChangesetId}}",
              "state": "published",
              "entries": [
                {
                  "entry": "{{PlaceSample.EntryId}}",
                  "type": "article",
                  "title": "One",
                  "kind": "changed",
                  "parts": [{ "locale": "en", "before": "{{v1}}", "after": "{{v2}}", "current": "{{v2}}" }],
                  "pages": [],
                  "changedAgain": null,
                  "beforeMissing": false
                },
                {
                  "entry": "{{SecondEntry}}",
                  "type": "article",
                  "title": "Two",
                  "kind": "changed",
                  "parts": [{ "locale": "en", "before": "{{v1}}", "after": "{{v3}}", "current": "{{v3}}" }],
                  "pages": [],
                  "changedAgain": null,
                  "beforeMissing": false
                }
              ],
              "total": 2,
              "next": null
            }
            """;
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}")
            {
                return Reply.Json(PublishedChangeset());
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}/compare")
            {
                return Reply.Json(compare);
            }
            if (path.EndsWith("/versions/" + v1, StringComparison.Ordinal))
            {
                return Reply.Json(PlaceSample.Version(PlaceSample.EntryId, v1, """{"heading":"Old"}"""));
            }
            if (path.EndsWith("/versions/" + v2, StringComparison.Ordinal))
            {
                return Reply.Json(PlaceSample.Version(PlaceSample.EntryId, v2, """{"heading":"One"}"""));
            }
            if (path.EndsWith("/versions/" + v3, StringComparison.Ordinal))
            {
                return Reply.Json(PlaceSample.Version(SecondEntry, v3, """{"heading":"Two"}"""));
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var detail = await workspace.RecordAsync("changesets", PlaceSample.ChangesetId, CancellationToken.None);
        var diff = PlaceSample.Section<ChangesSection>(detail, "diff");
        Assert.Equal(2, diff.Changes.Count);
        Assert.Equal(3, handler.Requests.Count(r => r.PathAndQuery.Contains("/versions/", StringComparison.Ordinal)));
        Assert.Single(handler.Requests, r => r.PathAndQuery.EndsWith("/versions/" + v1, StringComparison.Ordinal));
        Assert.Contains(diff.Changes[0].Fields, f => f == new FieldChange("[en] heading", "Old", "One"));
        Assert.Contains(diff.Changes[1].Fields, f => f == new FieldChange("[en] heading", "Old", "Two"));
    }

    [Fact(Timeout = 20000)]
    public async Task PublishedCompareKeepsOtherEntriesWhenAVersionCannotBeRead()
    {
        var badVersion = "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6d01";
        var goodBefore = "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6d02";
        var goodAfter = "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6d03";
        var goodAfter2 = "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6d04";
        var compare = $$"""
            {
              "changeset": "{{PlaceSample.ChangesetId}}",
              "state": "published",
              "entries": [
                {
                  "entry": "{{PlaceSample.EntryId}}",
                  "type": "article",
                  "title": "Broken",
                  "kind": "changed",
                  "parts": [{ "locale": "en", "before": "{{badVersion}}", "after": "{{goodAfter}}", "current": "{{goodAfter}}" }],
                  "pages": [],
                  "changedAgain": null,
                  "beforeMissing": false
                },
                {
                  "entry": "{{SecondEntry}}",
                  "type": "article",
                  "title": "Fine",
                  "kind": "changed",
                  "parts": [{ "locale": "en", "before": "{{goodBefore}}", "after": "{{goodAfter2}}", "current": "{{goodAfter2}}" }],
                  "pages": [],
                  "changedAgain": null,
                  "beforeMissing": false
                }
              ],
              "total": 2,
              "next": null
            }
            """;
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}")
            {
                return Reply.Json(PublishedChangeset());
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}/compare")
            {
                return Reply.Json(compare);
            }
            if (path.EndsWith("/versions/" + badVersion, StringComparison.Ordinal))
            {
                return PlaceSample.Refused("missingPermission", "Cannot read this version", "Ask the owner");
            }
            if (path.EndsWith("/versions/" + goodBefore, StringComparison.Ordinal))
            {
                return Reply.Json(PlaceSample.Version(SecondEntry, goodBefore, """{"heading":"Old"}"""));
            }
            if (path.EndsWith("/versions/" + goodAfter, StringComparison.Ordinal))
            {
                return Reply.Json(PlaceSample.Version(PlaceSample.EntryId, goodAfter, """{"heading":"Broken"}"""));
            }
            if (path.EndsWith("/versions/" + goodAfter2, StringComparison.Ordinal))
            {
                return Reply.Json(PlaceSample.Version(SecondEntry, goodAfter2, """{"heading":"Fine"}"""));
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var detail = await workspace.RecordAsync("changesets", PlaceSample.ChangesetId, CancellationToken.None);
        var diff = PlaceSample.Section<ChangesSection>(detail, "diff");
        Assert.Equal(2, diff.Changes.Count);
        Assert.Contains(diff.Changes[0].Notes, n => n.Text!.Contains("Couldn't read version " + badVersion, StringComparison.Ordinal)
            && n.Text.Contains("Cannot read this version", StringComparison.Ordinal));
        Assert.Contains(diff.Changes[1].Fields, f => f == new FieldChange("[en] heading", "Old", "Fine"));
    }

    [Fact(Timeout = 20000)]
    public async Task PublishedCompareLostSignInInAVersionIsThrown()
    {
        var before = "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6e01";
        var after = "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6e02";
        var compare = $$"""
            {
              "changeset": "{{PlaceSample.ChangesetId}}",
              "state": "published",
              "entries": [
                {
                  "entry": "{{PlaceSample.EntryId}}",
                  "type": "article",
                  "title": "One",
                  "kind": "changed",
                  "parts": [{ "locale": "en", "before": "{{before}}", "after": "{{after}}", "current": "{{after}}" }],
                  "pages": [],
                  "changedAgain": null,
                  "beforeMissing": false
                }
              ],
              "total": 1,
              "next": null
            }
            """;
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}")
            {
                return Reply.Json(PublishedChangeset());
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}/compare")
            {
                return Reply.Json(compare);
            }
            if (path.Contains("/versions/", StringComparison.Ordinal))
            {
                return PlaceSample.NotSignedIn();
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var error = await Assert.ThrowsAsync<DevToolsException>(() => workspace.RecordAsync("changesets", PlaceSample.ChangesetId, CancellationToken.None));
        Assert.Equal(Failure.NotSignedIn, error.Failure);
    }

    [Fact(Timeout = 20000)]
    public async Task PublishedCompareMissingOnAnOlderHostIsANote()
    {
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}")
            {
                return Reply.Json(PublishedChangeset($$"""
                    [{"id":"{{PlaceSample.EntryId}}","type":"article","title":"The title","created":false,"parts":[],"changes":[]}]
                    """));
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}/compare")
            {
                return Reply.Problem(404, "There is no such endpoint.", "Check the host's version.");
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var detail = await workspace.RecordAsync("changesets", PlaceSample.ChangesetId, CancellationToken.None);
        Assert.Single(PlaceSample.Section<RecordsSection>(detail, "entries").Records);
        var diff = PlaceSample.Section<ChangesSection>(detail, "diff");
        Assert.Empty(diff.Changes);
        Assert.Contains("changesets.compare", diff.Note, StringComparison.Ordinal);
        Assert.Contains("There is no such endpoint.", diff.Note, StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public async Task WithheldChangeIsANoteAndHasNoBeforeOrAfter()
    {
        var changeset = $$"""
            {
              "id": "{{PlaceSample.ChangesetId}}",
              "title": "Draft",
              "state": "open",
              "owner": { "kind": "user", "id": "u1", "name": "Ada" },
              "entries": [{ "id": "{{PlaceSample.EntryId}}", "type": "article", "title": "The title", "created": false, "parts": [], "changes": [] }],
              "review": {}
            }
            """;
        var diff = $$"""
            {
              "changeset": "{{PlaceSample.ChangesetId}}",
              "contentHash": "sha256:d",
              "entries": [
                {
                  "entry": "{{PlaceSample.EntryId}}",
                  "type": "article",
                  "title": "The title",
                  "created": false,
                  "parts": [
                    {
                      "locale": "en",
                      "changes": [
                        { "path": "email", "before": null, "after": null, "component": null, "withheld": true },
                        { "path": "heading", "before": "Old", "after": "New", "component": null }
                      ],
                      "conflicts": []
                    }
                  ],
                  "changes": []
                }
              ],
              "total": 1,
              "next": null,
              "state": "open",
              "review": {}
            }
            """;
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}")
            {
                return Reply.Json(changeset);
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}/diff")
            {
                return Reply.Json(diff);
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var detail = await workspace.RecordAsync("changesets", PlaceSample.ChangesetId, CancellationToken.None);
        var change = Assert.Single(PlaceSample.Section<ChangesSection>(detail, "diff").Changes);
        var field = Assert.Single(change.Fields);
        Assert.Equal(new FieldChange("[en] heading", "Old", "New"), field);
        var note = Assert.Single(change.Notes);
        Assert.Equal(Tone.Attention, note.Tone);
        Assert.Contains("Withheld", note.Text, StringComparison.Ordinal);
        Assert.Contains("[en] email", note.Text, StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public async Task StructuralChangesAfterTheFirstPublishUntilAndVisibilityAreNotes()
    {
        var changeset = $$"""
            {
              "id": "{{PlaceSample.ChangesetId}}",
              "title": "Draft",
              "state": "open",
              "owner": { "kind": "user", "id": "u1", "name": "Ada" },
              "entries": [{ "id": "{{PlaceSample.EntryId}}", "type": "article", "title": "The title", "created": false, "parts": [], "changes": [] }],
              "review": {}
            }
            """;
        var diff = $$"""
            {
              "changeset": "{{PlaceSample.ChangesetId}}",
              "contentHash": "sha256:d",
              "entries": [
                {
                  "entry": "{{PlaceSample.EntryId}}",
                  "type": "article",
                  "title": "The title",
                  "created": false,
                  "parts": [],
                  "changes": [
                    { "kind": "move", "locale": null },
                    { "kind": "unpublish", "locale": "nb" },
                    { "kind": "delete", "locale": null }
                  ],
                  "publishUntil": {
                    "parts": [
                      { "locale": "en", "before": "2027-01-01T00:00:00Z", "after": "2027-02-01T00:00:00Z" },
                      { "locale": "nb", "before": null, "after": "2027-03-01T00:00:00Z" }
                    ]
                  },
                  "visibility": {
                    "before": [],
                    "after": ["staff"],
                    "widens": true,
                    "pages": [],
                    "count": 4
                  }
                }
              ],
              "total": 1,
              "next": null,
              "state": "open",
              "review": {}
            }
            """;
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}")
            {
                return Reply.Json(changeset);
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}/diff")
            {
                return Reply.Json(diff);
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var detail = await workspace.RecordAsync("changesets", PlaceSample.ChangesetId, CancellationToken.None);
        var change = Assert.Single(PlaceSample.Section<ChangesSection>(detail, "diff").Changes);
        Assert.Equal(("move", Tone.Plain), (change.Action.Text, change.Action.Tone));
        Assert.Empty(change.Fields);
        Assert.Contains(change.Notes, n => n.Text == "Also: unpublish [nb]");
        Assert.Contains(change.Notes, n => n.Text == "Also: delete");
        Assert.Contains(change.Notes, n => n.Text == "[en] Publish until: 2027-01-01T00:00:00Z → 2027-02-01T00:00:00Z");
        Assert.Contains(change.Notes, n => n.Text == "[nb] Publish until: (none) → 2027-03-01T00:00:00Z");
        Assert.Contains(change.Notes, n => n.Text == "Visibility widens: public → staff" && n.Tone == Tone.Attention);
    }
}
