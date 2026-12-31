using Aronia.DevTools.Core;
using Aronia.DevTools.Host;

namespace Aronia.DevTools.Demo;

/// <summary>
/// Uploads to a made-up host. The file is read as a real one is, and nothing is sent anywhere. A part of its name decides what happens: <c>known</c> is there already,
/// <c>refused</c> is refused, <c>breaks</c> breaks off in the middle, <c>lost</c> loses the first answer, and any other works.
/// </summary>
public sealed class DemoUploads(DemoWorkspace workspace, Func<string, string, CancellationToken, Task> ask, Func<DateTimeOffset>? now)
{
    private static readonly byte[] Picture = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");
    private readonly Dictionary<string, HostFile> _files = [];

    private sealed class FileReview(string path) : Review
    {
        public readonly SemaphoreSlim One = new(1);
        public required DemoUploads Owner;
        public string Path => path;
        public bool MayHaveRun;
        public Outcome? Ended;
    }

    private DateTimeOffset Now => (now ?? (() => DateTimeOffset.UtcNow))();
    private HostFile? Known(FileToSend file)
    {
        lock (_files) { return _files.GetValueOrDefault(file.Sha256) ?? (Is(file, "known") ? new(file.Sha256, "an-older-name" + Path.GetExtension(file.Name), file.MediaType, file.Size) : null); }
    }
    private static bool Is(FileToSend file, string what) => file.Name.Contains(what, StringComparison.OrdinalIgnoreCase);

    public async Task<Review> CheckAsync(string path, CancellationToken ct, IProgress<string>? progress)
    {
        var operation = await workspace.OperationAsync(new(HostFiles.Upload, "{}"), ct);
        var file = await UploadReview.ReadAsync(path, progress, ct);
        await ask("file", file.Name, ct);
        ct.ThrowIfCancellationRequested();
        var known = Known(file);
        return new FileReview(path)
        {
            Owner = this, Environment = workspace.Environment, EnvironmentKind = workspace.EnvironmentKind, Operation = operation, Call = new(HostFiles.Upload, "{}"),
            Preview = UploadReview.Shown(file, known), Consent = Consents.For(workspace.EnvironmentKind, workspace.Environment.Url, operation), Until = Now.AddMinutes(10),
            Upload = file, Known = known, NothingToDo = known is null ? null : UploadReview.NothingToSend, NotShown = known is null ? UploadReview.NotTried : [],
        };
    }

    /// <summary>Runs a review of <see cref="CheckAsync"/>. Null when it is of another operation.</summary>
    public Task<Outcome>? RunAsync(Review review, string? typedName, CancellationToken ct, IProgress<string>? progress) =>
        review is not FileReview mine ? null : mine.Owner == this ? SendAsync(mine, typedName, ct, progress) : throw new ArgumentException("The review wasn't made by this workspace. Nothing was sent.");

    private async Task<Outcome> SendAsync(FileReview review, string? typedName, CancellationToken ct, IProgress<string>? progress)
    {
        var file = review.Upload!;
        if (review.NothingToDo is { } nothing) { return No($"{nothing} Nothing was sent."); }
        if (review.Consent == Consent.Name && typedName != review.Environment.Name) { return No($"Type the environment's name, {review.Environment.Name}, to run this. Nothing was sent."); }
        await review.One.WaitAsync(ct);
        try
        {
            if (review.Ended is { } ended) { return ended; }
            if (review.MayHaveRun)
            {
                await ask("file", file.Name, ct);
                if (ct.IsCancellationRequested) { return new Outcome.Unknown("The waiting was stopped before the host had said whether it has the file."); }
                return review.Ended = Taken(file, true);
            }
            if (Now >= review.Until) { return new Outcome.Stale("The review is too old. Nothing was sent."); }
            for (var part = 1; part <= 4; part++)
            {
                await ask("upload", $"{file.Name}:{part}", ct);
                ct.ThrowIfCancellationRequested();
                if (part == 2 && Is(file, "breaks")) { return review.Ended = No($"The connection to {review.Environment.Name} broke in the middle of the file. The host has kept nothing."); }
                progress?.Report(part < 4 ? $"{HostFiles.Size(file.Size * part / 4)} of {HostFiles.Size(file.Size)} is sent" : "All of it is sent. Waiting for the host's answer");
            }
            if (Is(file, "refused")) { return review.Ended = No("The host takes pictures of at most 25 MB."); }
            if (await UploadReview.ReadAsync(review.Path, null, ct) is var again && again.Sha256 != file.Sha256)
            {
                return review.Ended = new Outcome.Stale("The file has changed since it was checked. The upload was broken off before its end, so the host has kept nothing.");
            }
            if (Is(file, "lost")) { review.MayHaveRun = true; return new Outcome.Unknown($"The file may be uploaded. No answer from {review.Environment.Url.Host}.", "Ask again: the host is asked whether it has the file before anything is sent."); }
            return review.Ended = Taken(file, false);
        }
        catch (DevToolsException e) { return review.Ended = new Outcome.Refused(e); }
        finally { review.One.Release(); }
    }

    private Outcome.Done Taken(FileToSend file, bool repeated)
    {
        var there = new HostFile(file.Sha256, file.Name, file.MediaType, file.Size);
        lock (_files) { _files[file.Sha256] = there; }
        return new(UploadReview.Shown(file, there), repeated) { File = there };
    }

    private static Outcome.Refused No(string why) => new(new DevToolsException(Failure.Refused, why));

    public async Task<FileAnswer> LookAsync(OperationCall call, CancellationToken ct)
    {
        await ask("file", call.Operation, ct);
        ct.ThrowIfCancellationRequested();
        return new("picture.png", Picture.Length, "image/png");
    }

    public Task<FileAnswer> SaveAsync(string path, bool replace, CancellationToken ct, IProgress<string>? progress) => SavedFile.WriteAsync(path, replace, async to =>
    {
        await ask("file", "save", ct);
        await to.WriteAsync(Picture, ct);
        progress?.Report($"{HostFiles.Size(Picture.Length)} is here");
        return new("picture.png", Picture.Length, "image/png");
    }, ct);
}
