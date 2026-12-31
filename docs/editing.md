# Step 5: editing content

Paths are in Aronia at `origin/main` (558b44d68). `E/` is `src/Aronia.Core/Operations/Entries/`, `C/` is `src/Aronia.Core/Operations/Changesets/`.

This file goes when step 5 is done, after what still holds has moved to [plan.md](plan.md).

## Agreed with the maintainer

1. On hosts elsewhere a person agrees once per changeset, and saves then go without a question (section 7).
2. The drawer never writes to the shared draft. It must be **super simple and never annoying**, so on this machine nothing is asked (section 1).
3. One field may be set in many entries on staging and production, with the consent of the plan's table. That plan holds only `set` steps.
4. An upload is reviewed without a dry run, since that would send the file twice.

## Decisions

### 1. The changeset

- **The header names it everywhere**, beside the environment. It says "No changeset" before there is one, and nothing about editing until package 2. Save buttons and reviews repeat the name.
- **What is shown is what is written to.** The grid and the drawer read through the changeset. A revision belongs to the view it was read in, and the host refuses one from another view (`E/UpdateEntryHandler.cs:801-807`).
- **On this machine (development or test, loopback) nothing is asked.** A person starts typing. The first save uses their last changeset on this host while it is open, and
  otherwise their own open "DevTools edits", also one from another window. Without that it makes one in the same action, without a review. After it is published or closed the
  next save does the same. A lost answer never makes two.
- **Elsewhere** the first try to edit opens the card, with the last changeset preselected. A new one is made there, and agreeing to the card is the only question.
- **Choosing another:** Ctrl+E or the header. The card lists open changesets, one's own first.
- **`aronia cs use` is read and never written** (`src/Aronia.Cli/Host/Credentials.cs:250`). It is preselected when DevTools has no last choice for the host. Writing it would redirect a script in a terminal. The window never starts in editing, but it says which changeset the next save would use.
- **Entries with only a shared draft** show default values in a changeset, although a save would start from the shared draft (`E/BaseRevisions.cs:74-81`). `entries.find` marks them `layer: "shared"` (`E/FindEntries.cs:235`). On this machine the first save adds the entry (`changesets.addEntry`) by itself. Elsewhere **Add to changeset** does it with one click. Before typing starts, the drawer reads the shared draft's values, so that nobody edits over default values.
- **A changeset can have a part of an entry:** the shared fields without a language, or the reverse. For a part that isn't there and isn't published, the host shows default values, or what was
  last published. `changesets.get` lists the parts, so an unpublished entry is checked against that. The shared draft's values are shown for what is missing, and a save adds the part first.
- **Only `open` changesets are edited.** The host also takes writes in review and approved (`C/ChangesetRules.cs:28`), and then drops the approval (`C/ReviewOperations.cs:553-564`).
- **When it closes meanwhile:** the state is read when the window gets focus, and before a save if it is over 30 seconds old. The host's `changesetNotOpen` says the same. Editing stops, the header says why, and the text stays. In another changeset, a text whose old value differs there becomes a conflict.

### 2. Drafts

- **Losing focus saves nothing.** Enter saves a one-line field. Ctrl+S saves all changed fields of the entry in one call. Escape closes the editor and keeps the text as "Not saved".
- **Only `entries.update` is saved without a question**, always with language, changeset and base revision.
- **The base revision is from when the editor was opened**, also after a refresh. The host merges a save unless one of its fields changed since, and then refuses all of it (`E/UpdateEntryHandler.cs:797-827`). It doesn't protect against changes to different fields that disagree in meaning.
- **Undo:** Ctrl+Z in the text. After a save, one Undo per entry, which sends the values in the host's `undo` as a normal save. Only values of fields that were saved are taken
  from it. There is no Undo when somebody saved the entry again before it was read.
- **Unsaved text** is kept in memory per host, entry and language, and never on disk. Leaving the changeset, the environment or the window lists it, with Save, Discard and Stay.
- **An entry that no longer fits the query** after a save stays in the drawer until the person goes on, and the drawer says so.
- **Unreachable host:** the text stays. After a lost answer, the same call goes once more, then "It may have been saved" and Ask again with the same key. New text for that entry waits until this is settled.
  A refused connection, as while the host restarts, means that nothing was sent, so the person just saves again.
  A save that the host has no result of after ten minutes counts as not saved. A changeset or an added entry is then asked for again, since none of the text was sent. After 23 hours the host has forgotten the key, and the window says that it can't tell.
- **Leases** (who has a form open) are shown. DevTools takes none, since they must be renewed every 30 seconds. If someone else has the entry open, the button says "Save anyway". One's own admin tab counts as the same holder (`E/EditLeases.cs:187`), so the window says "You have it open in the admin". Where the host blocks (`draftLeased`), the text stays.

