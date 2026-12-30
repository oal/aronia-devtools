# Aronia DevTools: what it is and where it is going

A desktop tool that does in a window much of what the `aronia` CLI does in a terminal, for the person who builds and runs the site. Editors have the admin.

This page holds the goal, the decisions and the order of work. How the code works belongs in the code and in [AGENTS.md](../AGENTS.md), and progress in commits
and issues. Take out a step when it is done, after what still holds has moved to the decisions.

## What it must be

- **Fast.** The targets, on a normal developer machine: a first frame within 300 ms, the grid drawn in under 2 ms, and a query over 20,000 entries in under 10 ms.
- **Light.** At most 150 MB of memory at the first frame. It takes about 100 MB there, and 210 MB after scrolling through 100,000 entries.
- **Honest.** It says how much is loaded, what a query could not decide yet, and which environment is open. Production is unmistakable.
- **For the keyboard first,** and complete with a mouse.
- **On Linux, macOS and Windows.** Only Linux has been tried.

## Decisions

| Decision | Why |
|---|---|
| .NET and Avalonia, published as native AOT | The CLI's sign-in and connection code can be used as it is. Blood was too young: pre-alpha, with TLS that nobody has audited. |
| Our own grid, drawn by hand | Avalonia's `DataGrid` is deprecated, and `TreeDataGrid` is paid. Drawing only the visible cells makes it fast. |
| A query line over a dense grid, a type sidebar that can be toggled, and a trail of references in the drawer | Chosen from three prototypes, which are on the branch `spike/gui`. |
| It is an HTTP client of the Authoring API and never opens a database | As the CLI (Aronia's ADR 0014): permissions and the audit hold, and a remote host works like a local one. |
| It shares the CLI's credentials, by copying the CLI's own code for them | One sign-in serves both. Two implementations of rotating refresh tokens would sign people out. |
| Signing in asks for admin rights only when the person chooses it | Jobs, handlers and webhooks need the `admin` scope. The CLI shares the sign-in, so it gets the same rights, and the window says so before the browser opens. |
| A type's entries are loaded into memory and queried there, up to 20,000 | It works with released hosts, filters on every field with drafts included, and answers at once. |
| Everything but content has one shape: a list of records, and a detail of facts and sections | One screen draws them all. A new list needs only its reading on the host side. |
| The window's frame is separate from its places, and commands are a list | Content is the first of several places. The palette and the shortcuts come from that list. |
| Any operation has one generated form, and a button on an entry or a job opens that form filled in | A host describes some 130 operations, and modules add their own. A new action is a line in a table. |
| Local work comes before editing | A developer does it daily, it is smaller, and a mistake costs a seed. The form can already edit, and editors have the admin. |
| Files and processes are left to the project's own `aronia`, run as a process with JSON output | Its `dev` and plans are over 10,000 lines that change with Aronia, and the project's version fits its host. The rest goes over HTTP. |

Listing gives 100 entries a request. With `select` on `entries.find`, a page brings its fields too, so 20,000 entries take about 200 requests. Older hosts give the
fields of one entry per request, and allow a person 1,200 requests a minute: 400 entries take about two seconds, and 5,000 take minutes. The rows on screen are read
first, and part of the limit is left to the person's other tools. Filtering in the database (`entries.query` in Aronia) comes only when a real site outgrows this.

## The order of work

1. **Content, reading only.** Environments, the query line, the grid, the drawer with fields, JSON, references and history. *Built, and being tried out.*
   CLI: `find`, `get`, `refs`, `history`, `types`, `env`, `login`.
2. **The other places, reading only.** Changesets with their diffs, schema status and plans, jobs and their runs, event handlers, webhooks and deliveries, redirects. *Built.*
   CLI: `cs ls`, `cs show`, `cs diff`, `schema status`, `schema plan`, `jobs`, `handlers`, `webhooks`, `redirects`.
3. **Any operation, from a form.** The one way to write, the review, the form, and buttons that open it filled in. Also open an entry by its address or by words
   in its text, which the form's entry picker needs. Approving needs a passkey, so it opens the host's page.
   CLI: `ops`, `op`, `search`, `publish`, `unpublish`, `move`, `duplicate`, `delete`, `restore`, `restore-version`, `discard`, the rest of `cs`, `jobs run`,
   `schema apply`, and `users`, `roles`, `token`, `clients` and `connections` without places of their own.
4. **The project on this machine.** Open its folder, start and stop it with its log, check its setup, seed or reset it, pull content from another environment,
   apply a plan, and write entries back into the seed.
   CLI: `dev`, `doctor`, `seed`, `reset`, `sync pull`, `apply`, `export`.
5. **Editing content** in a changeset that the window always names. First plain fields in the drawer, with Markdown and JSON as text, then new entries and files,
   then one field for up to 500 selected entries, as one plan so that all or none are written.
   CLI: `set`, `create`, `upload`, `locale add`, `cs use`.
6. **Between environments.** Push local changes, fetch files, apply a plan to a remote host, and browse a site's tree.
   CLI: `sync push`, `sync files`, `apply`, `env status`, `env adopt`, `tree`.

Not in the window: `codegen` (`dev` runs it), and `mcp`, `skill` and `graphql register`, which are for agents and scripts. Editing rich text and components
visually belongs to the admin.

## The form

`GET /operations` gives each operation's input as JSON Schema, with its effect and examples. `GET /access` says which ones this person may run.

- **From the schema:** text, numbers, switches, dates, choices, lists of those, and limits. An entry reference is marked there and gets a picker.
- **From the property's name:** `type`, `site`, `locale` and `changeset`, which the schema doesn't mark. They only suggest values.
- **From elsewhere:** a job's input has its schema in `jobs.get`, and a file comes from the disk.
- **As JSON:** everything else, such as field values, patches, plans and filters. The whole input can be edited so too.

The host checks the input, and the form shows each error at its field.

## Rules for writing, from step 3 on

Until step 3, the content client only sends GET. Then the rule is: **nothing is written without a review that the host answered and a person agreed to.** Drafts in step 5 are the one exception.

**One door in the code.** `HostSession` gets one method that can write. It takes a checked call, which only the class `Writer` can make, from a dry run. A read
may be a POST only when the catalog gives its effect as `read`. `CliRunner` alone starts the CLI, from a fixed list of commands, and those that write go through
the same review. A test fails when another file uses `HttpClient`, `HostClient` or `Process`, apart from a short list that signing in needs. No argument, link or
file makes the tool write.

**The review** shows the environment, the operation, where it writes, what changes and the warnings.

- Editing the input or changing environment ends it. The input names a changeset or the shared draft where it can, so the host never chooses silently.
- The dry run is asked for in the header and the query, and the answer must say that it was one. If not, it may have been carried out, and the window says so.
- Its confirm token, if any, goes with the real call. After ten minutes, or when the content has changed, there is a new dry run and a new question.
- What a dry run can't show is said in words: what a job will do, a plan too large to try, the later pages of a pull. `sync push` has none, so its review
  lists the changes to send. A plan's dry run does upload its files.

**Drafts (step 5)** are saved through `Writer` without a question, by a short list of operations. Each names an open changeset and the revision that was read. A
conflict shows both values, and the person chooses. Publishing always has a review.

**A lost answer.** Every real call has an idempotency key, made with the review, except the few CLI commands that take none and are safe to run again.
After a broken connection the same call is sent once more with that key. If that fails too, the window says "It may have been carried out" and offers to ask again
with the same key, never a new one.

**Who is asked, and how:**

| Host | Before a real call |
|---|---|
| Development or test, on this machine | The review. Enter agrees, except when it deletes. |
| Development, test or staging elsewhere | The review and a click. No key agrees. |
| Production, or a kind the tool doesn't know | The review, and the environment's name typed. |

- The host says its kind, and "on this machine" is a loopback address. A name in `aronia.json` decides nothing.
- `seed` and `reset` are offered only in the first row.
- An agent's token follows the same rules, and the window says that it is one.
- The host decides what is allowed. The tool holds no content rule of its own.

**Running the CLI.** The project's own tool comes first (`dotnet aronia`, then its npm package), then `aronia` on the path. The window shows which one and its
version. If it is missing or too old, only these actions are off, with the command that installs it. Opening a folder runs nothing, since the tool is
the project's code. Each call names the host's address and whether a person or an agent runs it. The window stops the `dev` it started and
waits for its cleanup. One started elsewhere is left alone.

## Not decided

- Whether the repository is public, its licence, and how the tool is distributed and updated.
- Whether the copied CLI code should become a package that both use, and whether `aronia devtools` should start the window.
- How `dev` is stopped on Windows, and when the window crashes. A CLI that stops when its input closes would solve both.
