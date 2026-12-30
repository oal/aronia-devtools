using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Aronia.Cli;
using Aronia.Cli.Config;
using Aronia.Cli.Host;
using Aronia.Cli.Output;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>Reads a project's aronia.json, and runs nothing.</summary>
internal static class ProjectReader
{
    /// <summary>The most that is read of an aronia.json, before it is parsed.</summary>
    internal const int MaxConfigBytes = 1024 * 1024;

    /// <summary>The longest a name from a project may be shown as.</summary>
    internal const int MaxNameLength = 100;

    /// <summary>The project in a folder or in one above it, without its CLI, which <see cref="ToolFinder"/> finds.</summary>
    public static Project Read(string folder, CliContext context)
    {
        var start = RealPath(Path.IsPathFullyQualified(folder) ? folder : Path.Combine(context.WorkingDirectory, folder));
        var path = FindConfigFile(start);
        if (path is null)
        {
            throw new DevToolsException(Failure.NotFound,
                $"There is no aronia.json in {Safe(start)} or above it.",
                "Open a folder in an Aronia project, or add an aronia.json to it.");
        }
        var config = LoadConfig(path, context);
        var projectFolder = Path.GetDirectoryName(config.Path)!;
        var name = Name(Path.GetFileName(projectFolder));
        if (name.Length == 0)
        {
            name = Name(projectFolder);
        }
        var environments = ReadEnvironments(config, context);
        var (dev, devProblem) = ReadDev(config);
        return new Project(projectFolder, name, environments)
        {
            Dev = dev,
            DevProblem = devProblem,
            Seed = File.Exists(config.SeedPlan) ? RealPath(config.SeedPlan) : null,
        };
    }

    /// <summary>The nearest aronia.json in a folder or above it, loaded, or null when there is none.</summary>
    internal static ProjectConfig? FindConfig(string folder, CliContext context)
    {
        var start = RealPath(Path.IsPathFullyQualified(folder) ? folder : Path.Combine(context.WorkingDirectory, folder));
        var path = FindConfigFile(start);
        return path is null ? null : LoadConfig(path, context);
    }

