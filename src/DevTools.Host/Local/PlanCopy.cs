using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli;
using Aronia.Cli.Plans;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// A private copy of a plan's folder. The CLI only works on such a copy, so what a person reviewed is what runs, whatever happens to the project's
/// files meanwhile. A plan can't name a file outside its folder, so the copy is whole. Nothing here writes in the project.
/// </summary>
internal sealed class PlanCopy
{
    private const string Prefix = "aronia-devtools-plan-";
    private const string TooLarge = "The plan's folder is too large to copy. Put the plan in a folder of its own, or use the terminal.";
    private static readonly TimeSpan LeftOver = TimeSpan.FromDays(1);
    private static readonly StringComparison Paths = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Tests set other limits and another place, and look in after each file that was copied.</summary>
    public sealed record Rules
    {
        public string Root { get; init; } = Path.GetTempPath();
        public int MostFiles { get; init; } = 10_000;
        public long MostBytes { get; init; } = 1L << 30;
        public Action<string>? Copied { get; init; }
    }

    /// <summary>A file of the project as it was when it was copied.</summary>
    /// <param name="Name">Its path from the plan's folder, with <c>/</c>.</param>
    /// <param name="RealPath">Where it is, with links followed.</param>
    public sealed record Original(string Name, string RealPath, long Size, DateTime Time, string Hash);

    /// <summary>A file of the copy that a command changed or made. <paramref name="Before"/> is null for a new one.</summary>
    public sealed record Difference(string Name, string Path, long Size, string Hash, Original? Before);

    private sealed class ChangedMeanwhile(string name) : Exception
    {
        public string Name { get; } = name;
    }

    private readonly Dictionary<string, Original> _originals;

    /// <summary>The names of the files that are in the copy, once <see cref="KeepNamedAsync"/> has deleted the others.</summary>
    private HashSet<string>? _kept;

    private PlanCopy(string home, string folder, string planName, Dictionary<string, Original> originals) =>
        (Home, Folder, Plan, _originals) = (home, folder, Path.Combine(folder, planName), originals);

    /// <summary>The real path of the plan's own folder.</summary>
    public string Home { get; }

    /// <summary>The real path of the copy.</summary>
    public string Folder { get; }

    /// <summary>The plan in the copy.</summary>
    public string Plan { get; }

    /// <summary>Copies the folder that a plan is in. A file that changes meanwhile gives one new try.</summary>
    public static async Task<PlanCopy> MakeAsync(string plan, Rules rules, CancellationToken ct) => await Task.Run(() =>
    {
        var real = ProjectReader.RealPath(plan);
        if (!File.Exists(real))
        {
            throw new DevToolsException(Failure.NotFound, $"The plan {ProjectReader.Safe(plan)} isn't there.");
        }
        var home = Path.GetDirectoryName(real)!;
        for (var last = false; ; last = true)
        {
            var files = Files(home, rules, ct);
            var folder = ProjectReader.RealPath(Make(rules.Root));
            try
            {
                return new PlanCopy(home, folder, Path.GetFileName(real), Copy(files, folder, rules, ct));
            }
            catch (ChangedMeanwhile) when (!last)
            {
                Delete(folder);
            }
            catch (Exception e)
            {
                Delete(folder);
                throw e switch
                {
                    ChangedMeanwhile { Name: var name } => Refuse($"{ProjectReader.Safe(name)} changed while the plan's folder was copied. Try again when nothing writes there."),
                    IOException or UnauthorizedAccessException => new DevToolsException(Failure.Unexpected,
                        $"The plan's folder couldn't be copied: {ProjectReader.Safe(e.Message.Replace(folder, home, StringComparison.Ordinal))}", inner: e),
                    _ => e,
                };
            }
        }
    }, CancellationToken.None).ConfigureAwait(false);

