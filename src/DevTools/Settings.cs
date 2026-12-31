using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aronia.DevTools;

public enum ThemeChoice { System, Light, Dark }

/// <summary>A column as a person left it: its place is its place in the list.</summary>
public sealed class ColumnSetup
{
    public string Key { get; set; } = "";
    public double Width { get; set; }
    public bool Hidden { get; set; }
}

/// <summary>Where a place's drawer is, and whether it is open.</summary>
public interface IDrawerState
{
    bool Open { get; set; }
    bool Right { get; set; }
    double Height { get; set; }
    double Width { get; set; }
}

/// <summary>The drawer of the lists of records. It starts open, because it tells of the whole list until a record is chosen.</summary>
public sealed class RecordDrawerState : IDrawerState
{
    public bool Open { get; set; } = true;
    public bool Right { get; set; } = true;
    public double Height { get; set; } = 380;
    public double Width { get; set; } = 620;
}

/// <summary>What is remembered of one host.</summary>
public sealed class HostSettings
{
    public List<string> Recent { get; set; } = [];
    public Dictionary<string, List<ColumnSetup>> Columns { get; set; } = [];
    /// <summary>The id of the changeset that content was read through last. It is only suggested.</summary>
    public string? Changeset { get; set; }
    /// <summary>Whether the sidebar shows the pages and not the types.</summary>
    public bool Pages { get; set; }
}

/// <summary>What the app remembers between two starts. A file that is missing or can't be read gives the defaults.</summary>
public sealed class Settings : IDrawerState
{
    public const int MostRecent = 50, MostProjects = 10, MostTrusted = 200;
    public double Width { get; set; } = 1440;
    public double Height { get; set; } = 900;
    public bool Maximized { get; set; }
    /// <summary>How many pixels of the screen the window had, which decides what draws it the next time.</summary>
    public double Pixels { get; set; }
    public bool Sidebar { get; set; } = true;
    public bool Drawer { get; set; }
    public bool DrawerRight { get; set; }
    public double DrawerHeight { get; set; } = 320;
    public double DrawerWidth { get; set; } = 460;
    /// <summary>The drawer beside changesets, jobs and the other lists. The entry's own is the four above.</summary>
    public RecordDrawerState Records { get; set; } = new();
    bool IDrawerState.Open { get => Drawer; set => Drawer = value; }
    bool IDrawerState.Right { get => DrawerRight; set => DrawerRight = value; }
    double IDrawerState.Height { get => DrawerHeight; set => DrawerHeight = value; }
    double IDrawerState.Width { get => DrawerWidth; set => DrawerWidth = value; }
    public ThemeChoice Theme { get; set; }
    public string? Environment { get; set; }
    /// <summary>The folder of the project that was open last. It is read at the next start, and nothing of it is run.</summary>
    public string? Project { get; set; }
    /// <summary>The folders that were opened, the latest first.</summary>
    public List<string> Projects { get; set; } = [];
    /// <summary>The folders, with links resolved, whose code the person has said may run.</summary>
    public List<string> Trusted { get; set; } = [];
    public Dictionary<string, HostSettings> Hosts { get; set; } = [];

    private string? _file;
    private Timer? _timer;
    private readonly Lock _lock = new();

    /// <summary>The platform's folder for configuration: ~/.config, ~/Library/Application Support or %AppData%.</summary>
    public static string Folder => Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData, System.Environment.SpecialFolderOption.DoNotVerify), "aronia-devtools");

    /// <param name="file">Null keeps nothing.</param>
    public static Settings Load(string? file)
    {
        Settings? found = null;
        try { if (file is not null && File.Exists(file)) { using var stream = File.OpenRead(file); found = JsonSerializer.Deserialize(stream, SettingsJson.Default.Settings); } }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException) { }
        found ??= new();
        found._file = file;
        found.Mend();
        return found;
    }

    /// <summary>A file edited by hand may hold nulls and sizes that can't be used.</summary>
    private void Mend()
    {
        static double Sane(double v, double low, double high, double otherwise) => double.IsFinite(v) && v >= low && v <= high ? v : otherwise;
        (Width, Height) = (Sane(Width, 400, 16_000, 1440), Sane(Height, 300, 16_000, 900));
        (DrawerHeight, DrawerWidth) = (Sane(DrawerHeight, 120, 8_000, 320), Sane(DrawerWidth, 280, 8_000, 460));
        Records ??= new();
        (Records.Height, Records.Width) = (Sane(Records.Height, 120, 8_000, 380), Sane(Records.Width, 280, 8_000, 620));
        if (!Enum.IsDefined(Theme)) { Theme = ThemeChoice.System; }
        if (string.IsNullOrWhiteSpace(Project)) { Project = null; }
        Projects = [.. (Projects ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().Take(MostProjects)];
        Trusted = [.. (Trusted ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().TakeLast(MostTrusted)];
        Hosts ??= [];
        foreach (var key in Hosts.Keys.ToList())
        {
            var host = Hosts[key] ??= new();
            host.Recent = [.. (host.Recent ?? []).Where(r => !string.IsNullOrWhiteSpace(r)).Take(MostRecent)];
            host.Columns ??= [];
            if (!Guid.TryParse(host.Changeset, out _)) { host.Changeset = null; }
            foreach (var type in host.Columns.Keys.ToList())
            {
                host.Columns[type] = [.. (host.Columns[type] ?? []).Where(c => c?.Key is { Length: > 0 }).DistinctBy(c => c.Key)];
                foreach (var c in host.Columns[type]) { c.Width = Sane(c.Width, 0, 4000, 0); }
            }
        }
    }

    public HostSettings Host(Uri url)
    {
        if (!Hosts.TryGetValue(url.AbsoluteUri, out var host)) { Hosts[url.AbsoluteUri] = host = new(); }
        return host;
    }

    public void Opened(string folder)
    {
        Project = folder;
        Projects = [.. Projects.Where(p => p != folder).Prepend(folder).Take(MostProjects)];
        Touch();
    }

    public void Trust(string folder)
    {
        Trusted = [.. Trusted.Where(p => p != folder).Append(folder).TakeLast(MostTrusted)];
        Touch();
    }

    /// <summary>Saves soon, once for many changes in a row. Called on the UI thread, which is the only one that changes the settings.</summary>
    public void Touch()
    {
        if (_file is null) { return; }
        _timer?.Dispose();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, SettingsJson.Default.Settings);
        _timer = new Timer(_ => Write(bytes), null, 400, Timeout.Infinite);
    }

    public void Flush()
    {
        if (_file is null) { return; }
        _timer?.Dispose();
        _timer = null;
        Write(JsonSerializer.SerializeToUtf8Bytes(this, SettingsJson.Default.Settings));
    }

    private void Write(byte[] bytes)
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file!)!);
                var fresh = _file + ".new";
                File.WriteAllBytes(fresh, bytes);
                File.Move(fresh, _file!, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true, AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip)]
[JsonSerializable(typeof(Settings))]
public sealed partial class SettingsJson : JsonSerializerContext;