### 3. Conflicts

- After the host's 409 the window reads the entry again. The value shown and the new base revision come from that one answer.
- Each field shows **When you opened it**, **Now** and **Yours**, with **Keep theirs**, **Use mine** and **Edit mine**. None is preselected. Other fields wait and go with the next save.
- If the field changes again, there is a new conflict.
- **One rule covers every case where the revision doesn't count:** the first save from the normal view, a shared draft that was added, the next changeset after a published one, and the
  host's 409. The entry is read again in the changeset. A field is in conflict when its value there is neither what the person saw nor what they wrote. Otherwise the
  save goes on with the new revision. So a field that was changed and changed back is no conflict, and neither is a reference whose title changed.

### 4. Fields

| Kind | Editor |
|---|---|
| Text, slug, number, decimal, boolean, enum, date, time, instant, lists of them | The form's controls |
| Rich text | Markdown if it reads back as the same document, otherwise JSON, with the reason |
| `json`, `object(s)`, `component(s)`, `link`, `geo` | JSON of the whole field |
| `ref`, `refs`, `asset` | The entry picker, limited to the field's types |
| `blob` | Its name, size and type, with Replace file |
| Computed, retired, `url`, place, visibility, end time, text over 200,000 characters | Read-only |

- Markdown leaves out underline, heading ids and table alignment (`src/Aronia.Core/Content/MarkdownWriter.cs:34-37`). The CLI has the same check (`src/Aronia.Cli/Plans/PlanValueMapper.cs:1264`).
- Emptying a text gives `""`. **Set to null** is a separate choice.
- A field that isn't localized says "all 3 languages". The host creates a missing language on a write (`E/EntryOperations.cs:103`), so the window refuses that and offers **Add language**.

### 5. New entries, languages and files

- **New entry** and **Add language** open the present forms, reviewed as today. `fields` gets the type's own editors.
- **Upload** takes one file, and its review is the file's name, size, type and SHA-256. A file that the host has isn't sent. The hash is checked again before the last block and the
  end of the body go out, and the host keeps nothing of a body without its end. An idempotency key doesn't help: the host answers a repeated one with the first file, whatever is sent
  now. So the answer's hash is compared, and Ask again asks for the file before it sends. A picture with a location is kept without it, and the host finds it by both hashes.
- **Replace file** uploads for a field. The new file is then a text like any other. The file that is there already keeps its name and focal point. `uploads.file` and other operations that give a file have "Save as".

### 6. One field in many entries

- **Selection** is what the grid has, plus Ctrl+Space for one row. Ctrl+click still follows a reference. A new query clears it. Above 500 the button says why it is off.
- **Kinds:** plain values, lists of them, references and null. No Markdown or JSON (`ManyEntries.WhyNot`).
- **The check** reads the entries again and builds one `plans.apply` with `publish: false`, the changeset and a `set` step per entry. Entries that have the value already are left out. Then comes the dry run.
- Up to 500 steps are one transaction (`src/Aronia.Core/Plans/PlanRuns.cs`). A host with a lower limit refuses the dry run, and the window never splits the plan.
- **On this machine without a changeset** the plan makes "DevTools edits" itself, in the same transaction. So nothing is written before the review, and the review says that the call makes it.
- **The review** counts entries by old value and lists each with both values. It names entries changed since the list was read, open leases, and the host's warnings and refusals by title.
- **Changes after the review:** a `set` step has no base revision. So all chosen entries are read again before every sending, also after a wait, a broken connection or Ask again. If the field changed in one,
  nothing is sent, and a call that may have arrived is only asked about. A short gap remains, which change A closes.
- **An entry that can't be part** is named with the reason, and nothing can be run until the person takes it out. The host names one refused entry at a time.

| The changeset has | What happens |
|---|---|
| The part with the field, or the entry is published | The value there is shown and written over |
| Nothing of an unpublished entry without languages | The shared draft comes along whole. The review says so, and any change to that draft ends the review |
| Only the other part of an unpublished entry | The same, for the missing part |
| Nothing of an unpublished entry with languages | Taken out: a step would bring in only one part of it. Add it first |
| A shared draft for which the new value is what an empty field has | Taken out: the host would leave it out without a word |
| No such language, or a site without it | Taken out. A step would make the language |
| No changeset yet, and the shared draft has another value than what is published | Taken out: the host would start from what is published |

A field that all languages share is written once, and the review says "All languages". Without a changeset it is enough that one language is published.
An entry without a title in the list's language is called by its title in another one, or else by its id.

### 7. Saving without a question

