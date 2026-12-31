using System.Globalization;
using System.Text;

namespace Aronia.DevTools.Core;

/// <summary>A file that a host has, for the <c>blob</c> field of an asset. <see cref="Sha256"/> is that of the bytes it keeps, which may be another than the file that was sent.</summary>
public sealed record HostFile(string Sha256, string Name, string MediaType, long Size)
{
    /// <summary>The value of a field with this file.</summary>
    public string Json => $"{{\"sha256\":{JsonEdit.Text(Sha256).GetRawText()},\"name\":{JsonEdit.Text(Name).GetRawText()}}}";
}

/// <summary>A file on this machine as it was when it was checked. Its path isn't part of it, so that nothing shows or keeps it by accident.</summary>
/// <param name="MediaType">By its first bytes, as the host decides it. The host's own word counts.</param>
public sealed record FileToSend(string Name, long Size, string MediaType, string Sha256);

/// <summary>A file that an operation answers with. <see cref="Size"/> is null when the host doesn't say.</summary>
public sealed record FileAnswer(string Name, long? Size, string? MediaType);

/// <summary>What a value of a <c>blob</c> field says of its file. <see cref="Width"/> and <see cref="Height"/> are in pixels, and 0 when the host doesn't say.</summary>
public sealed record StoredFile(string Sha256, string? MediaType, int Width, int Height)
{
    /// <summary>Whether a host can make a small picture of it. It may be asked when it hasn't said what the file is.</summary>
    public bool Pictured => MediaType is null or "image/jpeg" or "image/png" or "image/gif" or "image/webp" or "image/avif";
}

/// <summary>What is known of files and of the operations that take or give them.</summary>
public static class HostFiles
{
    public const string Upload = "uploads.create";

    /// <summary>The input that names the file, which stays on this machine.</summary>
    public const string Input = "file";

    /// <summary>What an asset type holds, as the schema's <c>assetKind</c> says it.</summary>
    public static string Kind(string mediaType) => mediaType.Split('/')[0] is "image" or "video" or "audio" ? mediaType.Split('/')[0] : "file";

    /// <summary>Whether an asset of this kind may have the file. The host has the same rule.</summary>
    public static bool Fits(string? assetKind, string mediaType) => assetKind is null or "file" || assetKind == Kind(mediaType);

    /// <summary>The types whose new entry can have the file: those made for its kind, or else those that take any.</summary>
    public static IReadOnlyList<TypeInfo> TypesFor(IEnumerable<TypeInfo> types, string mediaType)
    {
        var fitting = types.Where(t => t.Kind == "asset" && Field(t) is not null && Fits(t.AssetKind, mediaType)).ToList();
        var made = fitting.Where(t => t.AssetKind == Kind(mediaType)).ToList();
        return made.Count > 0 ? made : fitting;
    }

    /// <summary>What a value of a <c>blob</c> field says of its file: its name, and its size and type when the host has added them.</summary>
    public static (string? Name, string? About) Told(string? json)
    {
        if (json is null || !JsonEdit.TryRead(json, out var value, out _) || value.ValueKind != System.Text.Json.JsonValueKind.Object) { return (null, null); }
        string? Text(string key) => JsonEdit.Step(value, key) is { ValueKind: System.Text.Json.JsonValueKind.String } text ? text.GetString() : null;
        var size = JsonEdit.Step(value, "size") is { ValueKind: System.Text.Json.JsonValueKind.Number } number && number.TryGetInt64(out var bytes) ? Size(bytes) : null;
        var sha = Text("sha256");
        var about = string.Join(", ", new[] { size, Text("mediaType") }.OfType<string>());
        return (Text("name") ?? sha ?? "A file without a name", about.Length > 0 ? about : sha is { Length: > 12 } ? $"SHA-256 {sha[..12]}" : null);
    }

