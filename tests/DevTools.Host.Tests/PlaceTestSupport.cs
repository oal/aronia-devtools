#pragma warning disable xUnit1051
using System.Globalization;
using Aronia.DevTools.Core;
using Xunit;

namespace DevTools.Host.Tests;

internal static class PlaceSample
{
    public const string ChangesetId = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01";
    public const string EntryId = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90";
    public const string RunId = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f91";
    public const string WebhookId = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f92";

    public static string Meta(string? permissionsJson = "[\"*\"]", string? scopesJson = "[\"*\"]", bool restored = false)
    {
        var scopes = scopesJson is null ? "" : $"\"scopes\":{scopesJson},";
        var permissions = permissionsJson is null ? "" : $"\"permissions\":{permissionsJson},";
        return "{\"version\":\"9.9.9\",\"environment\":\"test\",\"catalogHash\":\"h\",\"schemaHash\":\"h\","
            + "\"schemaApplied\":true,\"actor\":{\"kind\":\"user\",\"id\":\"u1\",\"name\":\"Ada\",\"client\":\"aronia-cli\",\"agent\":false,\"token\":\"t1\"},"
            + scopes + permissions + $"\"restored\":{(restored ? "true" : "false")},\"features\":[]}}";
    }

    public static FakeHandler Host(Func<HttpRequestMessage, HttpResponseMessage?> handle, string? meta = null,
        string? schema = null, string? sites = null)
    {
        var schemaBody = schema ?? Sample.Schema(Sample.Type("article", "entry", Sample.Field("heading", "text")));
        var sitesBody = sites ?? Sample.Sites("en,nb");
        return new FakeHandler((request, _) =>
        {
            if (handle(request) is { } handled)
            {
                return handled;
            }
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta")
            {
                return Reply.Json(meta ?? Meta());
            }
            if (path == "/api/authoring/v1/schema")
            {
                return Reply.Json(schemaBody);
            }
            if (path == "/api/authoring/v1/sites")
            {
                return Reply.Json(sitesBody);
            }
            return Reply.Problem(404, "not found");
        });
    }

    public static HttpResponseMessage Refused(string reason, string detail, string? hint = null)
    {
        var body = "{\"type\":\"urn:aronia:problem:refused\",\"title\":\"Refused\",\"status\":403,\"code\":\"refused\","
            + "\"reason\":" + Sample.Json(reason) + ",\"detail\":" + Sample.Json(detail) + ",\"hint\":" + Sample.Json(hint) + ",\"errors\":[]}";
        return Reply.Json(body, 403);
    }

    public static HttpResponseMessage NotSignedIn(string detail = "Token expired") =>
        Reply.Problem(401, detail, "Sign in again");

    public static string Version(string entry, string version, string fieldsJson, string? withheldJson = null) => $$"""
        {
          "entry": "{{entry}}",
          "type": "article",
          "version": {
            "id": "{{version}}",
            "number": 1,
            "locale": "en",
            "kind": "published",
            "reason": null,
            "note": null,
            "changeset": null,
            "actor": { "kind": "user", "id": "u1", "client": "aronia-cli", "name": "Ada" },
            "createdAt": "2026-01-01T00:00:00Z",
            "parents": [],
            "current": false
          },
          "parent": null,
          "fields": {{fieldsJson}},
          "withheld": {{withheldJson ?? "null"}}
        }
        """;

    public static long Ticks(string iso) =>
        DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal).UtcTicks;

    public static Value Cell(RecordList list, int row, string column)
    {
        var index = -1;
        for (var i = 0; i < list.Columns.Count; i++)
        {
            if (list.Columns[i].Key == column)
            {
                index = i;
                break;
            }
        }
        Assert.True(index >= 0, $"No column '{column}'.");
        return list.Records[row].Cells[index];
    }

    public static Value Cell(RecordsSection section, int row, string column)
    {
        var index = -1;
        for (var i = 0; i < section.Columns.Count; i++)
        {
            if (section.Columns[i].Key == column)
            {
                index = i;
                break;
            }
        }
        Assert.True(index >= 0, $"No column '{column}'.");
        return section.Records[row].Cells[index];
    }

    public static Fact Fact(RecordDetail detail, string label)
    {
        var fact = detail.Facts.FirstOrDefault(f => f.Label == label);
        Assert.NotNull(fact);
        return fact!;
    }

    public static T Section<T>(RecordDetail detail, string key) where T : Section
    {
        var section = detail.Sections.FirstOrDefault(s => s.Key == key);
        Assert.NotNull(section);
        return Assert.IsType<T>(section);
    }
}
