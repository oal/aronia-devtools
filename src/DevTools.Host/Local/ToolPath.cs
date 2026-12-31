namespace Aronia.DevTools.Host;

/// <summary>What a terminal of the person's has. <paramref name="Path"/> is as their shell gave it, and <paramref name="DotnetRoot"/> is null when it has none.</summary>
internal sealed record ShellAnswer(string Path, string? DotnetRoot);

/// <summary>
/// The PATH that a project's tools are found on and run with. A window that was opened from a menu, the Dock or Finder gets a short one, without what the person's
/// shell adds. The shell is then asked once, before the first command runs or when a tool isn't found without it. Nothing waits for it before that.
/// </summary>
internal sealed class ToolPath
{
    private const string Name = "PATH", Root = "DOTNET_ROOT";

    private readonly Func<string, string?> _variable;
    private readonly Lazy<(string? Path, string? DotnetRoot)>? _full;
    private readonly string? _near;

    /// <summary>The PATH as this window has it, which is right when it was started from a terminal.</summary>
    /// <param name="variable">Reads an environment variable of this window's.</param>
    public ToolPath(Func<string, string?> variable) => (_variable, _near) = (variable, Clean([Own(variable)]));

    /// <param name="ask">Asks the person's shell. It takes a while, and gives null when there is no answer.</param>
    /// <param name="usual">Folders where tools are installed, which are looked in last.</param>
    /// <param name="home">The person's own folder.</param>
    public ToolPath(Func<string, string?> variable, Func<ShellAnswer?> ask, IReadOnlyList<string> usual, string home)
    {
        _variable = variable;
        var places = string.Join(Path.PathSeparator, usual.Where(Directory.Exists));
        _near = Clean([Own(variable), places]);
        _full = new(() => ask() is { } said ? (Clean([said.Path, Own(variable), places]), Absolute(said.DotnetRoot)) : (_near, OwnDotnet(_near, home)));
    }

    /// <summary>The one for this window.</summary>
    public static ToolPath OfThisWindow(Func<string, string?> variable)
    {
        if (OperatingSystem.IsWindows() || HasTerminal())
        {
            return new(variable);
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new(variable, () => LoginShell.Ask(variable("SHELL"), home, LoginShell.Longest), Usual(home), home);
    }

    /// <summary>As this window's environment, but with the PATH that is known without asking the shell, or with the whole one when that is known already.</summary>
    public string? Near(string name) => name != Name ? _variable(name) : _full is { IsValueCreated: true } ? _full.Value.Path : _near;

    /// <summary>As this window's environment, but with the whole PATH. The first call may wait for the shell, so it isn't for the window's own thread.</summary>
    public string? Full(string name) => name != Name ? _variable(name) : _full is null ? _near : _full.Value.Path;

    /// <summary>Whether <see cref="Full"/> may know more than <see cref="Near"/>.</summary>
    public bool MayHaveMore => _full is { IsValueCreated: false };

    /// <summary>Gives a new process the same PATH, so that what it starts is found too.</summary>
    public void Give(IDictionary<string, string?> environment)
    {
        if (Full(Name) is { } path)
        {
            environment[Name] = path;
        }
        // The program that starts a .NET tool looks for .NET there, and not on the PATH.
        if (_full?.Value.DotnetRoot is { } root)
        {
            environment[Root] = root;
        }
    }

    private static string? Own(Func<string, string?> variable) => variable(Name) is { Length: > 0 } path ? path : variable("Path");

    /// <summary>
    /// One PATH of several, each folder once. An empty or relative part means the folder that a process runs in. That is the project's, whose files must not be
    /// taken for the person's tools, so those are left out.
    /// </summary>
    private static string? Clean(string?[] paths)
    {
        var parts = paths.SelectMany(p => (p ?? "").Split(Path.PathSeparator)).Where(p => Path.IsPathFullyQualified(p.Trim('"')) && !p.Contains('\0')).Distinct(StringComparer.Ordinal).ToList();
        return parts.Count == 0 ? null : string.Join(Path.PathSeparator, parts);
    }

    private static string? Absolute(string? folder) => folder is not null && Path.IsPathFullyQualified(folder) ? folder : null;

    /// <summary>.NET in the person's own folder, when it is the first on the PATH and the shell couldn't say where it is.</summary>
    private static string? OwnDotnet(string? path, string home)
    {
        var folder = Path.Combine(home, ".dotnet");
        return (path ?? "").Split(Path.PathSeparator).FirstOrDefault(p => File.Exists(Path.Combine(p, "dotnet"))) == folder && Directory.Exists(Path.Combine(folder, "host", "fxr")) ? folder : null;
    }

    /// <summary>Where installers put tools, and on macOS what every shell starts with.</summary>
    internal static List<string> Usual(string home, string etc = "/etc")
    {
        List<string> folders = ["/opt/homebrew/bin", "/usr/local/bin"];
        try
        {
            var more = Path.Combine(etc, "paths.d");
            foreach (var file in new[] { Path.Combine(etc, "paths") }.Concat(Directory.Exists(more) ? Directory.GetFiles(more).Order(StringComparer.Ordinal) : []).Where(File.Exists))
            {
                folders.AddRange(File.ReadLines(file).Select(l => l.Trim()));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The others are still looked in.
        }
        return [.. folders, "/usr/local/share/dotnet", Path.Combine(home, ".dotnet"), Path.Combine(home, ".dotnet", "tools"), Path.Combine(home, ".local", "bin")];
    }

    /// <summary>
    /// Whether this window belongs to a terminal, also when its output goes elsewhere. Then its PATH is the terminal's already. An interactive shell would also
    /// take that terminal over.
    /// </summary>
    private static bool HasTerminal()
    {
        try
        {
            using var terminal = File.OpenHandle("/dev/tty");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
