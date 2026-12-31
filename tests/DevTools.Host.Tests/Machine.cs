using System.Runtime.CompilerServices;
using Aronia.DevTools.Core;

/// <summary>What makes the tests the same on every machine.</summary>
internal static class Machine
{
    [ModuleInitializer]
    internal static void Set()
    {
        Times.Zone = TimeZoneInfo.Utc;
        // The temporary folder of macOS is behind a link, and the program shows a project's folder by its real path.
        if (!OperatingSystem.IsWindows()) { Environment.SetEnvironmentVariable("TMPDIR", Real(Path.TrimEndingDirectorySeparator(Path.GetTempPath()))); }
    }

    private static string Real(string path)
    {
        if (Path.GetDirectoryName(path) is not { } above) { return path; }
        var here = Path.Combine(Real(above), Path.GetFileName(path));
        return Directory.ResolveLinkTarget(here, true) is { } target ? Real(target.FullName) : here;
    }
}
