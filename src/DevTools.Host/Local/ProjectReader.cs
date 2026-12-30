using Aronia.Cli;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>Reads a project's aronia.json, and runs nothing.</summary>
internal static class ProjectReader
{
    /// <summary>The project in a folder or in one above it, without its CLI, which <see cref="ToolFinder"/> finds.</summary>
    public static Project Read(string folder, CliContext context) => throw new DevToolsException(Failure.Unexpected, "Opening a project isn't there yet.");
}
