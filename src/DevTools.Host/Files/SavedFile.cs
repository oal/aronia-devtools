using System.Collections.Concurrent;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// A new file on this machine that has its name only when all of it is there. Until then it is a hidden file in the same folder, which is taken away when the
/// writing fails, is stopped, or the program ends. Its failures are sentences without the path. Public for the demo.
/// </summary>
public static class SavedFile
{
    private static readonly ConcurrentDictionary<string, bool> Parts = [];

    static SavedFile() => AppDomain.CurrentDomain.ProcessExit += (_, _) =>
    {
        foreach (var part in Parts.Keys)
        {
            Remove(part);
        }
    };

    /// <param name="replace">Whether a file that is there may be replaced.</param>
    /// <param name="write">Writes the whole file, and gives what it is.</param>
    public static async Task<FileAnswer> WriteAsync(string path, bool replace, Func<Stream, Task<FileAnswer>> write, CancellationToken ct)
    {
        var (target, part) = Local(() =>
        {
            var full = Path.GetFullPath(path);
            Free(full, replace);
            return (full, Path.Combine(Path.GetDirectoryName(full)!, $".{Guid.NewGuid():N}.part"));
        });
        Parts[part] = true;
        try
        {
            FileAnswer about;
            using (var file = Local(() => new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.Delete, bufferSize: 0)))
            {
                about = await write(file).ConfigureAwait(false);
                Local(() => { file.Flush(flushToDisk: true); return true; });
            }
            ct.ThrowIfCancellationRequested();
            Local(() =>
            {
                Free(target, replace);
                File.Move(part, target, replace);
                return true;
            });
            return about with { Name = Path.GetFileName(target) };
        }
        finally
        {
            Remove(part);
            Parts.TryRemove(part, out _);
        }
    }

    private static void Remove(string part)
    {
        try
        {
            File.Delete(part);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The folder went away with it, or no longer lets us write.
        }
    }

    private static void Free(string target, bool replace)
    {
        if (Directory.Exists(target) || Path.GetFileName(target).Length == 0)
        {
            throw LocalFile.Refuse("There is a folder with this name.");
        }
        var there = new FileInfo(target);
        if (there.LinkTarget is not null)
        {
            throw LocalFile.Refuse("There is a link with this name. Choose another name.");
        }
        if (there.Exists && !replace)
        {
            throw LocalFile.Refuse("There is a file with this name now. It was left as it is.");
        }
    }

    /// <summary>Does something with the disk, and tells a failure without the path that the exception may have.</summary>
    internal static T Local<T>(Func<T> act)
    {
        try
        {
            return act();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw e switch
            {
                DirectoryNotFoundException or DriveNotFoundException => LocalFile.Refuse("The folder isn't there. Nothing was saved."),
                UnauthorizedAccessException => LocalFile.Refuse("You may not write in this folder. Nothing was saved."),
                ArgumentException or NotSupportedException or PathTooLongException => LocalFile.Refuse("A file can't have this name. Nothing was saved."),
                // ENOSPC, and ERROR_DISK_FULL.
                IOException { HResult: 28 or unchecked((int)0x80070070) } => LocalFile.Refuse("The disk is full. Nothing was saved."),
                _ => LocalFile.Refuse("The file can't be written there. Nothing was saved."),
            };
        }
    }
}