**Without any question this would not be right for production and other remote hosts.** Webhooks can send a draft out on `entry.draftSaved` (`docs/spec/10-platform.md:270`). A colleague who publishes the changeset publishes your edit too. Where four-eyes is on, writing makes you an author who can't approve (`docs/spec/09-security.md:1025`).

**So** choosing the changeset is the agreement, by the plan's own table: nothing on this machine, a click elsewhere, the typed name on production. It ends with the changeset, the environment or the sign-in, and on remote hosts after an hour without a save. `Writer` enforces it. Saves inside it aren't asked about.
There is one agreement at a time, so choosing another changeset ends the first. After it has ended, a save without an answer can still be asked about, and is never carried out for the first time. Asking doesn't bring the agreement back.

`Writer.CallAsync` is the only way past the dry run. It makes `entries.update`, and on this machine also `changesets.create` and `changesets.addEntry`. If the host's catalog says that one of
them does more than write, it is refused. Elsewhere those two are reviewed like any other operation.

### 8. Older hosts

The catalog decides, never a version number. Editing needs `changeset` and `baseRevision` in `entries.update`. Bulk edit needs `plans.apply`, and files need `uploads.create`. What is missing is off, with one sentence.

## Changes in Aronia, none needed to ship

- **A.** `baseRevision` on a plan's `set` step.
- **B.** A way for `entries.update` to refuse an approved changeset. Until then, a save can drop an approval given in the last 30 seconds.

## Contract in Core

```csharp
// Built in package 1: `changeset` on OpenAsync, GetAsync and ReferencesAsync, NoChangesetsAsync, ChangesetsAsync, ChangesetAsync,
// ChangesetChoice, ITable.FromSharedDraft, EntryDetail.FromSharedDraft and DevToolsException.ChangesetGone.
// Built in package 2: Editing.cs, EditAsync, SaveAsync, AskAgainAsync and EntryDetail.Reading, which holds the revision, the changeset, the language and the values.
// EntryDetail: + Leases, ReadOnly (why)
// DetailField: + Raw (JSON), Markdown.  FieldInfo: + Editor, Targets, ReadOnly.  InputKind: + File
abstract class EntryReading;                                        // made only by the host side, follows the EntryDetail
abstract class EditTarget { ChangesetChoice? Changeset; }           // made only by Writer. Null on this machine until a save has found or made one
record FieldEdit(string Key, string Json);
record DraftSave(EntryDetail Read, IReadOnlyList<FieldEdit> Edits); // Read has language and revision
abstract class PendingSave;                                         // keeps its key
abstract record SaveOutcome; // Saved(Entry?, Undo?, Notes), Conflict(Keys, Now), Closed(Message), Refused(Problem), Unknown(Save, Message)

// IWorkspace, each with a CancellationToken
Task<EditTarget> EditAsync(Guid? changeset, string? typedName);     // null only on this machine
Task<SaveOutcome> SaveAsync(EditTarget target, DraftSave save);
Task<SaveOutcome> AskAgainAsync(PendingSave save);
Task<Review> CheckFieldAsync(EditTarget target, ITable table, IReadOnlyList<Guid> entries, FieldEdit edit); // Built. Run by RunAsync
// Review: + TakeOut (entries).  Destination: + Makes.  ManyEntries: Most, WhyNot(field), WhyNot(count)
Task<Review> CheckUploadAsync(string file); // Built. Run by RunAsync, which throws a cancellation only when the host has nothing
Task<FileAnswer> FileAsync(OperationCall call), SaveFileAsync(OperationCall call, string path, bool replace);
```

Raw values are kept only for the entry in the drawer, so the table's memory doesn't grow.

## Packages

| # | What | Files | Tests | Needs | Who |
|---|---|---|---|---|---|
| 1 | **Read content as a changeset has it.** *Built* | `Workspace`, `EntryTable`, `MainWindow`, new `ChangesetReading`, `Changesets` | `layer: "shared"`, a late answer after a switch | | Opus |
| 2 | **Saving**, conflicts, lost answers. *Built* | new `Editing`, `Saving`, `DemoSaves`, `Writer` | Attacks 1 to 8 | 1 | Opus |
| 3 | **Field values:** schema, raw JSON, Markdown. *Built* | `Workspace`, new `FieldValues`, `copy-cli.sh` | Each kind there and back | 1 | Savant |
| 4 | **Editing in the drawer.** *Built* | `EntryPane`, `Drawer`, new `Editing/` | UI checks, pictures, `--bench` | 2, 3 | Opus |
| 5 | **New entry and language** | `Form`, `FormView` | Errors at `/fields/x` | 3 | Savant |
| 6 | **Files.** *Built* | `Uploads`, new `Files/`, `HostSession`, `DemoUploads` | A changed file, 100 MB unbuffered | 2, 5 | Opus |
| 7 | **One field in many entries.** *Host side built* | `GridView`, new `BulkPane`, `Fields`, `FieldPage`, `DemoFields` | 0, 500 and 501 entries | 2, 3 | Opus |

