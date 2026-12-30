using System.Reflection;

namespace Aronia.Cli.Output;

/// <summary>
/// The little of the CLI's output class that the copied host code reads: the CLI's version.
/// The explorer has its own output; /meta and User-Agent only need the version string.
/// </summary>
internal static class CliOutput
{
    public static string Version { get; } = ReadVersion();

    private static string ReadVersion()
    {
        var version = typeof(CliOutput).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? version : version[..plus];
    }
}
