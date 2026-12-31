using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Aronia.DevTools.Core;
using Microsoft.Win32.SafeHandles;

namespace Aronia.DevTools.Host;

/// <summary>
/// A file on this machine that is to be sent. Its failures are sentences without the path, and without the exception that has it, so that a path never ends
/// up where it is kept.
/// </summary>
internal static partial class LocalFile
{
    public const int Block = 128 * 1024;
    private const string Gone = "The file isn't there any more, or can't be reached.";
    private const string NoRight = "You may not read this file.";
    private const string NotOrdinary = "This isn't an ordinary file, so it can't be uploaded.";
    private const string Empty = "The file is empty, so there is nothing to upload.";

    public static DevToolsException Refuse(string message) => new(Failure.Refused, message);

    /// <summary>Opens an ordinary file to read. It never waits, as opening a pipe would.</summary>
    public static FileStream Open(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var kind = File.GetAttributes(full);
            if (kind.HasFlag(FileAttributes.Directory))
            {
                throw Refuse("This is a folder. Choose one file.");
            }
            if (new FileInfo(full).LinkTarget is not null)
            {
                throw Refuse("This is a link. Choose the file that it leads to.");
            }
            if (kind.HasFlag(FileAttributes.Device))
            {
                throw Refuse(NotOrdinary);
            }
            var file = new FileStream(OpenWithoutWaiting(full), FileAccess.Read, bufferSize: 0);
            if (file.CanSeek)
            {
                return file;
            }
            file.Dispose();
            throw Refuse(NotOrdinary);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw Failed(e);
        }
    }

    /// <summary>A failure to read, without the path that the exception may have.</summary>
    public static DevToolsException Failed(Exception e) => e switch
    {
        DevToolsException known => known,
        FileNotFoundException or DirectoryNotFoundException or DriveNotFoundException => new(Failure.NotFound, Gone),
        UnauthorizedAccessException => Refuse(NoRight),
        ArgumentException or NotSupportedException or PathTooLongException => Refuse("This isn't the path of a file."),
        _ => Refuse("The file can't be read. Another program may be using it, or the disk may be out of reach."),
    };

    /// <summary>
    /// Reads the whole file once, in blocks, and tells what it is. An empty file is refused, and so is one that changes meanwhile. A device looks like an
    /// empty file and is refused as one.
    /// </summary>
    public static async Task<FileToSend> ReadAsync(string path, IProgress<string>? progress, CancellationToken ct)
    {
        using var file = Open(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(Block);
        try
        {
            var (size, read) = (file.Length, 0L);
            if (size == 0)
            {
                throw Refuse(Empty);
            }
            var mediaType = "";
            var steps = new Steps(progress, size, "read");
            while (true)
            {
                var count = await file.ReadAtLeastAsync(buffer.AsMemory(0, Block), Block, throwOnEndOfStream: false, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    mediaType = HostFiles.Sniff(buffer.AsSpan(0, Math.Min(count, HostFiles.Head)));
                }
                hash.AppendData(buffer, 0, count);
                read += count;
                if (read > size || (count < Block && read != size))
                {
                    throw Refuse("The file is being written to right now. Try again when it is finished.");
                }
                if (count < Block)
                {
                    return new FileToSend(NameOf(path), size, mediaType, Convert.ToHexStringLower(hash.GetHashAndReset()));
                }
                steps.At(read);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw Failed(e);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>The file's name to show and to send, without what could break a line or turn the text around.</summary>
    private static string NameOf(string path) =>
        string.Concat(Path.GetFileName(Path.GetFullPath(path)).Select(c =>
            char.IsControl(c) || char.IsSurrogate(c) is false && char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator ? '_' : c));

    private static SafeFileHandle OpenWithoutWaiting(string path)
    {
        // O_NONBLOCK | O_CLOEXEC, which have other values on each system.
        var flags = OperatingSystem.IsLinux() ? 0x800 | 0x80000 : OperatingSystem.IsMacOS() ? 0x4 | 0x1000000 : 0;
        if (flags == 0)
        {
            return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        var handle = OpenFile(path, flags);
        return handle >= 0 ? new SafeFileHandle(handle, ownsHandle: true) : throw (Marshal.GetLastPInvokeError() switch
        {
            1 or 13 => new UnauthorizedAccessException(),
            2 or 20 => new FileNotFoundException(),
            _ => new IOException(),
        });
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int OpenFile(string path, int flags);

    /// <summary>Tells how far it has come, a few times a second.</summary>
    internal sealed class Steps(IProgress<string>? progress, long total, string done)
    {
        private long _next;

        public void At(long bytes)
        {
            if (progress is null || Environment.TickCount64 < _next)
            {
                return;
            }
            _next = Environment.TickCount64 + 200;
            Say($"{HostFiles.Size(bytes)} of {HostFiles.Size(total)} {done}.");
        }

        public void Say(string text)
        {
            try
            {
                progress?.Report(text);
            }
            catch (Exception)
            {
                // It goes on whether anyone could be told or not.
            }
        }
    }
}
