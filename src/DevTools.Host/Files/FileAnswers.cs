using System.Buffers;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>Operations that answer with a file (<c>uploads.file</c>, an export). They only read, and the file is saved where the person says.</summary>
internal sealed class FileAnswers(HostSession session, Func<string, CancellationToken, Task<HostOperation>> find)
{
    /// <summary>Asks for the file and leaves as soon as the host has said what it is.</summary>
    public async Task<FileAnswer> LookAsync(OperationCall call, CancellationToken ct)
    {
        FileAnswer? about = null;
        await session.GetFileAsync(await AddressAsync(call, ct).ConfigureAwait(false), (response, _, _) =>
        {
            about = About(response.Content.Headers);
            return Task.CompletedTask;
        }, ct).ConfigureAwait(false);
        return about!;
    }

    public async Task<FileAnswer> SaveAsync(OperationCall call, string path, bool replace, CancellationToken ct, IProgress<string>? progress)
    {
        var url = await AddressAsync(call, ct).ConfigureAwait(false);
        var sha = await HashAsync(call, ct).ConfigureAwait(false);
        return await SavedFile.WriteAsync(path, replace, file => ReceiveAsync(url, file, sha, progress, ct), ct).ConfigureAwait(false);
    }

    /// <summary>640 is one of the widths that a host gives without a signature, and is sharp on a screen of double resolution. WebP keeps what is transparent.</summary>
    private const string Small = "w=640&fmt=webp";

    /// <summary>What a small picture may take. The host's are some tens of kilobytes.</summary>
    internal const int MostPictureBytes = 8_000_000;

