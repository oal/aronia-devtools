# Aronia DevTools: what it is and where it is going

A desktop tool that does in a window much of what the `aronia` CLI does in a terminal, for the person who builds and runs the site. Editors have the admin.

Progress belongs in commits and issues. Take out a step when it is done, after what still holds has moved to the decisions.

## What it must be

- **Fast.** The targets, on a normal developer machine: a first frame within 300 ms, the grid drawn in under 2 ms, and a query over 20,000 entries in under 10 ms.
- **Light.** At most 150 MB of memory at the first frame.
- **Honest.** It says how much is loaded, what a query could not decide yet, and which environment is open. Production is unmistakable.
- **For the keyboard first,** and complete with a mouse.
- **On Linux, macOS and Windows.** Only Linux has been tried.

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
| Local work comes before editing | A developer does it daily, it is smaller, and a mistake costs a seed. The form can already edit. |
| Files and processes are left to the project's own `aronia`, run as a process | Its `dev` and plans are large and change with Aronia, and the project's version fits its host. |

Listing gives 100 entries a request. With `select` on `entries.find`, a page brings its fields too. Older hosts give the fields of one entry per request, and
allow 1,200 a minute. The rows on screen are read first, and part of the limit is left to the person's other tools.

## The order of work

1. **Content, reading only.** The query line, the grid and the drawer. *Built.*
2. **The other places, reading only.** Changesets, schema, jobs, event handlers, webhooks and redirects. *Built.*
3. **Any operation, from a form.** Approving needs a passkey, so it opens the host's page. Users, roles, tokens, clients and connections have no places of
   their own. *Built.*
4. **The project on this machine,** in two parts.
   First: run it, check its setup, and pull content from another environment. *Built.*
   Then: apply a plan, reset the content to the seed, and write content back into the seed. *Built.* CLI: `seed`, `reset`, `apply`, `export --into`.
5. **Editing content** in a changeset that the window always names: fields in the drawer, new entries, files, and one field for up to 500 entries.
   The design and its parts are in [editing.md](editing.md). Reading content as a changeset has it, saving, and the values that an editor works with are *built*. The
   editors in the drawer aren't.
   CLI: `set`, `create`, `upload`, `locale add`, `cs use`.
6. **Between environments.** Push local changes, fetch files, apply a plan to a remote host, and browse a site's tree.
   CLI: `sync push`, `sync files`, `apply`, `env status`, `env adopt`, `tree`.

Not in the window: `codegen` (`dev` runs it), and `mcp`, `skill` and `graphql register`, which are for agents and scripts. Editing rich text and components
visually belongs to the admin.

## The form

`GET /operations` gives each operation's input as JSON Schema, with its effect and examples. `GET /access` says which ones this person may run.

- **From the schema:** text, numbers, switches, dates, choices, lists of those, and limits. An entry reference is marked there and gets a picker.
- **From the property's name:** `type`, `site`, `locale` and `changeset`, which the schema doesn't mark. They only suggest values.
- **From elsewhere:** a job's input has its schema in `jobs.get`. An operation that takes or gives a file is listed, and can't be run before step 5.
- **As JSON:** everything else, such as field values, patches, plans and filters. The whole input can be edited so too.

The host checks the input. The form shows each error at its field.

## Rules for writing, from step 3 on

**Nothing is written without a review that the host answered and a person agreed to.** The exceptions are drafts, an upload, whose dry run would send the file
twice, and a reset's seed, which can't be tried before the content is gone, so only its form is checked.

**One door in the code.** `HostSession` gets one method that can write. It takes a checked call, which only the class `Writer` can make, from a dry run, and
`Writer` runs only the reviews it made itself. A read may be a POST only when the catalog gives its effect as `read`. `CliRunner` alone starts the CLI, from a
fixed list of commands, and those that write need a review too. A test fails when another file uses `HttpClient`, `HostClient` or `Process`, apart from a
short list for signing in. No argument, link or file makes the tool write.

**The review** shows the environment, the operation, where it writes, what changes and the warnings.

