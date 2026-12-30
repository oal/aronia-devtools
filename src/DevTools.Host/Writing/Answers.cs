using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>Draws the answer of any operation as a record. For now that is the host's JSON.</summary>
internal static class Answers
{
    public static RecordDetail Read(string title, JsonElement answer) => new("", title, null, [], [], JsonValues.Pretty(answer));
}
