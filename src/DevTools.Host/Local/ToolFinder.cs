using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>Finds the aronia CLI that a project uses, and runs nothing.</summary>
internal static class ToolFinder
{
    /// <summary>What to start: an absolute program, and the arguments that come before the command's own.</summary>
    public sealed record Found(ProjectTool Tool, string Program, IReadOnlyList<string> First);

    /// <param name="variable">Reads an environment variable, such as <c>PATH</c>.</param>
    public static (Found? Tool, DevToolsException? Problem) Find(string folder, string? webFolder, Func<string, string?> variable) =>
        throw new DevToolsException(Failure.Unexpected, "Finding the project's CLI isn't there yet.");
}
