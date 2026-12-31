using System.Globalization;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>What the review of an upload is made of. Public for the demo, which reads files and shows them the same way.</summary>
public static class UploadReview
{
    public const string NothingToSend = "The host has this file already, so nothing needs to be sent.";

    public static IReadOnlyList<string> NotTried { get; } =
    [
        "There was no dry run, because it would send the whole file. The host may still refuse the file for its size or its type.",
        "The host removes the file after a day when no entry has it.",
    ];

    public static Task<FileToSend> ReadAsync(string path, IProgress<string>? progress, CancellationToken ct) => LocalFile.ReadAsync(path, progress, ct);

    /// <summary>The host's answer, and that it keeps other bytes than were sent when it does.</summary>
    public static RecordDetail Told(FileToSend file, HostFile there, RecordDetail answer) => there.Sha256 == file.Sha256 ? answer : answer with { Facts = [.. answer.Facts, OtherBytes] };

    private static Fact OtherBytes { get; } =
        new("changed by the host", new("The host keeps the file with other bytes than were sent, as it does with a picture that says where it was taken.", Tone: Tone.Attention));

    public static RecordDetail Shown(FileToSend file, HostFile? known)
    {
        var shown = About(file, known);
        return known is null ? shown : Told(file, known, shown);
    }

    private static RecordDetail About(FileToSend file, HostFile? known)
    {
        var bytes = file.Size < 1000 ? "" : string.Create(CultureInfo.InvariantCulture, $" ({file.Size:N0} bytes)");
        return new("", HostFiles.Upload, null,
            [
                new("name", new(file.Name)), new("size", new(HostFiles.Size(file.Size) + bytes)), new("type", new(file.MediaType)), new("SHA-256", new(file.Sha256)),
                new("on the host", known is null ? new("not yet") : new(known.Name == file.Name ? "already there" : $"already there, as {known.Name}", Tone: Tone.Good)),
            ], [], $$"""{"name":{{JsonEdit.Text(file.Name).GetRawText()}},"size":{{file.Size}},"mediaType":"{{file.MediaType}}","sha256":"{{file.Sha256}}"}""");
    }
}
