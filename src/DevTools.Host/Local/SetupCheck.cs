using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>Reads what <c>aronia doctor</c> answered.</summary>
internal static class SetupCheck
{
    private const int MaxErrorText = 8 * 1024;

    public static SetupReport Read(CliAnswer answer)
    {
        if (answer.Envelope is null)
        {
            var error = answer.Error ?? "";
            if (error.Contains("dotnet tool restore", StringComparison.Ordinal))
            {
                throw new DevToolsException(Failure.Unexpected, "The project's tools aren't installed yet", "dotnet tool restore");
            }
            var end = EndOf(error);
            if (end.Length > 0)
            {
                throw new DevToolsException(Failure.Unexpected, end);
            }
            throw new DevToolsException(Failure.Unexpected, $"The project's CLI ended with exit code {answer.ExitCode} and gave no answer.");
        }

        var root = answer.Envelope.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new DevToolsException(Failure.Unexpected, "The CLI's answer isn't what an Aronia CLI sends.");
        }

        var ok = root.TryGetProperty("ok", out var okValue) && okValue.ValueKind == JsonValueKind.True;
        if (!ok)
        {
            var error = root.TryGetProperty("error", out var errorValue) && errorValue.ValueKind == JsonValueKind.Object
                ? errorValue
                : default;
            var code = Text(error, "code");
            var message = Text(error, "message");
            var hint = Text(error, "hint");
            if (string.IsNullOrEmpty(message))
            {
                message = EndOf(answer.Error ?? "");
            }
            if (string.IsNullOrEmpty(message))
            {
                message = "The project's CLI failed.";
            }
            var failure = code switch
            {
                "unauthenticated" => Failure.NotSignedIn,
                "refused" => Failure.Refused,
                "not_found" => Failure.NotFound,
                "unavailable" or "rate_limited" => Failure.Unreachable,
                _ => Failure.Unexpected,
            };
            throw new DevToolsException(failure, ProjectReader.Safe(message), string.IsNullOrEmpty(hint) ? null : ProjectReader.Safe(hint));
        }

        string? toolVersion = null;
        if (root.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object
            && meta.TryGetProperty("version", out var version))
        {
            toolVersion = ProjectReader.Name(ReadString(version));
        }

        var findings = new List<Finding>();
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("findings", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                var check = ProjectReader.Name(Text(item, "check"));
                var tone = (Text(item, "severity") ?? "").ToLowerInvariant() switch
                {
                    "ok" => FindingTone.Ok,
                    "info" => FindingTone.Info,
                    "warning" => FindingTone.Warning,
                    "error" => FindingTone.Error,
                    _ => FindingTone.Warning,
                };
                var message = ProjectReader.Safe(Text(item, "message"));
                string? fix = null;
                if (item.TryGetProperty("fix", out var fixValue))
                {
                    if (fixValue.ValueKind == JsonValueKind.String)
                    {
                        fix = ProjectReader.Safe(ReadString(fixValue));
                    }
                    else if (fixValue.ValueKind == JsonValueKind.Object
                        && fixValue.TryGetProperty("command", out var command))
                    {
                        fix = ProjectReader.Safe(ReadString(command));
                    }
                }
                string? environment = null;
                if (item.TryGetProperty("environment", out var environmentValue))
                {
                    environment = environmentValue.ValueKind == JsonValueKind.String ? ProjectReader.Name(ReadString(environmentValue)) : null;
                }
                findings.Add(new Finding(check, tone, message, fix, environment));
            }
        }

        var ordered = findings
            .Select((finding, index) => (finding, index))
            .OrderBy(pair => Priority(pair.finding.Tone))
            .ThenBy(pair => pair.index)
            .Select(pair => pair.finding)
            .ToArray();
        return new SetupReport(ordered, toolVersion, DateTimeOffset.UtcNow);
    }

    private static int Priority(FindingTone tone) => tone switch
    {
        FindingTone.Error => 0,
        FindingTone.Warning => 1,
        _ => 2,
    };

    private static string? Text(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? ReadString(value) : null;

    /// <summary>
    /// A JSON string, with a half surrogate pair made U+FFFD instead of refusing the whole answer.
    /// <see cref="JsonElement.GetString"/> throws on a lone surrogate.
    /// </summary>
    private static string? ReadString(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return null;
        }
        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            return Unescape(value.GetRawText());
        }
    }

    private static string Unescape(string raw)
    {
        // raw includes the quotes around the JSON string.
        var text = new System.Text.StringBuilder(raw.Length);
        for (var i = 1; i < raw.Length - 1; i++)
        {
            var c = raw[i];
            if (c != '\\' || i + 1 >= raw.Length - 1)
            {
                text.Append(c);
                continue;
            }
            var next = raw[++i];
            switch (next)
            {
                case '"': text.Append('"'); break;
                case '\\': text.Append('\\'); break;
                case '/': text.Append('/'); break;
                case 'b': text.Append('\b'); break;
                case 'f': text.Append('\f'); break;
                case 'n': text.Append('\n'); break;
                case 'r': text.Append('\r'); break;
                case 't': text.Append('\t'); break;
                case 'u':
                    if (ReadHex(raw, i + 1, out var code))
                    {
                        i += 4;
                        if (char.IsHighSurrogate((char)code) && i + 6 < raw.Length && raw[i + 1] == '\\' && raw[i + 2] == 'u' && ReadHex(raw, i + 3, out var low) && char.IsLowSurrogate((char)low))
                        {
                            text.Append((char)code).Append((char)low);
                            i += 6;
                        }
                        else
                        {
                            text.Append(char.IsSurrogate((char)code) ? '\uFFFD' : (char)code);
                        }
                    }
                    else
                    {
                        text.Append('\uFFFD');
                    }
                    break;
                default:
                    text.Append(next);
                    break;
            }
        }
        return text.ToString();
    }

    private static bool ReadHex(string raw, int start, out int value)
    {
        value = 0;
        if (start + 4 > raw.Length)
        {
            return false;
        }
        for (var i = 0; i < 4; i++)
        {
            var c = raw[start + i];
            var digit = c is >= '0' and <= '9' ? c - '0' : c is >= 'a' and <= 'f' ? c - 'a' + 10 : c is >= 'A' and <= 'F' ? c - 'A' + 10 : -1;
            if (digit < 0)
            {
                return false;
            }
            value = value * 16 + digit;
        }
        return true;
    }

    private static string EndOf(string error)
    {
        var text = error.Trim();
        if (text.Length > MaxErrorText)
        {
            var start = text.Length - MaxErrorText;
            if (char.IsLowSurrogate(text[start]))
            {
                start++;
            }
            text = text[start..];
        }
        return ProjectReader.Safe(text);
    }
}