    /// <summary>The file that a value of a <c>blob</c> field has, or null when it has none.</summary>
    public static StoredFile? Stored(string? json)
    {
        if (json is null || !JsonEdit.TryRead(json, out var value, out _) || value.ValueKind != System.Text.Json.JsonValueKind.Object) { return null; }
        string? Text(string key) => JsonEdit.Step(value, key) is { ValueKind: System.Text.Json.JsonValueKind.String } text ? text.GetString() : null;
        int Pixels(string key) => JsonEdit.Step(value, key) is { ValueKind: System.Text.Json.JsonValueKind.Number } number && number.TryGetInt32(out var pixels) && pixels > 0 ? pixels : 0;
        return Text("sha256") is { } sha && IsHash(sha) ? new(sha, Text("mediaType"), Pixels("width"), Pixels("height")) : null;
    }

    /// <summary>Whether it is a SHA-256 as hosts write it.</summary>
    public static bool IsHash(string sha256) => sha256.Length == 64 && sha256.All(char.IsAsciiHexDigitLower);

    /// <summary>Whether a value of a <c>blob</c> field has this file.</summary>
    public static bool Is(string? json, HostFile file) =>
        json is not null && JsonEdit.TryRead(json, out var value, out _) && JsonEdit.Step(value, "sha256") is { ValueKind: System.Text.Json.JsonValueKind.String } sha && sha.GetString() == file.Sha256;

    /// <summary>The field of a type that holds its file.</summary>
    public static FieldInfo? Field(TypeInfo type) => type.Fields.FirstOrDefault(f => f.Kind == "blob" && f.ReadOnly is null);

    public static string Size(long bytes) => bytes switch
    {
        1 => "1 byte",
        < 1_000 => $"{bytes} bytes",
        < 1_000_000 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e3:0.#} kB"),
        < 1_000_000_000 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e6:0.#} MB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e9:0.##} GB"),
    };

    /// <summary>How many of a file's first bytes <see cref="Sniff"/> looks at.</summary>
    public const int Head = 1024;

    /// <summary>A file's media type by its first bytes, for the types that Aronia knows.</summary>
    public static string Sniff(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])) { return "image/jpeg"; }
        if (head.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) { return "image/png"; }
        if (head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8)) { return "image/gif"; }
        if (head.StartsWith("RIFF"u8) && head.Length >= 12)
        {
            var form = head.Slice(8, 4);
            if (form.SequenceEqual("WEBP"u8)) { return "image/webp"; }
            if (form.SequenceEqual("WAVE"u8)) { return "audio/wav"; }
            if (form.SequenceEqual("AVI "u8)) { return "video/x-msvideo"; }
        }
        if (head.Length >= 12 && head.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            return Encoding.ASCII.GetString(head.Slice(8, 4)) switch
            {
                "avif" or "avis" => "image/avif",
                "heic" or "heix" or "heim" or "heis" or "hevc" or "hevx" or "hevm" or "hevs" or "mif1" or "msf1" => "image/heic",
                "qt  " => "video/quicktime",
                "M4A " or "M4B " => "audio/mp4",
                _ => "video/mp4",
            };
        }
        if (head.StartsWith((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3])) { return "video/webm"; }
        if (head.StartsWith("OggS"u8)) { return "audio/ogg"; }
        if (head.StartsWith("fLaC"u8)) { return "audio/flac"; }
        if (head.StartsWith("ID3"u8) || (head.Length >= 2 && head[0] == 0xFF && (head[1] & 0xE0) == 0xE0)) { return "audio/mpeg"; }
        if (head.StartsWith("%PDF-"u8)) { return "application/pdf"; }
        if (head.StartsWith("PK\u0003\u0004"u8)) { return "application/zip"; }
        if (head.Contains((byte)0) || !IsText(head)) { return "application/octet-stream"; }
        var text = Encoding.UTF8.GetString(head).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        var xml = text.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase);
        return text.StartsWith("<svg", StringComparison.OrdinalIgnoreCase) || (xml && text.Contains("<svg", StringComparison.OrdinalIgnoreCase)) ? "image/svg+xml"
            : text.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) || text.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ? "text/html"
            : xml ? "application/xml" : "text/plain";
    }

    /// <summary>Whether it is UTF-8, of which the last character may be cut off.</summary>
    private static bool IsText(ReadOnlySpan<byte> head)
    {
        for (var cut = 0; cut < 4 && cut <= head.Length; cut++)
        {
            if (System.Text.Unicode.Utf8.IsValid(head[..^cut])) { return true; }
        }
        return false;
    }
}
