using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// The upload of a file. Its review comes from the file and from one question to the host, and not from a dry run, which would send the file twice. The host
/// goes by a file's SHA-256 and has it once, however often it is sent, so a lost answer is asked for with a GET before anything is sent again.
/// </summary>
internal sealed partial class Writer
{
    /// <summary>What a review sends, and who is told how it goes. The path stays in the function that makes the body.</summary>
    private sealed class Uploading(FileToSend file)
    {
        internal FileToSend File { get; } = file;
        internal IProgress<string>? Progress;

        /// <summary>Whether the connection broke at the latest sending, so that the host isn't taking it in any more.</summary>
        internal bool Broke;
    }

    public async Task<Review> CheckUploadAsync(string path, CancellationToken ct, IProgress<string>? progress)
    {
        var found = await UploaderAsync(ct).ConfigureAwait(false);
        var file = await LocalFile.ReadAsync(path, progress, ct).ConfigureAwait(false);
        var known = await FindFileAsync(file.Sha256, ct).ConfigureAwait(false);
        var call = new OperationCall(HostFiles.Upload, "{}");
        using var input = CallRequest.Input(call);
        var sending = new Uploading(file);
        return new Checked
        {
            Maker = this,
            Request = CallRequest.Make(session.BaseUrl, found, call, input.RootElement).With(() => new UploadBody(path, file, sending.Progress)),
            ConfirmToken = null,
            Made = session.Elapsed,
            Environment = environment,
            EnvironmentKind = environmentKind,
            Operation = found.Operation,
            Call = call,
            Preview = UploadReview.Shown(file, known),
            Consent = Consents.For(environmentKind, environment.Url, found.Operation),
            Until = session.Now + ReviewLifetime,
            File = sending,
            Upload = file,
            Known = known,
            NothingToDo = known is null ? null : UploadReview.NothingToSend,
            NotShown = known is null ? UploadReview.NotTried : [],
        };
    }

    private async Task<HostOperation> UploaderAsync(CancellationToken ct)
    {
        HostOperation found;
        try
        {
            found = await FindAsync(new OperationCall(HostFiles.Upload, "{}"), ct).ConfigureAwait(false);
        }
        catch (DevToolsException e) when (e.Failure == Failure.NotFound && e.InnerException is null)
        {
            throw Refuse("This host takes no files.");
        }
        // Nothing was tried before a file is sent, so it goes to the one address that takes files, whatever else the host's list says.
        return found.Operation is { Effect: Effect.Write, Destructive: false } && found.Method.Equals("POST", StringComparison.OrdinalIgnoreCase) && found.Path == "uploads"
            ? found : throw Refuse("This host takes files in a way that this version doesn't know.");
    }

    /// <summary>The file as the host has it, by the hash of what it keeps or of what was sent. Null when it hasn't.</summary>
    private async Task<HostFile?> FindFileAsync(string sha256, CancellationToken ct)
    {
        try
        {
            using var json = await session.GetJsonAsync($"{CallRequest.Api}uploads/{sha256}", ct).ConfigureAwait(false);
            return FileOf(json.RootElement) ?? throw new DevToolsException(Failure.NotAronia, "The host's answer about the file isn't one that this version can read.");
        }
        catch (DevToolsException e) when (e.InnerException is HostStatusException { Status: 404, FromAronia: true, Reason: "blob" })
        {
            return null;
        }
    }

