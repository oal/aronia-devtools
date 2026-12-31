# Aronia DevTools: what it is and where it is going

A desktop tool that does in a window much of what the `aronia` CLI does in a terminal, for the person who builds and runs the site. Editors have the admin.

Progress belongs in commits and issues. Take out a step when it is done, after what still holds has moved to the decisions.

## What it must be

- **Fast.** The targets, on a normal developer machine: a first frame within 300 ms, the grid drawn in under 2 ms, and a query over 20,000 entries in under 10 ms.
- **Light.** At most 150 MB of memory at the first frame.
- **Honest.** It says how much is loaded, what a query could not decide yet, and which environment is open. Production is unmistakable.
- **For the keyboard first,** and complete with a mouse.
- **On Linux, macOS and Windows.** Every test runs on all three, and the native program opens there with made-up content. Only on Linux has it been used against a host.

## Decisions

| Decision | Why |
|---|---|
| .NET and Avalonia, published as native AOT | The CLI's sign-in and connection code can be used as it is. |
| Our own grid, drawn by hand | Avalonia's `DataGrid` is deprecated, and `TreeDataGrid` is paid. Drawing only the visible cells makes it fast. |
| A query line over a dense grid, a type sidebar that can be toggled, and a trail of references in the drawer | Chosen from three prototypes, which are on the branch `spike/gui`. |
| It is an HTTP client of the Authoring API and never opens a database | As the CLI (Aronia's ADR 0014): permissions and the audit hold, and a remote host works like a local one. |
| It shares the CLI's credentials, by copying the CLI's own code for them | One sign-in serves both. Two that rotate refresh tokens would sign people out. |
| Signing in asks for admin rights only when the person chooses it | Jobs, handlers and webhooks need the `admin` scope. The CLI shares the sign-in and gets them too, and the window says so first. |
| A type's entries are loaded into memory and queried there, up to 20,000 | It works with released hosts, filters on every field with drafts included, and answers at once. |
| Everything but content has one shape: a list of records, and a detail of facts and sections | One screen draws them all. A new list needs only its reading on the host side. |
| The window's frame is separate from its places, and commands are a list | The palette and the shortcuts come from that list. |
| Any operation has one generated form, and a button on an entry or a job opens that form filled in | A host describes some 130 operations, and modules add their own. An action is a line in a table. |
| Files and processes are left to the project's own `aronia`, run as a process | Its `dev` and plans are large and change with Aronia, and the project's version fits its host. |

With `select` on `entries.find`, a page of 100 entries brings its fields too. Older hosts give the fields of one entry per request, and allow 1,200 a minute.
The rows on screen are read first, and part of the limit is left to the person's other tools.

## What is built

Everything this plan set out to do: reading content and the other places, any operation from a form, the project on this machine, editing in a changeset, and
moving content between environments. Approving needs a passkey, so it opens the host's page. Users, roles, tokens, clients and connections have no places of their own.

Not in the window: `codegen` (`dev` runs it), `mcp`, `skill` and `graphql register`. Editing rich text and components visually belongs to the admin.

## The form

`GET /operations` gives each operation's input as JSON Schema, with its effect and examples. `GET /access` says which ones this person may run.

- **From the schema:** text, numbers, switches, dates, choices, lists of those, and limits. An entry reference is marked there and gets a picker.
- **From the property's name:** `type`, `site`, `locale` and `changeset`, which the schema doesn't mark. They only suggest values.
- **From elsewhere:** a job's input has its schema in `jobs.get`. An operation that takes a file in another way than `uploads.create` is listed, and can't be run.
- **As JSON:** everything else, such as field values, patches, plans and filters. The whole input can be edited so too.

The host checks the input. The form shows each error at its field.

## Rules for writing, from step 3 on

**Nothing is written without a review that the host answered and a person agreed to.** The exceptions are drafts, an upload, whose dry run would send the file
twice, and a reset's seed, which can't be tried before the content is gone, so only its form is checked.

**One door in the code.** `HostSession` has one method that can write. It takes a checked call, which only `Writer` can make, and `Writer` runs only the reviews it made itself. A read may be a POST only when the catalog gives its effect as `read`. The environment that a push comes from is read by `SourceFeed`, whose handler lets nothing but a GET through. `CliRunner` alone starts the CLI, from a
fixed list of commands, and those that write need a review too. A test fails when another file uses `HttpClient`, `HostClient` or `Process`, apart from a
short list for signing in.

**The review** shows the environment, the operation, where it writes, what changes and the warnings.

- Editing the input or changing environment ends it. The input names a changeset or the shared draft where it can, so the host never chooses silently.
- The dry run is asked for in the header and the query. If the answer doesn't say that it was one, the window says that the call may have been carried out.
- Its confirm token, if any, goes with the real call. After ten minutes, or when the content has changed, there is a new dry run and a new question. Without a token
  the host doesn't compare, so only the ten minutes hold.
- What a dry run can't show is said in words: what a job will do, a plan too large to try, and the later pages of a pull or of fetching files, which go on under the same review.
  The host can try the first page of a push, and not the later ones. A plan's dry run does upload its files.

**Plans and the seed (step 4).** The CLI works on a private copy of the plan's folder, made before the check, so what was reviewed is what runs. When the
originals have changed, nothing runs.

- `aronia reset` and `seed` aren't run. A reset is `system.reset` through `Writer`, and then the seed applied as a plan. It isn't
  offered when the seed is sure to be refused afterwards.
- Writing the seed changes files and not a host. `export --into` changes the copy, the review shows the differences, and agreeing moves all the files or none.

**Reading through a changeset** needs `changeset` in `entries.find` and `entries.get`, and `changesets.list` and `changesets.get`. The catalog says so.

- `updatedAt` stays when a changeset's draft is saved, and `lastEdit.at` moves. A refresh compares both.
- For an entry with only a shared draft (`layer: "shared"`) the host gives default values. The window reads the shared draft instead, and says so.
- `entries.find` doesn't show that a changeset deletes an entry. The marks come from `changesets.get`.
- `entries.find` still answers for a published changeset, so its end is learnt from its state.

**Drafts** are saved through `Writer` in an open changeset, never in the shared draft, and name the revision that was read. On this machine nothing is asked:
the first save, or the review of something new, finds or makes the changeset, and a save adds the entry to it. No other call skips the review.
Elsewhere the person agrees once for each changeset, as in the table below, and again after an hour without a save.

- Only Enter, Ctrl+S and the button save. Leaving a field, an entry or a list keeps the text in memory, and the status line counts what isn't saved.
  Leaving the changeset, the host or the window asks.
- The base revision is from when the editor was opened, also after a refresh. When it doesn't count, as after the host's 409, in another changeset or for an added
  entry, the entry is read again. A field is then in conflict when its value is neither what the person saw nor what they wrote, and the person chooses.
- Undo sends what the host's `undo` has for the fields that were saved, as a normal save.
- A changeset can have only a part of an entry: the shared fields or one language. The window shows the shared draft for the rest, and a save adds the part first.
- Only an `open` changeset is edited, since the host drops an approval on a write. `aronia cs use` is read and never written.
- DevTools takes no lease. When someone else has the entry open, it says so, and the button is "Save anyway".
- Rich text is edited as Markdown when that reads back as the same document, and otherwise as JSON. What Markdown would lose is named.
- Publishing always has a review, and on production every review asks for the name, also right after agreeing to a changeset.

**One field in many entries** is one plan of `set` steps in a changeset, with a review everywhere. A step has no base revision, so the entries are read again before every
sending, and nothing is sent when the field has changed in one. An entry where a step would do more than the review shows, such as make a language or bring in half an
entry, is named with the reason and has to be taken out (`Writing/Fields.cs`).

**Files.** An upload's review has the file's name, size, type and SHA-256, and the hash is checked again before the last block goes out. The host answers a repeated key
with the first file, so the answer's hash is compared.

**A lost answer.** Every real call to a host has an idempotency key, made with the review, and so has a CLI command that writes there.
Each step of a call that goes on in steps has a key of its own.
After a broken connection the same call is sent once more. If that fails too, the window says "It may have been carried out" and can ask again with the same key.

**Who is asked, and how:**

| Host | Before a real call |
|---|---|
| Development or test, on this machine | The review. Enter agrees, except when it deletes, pulls, pushes, adopts a database, writes the seed, or is a plan that couldn't be tried. |
| Development, test or staging elsewhere | The review and a click. No key agrees. |
| Production, or a kind the tool doesn't know | The review, and the environment's name typed. |

- The host says its kind, and "on this machine" is a loopback address. `Consents` in Core holds this table, and `Writer` checks the typed name.
- Resets and writing the seed are offered only in the first row, for the project's `local`. Plans, and setting one field in many entries, are offered in all three.
- Outside the first row a plan is applied only in one of the project's environments, and only when the project's CLI is signed in there as the same person as the
  window, and as an agent only when the window is. The window asks the host which of the plan's files it lacks. Sending those has a question of its own, and agreeing to it isn't agreeing to the plan.
- An agent's token follows the same rules, and the window says that it is one. The host decides what is allowed.

**Running the CLI.** The project's own tool comes first (`dotnet aronia`, then its npm package), then `aronia` on the path. The window shows which one. If it is
missing or too old, only these actions are off, with the command that installs it.
- Opening a folder only reads. The tool is the project's code, so the window asks once for each folder before it runs anything there.
- A window that wasn't started from a terminal asks the person's login shell for its PATH and DOTNET_ROOT, once, before the first command or when a tool isn't found.
  Without an answer in 5 seconds it looks in the usual places. The CLI and all it starts get the same PATH, without empty and relative parts.
- Each call names the host's address and whether a person or an agent runs it. Arguments never pass through a shell, and the tool doesn't get this window's token.
  A fix that `doctor` suggests is shown and never run.
- `dev` stops when its input closes, also when the window crashes. It is never killed, since that leaves the host and the container running. An older CLI gets
  SIGTERM on Linux and macOS, and isn't started on Windows.
- The log is kept in memory only.

## Between environments

The window writes only to the environment that is open. The other one in a push is a source, so the red frame and the typed name are always about the target.

**Pushing** goes over HTTP, since the CLI's push has no dry run, question or idempotency key.

- It is refused when both have the same address or database id, or when either is a restored copy, which has the original's id. A source isn't opened while
  `ARONIA_TOKEN` is set, because that would go to both.
- The pages are kept as bytes, and what was reviewed is what is sent. Past 5,000 entries, 32 MB or 200 pages the rest goes on under the same review.
- A page is sent, then the files that the target lacks, then the page again, with a new key. With the old key the host answers from memory that files are missing.
  A file is fetched whole and its hash checked before any of it is sent on.
- Nothing is published before the end. A new push goes on from the target's cursor, which has passed the entries that were left out.
- The host publishes a push only in development, for someone who may publish, and when no rule asks for approval. The review reads those rights.
- An entry that becomes visible to everyone can't be shown: neither the source's page nor the dry run tells.
- The source is open for as long as its review may be run, also after a lost answer. Leaving while something is sent asks first.

**A plan elsewhere.** When the host refuses to publish because that needs approval, the page offers to check again without publishing.

**A restored database** is told of in every place. Pull and Fetch files are listed and say why they are off. Only a production host keeps its jobs, webhooks and email on.

## Not decided

- How the tool is distributed and updated. The repository is public, under MPL-2.0 like Aronia, and has no downloads.
- Whether the copied CLI code should become a package that both use, and whether `aronia devtools` should start the window.