Order: 1, then 2 and 3, then 4, 5 and 7, then 6. Each package updates the demo and `docs/plan.md`. Someone else reviews 2, 6 and 7.

What package 1 leaves for the others:

- `Changesets.Check` reads the state again. A save calls it first when the state is over 30 seconds old.
- An entry with `FromSharedDraft` has the shared draft's revision. It is never a base revision in the changeset, so the entry is added first.
- `EntryDetail` in a changeset offers no Publish. Its other buttons name the changeset, and a shared draft has no Update.

What package 2 leaves for package 7:

- `DraftSave.Read` is the `EntryDetail` from when the editor opened. After a save it is `Saved.Entry`, and after a conflict it is `Conflict.Now`.
- Look at `EditTarget.Changeset` after each save. When it is another one, the window switches to it.
- `Closed` opens the card. The text stays after every outcome but `Saved`.
- In the demo the first save of the articles in rows 4, 14 and so on is a conflict, and in rows 7, 17 and so on its answer is lost. A check turns that off with `DemoSaves.Surprises`.
  In rows 4, 14 and so on somebody else also has the entry open.

What package 4 leaves for 5 and 7:

- `FieldText` is what a person has written in one field: its text, and `TryRead`, which gives the JSON for the call or the reason why it can't be read. It has no controls and knows no entry.
- `FieldEditor` is the control over a `FieldText`, one for every kind. `EditorHelp` gives it the overlays and the entry picker, and says whether Enter saves, which languages the
  value goes to, and whether the notes on a Markdown text show under it. Give a new entry's fields an empty base value, and put what `TryRead` gives into `fields`.
- `Editing.MayAsync` makes sure that there is a changeset to write in, and opens `AgreeCard` only when somebody has to agree. A bulk edit has a review of its own, so on
  production the name would be typed twice. Package 7 should ask for the changeset alone.
- After a write, `ITable.Saved(EntryDetail)` puts one row right. After a bulk edit, refresh the table instead, since each entry would be read once more.
- A bulk edit must leave out, or ask about, entries with text in `Editing`, since that text began from the value before.
- A click on a field counts from press to release, because a `Tap` acts on the press.
- `Add language` in the drawer opens the operation's form. Package 5 can put its own there.
- A key takes about 0.2 s in a text of 100,000 characters. Avalonia's text box lays out the whole text for each key.

What package 7's host side leaves for its window:

- Call `EditAsync` first, as for a save. `ManyEntries.WhyNot` says why the button is off.
- `NothingToDo` turns the run off. Offer to take out the entries in `TakeOut`, and check again. The section `takeOut` has the reasons, `from` the old values and `entries` each entry.
- `ReviewView` must draw `Destination.Makes`. Today it says "In the shared draft" for it.
- After `Done`, look at `EditTarget.Changeset`, as after a save, and refresh the list. After `Stale`, check again.
- Saves wait while the plan is sent. After an answer that was lost while the plan makes the changeset, they are refused for up to ten minutes, so offer Ask again.
- 500 entries can be 1,000 reads for each check and run, and a host allows 1,200 a minute. So it can take a minute, and needs a Stop.
- In the demo the articles in rows 9, 109 and so on are refused, those in rows 14, 114 and so on change before the first run, and the answer about those in rows 27, 127 and so on is lost once.
  `DemoSaves.Surprises` turns that off. `RefuseEntry`, `Colleague` and `LoseNext` do it on purpose.

## What the review must try

1. A target from another workspace, a closed environment, another sign-in, or after the hour. A wrong typed name.
2. Another operation through `SaveAsync`, or an `undo` that names another operation or entry.
3. A refresh while an editor is open: the base revision must stay.
4. A switch of changeset, language or entry while a save or read is on its way.
5. The changeset published, approved or abandoned between typing and saving.
6. A lost answer, then new text, then Ask again, on a host that did save and one that didn't.
7. Two windows, or a window and the admin, on the same field and on different fields.
8. A field key such as `a.b`, which the host reads as a path. A JSON property given twice, half a surrogate pair, large numbers, 16 MB.
9. Rich text that Markdown can't say. Opening and saving it unchanged must send nothing.
10. A language the entry lacks, and a field shared by all languages.
11. A bulk edit with one deleted, locked or forbidden entry: none may be written. A change after the review.
12. Changesets with equal, very long or multi-line titles.
13. A file that changes, disappears, or is a link or a device.
14. Closing with unsaved text while the host is away. None of it in logs, settings or on disk.
15. The frame, grid and memory targets with 20,000 rows and 500 selected.