    /// <summary>A folder that only this user can read, on Windows because the temporary folder is the user's own.</summary>
    private static string Make(string root)
    {
        var folder = Path.Combine(root, Prefix + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows())
        {
            return Directory.CreateDirectory(folder).FullName;
        }
        return Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute).FullName;
    }

    /// <summary>Every file in the folder with its real path, counted before anything is copied.</summary>
    private static List<(string Name, string RealPath)> Files(string home, Rules rules, CancellationToken ct)
    {
        var files = new List<(string, string)>();
        var (folders, bytes) = (0, 0L);
        try
        {
            Walk(home, "", [home]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new DevToolsException(Failure.Unexpected, $"The plan's folder couldn't be read: {ProjectReader.Safe(e.Message)}", inner: e);
        }
        return files;

        void Walk(string folder, string prefix, List<string> above)
        {
            if (++folders > rules.MostFiles)
            {
                throw Refuse(TooLarge);
            }
            foreach (var item in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
            {
                ct.ThrowIfCancellationRequested();
                var name = prefix + item.Name;
                var real = item.FullName;
                if (item.LinkTarget is not null)
                {
                    try
                    {
                        real = ProjectReader.RealPath(real);
                    }
                    catch (DevToolsException)
                    {
                        throw Refuse($"The link {ProjectReader.Safe(name)} in the plan's folder loops.");
                    }
                    if (!Inside(real, home) && !string.Equals(real, home, Paths))
                    {
                        throw Refuse($"The link {ProjectReader.Safe(name)} leads out of the plan's folder.");
                    }
                }
                if (Directory.Exists(real))
                {
                    if (above.Exists(f => string.Equals(f, real, Paths)))
                    {
                        throw Refuse($"The link {ProjectReader.Safe(name)} leads back to a folder that it is in.");
                    }
                    Walk(real, name + "/", [.. above, real]);
                }
                else if (File.Exists(real))
                {
                    files.Add((name, real));
                    bytes += new FileInfo(real).Length;
                    if (files.Count > rules.MostFiles || bytes > rules.MostBytes)
                    {
                        throw Refuse(TooLarge);
                    }
                }
                // A link to nothing is no file, for the CLI either.
            }
        }
    }

    private static Dictionary<string, Original> Copy(List<(string Name, string RealPath)> files, string folder, Rules rules, CancellationToken ct)
    {
        var originals = new Dictionary<string, Original>(files.Count, StringComparer.Ordinal);
        var bytes = 0L;
        foreach (var (name, real) in files)
        {
            var to = Path.Combine(folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            if (Stat(real) is not { } before)
            {
                throw new ChangedMeanwhile(name);
            }
            // A file that grew after it was counted counts as it is now.
            if ((bytes += before.Size) > rules.MostBytes)
            {
                throw Refuse(TooLarge);
            }
            string hash;
            try
            {
                using var from = Open(real);
                using var into = new FileStream(to, FileMode.CreateNew, FileAccess.Write);
                hash = Copy(from, into, before.Size, ct) ?? throw new ChangedMeanwhile(name);
            }
            catch (FileNotFoundException)
            {
                throw new ChangedMeanwhile(name);
            }
            originals.Add(name, new Original(name, real, before.Size, before.Time, hash));
            rules.Copied?.Invoke(name);
        }
        // Also those that changed after their own turn: the copy is of one moment.
        return originals.Values.FirstOrDefault(o => Stat(o.RealPath) != (o.Size, o.Time)) is { } changed ? throw new ChangedMeanwhile(changed.Name) : originals;
    }

    /// <summary>Copies a stream that must have a known length, and gives its hash. Null when it has another length.</summary>
    internal static string? Copy(Stream from, Stream? into, long size, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        var copied = 0L;
        while (from.Read(buffer) is > 0 and var count)
        {
            ct.ThrowIfCancellationRequested();
            if ((copied += count) > size)
            {
                return null;
            }
            hash.AppendData(buffer, 0, count);
            into?.Write(buffer, 0, count);
        }
        return copied == size ? Convert.ToHexString(hash.GetHashAndReset()) : null;
    }

    internal static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static (long Size, DateTime Time)? Stat(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? (info.Length, info.LastWriteTimeUtc) : null;
    }

    /// <summary>The first of the project's files that isn't as it was when it was copied. Null when all are. A file that is new doesn't count, since the plan was read without it.</summary>
    public string? Changed(CancellationToken ct)
    {
        foreach (var original in _originals.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsAsItWas(original))
            {
                return original.Name;
            }
        }
        return null;
    }

    /// <summary>Whether a file still is in the same place, with the same size, time and content.</summary>
    public bool IsAsItWas(Original original)
    {
        try
        {
            if (!string.Equals(PlaceOf(original.Name), original.RealPath, Paths) || Stat(original.RealPath) != (original.Size, original.Time))
            {
                return false;
            }
            return Holds(original.RealPath, original);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DevToolsException)
        {
            return false;
        }
    }

    /// <summary>Whether the copy still has the files that <see cref="KeepNamedAsync"/> left in it, with the same content, and no others.</summary>
    public bool IsWhole(CancellationToken ct)
    {
        try
        {
            var found = Directory.GetFiles(Folder, "*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = true })
                .Select(f => Path.GetRelativePath(Folder, f).Replace(Path.DirectorySeparatorChar, '/')).ToList();
            return _kept is { } kept && kept.SetEquals(found) && kept.All(name =>
            {
                ct.ThrowIfCancellationRequested();
                return Holds(Path.Combine(Folder, name), _originals[name]);
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Whether a file has the content that an original had.</summary>
    public static bool Holds(string path, Original original)
    {
        using var stream = Open(path);
        return Copy(stream, null, original.Size, CancellationToken.None) == original.Hash;
    }

    /// <summary>The old files that <see cref="Aronia.Cli.Plans.FileBatch"/> has moved away in a folder, until it is done.</summary>
    public static IEnumerable<string> Backups(string folder) => Directory.Exists(folder) ? Directory.EnumerateFiles(folder, ".aronia-*.backup") : [];

    /// <summary>Where a file of the copy belongs in the project, with links followed. Throws when that is outside the plan's folder.</summary>
    public string PlaceOf(string name)
    {
        var place = ProjectReader.RealPath(Path.Combine(Home, name));
        return Inside(place, Home) ? place : throw Refuse($"{ProjectReader.Safe(name)} is outside the plan's folder.");
    }

    /// <summary>
    /// The files that the plan names and the CLI may send, each content once. Everything that the plan isn't seen to name is deleted from the copy, so the CLI
    /// can't send a file that isn't among these, whichever version it is. A text that is read into the plan (<c>$markdown</c>, <c>$html</c>) stays and isn't
    /// among them. A plan that can't be read is refused.
    /// </summary>
    public async Task<IReadOnlyList<Original>> KeepNamedAsync(CancellationToken ct)
    {
        var text = await File.ReadAllTextAsync(Plan, ct).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            var (sent, kept) = (new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal) { Path.GetFileName(Plan) });
            try
            {
                Find(Plan.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    ? JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
                    : Yaml.Parse(text, Path.GetFileName(Plan)), sends: true);
            }
            catch (CliProblemException e)
            {
                throw Refuse($"The plan can't be read. {ProjectReader.Safe(e.Problem.Message)}");
            }
            // A name that is there twice, or half a surrogate pair.
            catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
            {
                throw Refuse($"The plan isn't valid JSON. {ProjectReader.Safe(e.Message)}");
            }
            foreach (var name in _originals.Keys.Where(n => !kept.Contains(n) && !sent.Contains(n)))
            {
                ct.ThrowIfCancellationRequested();
                File.Delete(Path.Combine(Folder, name));
            }
            kept.UnionWith(sent);
            _kept = kept;
            return (IReadOnlyList<Original>)[.. sent.Order(StringComparer.Ordinal).Select(n => _originals[n]).DistinctBy(o => o.Hash)];

            void Find(JsonNode? node, bool sends)
            {
                switch (node)
                {
                    case JsonObject o:
                        foreach (var (key, value) in o)
                        {
                            Find(value, sends: o.Count != 1 || key is not ("$markdown" or "$html"));
                        }
                        break;
                    case JsonArray a:
                        foreach (var item in a)
                        {
                            Find(item, sends: true);
                        }
                        break;
                    // Any text that names a file counts, since another version may send it from other places than this one knows.
                    case JsonValue v when v.TryGetValue<string>(out var said) && said is ['@', _, ..] && !said.Contains('\0') && NameOf(said[1..]) is { } name:
                        (sends ? sent : kept).Add(name);
                        break;
                }
            }
        }, CancellationToken.None).ConfigureAwait(false);

        string? NameOf(string path)
        {
            var full = Path.GetFullPath(Path.Combine(Folder, path));
            var name = Path.GetRelativePath(Folder, full).Replace(Path.DirectorySeparatorChar, '/');
            if (_originals.ContainsKey(name))
            {
                return name;
            }
            // The file system may find it all the same, in another case. That is asked of the copy itself, since a disk of either system may be the other way.
            if (!Inside(full, Folder) || !File.Exists(full))
            {
                return null;
            }
            // Or in another way that can't be told here, such as a short name of Windows or an accent written apart on macOS.
            return _originals.Keys.FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new DevToolsException(Failure.Refused, $"The plan names the file {ProjectReader.Safe(name)} in another way than its own name.", "Write the name as the file has it.");
        }
    }

    /// <summary>What a command changed in the copy: the plan first, then the files that were there, then the new ones. What it removed isn't told, since nothing is deleted.</summary>
    public List<Difference> Differences(CancellationToken ct)
    {
        var plan = Path.GetFileName(Plan);
        var found = new List<Difference>();
        foreach (var file in new DirectoryInfo(Folder).EnumerateFiles("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = true }))
        {
            var name = Path.GetRelativePath(Folder, file.FullName).Replace(Path.DirectorySeparatorChar, '/');
            using var stream = Open(file.FullName);
            var size = file.Length;
            var hash = Copy(stream, null, size, ct) ?? throw new IOException($"{name} changed while it was read.");
            var before = _originals.GetValueOrDefault(name);
            if (before?.Hash != hash)
            {
                found.Add(new Difference(name, file.FullName, size, hash, before));
            }
        }
        return [.. found.OrderBy(d => d.Name == plan ? 0 : d.Before is null ? 2 : 1).ThenBy(d => d.Name, StringComparer.Ordinal)];
    }

    /// <summary>Text from the CLI with the project's own paths instead of the copy's.</summary>
    public string Named(string text) => text.Replace(Folder, Home, Paths);

    public void Delete() => Delete(Folder);

    /// <summary>Deletes what a crash left, by its name and only when it is older than a day.</summary>
    public static void DeleteLeftOvers(string root, DateTime now)
    {
        try
        {
            foreach (var folder in new DirectoryInfo(root).EnumerateDirectories(Prefix + "*"))
            {
                if (folder.LinkTarget is null && now - folder.LastWriteTimeUtc > LeftOver)
                {
                    Delete(folder.FullName);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The next start tries again.
        }
    }

    private static void Delete(string folder)
    {
        // A command that was killed may still hold a file for a moment.
        for (var tries = 0; tries < 10; tries++)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
        }
    }

    internal static bool Inside(string path, string folder) =>
        path.StartsWith(Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar, Paths);

    private static DevToolsException Refuse(string message) => new(Failure.Refused, message);
}