    public async Task<byte[]> PictureAsync(string sha256, CancellationToken ct)
    {
        if (!HostFiles.IsHash(sha256))
        {
            throw new DevToolsException(Failure.Refused, "The field has no file's SHA-256.");
        }
        byte[]? picture = null;
        await session.GetFileAsync(new Uri(session.BaseUrl, $"{CallRequest.Api}uploads/{sha256}/file?{Small}"), async (response, moved, stop) =>
        {
            if (response.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true)
            {
                throw new DevToolsException(Failure.Unexpected, "The host answered with something that isn't a picture.");
            }
            using var all = new MemoryStream();
            var source = await response.Content.ReadAsStreamAsync(stop).ConfigureAwait(false);
            var buffer = ArrayPool<byte>.Shared.Rent(LocalFile.Block);
            try
            {
                while (await source.ReadAsync(buffer, stop).ConfigureAwait(false) is > 0 and var count)
                {
                    moved();
                    if (all.Length + count > MostPictureBytes)
                    {
                        throw new DevToolsException(Failure.Unexpected, $"The host's small picture is larger than {HostFiles.Size(MostPictureBytes)}.");
                    }
                    all.Write(buffer, 0, count);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            picture = all.ToArray();
        }, ct).ConfigureAwait(false);
        return picture!;
    }

    private async Task<FileAnswer> ReceiveAsync(Uri url, Stream file, string? sha, IProgress<string>? progress, CancellationToken ct)
    {
        FileAnswer? about = null;
        await session.GetFileAsync(url, async (response, moved, stop) =>
        {
            about = About(response.Content.Headers);
            // An earlier try may have left a part of it.
            SavedFile.Local(() => { file.Position = 0; file.SetLength(0); return true; });
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var steps = about.Size is { } size ? new LocalFile.Steps(progress, size, "saved") : null;
            var source = await response.Content.ReadAsStreamAsync(stop).ConfigureAwait(false);
            var buffer = ArrayPool<byte>.Shared.Rent(LocalFile.Block);
            var total = 0L;
            try
            {
                while (await source.ReadAsync(buffer, stop).ConfigureAwait(false) is > 0 and var count)
                {
                    moved();
                    hash.AppendData(buffer, 0, count);
                    SavedFile.Local(() => { file.Write(buffer, 0, count); return true; });
                    total += count;
                    steps?.At(total);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            if (sha is not null && Convert.ToHexStringLower(hash.GetHashAndReset()) != sha)
            {
                throw new DevToolsException(Failure.Unexpected, "The file that came isn't the one that was asked for: its SHA-256 is another. Nothing was saved.");
            }
            about = about with { Size = total };
        }, ct).ConfigureAwait(false);
        return about!;
    }

    private async Task<Uri> AddressAsync(OperationCall call, CancellationToken ct)
    {
        var found = await find(call.Operation, ct).ConfigureAwait(false);
        if (found.Operation.Blocked is { } why)
        {
            throw new DevToolsException(Failure.Refused, why) { NeedsAdmin = found.Operation.NeedsAdmin };
        }
        if (found.Operation is not { GivesFile: true, Effect: Effect.Read })
        {
            throw new DevToolsException(Failure.Refused, $"{call.Operation} doesn't answer with a file.");
        }
        using var input = CallRequest.Input(call);
        var request = CallRequest.Make(session.BaseUrl, found, call, input.RootElement);
        return request.Method == HttpMethod.Get ? request.Url : throw new DevToolsException(Failure.Refused, $"{call.Operation} reads with {request.Method}, which isn't supported for a file.");
    }

    /// <summary>What the bytes of an uploaded file must hash to. Null for a rendering of a picture, and for every other operation.</summary>
    private async Task<string?> HashAsync(OperationCall call, CancellationToken ct)
    {
        if (call.Operation != OperationCatalog.UploadedFile)
        {
            return null;
        }
        using var input = CallRequest.Input(call);
        if (input.RootElement.EnumerateObject().Any(p => p.Name != "sha256" && p.Value.ValueKind != System.Text.Json.JsonValueKind.Null) || JsonValues.String(input.RootElement, "sha256") is not { } asked)
        {
            return null;
        }
        // It may be asked for by the hash that it had before the host took a picture's location out.
        using var known = await session.GetJsonAsync($"{CallRequest.Api}uploads/{Uri.EscapeDataString(asked)}", ct).ConfigureAwait(false);
        return JsonValues.String(known.RootElement, "sha256");
    }

    private static FileAnswer About(HttpContentHeaders headers) =>
        new(SafeName(headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName?.Trim('"')), headers.ContentLength, headers.ContentType?.MediaType);

    /// <summary>Most file systems take 255 bytes. The person may want to add something to it.</summary>
    private const int MostNameBytes = 200;

    /// <summary>A name that a host gave, as one that can't lead to another folder or hide itself.</summary>
    internal static string SafeName(string? name)
    {
        var last = (name ?? "").Split('/', '\\')[^1];
        // Half a surrogate pair has the replacement character's rune, which no name needs.
        var safe = string.Concat(last.EnumerateRunes().Select(r => r == Rune.ReplacementChar || r.Value is '<' or '>' or ':' or '"' or '|' or '?' or '*'
            || Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? "-" : r.ToString())).Trim(' ', '.');
        var stem = safe.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" || (stem.Length == 4 && stem[..3] is "COM" or "LPT" && stem[3] is (>= '0' and <= '9') or '\u00B9' or '\u00B2' or '\u00B3'))
        {
            safe = "_" + safe;
        }
        if (Encoding.UTF8.GetByteCount(safe) > MostNameBytes)
        {
            var end = Path.GetExtension(safe) is var extension && Encoding.UTF8.GetByteCount(extension) < 20 ? extension : "";
            var (left, start) = (MostNameBytes - Encoding.UTF8.GetByteCount(end), new StringBuilder());
            foreach (var rune in safe.EnumerateRunes())
            {
                if ((left -= rune.Utf8SequenceLength) < 0)
                {
                    break;
                }
                start.Append(rune);
            }
            safe = start.ToString().TrimEnd(' ', '.') + end;
        }
        return safe.Length == 0 ? "file" : safe;
    }
}
