using System.Buffers;
using System.Net.Http.Headers;
using System.Security.Cryptography;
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

    /// <summary>A name that a host gave, as one that can't lead to another folder or hide itself.</summary>
    internal static string SafeName(string? name)
    {
        var last = (name ?? "").Split('/', '\\')[^1];
        var safe = string.Concat(last.Select(c => char.IsControl(c) || c is '<' or '>' or ':' or '"' or '|' or '?' or '*' || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? '-' : c)).Trim(' ', '.');
        var stem = safe.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && stem[..3] is "COM" or "LPT" && char.IsAsciiDigit(stem[3])))
        {
            safe = "_" + safe;
        }
        if (safe.Length > 120)
        {
            var end = Path.GetExtension(safe) is { Length: < 20 } extension ? extension : "";
            safe = safe[..(120 - end.Length)] + end;
        }
        return safe.Length == 0 ? "file" : safe;
    }
}
