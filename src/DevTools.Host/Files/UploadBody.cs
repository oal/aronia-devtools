using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// One sending of a file, as the only part of a multipart body. The file is read in blocks and hashed while it is sent. Its last block and the end of the body
/// are held back until the size and the hash are those of the review. A host keeps nothing of a body without an end, so until then nothing can have come of it,
/// whatever goes wrong. <see cref="Stop"/> and the sending of the end exclude each other.
/// </summary>
internal sealed class UploadBody : HttpContent
{
    private const int Sending = 0, Ending = 1, Stopped = 2;
    private readonly string _path;
    private readonly FileToSend _file;
    private readonly LocalFile.Steps _steps;
    private readonly byte[] _head, _end;
    private int _state;

    public UploadBody(string path, FileToSend file, IProgress<string>? progress)
    {
        (_path, _file) = (path, file);
        _steps = new LocalFile.Steps(progress, file.Size, "sent");
        var boundary = $"aronia-{Guid.NewGuid():N}";
        _head = Encoding.ASCII.GetBytes($"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{Plain(file.Name)}\"; filename*=UTF-8''{Uri.EscapeDataString(file.Name)}\r\nContent-Type: application/octet-stream\r\n\r\n");
        _end = Encoding.ASCII.GetBytes($"\r\n--{boundary}--\r\n");
        Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}");
    }

    /// <summary>Why the file can't be sent any more: it isn't what was reviewed, or can't be read.</summary>
    public DevToolsException? Problem { get; private set; }

    /// <summary>Whether <see cref="Problem"/> is that the file is another than the one that was reviewed.</summary>
    public bool Changed { get; private set; }

    /// <summary>How much of the file has been sent.</summary>
    public long Sent { get; private set; }

    /// <summary>Called when something was sent, so that a slow connection isn't taken for a dead one.</summary>
    public Action? Moved { get; set; }

    /// <summary>Ends the sending for good, unless the end of the body may be on its way.</summary>
    /// <returns>Whether the host can't have got the whole file, now or later.</returns>
    public bool Stop() => Interlocked.CompareExchange(ref _state, Stopped, Sending) != Ending;

    protected override bool TryComputeLength(out long length)
    {
        length = _head.Length + _file.Size + _end.Length;
        return true;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        // Two blocks: one to read into, and the one before it, which is sent when it turns out not to be the last.
        var (next, held) = (ArrayPool<byte>.Shared.Rent(LocalFile.Block), ArrayPool<byte>.Shared.Rent(LocalFile.Block + _end.Length));
        try
        {
            await SendAsync(stream, next, held, cancellationToken).ConfigureAwait(false);
        }
        catch (FileFailure e)
        {
            Problem = e.Problem;
            throw new IOException("The file couldn't be sent.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(next);
            ArrayPool<byte>.Shared.Return(held);
        }
    }

    private async Task SendAsync(Stream stream, byte[] next, byte[] held, CancellationToken ct)
    {
        using var file = Local(() => LocalFile.Open(_path));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var (read, holding) = (0L, 0);
        Sent = 0;
        await stream.WriteAsync(_head, ct).ConfigureAwait(false);
        while (true)
        {
            var count = await LocalAsync(() => file.ReadAtLeastAsync(next.AsMemory(0, LocalFile.Block), LocalFile.Block, throwOnEndOfStream: false, ct)).ConfigureAwait(false);
            read += count;
            if (read > _file.Size)
            {
                throw Another();
            }
            if (count == 0)
            {
                break;
            }
            hash.AppendData(next, 0, count);
            await WriteAsync(stream, held, holding, ct).ConfigureAwait(false);
            next.AsSpan(0, count).CopyTo(held);
            holding = count;
        }
        if (read != _file.Size || Convert.ToHexStringLower(hash.GetHashAndReset()) != _file.Sha256)
        {
            throw Another();
        }
        _end.CopyTo(held, holding);
        if (Interlocked.CompareExchange(ref _state, Ending, Sending) == Stopped)
        {
            throw new OperationCanceledException();
        }
        await stream.WriteAsync(held.AsMemory(0, holding + _end.Length), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
        Sent = _file.Size;
        Moved?.Invoke();
        _steps.Say("All of it is sent. The host is taking it in.");
    }

    private async Task WriteAsync(Stream stream, byte[] block, int count, CancellationToken ct)
    {
        if (Volatile.Read(ref _state) == Stopped)
        {
            throw new OperationCanceledException();
        }
        await stream.WriteAsync(block.AsMemory(0, count), ct).ConfigureAwait(false);
        Sent += count;
        Moved?.Invoke();
        _steps.At(Sent);
    }

    private FileFailure Another()
    {
        Changed = true;
        return new FileFailure(LocalFile.Refuse("The file has changed since it was checked."));
    }

    private static T Local<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception e) when (e is DevToolsException or IOException or UnauthorizedAccessException)
        {
            throw new FileFailure(LocalFile.Failed(e));
        }
    }

    private static async ValueTask<int> LocalAsync(Func<ValueTask<int>> read)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new FileFailure(LocalFile.Failed(e));
        }
    }

    /// <summary>The name for a host that doesn't know <c>filename*</c>, without anything that could end the header or its quotes.</summary>
    private static string Plain(string name) => string.Concat(name.Select(c => c is >= ' ' and <= '~' and not '"' and not '\\' and not '%' ? c : '_'));

    /// <summary>What went wrong on this machine, apart from what goes wrong with the connection.</summary>
    private sealed class FileFailure(DevToolsException problem) : Exception
    {
        public DevToolsException Problem { get; } = problem;
    }
}
