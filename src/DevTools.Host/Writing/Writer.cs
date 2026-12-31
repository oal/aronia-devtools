using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// Every call of an operation: reads, dry runs and the calls a person agreed to. Nothing else may write to a host
/// (docs/plan.md, "Rules for writing"). All that writes goes through <see cref="SendAsync"/> below. Saving.cs has the drafts, which are saved without a review,
/// Fields.cs the review of one field in many entries, Uploads.cs that of a file, which has no dry run, and Push.cs that of another environment's content.
/// </summary>
internal sealed partial class Writer(EnvironmentRef environment, string environmentKind, HostSession session, Func<string, CancellationToken, Task<HostOperation>> find,
    Func<OperationCall, CancellationToken, Task<Section?>>? contents = null)
{
    private const int MaxWaits = 3;

    /// <summary>How long a review holds when the host gives no confirm token.</summary>
    private static readonly TimeSpan ReviewLifetime = TimeSpan.FromMinutes(10);

    /// <summary>The host forgets an idempotency key after 24 hours. Then the same call would be done a second time.</summary>
    private static readonly TimeSpan KeyLifetime = TimeSpan.FromHours(23);

    /// <summary>The only kind of review that can be run. What the host needs with the real call is private to this file.</summary>
    private sealed class Checked : Review
    {
        internal required Writer Maker;
        internal required CallRequest Request;
        internal required string? ConfirmToken;
        internal readonly string Key = Guid.NewGuid().ToString();
        internal readonly Lock Lock = new();

        /// <summary>The sending that is going on, or the latest one.</summary>
        internal Task<Outcome>? Run;
        internal DateTimeOffset? FirstSent;

        /// <summary>When it was made and first sent by <see cref="HostSession.Elapsed"/>, so that a clock set back doesn't make either younger.</summary>
        internal required TimeSpan Made;
        internal TimeSpan FirstElapsed;

        /// <summary>Whether any sending so far may have been carried out without its result being known.</summary>
        internal bool MayHaveRun;

        /// <summary>Whether it may only be asked about, and never carried out for the first time: the leave that it was sent with has ended.</summary>
        internal bool AskOnly;

        /// <summary>Whether the host said at the latest asking that it has no result of the key.</summary>
        internal bool NoResult;

        /// <summary>Whether the host refused the sign-in at the latest sending, which may be hidden behind an earlier one without an answer.</summary>
        internal bool SignedOut;

        /// <summary>What has come of the steps so far. Null for an operation that is one call.</summary>
        internal Stepping? Steps;

        /// <summary>The operation that the steps after the first are calls of.</summary>
        internal HostOperation? Found;

        /// <summary>What a change of one field in many entries goes by. Null for every other operation.</summary>
        internal Many? Many;

        /// <summary>The file of an upload. Null for every other operation.</summary>
        internal Uploading? File;

        /// <summary>Why the latest look before a sending held it back: the entries aren't as the person saw them.</summary>
        internal string? Moved;

        /// <summary>The step it has come to, with a key of its own. Null at the first, which is the review itself.</summary>
        internal Checked? Step;
    }

    public async Task<RecordDetail> ReadAsync(OperationCall call, CancellationToken ct)
    {
        var found = await FindAsync(call, ct).ConfigureAwait(false);
        if (found.Operation.GivesFile)
        {
            throw Refuse($"{call.Operation} answers with a file, so it is saved and not shown. Nothing was sent.");
        }
        if (found.Operation.Effect != Effect.Read)
        {
            throw Refuse($"{call.Operation} doesn't only read, so it needs a review. Nothing was sent.");
        }
        using var input = CallRequest.Input(call);
        var request = CallRequest.Make(session.BaseUrl, found, call, input.RootElement);
        if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Post)
        {
            throw Refuse($"{call.Operation} reads with {request.Method}, which isn't supported. Nothing was sent.");
        }
        try
        {
            using var answer = request.Method == HttpMethod.Get
                ? await session.GetJsonAsync(request.Url.AbsoluteUri, ct).ConfigureAwait(false)
                : await session.PostReadAsync(request.Url, request.Body!, ct).ConfigureAwait(false);
            return Answers.Read(call.Operation, answer.RootElement);
        }
        catch (DevToolsException e) when (found.Operation.NeedsAdmin && e.InnerException is HostStatusException { Reason: "missingScope" })
        {
            throw new DevToolsException(e.Failure, e.Message, e.Hint, e.InnerException) { Errors = e.Errors, NeedsAdmin = true };
        }
    }

    public async Task<Review> CheckAsync(OperationCall call, CancellationToken ct)
    {
        var found = await FindAsync(call, ct).ConfigureAwait(false);
        var operation = found.Operation;
        if (operation.Effect is Effect.Read or Effect.Unknown)
        {
            throw Refuse(operation.Effect == Effect.Read ? $"{call.Operation} only reads, so there is nothing to review." : $"This version doesn't know what {call.Operation} does.");
        }
        if (operation.Name == HostFiles.Upload)
        {
            throw Refuse("A file is checked in its own way, since a dry run would send all of it. Nothing was sent.");
        }
        using var input = CallRequest.Input(call);
        var changeset = ChangesetOf(operation.Layer, input.RootElement);
        var request = CallRequest.Make(session.BaseUrl, found, call, input.RootElement);
        if (request.Method == HttpMethod.Get)
        {
            throw Refuse($"{call.Operation} writes with GET, which isn't supported. Nothing was sent.");
        }

        var (answer, json, made) = await TryAsync(operation, request, ct).ConfigureAwait(false);
        using var tried = json;
        var token = answer.Header("Aronia-Confirm-Token");
        var preview = Answers.Read(call.Operation, json.RootElement);
        if (contents is not null && await contents(call, ct).ConfigureAwait(false) is { } carried)
        {
            preview = preview with { Sections = [.. preview.Sections.Where(s => s.Key == "warnings"), carried, .. preview.Sections.Where(s => s.Key != "warnings")] };
        }
        return new Checked
        {
            Maker = this,
            Request = request,
            ConfirmToken = string.IsNullOrEmpty(token) ? null : token,
            Made = made,
            Environment = environment,
            EnvironmentKind = environmentKind,
            Operation = operation,
            Call = call,
            Preview = preview,
            Consent = Consents.For(environmentKind, environment.Url, operation),
            Until = UntilOf(token, answer.Header("Aronia-Confirm-Token-Expires")),
            Destination = operation.Layer == Layer.None ? null : await DestinationAsync(changeset, ct).ConfigureAwait(false),
            NotShown = NotShown(operation, json.RootElement),
            NothingToDo = FetchFiles.Is(operation) ? Fetching.NothingToDo(json.RootElement) : Adopt.Is(operation) ? Adoption.NothingToDo(json.RootElement) : null,
            Steps = Stepping.Of(operation, call, session.BaseUrl),
            Found = found,
        };
    }

    /// <summary>Sends the dry run and gives its answer. Throws when it wasn't carried out, and when the host doesn't say that it was one.</summary>
    private async Task<(HostAnswer Answer, JsonDocument Json, TimeSpan Made)> TryAsync(Operation operation, CallRequest request, CancellationToken ct)
    {
        var answer = await SendAsync(() => WriteCall.Try(request), null, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (answer.Lost != Lost.None)
        {
            throw session.Unreachable(answer);
        }
        if (!answer.Succeeded)
        {
            throw HostSession.Problem(answer, request.Method, request.Url, operation.NeedsAdmin);
        }
        if (!answer.Says("Aronia-Dry-Run"))
        {
            throw new DevToolsException(Failure.Unexpected, $"The host didn't say that this was a dry run, so {operation.Name} may have been carried out.",
                "Look at what it changes before you try again.") { MayHaveRun = true };
        }
        return (answer, HostSession.Json(answer) ?? throw HostSession.NotJson(request.Url), session.Elapsed);
    }

    private DateTimeOffset UntilOf(string? token, string? expires) =>
        !string.IsNullOrEmpty(token) && DateTimeOffset.TryParse(expires, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var until)
            ? until : session.Now + ReviewLifetime;

    /// <summary>
    /// A review is sent by one call at a time. A second call while it is being sent, or after it has ended, gives the same outcome and sends nothing.
    /// </summary>
    /// <param name="progress">Gets a sentence after each step of an operation in several (<see cref="Stepped"/>), and now and then while a file is sent. Every other operation says nothing.</param>
    public async Task<Outcome> RunAsync(Review review, string? typedName, CancellationToken ct, IProgress<string>? progress = null)
    {
        if (review is not Checked mine || !ReferenceEquals(mine.Maker, this))
        {
            throw new ArgumentException("The review wasn't made by this workspace. Nothing was sent.", nameof(review));
        }
        if (mine.NothingToDo is { } nothing)
        {
            return new Outcome.Refused(Refuse($"{nothing} Nothing was sent."));
        }
        if (mine.Consent == Consent.Name && !string.Equals(typedName, mine.Environment.Name, StringComparison.Ordinal))
        {
            // An earlier call may have sent it, or some of its steps.
            bool before;
            lock (mine.Lock)
            {
                before = mine.Run is not null;
            }
            return new Outcome.Refused(Refuse($"Type the environment's name, {mine.Environment.Name}, to run this.{(before ? "" : " Nothing was sent.")}"));
        }
        Task<Outcome> run;
        lock (mine.Lock)
        {
            // A run that threw was cancelled before anything was sent, or after the host had refused all that was.
            if (mine.Run is null || (mine.Run.IsCompleted && (!mine.Run.IsCompletedSuccessfully || mine.Run.Result is Outcome.Unknown)))
            {
                mine.Run = Task.Run(() => mine.Steps is { } steps ? StepsAsync(mine, steps, progress, ct) : mine.Many is { } many ? ManyAsync(mine, many, ct)
                    : mine.File is { } file ? UploadAsync(mine, file, progress, ct) : DeliverAsync(mine, ct), CancellationToken.None);
            }
            run = mine.Run;
        }
        return await run.ConfigureAwait(false);
    }

    /// <summary>
    /// The steps of an operation, one after the other, each delivered as any other call. A step without an answer stays with the review, so running it again asks for
    /// that one first. A step whose answer came long after it was sent, because it was asked for later or the machine slept, is the last one: what follows would
    /// be written and published on an agreement that nobody remembers.
    /// </summary>
    private async Task<Outcome> StepsAsync(Checked review, Stepping steps, IProgress<string>? progress, CancellationToken ct)
    {
        while (true)
        {
            var step = review.Step ?? review;
            Outcome outcome;
            try
            {
                outcome = step.File is { } file ? await UploadAsync(step, file, progress, ct).ConfigureAwait(false) : await DeliverAsync(step, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && review.Step is { MayHaveRun: false })
            {
                // Stopped before this step was sent.
                return steps.Stopped();
            }
            catch (ObjectDisposedException) when (review.Step is not null)
            {
                // The environment was closed or another one opened. What was done before must still be told.
                return steps.Ended(step.MayHaveRun ? Unknown(step, Closed().Message, "Look at what it changes before you check it again.") : new Outcome.Refused(Closed()));
            }
            if (outcome is not Outcome.Done done)
            {
                return steps.Ended(outcome);
            }
            var end = done.File is not null && steps is Pushing sent ? sent.TakeFile(done) : steps.Take(done);
            try
            {
                progress?.Report(steps.Progress);
            }
            catch (Exception)
            {
                // The step is done whether anyone could be told or not.
            }
            if (end is not null || ct.IsCancellationRequested || session.Now >= step.FirstSent + ReviewLifetime || session.Elapsed - step.FirstElapsed >= ReviewLifetime)
            {
                return end ?? steps.Stopped();
            }
            var began = (session.Now, session.Elapsed);
            try
            {
                review.Step = steps is Pushing push ? await PushStepAsync(review, push, progress, ct).ConfigureAwait(false) : StepAfter(review, RequestOf(review.Found!, steps.Next), steps.Next);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return steps.Stopped();
            }
            catch (DevToolsException e)
            {
                return steps.Ended(new Outcome.Refused(e));
            }
            catch (ObjectDisposedException)
            {
                return steps.Ended(new Outcome.Refused(Closed()));
            }
            // What the next step needs may have taken long to read, or the machine slept meanwhile.
            if (ct.IsCancellationRequested || session.Now >= began.Now + ReviewLifetime || session.Elapsed - began.Elapsed >= ReviewLifetime)
            {
                return steps.Stopped();
            }
        }
    }

    /// <summary>
    /// A later step of what a person agreed to, always with a new key. The review's age and its confirm token count for the first one only. This one has an age of its own, so
    /// that a step without an answer is only asked about when it is old, as any other call.
    /// </summary>
    /// <param name="sending">The file, when the step is an upload.</param>
    private Checked StepAfter(Checked review, CallRequest request, OperationCall call, Operation? operation = null, Uploading? sending = null) => new()
    {
        Maker = review.Maker,
        Request = request,
        ConfirmToken = null,
        Made = session.Elapsed,
        Until = session.Now + ReviewLifetime,
        Environment = review.Environment,
        EnvironmentKind = review.EnvironmentKind,
        Operation = operation ?? review.Operation,
        Call = call,
        Preview = review.Preview,
        Consent = review.Consent,
        File = sending,
        Upload = sending?.File,
    };

    private CallRequest RequestOf(HostOperation found, OperationCall call)
    {
        using var input = CallRequest.Input(call);
        return CallRequest.Make(session.BaseUrl, found, call, input.RootElement);
    }

    /// <summary>Sends the call, or asks for its answer. Throws a cancellation only when nothing was carried out.</summary>
    private async Task<Outcome> DeliverAsync(Checked review, CancellationToken ct)
    {
        if (ct.IsCancellationRequested && review.MayHaveRun)
        {
            return StoppedAsking(review);
        }
        ct.ThrowIfCancellationRequested();
        if (!review.MayHaveRun && TooOld(review))
        {
            return new Outcome.Stale("The review is too old. Nothing was sent.");
        }
        if (review.MayHaveRun && (session.Now >= review.FirstSent + KeyLifetime || session.Elapsed - review.FirstElapsed >= KeyLifetime))
        {
            return new Outcome.Unknown("It may have been carried out. It wasn't sent again, because the host no longer remembers the first sending and could do it twice.",
                "Look at what it changes before you check it again.");
        }
        try
        {
            if (!await LookAsync(review, ct).ConfigureAwait(false))
            {
                return new Outcome.Stale($"{review.Moved} Nothing was sent.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && review.MayHaveRun)
        {
            return StoppedAsking(review);
        }
        catch (DevToolsException e)
        {
            return new Outcome.Refused(e);
        }
        if (review.FirstSent is null)
        {
            (review.FirstSent, review.FirstElapsed) = (session.Now, session.Elapsed);
        }

        review.NoResult = false;
        var (operation, request) = (review.Operation, review.Request);
        var answer = await SendAsync(() => Agreed(review), review, ct).ConfigureAwait(false);
        if (!review.MayHaveRun && review.Moved is { } moved)
        {
            return new Outcome.Stale($"{moved} The host didn't take the call, and nothing was changed.");
        }
        if (!review.MayHaveRun && NeverSent(answer))
        {
            return new Outcome.Refused(session.Unreachable(answer));
        }
        if (answer is { Unfinished: true, File: { } file } && (answer.Lost != Lost.None || file.Problem is not null))
        {
            return NotSent(review, answer, file);
        }
        if (answer.Lost != Lost.None)
        {
            return Unknown(review, answer.Lost == Lost.Cancelled ? "The waiting was stopped, and not the call." : session.Unreachable(answer).Message);
        }
        if (answer.Succeeded)
        {
            using var json = HostSession.Json(answer);
            if (json is not null && review.File is { } sent)
            {
                return await TakenAsync(review, sent, answer, json.RootElement, ct).ConfigureAwait(false);
            }
            return json is null
                ? Unknown(review, HostSession.NotJson(request.Url).Message)
                : new Outcome.Done(Answers.Read(operation.Name, json.RootElement), answer.Says("Aronia-Repeated") || answer.Says("Aronia-Idempotent-Replay"),
                    RunOf(operation, answer, json.RootElement));
        }
        var problem = HostSession.Problem(answer, request.Method, request.Url, operation.NeedsAdmin);
        review.SignedOut = problem.Failure == Failure.NotSignedIn;
        if (MayHaveRun(operation, answer, request.Url))
        {
            return Unknown(review, problem.Message, problem.Hint);
        }
        // The host looks the key up before it compares the token, so these also tell that an earlier sending has no result.
        var said = (HostStatusException)problem.InnerException!;
        if (review.MayHaveRun && said.Reason == "badConfirmToken")
        {
            review.NoResult = true;
            // The token was good when it was first sent. That sending may still be running, and has no result until it ends.
            return Unknown(review, "The host has no result of it so far.", "Ask again in a while, or look at what it changes before you check it again.");
        }
        if (said.Code == "needs_confirmation" || said.Reason is "approvalStale" or "badConfirmToken")
        {
            return new Outcome.Stale(problem.Message);
        }
        if (!review.MayHaveRun && (said.Status is 401 or 429 or 503) && TooOld(review))
        {
            return new Outcome.Stale($"The review became too old before the host took the call. {problem.Message}");
        }
        // Rights are checked before the key is looked up, so such a refusal says nothing of an earlier sending. A conflict or an invalid value does.
        return review.MayHaveRun && said.Status is not (409 or 422) ? Unknown(review, problem.Message, problem.Hint) : new Outcome.Refused(problem);
    }

    /// <summary>Whether a review no longer holds. The host's time for its token counts too, but never makes a review hold longer than the rule says.</summary>
    private bool TooOld(Checked review) => session.Now >= review.Until || session.Elapsed - review.Made >= ReviewLifetime;

    /// <summary>
    /// The call that a person agreed to. When the review has become too old without a token of the host's, it goes with one that no host gave:
    /// the host looks the key up first and answers with the result, and refuses the token if there is none. So an old review is asked
    /// about, and never carried out for the first time. One that must only be asked about never goes with the host's own token.
    /// </summary>
    private WriteCall Agreed(Checked review) =>
        WriteCall.Agreed(review.Request, review.Key, review.AskOnly ? "arc_too-old" : review.ConfirmToken ?? (TooOld(review) ? "arc_too-old" : null));

    private static Outcome.Unknown StoppedAsking(Checked review) => Unknown(review, "The waiting was stopped before the host was asked again.");

    private static Outcome.Unknown Unknown(Checked review, string why, string? hint = null)
    {
        review.MayHaveRun = true;
        return new Outcome.Unknown($"It may have been carried out. {why}", hint ?? "Ask again: the call is sent with the same key, so that it isn't done twice.");
    }

    /// <summary>
    /// The one place that sends a dry run (no <paramref name="review"/>) or an agreed call, and sends the very same one again: once after a broken
    /// connection, once with a new token after a 401, and up to three times when the host asks it to wait. Throws only when nothing was sent, or nothing was carried out.
    /// </summary>
    private async Task<HostAnswer> SendAsync(Func<WriteCall> make, Checked? review, CancellationToken ct)
    {
        var (resent, renewed, waits) = (false, false, 0);
        var call = make();
        var answer = await session.SendAsync(call, ct).ConfigureAwait(false);
        while (true)
        {
            if (review is not null && !answer.Succeeded && MayHaveRun(review.Operation, answer, call.Url))
            {
                review.MayHaveRun = true;
            }
            try
            {
                if (answer.File is { } file && (file.Problem is not null || (answer.Lost != Lost.None && !answer.Unfinished)))
                {
                    // The file isn't what was reviewed any more, or the host may have all of it, which is asked before it is sent again.
                    review!.File!.Broke = answer.Lost == Lost.Broken;
                    return answer;
                }
                if (answer.Lost == Lost.Broken && !resent)
                {
                    resent = true;
                }
                else if (answer.Status == 401 && !renewed)
                {
                    renewed = true;
                    if (!await session.RenewTokenAsync(answer, ct).ConfigureAwait(false))
                    {
                        return answer;
                    }
                }
                else if (waits < MaxWaits && (answer.Status == 429 || (answer.Status == 503 && answer.Header("Retry-After") is not null)))
                {
                    await session.WaitToRetryAsync(answer, ++waits, ct).ConfigureAwait(false);
                }
                else
                {
                    return answer;
                }
                if (review is { MayHaveRun: false } && TooOld(review))
                {
                    // Too old to send again. What the host refused wasn't carried out.
                    return answer;
                }
                if (review is not null && !await LookAsync(review, ct).ConfigureAwait(false))
                {
                    return answer;
                }
                call = make();
                answer = await session.SendAsync(call, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && review is not { MayHaveRun: false })
            {
                return new HostAnswer { Lost = Lost.Cancelled };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The host refused every sending so far, so nothing was carried out.
                throw;
            }
            catch (Exception)
            {
                // No new token (whatever went wrong with it, its own time limit included), a wait no timer can do, or the workspace was closed:
                // nothing more was sent, so the latest answer stands.
                return answer;
            }
        }
    }

    /// <summary>
    /// Whether there was no connection to send the call on, as while a host restarts. Only a refused connection counts: any other failure may have come after
    /// the host got the call.
    /// </summary>
    internal static bool NeverSent(HostAnswer answer) => answer is
    {
        Lost: Lost.Broken,
        Failure: HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError, InnerException: SocketException { SocketErrorCode: SocketError.ConnectionRefused } },
    };

    /// <summary>Whether a call may have been carried out although this answer isn't its result.</summary>
    private static bool MayHaveRun(Operation operation, HostAnswer answer, Uri url)
    {
        if (answer.Unfinished)
        {
            return false;
        }
        if (answer.Lost != Lost.None)
        {
            return !NeverSent(answer);
        }
        var problem = HostSession.Problem(answer, HttpMethod.Post, url);
        var said = (HostStatusException)problem.InnerException!;
        if (problem.Hint?.Contains("may already have acted outside Aronia", StringComparison.Ordinal) == true)
        {
            // An external operation that failed after it began keeps its own status, and says this in its hint.
            return true;
        }
        if (said.Status is 401 or 429)
        {
            // Refused before the operation began.
            return false;
        }
        if (!said.FromAronia || said.Reason is "concurrentChange" or "idempotencyKeyReused")
        {
            return true;
        }
        if (said.Status >= 500 && (said.Status != 503 || said.Reason == "databaseUnavailable"))
        {
            // The connection to the database may have been lost while it committed. Every other 503 is given before anything is kept.
            return true;
        }
        return operation.Effect == Effect.External && said.Status is not (400 or 403 or 404) && said.Reason is not ("approvalStale" or "badConfirmToken");
    }

    private async Task<HostOperation> FindAsync(OperationCall call, CancellationToken ct)
    {
        var found = await find(call.Operation, ct).ConfigureAwait(false);
        return found.Operation.Blocked is { } why
            ? throw new DevToolsException(Failure.Refused, why) { NeedsAdmin = found.Operation.NeedsAdmin }
            : found;
    }

    private DevToolsException Closed() => Refuse($"The connection to {environment.Name} was closed.");

    private static DevToolsException Refuse(string message) => new(Failure.Refused, message);

    /// <summary>The changeset the input names, or null for the shared draft. Refuses an input that leaves the choice to the host.</summary>
    private static Guid? ChangesetOf(Layer layer, JsonElement input)
    {
        if (layer == Layer.None)
        {
            return null;
        }
        if (input.TryGetProperty("changeset", out var changeset) && changeset.ValueKind != JsonValueKind.Null)
        {
            return JsonValues.GuidOf(input, "changeset") ?? throw CallRequest.Invalid("changeset", "must be a changeset's id");
        }
        return layer == Layer.SharedUnlessNamed || JsonValues.String(input, "target") == "shared"
            ? null
            : throw CallRequest.Invalid("changeset", "is needed, or \"target\": \"shared\" for the shared draft");
    }

    private async Task<Destination> DestinationAsync(Guid? changeset, CancellationToken ct)
    {
        if (changeset is not { } id)
        {
            return new Destination(null, "The shared draft");
        }
        try
        {
            using var json = await session.GetJsonAsync($"{CallRequest.Api}changesets/{id}", ct).ConfigureAwait(false);
            return new Destination(id, ChangesetListing.Name(json.RootElement));
        }
        catch (Exception e) when (e is DevToolsException or InvalidOperationException)
        {
            // The id says where it goes too.
            return new Destination(id, id.ToString());
        }
    }

    private static List<string> NotShown(Operation operation, JsonElement answer)
    {
        var sentences = new List<string>();
        if (SyncPull.Is(operation))
        {
            sentences.Add(JsonValues.String(answer, "step") == "published" ? Pull.PublishesAtOnce : Pull.NotShown);
        }
        if (FetchFiles.Is(operation))
        {
            sentences.AddRange(Fetching.NotShown(answer));
        }
        if (operation.Name == "jobs.run")
        {
            sentences.Add("The dry run only shows that the job can be queued, and not what the job will do.");
        }
        if (answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("warnings", out var warnings) && warnings.ValueKind == JsonValueKind.Array
            && warnings.EnumerateArray().Any(w => JsonValues.String(w, "code") == "notDryRun"))
        {
            sentences.Add("The plan is too large for a dry run, so its steps weren't tried.");
        }
        if (answer.ValueKind == JsonValueKind.Object && (JsonValues.String(answer, "secret") ?? JsonValues.String(answer, "token") ?? JsonValues.String(answer, "link")) is not null)
        {
            sentences.Add("The secret or link in this dry run never works. The real one is shown once, when the call is done.");
        }
        return sentences;
    }

    /// <summary>The run that goes on by itself after a 202: <c>run.id</c> in the answer, or the last part of its address. <c>jobs.run</c> answers 200 with
    /// the job run it queued.</summary>
    private static Guid? RunOf(Operation operation, HostAnswer answer, JsonElement json)
    {
        var job = string.Equals(operation.Name, "jobs.run", StringComparison.Ordinal);
        if (answer.Status != 202 && !job)
        {
            return null;
        }
        try
        {
            if (job)
            {
                return JsonValues.GuidOf(json, "id");
            }
            if (json.ValueKind == JsonValueKind.Object && json.TryGetProperty("run", out var run)
                && (JsonValues.GuidOf(run, "id") ?? JsonValues.GuidOf(json, "run")) is { } id)
            {
                return id;
            }
        }
        catch (InvalidOperationException)
        {
            // Text that isn't valid Unicode, as in Answers.Read: the call was carried out, and that must be said.
        }
        var location = answer.Header("Location")?.Split('/');
        return location is [.., "runs", var last] && Guid.TryParse(last, out var named) ? named : null;
    }
}
