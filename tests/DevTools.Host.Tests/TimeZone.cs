using System.Runtime.CompilerServices;
using Aronia.DevTools.Core;

internal static class TimeZone
{
    /// <summary>The tests, and their pictures, are the same on every machine.</summary>
    [ModuleInitializer]
    internal static void Set() => Times.Zone = TimeZoneInfo.Utc;
}
