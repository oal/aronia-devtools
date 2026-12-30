using System.Text.Json;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class SetupCheckTests
{
    private static CliAnswer Answer(string? json, int exitCode = 0, string error = "") =>
        new(exitCode, json is null ? null : JsonDocument.Parse(json), error);

    [Fact]
    public void ExitCodeFiveWithOkTrueIsANormalReport()
    {
        using var answer = Answer("""
            {"ok":true,"data":{"findings":[{"check":"cli","severity":"ok","message":"aronia 0.4.0.","fix":null}],"errors":0,"warnings":0},"meta":{"version":"0.4.0"}}
            """, exitCode: 5);

        var before = DateTimeOffset.UtcNow;
        var report = SetupCheck.Read(answer);

        Assert.Equal("0.4.0", report.ToolVersion);
        Assert.True(report.At >= before && report.At <= DateTimeOffset.UtcNow.AddSeconds(5));
        var finding = Assert.Single(report.Findings);
        Assert.Equal("cli", finding.Check);
        Assert.Equal(FindingTone.Ok, finding.Tone);
        Assert.Equal("aronia 0.4.0.", finding.Message);
        Assert.Null(finding.Fix);
        Assert.Null(finding.Environment);
    }

    [Fact]
    public void ErrorsComeFirstThenWarningsThenTheRestInTheCLIsOrder()
    {
        using var answer = Answer("""
            {
              "ok": true,
              "data": {
                "findings": [
                  {"check":"a","severity":"ok","message":"ok-1","fix":null},
                  {"check":"b","severity":"warning","message":"warn-1","fix":null},
                  {"check":"c","severity":"info","message":"info-1","fix":null},
                  {"check":"d","severity":"error","message":"error-1","fix":null},
                  {"check":"e","severity":"error","message":"error-2","fix":null},
                  {"check":"f","severity":"warning","message":"warn-2","fix":null},
                  {"check":"g","severity":"ok","message":"ok-2","fix":null},
                  {"check":"h","severity":"surprise","message":"unknown","fix":null}
                ],
                "errors": 2,
                "warnings": 3
              },
              "meta": { "version": "0.4.0" }
            }
            """, exitCode: 5);

        var report = SetupCheck.Read(answer);

        Assert.Equal(
            ["error-1", "error-2", "warn-1", "warn-2", "unknown", "ok-1", "info-1", "ok-2"],
            report.Findings.Select(f => f.Message));
        Assert.Equal(
            [FindingTone.Error, FindingTone.Error, FindingTone.Warning, FindingTone.Warning, FindingTone.Warning, FindingTone.Ok, FindingTone.Info, FindingTone.Ok],
            report.Findings.Select(f => f.Tone));
    }

    [Theory]
    [InlineData("unauthenticated", Failure.NotSignedIn)]
    [InlineData("refused", Failure.Refused)]
    [InlineData("not_found", Failure.NotFound)]
    [InlineData("unavailable", Failure.Unreachable)]
    [InlineData("rate_limited", Failure.Unreachable)]
    [InlineData("usage", Failure.Unexpected)]
    [InlineData("internal", Failure.Unexpected)]
    public void OkFalseThrowsTheCLIsMessageAndHint(string code, Failure failure)
    {
        using var answer = Answer($$$"""
            {"ok":false,"error":{"code":"{{{code}}}","reason":"test","message":"The CLI said no.","hint":"Try this.","fix":null,"details":[]},"meta":{"version":"0.4.0"}}
            """, exitCode: 0);

        var error = Assert.Throws<DevToolsException>(() => SetupCheck.Read(answer));

        Assert.Equal(failure, error.Failure);
        Assert.Equal("The CLI said no.", error.Message);
        Assert.Equal("Try this.", error.Hint);
    }

    [Fact]
    public void AnOkFalseWithoutAMessageShowsTheEndOfStderr()
    {
        using var answer = Answer("""
            {"ok":false,"error":{"code":"internal","reason":"test","message":null,"hint":null},"meta":{"version":"0.4.0"}}
            """, error: "line one\nlast line\n");

        var error = Assert.Throws<DevToolsException>(() => SetupCheck.Read(answer));

        Assert.Equal(Failure.Unexpected, error.Failure);
        Assert.Equal("line one\nlast line", error.Message);
    }

    [Fact]
    public void WithoutAnEnvelopeShowsTheEndOfStderr()
    {
        using var answer = Answer(null, exitCode: 1, error: "first line\nlast line\n");

        var error = Assert.Throws<DevToolsException>(() => SetupCheck.Read(answer));

        Assert.Equal(Failure.Unexpected, error.Failure);
        Assert.Equal("first line\nlast line", error.Message);
    }

    [Fact]
    public void AVeryLongStderrKeepsOnlyItsEnd()
    {
        using var answer = Answer(null, exitCode: 1, error: new string('x', 20_000) + "THE END\n");

        var error = Assert.Throws<DevToolsException>(() => SetupCheck.Read(answer));

        Assert.EndsWith("THE END", error.Message, StringComparison.Ordinal);
        Assert.True(error.Message.Length <= 8 * 1024);
    }

    [Fact]
    public void WithoutAnEnvelopeAndNoStderrSaysTheExitCode()
    {
        using var answer = Answer(null, exitCode: 42);

        var error = Assert.Throws<DevToolsException>(() => SetupCheck.Read(answer));

        Assert.Equal(Failure.Unexpected, error.Failure);
        Assert.Contains("42", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingToolsSaysToRestoreThem()
    {
        using var answer = Answer(null, exitCode: 1, error: "Could not execute because the specified command or file was not found.\nRun `dotnet tool restore` to install the project's tools.\n");

        var error = Assert.Throws<DevToolsException>(() => SetupCheck.Read(answer));

        Assert.Equal(Failure.Unexpected, error.Failure);
        Assert.Equal("The project's tools aren't installed yet", error.Message);
        Assert.Equal("dotnet tool restore", error.Hint);
    }

    [Fact]
    public void AFixIsACommandOrASentenceAndBothStayAsTheyAre()
    {
        using var answer = Answer("""
            {
              "ok": true,
              "data": {
                "findings": [
                  {"check":"a","severity":"ok","message":"command","fix":{"command":"dotnet build Example.Model"}},
                  {"check":"b","severity":"ok","message":"sentence","fix":{"command":"Restart the host after building the model"}},
                  {"check":"c","severity":"ok","message":"plain","fix":"aronia doctor"},
                  {"check":"d","severity":"ok","message":"none","fix":null},
                  {"check":"e","severity":"ok","message":"empty","fix":{}}
                ],
                "errors": 0,
                "warnings": 0
              },
              "meta": { "version": "0.4.0" }
            }
            """);

        var report = SetupCheck.Read(answer);

        Assert.Equal(
            ["dotnet build Example.Model", "Restart the host after building the model", "aronia doctor", null, null],
            report.Findings.Select(f => f.Fix));
    }

    [Fact]
    public void ControlCharactersBidiAndHalfASurrogatePairAreMadeSafe()
    {
        using var answer = Answer("""
            {
              "ok": true,
              "data": {
                "findings": [
                  {
                    "check": "bad\u001b[31m",
                    "severity": "error",
                    "message": "bad\u001b[31m and \ud83d and \u202e end",
                    "fix": {"command":"fix \u0007 \ud83d"},
                    "environment": "local\u001b[0m"
                  }
                ],
                "errors": 1,
                "warnings": 0
              },
              "meta": { "version": "0.4.0\u001b" }
            }
            """);

        var report = SetupCheck.Read(answer);

        var finding = Assert.Single(report.Findings);
        Assert.Equal("bad\\u001b[31m", finding.Check);
        Assert.Contains("bad\\u001b[31m", finding.Message, StringComparison.Ordinal);
        Assert.Contains('\uFFFD', finding.Message);
        Assert.Contains("\\u202e", finding.Message, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', finding.Message);
        Assert.Equal("fix \\u0007 \uFFFD", finding.Fix);
        Assert.Equal("local\\u001b[0m", finding.Environment);
        Assert.Equal("0.4.0\\u001b", report.ToolVersion);
        Assert.True(IsWellFormed(finding.Message));
        Assert.True(IsWellFormed(finding.Fix!));
    }

    private static bool IsWellFormed(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                {
                    return false;
                }
                i++;
            }
            else if (char.IsLowSurrogate(text[i]))
            {
                return false;
            }
        }
        return true;
    }

    [Fact]
    public void EnvironmentIsKeptWhenTheCLIGivesOne()
    {
        using var answer = Answer("""
            {
              "ok": true,
              "data": {
                "findings": [
                  {"check":"signedIn","severity":"warning","message":"Not signed in.","fix":null,"environment":"staging"},
                  {"check":"cli","severity":"ok","message":"aronia 0.4.0.","fix":null}
                ],
                "errors": 0,
                "warnings": 1
              },
              "meta": { "version": "0.4.0" }
            }
            """);

        var report = SetupCheck.Read(answer);

        Assert.Equal("staging", report.Findings.Single(f => f.Check == "signedIn").Environment);
        Assert.Null(report.Findings.Single(f => f.Check == "cli").Environment);
    }

    [Fact]
    public void AMalformedEnvelopeIsUnexpected()
    {
        using var answer = Answer("[1,2,3]", exitCode: 0);

        var error = Assert.Throws<DevToolsException>(() => SetupCheck.Read(answer));

        Assert.Equal(Failure.Unexpected, error.Failure);
    }
}