    private static string? FindConfigFile(string start)
    {
        for (var dir = start; dir is not null;)
        {
            var candidate = Path.Combine(dir, ProjectConfig.FileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
            var parent = Path.GetDirectoryName(dir);
            if (parent == dir || parent is null)
            {
                return null;
            }
            dir = parent;
        }
        return null;
    }

    private static ProjectConfig LoadConfig(string path, CliContext context)
    {
        long length;
        try
        {
            length = new FileInfo(path).Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new DevToolsException(Failure.Unexpected, Safe($"Couldn't read {context.Display(path)}: {e.Message}"), null, e);
        }
        if (length > MaxConfigBytes)
        {
            throw new DevToolsException(Failure.Unexpected,
                $"{Safe(context.Display(path))} is {length.ToString(CultureInfo.InvariantCulture)} bytes, more than the 1 MB that is read.",
                "Remove what the project doesn't need from aronia.json.");
        }
        try
        {
            return ProjectConfig.Load(path, context);
        }
        catch (CliProblemException e)
        {
            // The CLI's own message and hint, with its problem code kept as the failure.
            var mapped = TokenSource.Map(e);
            throw new DevToolsException(mapped.Failure, Safe(mapped.Message), mapped.Hint is null ? null : Safe(mapped.Hint), e);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new DevToolsException(Failure.Unexpected, Safe($"Couldn't read {context.Display(path)}: {e.Message}"), null, e);
        }
    }

    private static IReadOnlyList<EnvironmentRef> ReadEnvironments(ProjectConfig config, CliContext context)
    {
        var list = new List<EnvironmentRef>(config.Environments.Count);
        var store = new CredentialStore(context);
        var agent = context.GetEnvironmentVariable("ARONIA_AGENT") == "1";
        var environmentToken = context.GetEnvironmentVariable("ARONIA_TOKEN") is { Length: > 0 };
        foreach (var (name, url) in config.Environments)
        {
            list.Add(new EnvironmentRef(Name(name), url, config.Path, environmentToken || SignedIn(store, url, agent)));
        }
        return list;
    }

    private static bool SignedIn(CredentialStore store, Uri url, bool agent)
    {
        try
        {
            var stored = store.Get(url, agent);
            if (stored is null)
            {
                return false;
            }
            if (stored.RefreshToken is not null)
            {
                return true;
            }
            return !string.IsNullOrEmpty(stored.Token) && (stored.ExpiresAt is null || stored.ExpiresAt > DateTimeOffset.UtcNow);
        }
        catch (CliProblemException)
        {
            return false;
        }
    }

    private static (DevSetup? Dev, string? Problem) ReadDev(ProjectConfig config)
    {
        if (!config.Environments.TryGetValue("local", out var local))
        {
            return (null, "aronia.json has no local environment, so aronia dev doesn't know the host's URL.");
        }
        if (!IsLoopback(local))
        {
            return (null, $"The local environment {Safe(local.AbsoluteUri)} isn't on this machine; aronia dev runs only on a loopback address.");
        }
        if (config.DevHost is null)
        {
            return (null, "aronia.json names no host project for aronia dev.");
        }
        if (!Directory.Exists(config.DevHost))
        {
            return (null, $"The host project folder {Safe(config.DevHost)} doesn't exist.");
        }
        var webAddress = config.DevWeb is not null && Directory.Exists(config.DevWeb)
            ? new Uri($"http://localhost:{config.DevWebPort.ToString(CultureInfo.InvariantCulture)}/")
            : null;
        return (new DevSetup(config.DevHost, config.DevWeb, config.Sqlite, local, webAddress), null);
    }

    /// <summary>Whether a host address is on this machine, as <c>Consents</c> means it.</summary>
    internal static bool IsLoopback(Uri url) =>
        url.IsLoopback || (IPAddress.TryParse(url.Host, out var address) && IPAddress.IsLoopback(address));

    /// <summary>
    /// The real path of a folder, with every link resolved. A link that loops is refused rather than followed.
    /// </summary>
    internal static string RealPath(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new DevToolsException(Failure.NotFound, Safe($"The folder isn't valid: {e.Message}"));
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var hops = 0; hops <= 40; hops++)
        {
            if (!seen.Add(full))
            {
                throw new DevToolsException(Failure.NotFound, Safe($"The folder {full} has a link that loops."));
            }
            if (!ExpandFirstLink(full, out var expanded))
            {
                return full;
            }
            full = expanded;
        }
        throw new DevToolsException(Failure.NotFound, Safe($"The folder {full} has too many links in a row."));
    }

    /// <summary>Takes the first link out of a full path, if it has one.</summary>
    private static bool ExpandFirstLink(string full, out string expanded)
    {
        var root = Path.GetPathRoot(full) ?? Path.DirectorySeparatorChar.ToString();
        var rest = full[root.Length..];
        var parts = rest.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        for (var i = 0; i < parts.Length; i++)
        {
            var candidate = Path.Combine(current, parts[i]);
            string? target = null;
            try
            {
                target = new DirectoryInfo(candidate).LinkTarget ?? new FileInfo(candidate).LinkTarget;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A path that can't be inspected is treated as ordinary.
            }
            if (target is not null)
            {
                var where = Path.IsPathFullyQualified(target) ? target : Path.Combine(current, target);
                var restPath = string.Join(Path.DirectorySeparatorChar, parts[(i + 1)..]);
                expanded = Path.GetFullPath(restPath.Length == 0 ? where : Path.Combine(where, restPath));
                return true;
            }
            current = candidate;
        }
        expanded = full;
        return false;
    }

    /// <summary>Text shown from a project file: safe for a terminal, as the CLI writes it.</summary>
    internal static string Safe(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }
        if (HasLoneSurrogate(text))
        {
            var builder = new StringBuilder(text.Length);
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    builder.Append(c).Append(text[++i]);
                }
                else if (char.IsSurrogate(c))
                {
                    builder.Append('\uFFFD');
                }
                else
                {
                    builder.Append(c);
                }
            }
            text = builder.ToString();
        }
        return TerminalText.Safe(text);
    }

    private static bool HasLoneSurrogate(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                {
                    return true;
                }
                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>A name from a project, safe and at most 100 characters, without cutting a surrogate pair.</summary>
    internal static string Name(string? text)
    {
        var safe = Safe(text);
        if (safe.Length <= MaxNameLength)
        {
            return safe;
        }
        var length = MaxNameLength;
        if (char.IsHighSurrogate(safe[length - 1]))
        {
            length--;
        }
        return safe[..length];
    }
}
