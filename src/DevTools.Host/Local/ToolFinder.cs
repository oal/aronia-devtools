using System.Text.Json;
using Aronia.Cli.Config;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>Finds the aronia CLI that a project uses, and runs nothing.</summary>
internal static class ToolFinder
{
    private const string DotnetToolName = "aronia.cli";
    private const string NpmPackageName = "aronia-cms";
    private const string InstallHint = "dotnet new tool-manifest && dotnet tool install aronia.cli";

    /// <summary>What to start: an absolute program, and the arguments that come before the command's own.</summary>
    public sealed record Found(ProjectTool Tool, string Program, IReadOnlyList<string> First);

    /// <param name="variable">Reads an environment variable, such as <c>PATH</c>.</param>
    public static (Found? Tool, DevToolsException? Problem) Find(string folder, string? webFolder, Func<string, string?> variable) =>
        Find(folder, webFolder, variable, OperatingSystem.IsWindows());

    /// <param name="windows">Whether Windows names are used (<c>dotnet.exe</c>, <c>aronia.exe</c>). A test passes this rather than the platform.</param>
    /// <param name="workingDirectory">The working directory that is never looked in. Null uses this one.</param>
    internal static (Found? Tool, DevToolsException? Problem) Find(string folder, string? webFolder, Func<string, string?> variable, bool windows, string? workingDirectory = null)
    {
        var project = Normalize(folder);
        var web = webFolder is null ? null : Normalize(webFolder);
        var here = Normalize(workingDirectory ?? Environment.CurrentDirectory);
        var docs = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

        // 1. The project's local .NET tool manifest, up to the one that is the root.
        for (var dir = project; dir is not null;)
        {
            foreach (var name in new[] { Path.Combine(".config", "dotnet-tools.json"), "dotnet-tools.json" })
            {
                var manifest = Path.Combine(dir, name);
                var (found, version, isRoot) = ReadDotnetManifest(manifest, docs);
                if (found)
                {
                    var dotnet = FindOnPath("dotnet", variable, project, web, here, windows);
                    if (dotnet is null)
                    {
                        return (null, new DevToolsException(Failure.NotFound,
                            "The project's aronia CLI is a dotnet tool, but dotnet isn't on the PATH.",
                            "Install the .NET SDK, or open this project from a terminal where dotnet is on the PATH. A window started from a menu may have a shorter PATH than a terminal."));
                    }
                    return (new Found(new ProjectTool(ToolSource.DotnetTool, "dotnet aronia", version), dotnet, ["aronia"]), null);
                }
                if (isRoot)
                {
                    dir = null;
                    break;
                }
            }
            if (dir is null)
            {
                break;
            }
            var parent = Path.GetDirectoryName(dir);
            if (parent == dir)
            {
                break;
            }
            dir = parent;
        }

        // 2. The npm package, in the project or in the front end.
        foreach (var root in web is null || web == project ? new[] { project } : new[] { project, web })
        {
            var package = Path.Combine(root, "node_modules", NpmPackageName);
            var bin = Path.Combine(package, "dist", "bin.js");
            if (!File.Exists(bin))
            {
                continue;
            }
            var version = ReadPackageVersion(Path.Combine(package, "package.json"), docs);
            var node = FindOnPath("node", variable, project, web, here, windows);
            if (node is null)
            {
                return (null, new DevToolsException(Failure.NotFound,
                    "The project's aronia CLI is the npm package aronia-cms, but node isn't on the PATH.",
                    "Install Node.js, or open this project from a terminal where node is on the PATH. A window started from a menu may have a shorter PATH than a terminal."));
            }
            return (new Found(new ProjectTool(ToolSource.NpmPackage, "npx aronia-cms", version), node, [bin]), null);
        }

        // 3. aronia on the PATH.
        var program = FindOnPath("aronia", variable, project, web, here, windows);
        if (program is not null)
        {
            return (new Found(new ProjectTool(ToolSource.Path, "aronia", null), program, []), null);
        }

        return (null, new DevToolsException(Failure.NotFound,
            "No aronia CLI was found for this project.",
            InstallHint));
    }

    private static (bool Found, string? Version, bool IsRoot) ReadDotnetManifest(string path, JsonDocumentOptions options)
    {
        if (!File.Exists(path))
        {
            return (false, null, false);
        }
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path), options);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (false, null, false);
            }
            var isRoot = root.TryGetProperty("isRoot", out var rootFlag) && rootFlag.ValueKind == JsonValueKind.True;
            if (!root.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Object)
            {
                return (false, null, isRoot);
            }
            foreach (var tool in tools.EnumerateObject())
            {
                if (!tool.Name.Equals(DotnetToolName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var version = tool.Value.ValueKind == JsonValueKind.Object
                    && tool.Value.TryGetProperty("version", out var value)
                    && value.ValueKind == JsonValueKind.String
                        ? ProjectReader.Name(value.GetString())
                        : null;
                return (true, version, isRoot);
            }
            return (false, null, isRoot);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return (false, null, false);
        }
    }

    private static string? ReadPackageVersion(string path, JsonDocumentOptions options)
    {
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path), options);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("version", out var version)
                && version.ValueKind == JsonValueKind.String)
            {
                return ProjectReader.Name(version.GetString());
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
        }
        return null;
    }

    /// <summary>
    /// The absolute path of a program on the PATH. Empty and relative entries are skipped, as are the project's
    /// folders and the working directory: a project's own file named like a program is never run.
    /// </summary>
    private static string? FindOnPath(string name, Func<string, string?> variable, string project, string? web, string here, bool windows)
    {
        var path = variable("PATH") is { Length: > 0 } value ? value : variable("Path");
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }
        var separator = windows ? ';' : Path.PathSeparator;
        var fileName = windows ? name + ".exe" : name;
        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var part in path.Split(separator, StringSplitOptions.None))
        {
            var entry = part.Length >= 2 && part[0] == '"' && part[^1] == '"' ? part[1..^1] : part;
            if (string.IsNullOrEmpty(entry) || !Path.IsPathFullyQualified(entry))
            {
                continue;
            }
            string directory;
            try
            {
                directory = Normalize(entry);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }
            // The working directory only itself: it may be the home folder, which has ~/.dotnet in it.
            if (string.Equals(here, directory, comparison))
            {
                continue;
            }
            var candidate = Path.Combine(directory, fileName);
            if (File.Exists(candidate) && !Inside(candidate, project, comparison) && !(web is not null && Inside(candidate, web, comparison)))
            {
                return candidate;
            }
        }
        return null;
    }

    /// <summary>Whether a file is anywhere in a folder, as written or with the links followed.</summary>
    private static bool Inside(string file, string folder, StringComparison comparison)
    {
        return Under(file, folder) || Under(ProjectReader.RealPath(file), ProjectReader.RealPath(folder));

        bool Under(string path, string parent) =>
            path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, comparison);
    }

    private static string Normalize(string path)
    {
        var full = Path.GetFullPath(path);
        return Path.TrimEndingDirectorySeparator(full);
    }
}