    private static HostFile? FileOf(JsonElement blob) =>
        blob.ValueKind == JsonValueKind.Object && JsonValues.String(blob, "sha256") is { Length: 64 } sha && sha.All(char.IsAsciiHexDigitLower) && JsonValues.String(blob, "name") is { } name
            && blob.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out var bytes)
            ? new HostFile(sha, name, JsonValues.String(blob, "mediaType") ?? "application/octet-stream", bytes) : null;

    /// <summary>Sends the file, or asks what became of an earlier sending. Throws a cancellation only when the host has kept nothing.</summary>
    private async Task<Outcome> UploadAsync(Checked review, Uploading sending, IProgress<string>? progress, CancellationToken ct)
    {
        sending.Progress = progress;
        try
        {
            if (review.MayHaveRun)
            {
                if (await FindFileAsync(sending.File.Sha256, ct).ConfigureAwait(false) is { } there)
                {
                    return new Outcome.Done(UploadReview.Shown(sending.File, there), Repeated: true) { File = there };
                }
                if (TooOld(review))
                {
                    return new Outcome.Unknown("The host doesn't have the file so far, and the review is too old to send it again.", "Check the file again to see whether the host has it.");
                }
            }
            for (var resent = false; ; resent = true)
            {
                sending.Broke = false;
                var outcome = await DeliverAsync(review, ct).ConfigureAwait(false);
                if (outcome is not Outcome.Unknown || ct.IsCancellationRequested)
                {
                    return outcome;
                }
                if (await FindFileAsync(sending.File.Sha256, ct).ConfigureAwait(false) is { } taken)
                {
                    return new Outcome.Done(UploadReview.Shown(sending.File, taken)) { File = taken };
                }
                if (resent || !sending.Broke || TooOld(review))
                {
                    return outcome;
                }
            }
        }
        catch (DevToolsException e) when (review.MayHaveRun)
        {
            return Unknown(review, e.Message, "Ask again: the host is asked whether it has the file before anything is sent.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && review.MayHaveRun)
        {
            return StoppedAsking(review);
        }
    }

    /// <summary>The end of the file was never sent. Unless an earlier sending got further, the host has kept nothing.</summary>
    private Outcome NotSent(Checked review, HostAnswer answer, UploadBody file)
    {
        var why = file.Problem?.Message ?? session.Unreachable(answer).Message;
        if (review.MayHaveRun)
        {
            return Unknown(review, $"An earlier sending had no answer, and this one didn't get to its end. {why}", "Ask again: the host is asked whether it has the file before anything is sent.");
        }
        if (file.Changed)
        {
            return new Outcome.Stale($"{why} It wasn't sent to its end, so the host has kept nothing of it.");
        }
        var kept = $"{why} {HostFiles.Size(file.Sent)} of {HostFiles.Size(review.Upload!.Size)} were sent, and the host has kept nothing.";
        return new Outcome.Refused(new DevToolsException(file.Problem?.Failure ?? Failure.Unreachable, kept, file.Problem is null ? "Check the file and upload it again." : null));
    }

    /// <summary>
    /// The host said that it took a file. It answers a key that it knows with the file that came with it the first time, whatever was sent now, and it keeps a
    /// picture without its location under another hash. So when the hash isn't the one that was reviewed, the host is asked for that one.
    /// </summary>
    private async Task<Outcome> TakenAsync(Checked review, Uploading sending, HostAnswer answer, JsonElement json, CancellationToken ct)
    {
        var said = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("blob", out var blob) ? FileOf(blob) : null;
        var stored = said;
        if (said?.Sha256 != sending.File.Sha256)
        {
            try
            {
                stored = await FindFileAsync(sending.File.Sha256, ct).ConfigureAwait(false);
            }
            catch (DevToolsException e)
            {
                return Unknown(review, $"The host answered with a file of another SHA-256, and can't be asked about this one. {e.Message}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return Unknown(review, "The waiting was stopped before the host had said which file it took.");
            }
            if (stored is null)
            {
                return Unknown(review, "The host answered with another file than the one that was sent, and doesn't have this one.", "Check the file again.");
            }
            // Its answer is about this file after all, and has the name that was sent.
            stored = stored.Sha256 == said?.Sha256 ? said : stored;
        }
        return new Outcome.Done(stored == said ? UploadReview.Told(sending.File, stored!, Answers.Read(review.Operation.Name, json)) : UploadReview.Shown(sending.File, stored), answer.Says("Aronia-Repeated") || answer.Says("Aronia-Idempotent-Replay")) { File = stored };
    }
}
