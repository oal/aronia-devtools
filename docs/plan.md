# Aronia DevTools: what it is and where it is going

A desktop tool for developers that does in a window much of what the `aronia` CLI does in a terminal. Editors have the admin. This is for the person who
builds and runs the site.

This page holds the goal, the decisions and the order of work. How the code works belongs in the code and in [AGENTS.md](../AGENTS.md), and progress in commits
and issues. Take out a step when it is done, after what still holds has moved to the decisions.

## What it must be

- **Fast.** The targets, on a normal developer machine: a first frame within 300 ms, the grid drawn in under 2 ms, and a query over 20,000 entries in under 10 ms.
- **Light.** At most 150 MB of memory at the first frame. It takes about 100 MB there, and about 210 MB after 600 frames of scrolling through 100,000 entries.
- **Honest.** It says how much is loaded, what a query could not decide yet, and which environment is open. Production is unmistakable.
- **For the keyboard first,** and complete with a mouse.
- **On Linux, macOS and Windows.** Only Linux has been tried so far.

## Decisions

| Decision | Why |
|---|---|
| .NET and Avalonia, published as native AOT | The CLI's sign-in and connection code can be used as it is. Blood was considered, and was too young: pre-alpha, with TLS that nobody has audited. |
| Our own grid, drawn by hand | Avalonia's `DataGrid` is deprecated and `TreeDataGrid` is paid. Drawing only the visible cells is also what makes it fast. |
| A query line over a dense grid, a type sidebar that can be toggled, and a trail of followed references in the entry drawer | Chosen from three prototypes, which are on the branch `spike/gui`. |
| It is an HTTP client of the Authoring API and never opens a database | As for the CLI (Aronia's ADR 0014): permissions and the audit hold, and a remote host works like a local one. |
| It shares the CLI's credentials, by copying the CLI's own code for them | One sign-in serves both. Two implementations of rotating refresh tokens would sign people out. |
| A type's entries are loaded into memory and queried there, up to 20,000 | It works with hosts as they are released today, filters on every field with drafts included, and answers at once. The sites it was planned on have hundreds of entries. |
| Everything but content has one shape: a list of records, and a detail of facts and sections | One screen draws changesets, the schema, jobs, handlers, webhooks and redirects. A new list needs only its reading on the host side. |
| The window's frame is separate from its places, and commands are a list | Content is the first of several places. The palette, the shortcuts and later the CLI's verbs all come from that list. |

Listing gives 100 entries a request. On a host with `entries.find` and `select`, a page brings its fields too, so 20,000 entries take about 200 requests. Older
hosts give the fields of one entry per request, and a host allows a person 1,200 requests a minute across everything they use: a type of 400 entries is read in
about two seconds, and one of 5,000 takes minutes. The rows on screen are read first, and reading leaves part of the limit to the person's other tools. The two
changes in Aronia:

- `entries.find` with `select`, so a page of 100 brings its fields along. It is in Aronia, and DevTools uses it when the host has it, keeping the entry-by-entry way for older hosts.
- `entries.query`: filter and sort by any field in the database, drafts included, with a limit on its cost. Only when a real site outgrows the first.

## The order of work

1. **Content, reading only.** Environments, the query line, the grid, the drawer with fields, JSON, references and history. *Built, and being tried out.*
   CLI: `find`, `get`, `refs`, `history`, `types`, `env`, `login`.
2. **The other places, reading only.** Changesets with their diffs, schema status and plans, jobs and their runs, event handlers, webhooks and deliveries, redirects.
   CLI: `cs ls`, `cs show`, `cs diff`, `schema status`, `schema plan`, `jobs`, `handlers`, `webhooks`, `redirects`.
3. **Any operation, from a form.** The host describes every operation it has, with its input and its effect (`GET /operations`), those of a site's own modules
   included. One generated form reaches all of them, so only what is used often needs a screen of its own.
   CLI: `ops`, `op`.
4. **Editing and publishing** through changesets, in the grid and the drawer.
   CLI: `set`, `create`, `cs new`, `cs publish`, `discard`, `restore`, `restore-version`, `delete`.
5. **The project on this machine.** Start it, seed it, compare environments and sync them.
   CLI: `dev`, `seed`, `reset`, `sync`, `export`, `apply`.

Users, roles and tokens are reached through step 3 until something shows they need a place.

## Rules for writing, from step 3 on

Steps 1 and 2 cannot write: the content client only sends GET. When writing comes:

- It follows the CLI's rules. A dry run comes first, its confirm token is what the real call carries, and the person sees what will change before they agree.
- Content changes go through a changeset, and the window always shows which one.
- Production asks again, by name. Nothing that writes is one key press away there.
- The host decides what is allowed. The tool never holds a content rule of its own.

## Not decided

- Whether step 5 should come before step 4. It should if the tool is used mostly while developing locally.
- Whether the repository is public, its licence, and how the tool is distributed and updated.
- Whether the copied CLI code should become a package that both use. Copying is fine while it changes little.
- Whether `aronia devtools` in the CLI should start it.