- Editing the input or changing environment ends it. The input names a changeset or the shared draft where it can, so the host never chooses silently.
- The dry run is asked for in the header and the query. If the answer doesn't say that it was one, the window says that the call may have been carried out.
- Its confirm token, if any, goes with the real call. After ten minutes, or when the content has changed, there is a new dry run and a new question. Without a token
  the host doesn't compare, so only the ten minutes hold.
- What a dry run can't show is said in words: what a job will do, a plan too large to try, the later pages of a pull, which go on under the same review with a key for each step.
  A step answered over ten minutes late is the last. `sync push` has no dry run, so its review lists the changes to send. A plan's dry run does upload its files.

**Plans and the seed (step 4).** The CLI works on a private copy of the plan's folder, made before the check and kept until the review ends. So what was
reviewed is what runs. When the originals have changed, nothing runs.

- `aronia reset` and `seed` aren't run. A reset is `system.reset` through `Writer`, and then the seed applied as a plan. It isn't
  offered when the seed is sure to be refused afterwards: it names entries that it doesn't make, an agent's seed publishes, or the CLI is signed in as someone else.
- Writing the seed changes files and not a host. `export --into` changes the copy, the review shows the differences, and agreeing moves all the files or none.

**Reading through a changeset** needs `changeset` in `entries.find` and `entries.get`, and `changesets.list` and `changesets.get`. The catalog says so.

- `updatedAt` stays when a changeset's draft is saved, and `lastEdit.at` moves. A refresh compares both.
- The host gives default values for an entry with only a shared draft (`layer: "shared"`). The window reads the shared draft instead, and says so.
- `entries.find` doesn't show that a changeset deletes an entry. The marks come from `changesets.get`.
- `entries.find` still answers for a published changeset, so its end is learnt from its state.

**Drafts (step 5)** are saved through `Writer` in an open changeset, never in the shared draft, and name the revision that was read. On this machine nothing is asked.
A save there may also make the changeset and add the entry to it. No other call skips the review.
Elsewhere the person agrees once for each changeset, as in the table below, and again after an hour without a save. A conflict shows both values. Publishing always has a review.
One field in many entries is one plan with a review everywhere. The entries are read again before every sending, and nothing is sent when the field has changed in one of them.

**A lost answer.** Every real call to a host has an idempotency key, made with the review, and so has a CLI command that writes there.
After a broken connection the same call is sent once more. If that fails too, the window says "It may have been carried out" and offers to ask again with the
same key, never a new one.

**Who is asked, and how:**

| Host | Before a real call |
|---|---|
| Development or test, on this machine | The review. Enter agrees, except when it deletes, pulls, writes the seed, or is a plan that couldn't be tried. |
| Development, test or staging elsewhere | The review and a click. No key agrees. |
| Production, or a kind the tool doesn't know | The review, and the environment's name typed. |

- The host says its kind, and "on this machine" is a loopback address. `Consents` in Core holds this table, and `Writer` checks the typed name.
- Plans, resets and writing the seed are offered only in the first row, for the project's `local`. Setting one field in many entries is offered in all three.
- An agent's token follows the same rules, and the window says that it is one.
- The host decides what is allowed. The tool holds no content rule of its own.

**Running the CLI.** The project's own tool comes first (`dotnet aronia`, then its npm package), then `aronia` on the path. The window shows which one. If it is
missing or too old, only these actions are off, with the command that installs it.
- Opening a folder only reads. The tool is the project's code, so the window asks once for each folder before it runs anything there.
- Each call names the host's address and whether a person or an agent runs it. Arguments never pass through a shell. The tool doesn't get a token that this window was started with. A fix that `doctor` suggests is shown and never run.
- `dev` stops when its input closes, so it also stops when the window crashes. It is never killed, since that leaves the host and the container running. An older
  CLI gets SIGTERM on Linux and macOS, and isn't started on Windows. A `dev` started elsewhere is left alone.
- The log is kept in memory only.

## Not decided

- Whether the repository is public, its licence, and how the tool is distributed and updated.
- Whether the copied CLI code should become a package that both use, and whether `aronia devtools` should start the window.
