# Aronia DevTools

A desktop app for developers to look through an Aronia host: every type and entry, with its fields, JSON, references and history, and the
host's changesets, schema, jobs, event handlers, webhooks and redirects. It edits fields in a changeset, and runs any of the host's operations from a form after you have agreed to a
review. It is written in C# with Avalonia, without XAML, and compiles to a native program.

## Installing

Take the file for your system from [Releases](https://github.com/oal/aronia-devtools/releases). None needs .NET. They aren't signed yet, so Windows and macOS warn the first time.

| System | |
|---|---|
| Windows (x64) | Unpack `win-x64.zip` and start `aronia-devtools.exe`. If Windows says that it protected your PC, choose "More info" and "Run anyway" |
| macOS 14 or later (Apple silicon) | Unpack `osx-arm64.zip`, move Aronia DevTools to Applications and open it. When macOS stops it, go to System Settings, Privacy & Security, and choose "Open Anyway" |
| Linux (x64) | Unpack `linux-x64.tar.gz` and start `aronia-devtools`. It needs glibc 2.35 or later, X11 or XWayland, and fontconfig |

`SHA256SUMS` has the checksum of each file. There are no automatic updates.

With `--demo` it shows made-up content, without a network. To run it from the source, with the .NET 10 SDK:

```sh
dotnet run -c Release --project src/DevTools                  # the environments the Aronia CLI knows
dotnet run -c Release --project src/DevTools -- --demo        # made-up content
```

## Finding entries

Ctrl+O lists the environments. The app uses the CLI's sign-ins, and offers to sign in when there is none. A production host has
a red frame around its name and the word "production" beside it.

Ctrl+F opens "Find an entry" from anywhere in the window. Type an entry's id (with an optional `:locale` or `@version`), a path such as
`/docs/routes` or `docs:/en/routes`, a full URL, or words from its text. The list shows each entry's title, type, locale, status, address and the
matching text, a page at a time. The arrow keys move, Enter opens the entry, and Escape closes the search.

One line decides what the grid shows. The first word is the type, and the rest filters and sorts:

```
article status:changed,draft words>1000 author:moe -kind:news no:hero sort:-updatedAt harbour
```

| Term | Entries |
|---|---|
| `harbour` | whose title has the word |
| `field:value` | whose field has the text, or one of several with commas between |
| `place:"Bergen, Norway",Oslo` | the same, where quotes keep a comma or a space in a value |
| `author:<id>` | whose field refers to that entry, at any depth |
| `words>1000`, `updatedAt>=2026-12` | whose number or date is beyond a limit |
| `has:field`, `no:field` | with and without a value |
| `-term` | that the term leaves out |
| `sort:field`, `sort:-field` | all of them, first first or last first |

Times are shown in this computer's time zone, and a day or a time in the query is in it too. A date without a time is the same everywhere. An operation's form says which
time is sent, in UTC.

Tab completes a suggestion, and Up in an unedited line brings back earlier queries. Each column shows its commonest values or a histogram, and a
click on one filters by it. Columns can be sorted, resized, fitted, moved and hidden, and are kept for each type.

Space opens the selected entry below the grid or beside it. Following a reference adds a step to the trail, and Alt+Left goes back.

"Pages" beside "Types" in the sidebar (Ctrl+Shift+P) shows each site's pages as a tree. A click opens the page beside the grid.

### Content as a changeset has it

Ctrl+E, or "No changeset" in the top bar, lists the changesets that are under way, also those in review, approved or scheduled. After choosing one, the grid, the drawer,
the query and the references show content as that changeset has it. The top bar names it with its state. Ctrl+Shift+E or the cross beside the name leaves it. The query, the
selected entry and the place in the list stay.

| Mark | The entry |
|---|---|
| `new here`, `changed here` | was made in the changeset, or has a draft there |
| `unpublished here`, `deleted here` | is taken off the site, or deleted, when the changeset is published |
| `shared draft` | was never published, and the changeset has no draft of it. The values are those of the shared draft |

When the changeset is published, closed or deleted meanwhile, a message says so and the window shows content without a changeset again. The state is read on a
refresh, and when the window gets the focus. A new window starts without a changeset, and suggests the last one and the one that `aronia cs use` chose.
An entry's history and Ctrl+F are the same in and outside a changeset.

### Editing a field

Click a field in the drawer, or move to it and press Enter. Type, and press Enter again. F2 does the same from the grid, for the column you are in. The text is saved as a draft in a
changeset and never published from here.

| Key | |
|---|---|
| Enter | saves a short text, a number, a date or a choice |
| Ctrl+S | saves everything you have changed in the entry, also Markdown and JSON |
| Shift+Enter | breaks the line |
| Escape | closes the editor and keeps the text, marked "Not saved" |

On a development or test host on this machine nothing is asked. The first save goes into the changeset you used last, or into one called "DevTools edits", and the top bar names it.
Anywhere else a card asks once which changeset to use. Agreeing takes a click, and on production also the environment's name.

Rich text is edited as Markdown. When Markdown can't say all of it, it is JSON, with the reason. References and images are chosen from a list. What can't be edited says why.

When someone else has changed the same field, you see the value from when you opened it, theirs and yours, and choose. Changes to other fields don't get in the way. After a save there is
an Undo. When no answer comes, "Ask again" finds out whether the text was saved. Text that isn't saved is kept while the app is open, never on disk, and the status line counts it.
Before you leave the changeset, the host or the app, it asks.

### One field in many entries

Select rows with Shift and the arrows, by dragging, or with Ctrl+A. Ctrl+Space or Ctrl+click adds one row, or takes it out. The line over the grid counts them, and Escape clears them.
"Set a field", or F2, opens a panel with the field and its new value. Up to 500 entries can be changed at once. Markdown, JSON and files can't be set this way.

"Review the change" reads the entries again and asks the host what would happen. The review begins with the field, the new value and how many entries have which value now. Then it lists each entry with both values. All of them are changed in one call, or none. An entry
that can't be part is named with the reason, and one click takes it out and checks again. When somebody changes the field in one of the entries after the review, nothing is written
and you review it again.

### A new entry, or a new language

"New" over the grid, or Ctrl+N, opens a form for the type on the screen. What is needed to publish comes first, and Enter goes to the next field. An image or another file has "Choose a file" at the top. "Add a language" in the drawer opens the
same form for an entry's other languages, with the text to translate over each field, or with a copy to start from.

"Review", or Ctrl+S, asks the host what would happen. What the host refuses or warns about stands at its field. The entry goes into a changeset as a draft, by the same rules as a save, and
then it is open in the drawer and selected in the grid. Escape closes the form, and what you wrote in it is there when you open it again.

F1 lists every shortcut, and Ctrl+P runs any command by name. On macOS, Cmd takes the place of Ctrl, except in Control+Space.

## The other places

The top bar leads to them, and all work alike. The line over the list finds words in what is read so far, and "Read more" reads on. Space opens a record:

| Place | A record shows |
|---|---|
| Changesets | each field before and after, conflicts, reviews. A published changeset is compared through its entries' versions |
| Schema | a type's fields. "About the list" shows what the next deploy changes, and what would lose data |
| Jobs | the schedule, the latest runs and their errors |
| Handlers | what the handler waits on, the latest error and its failures |
| Webhooks | the address, the filters and the deliveries |
| Sync | how content moves between this environment and another. "About the list" says whose database it is |

A redirect opens the entry it leads to. An entry opened from a changeset is shown as that changeset has it, when the host can. Jobs, handlers and webhooks need a sign-in
with admin rights. When a listing says they are missing, choose "Sign in with admin rights" and continue in the question. The token can manage users,
tokens, webhooks and jobs, and the `aronia` CLI on this machine gets the same rights.

## Running an operation

"Operations" in the top bar, or Alt+0, lists every operation the host has. Type to find one by its name or by what it does. Ctrl+P finds them too. An operation that
can't be run from here is listed with the reason. A button on an entry or a record, or Ctrl+Shift+A, opens an operation with its form filled in.

The form shows what is required first. An optional input is a name to press, and is left out of the call until you do. Left out, `null` and an empty text are
three different things, and the menu beside an input chooses between them. Ctrl+T fills in one of the host's examples, and Ctrl+J shows the whole input as JSON.
What you typed is kept while the app is open, until you change environment.

Ctrl+Enter goes on. An operation that only reads gives its answer at once. Any other is tried by the host without changing anything, and a review shows the
environment, where it writes, what would change, and what the host couldn't try. A review holds for some minutes, and changing the input ends it. How you agree depends
on the environment:

| Environment | To agree |
|---|---|
| Development or test, on this machine | Enter or a click. Only a click when the operation can delete |
| Development, test or staging elsewhere | a click |
| Production, or a kind the app doesn't know | type the environment's name, then click |

When no answer comes, the call may have been carried out. "Ask again" sends the same call with the same key, so the host doesn't do it twice. A new review is a new
call, and says so. A secret, such as a new token, is shown once, with a button that copies it.

## Files

The arrow in the top bar uploads a file, and so does dropping one on the window. The review shows its name, size and type, and whether the host has it already. Then the
form of a new entry opens with the file in it. If you had begun that form with another file, it asks which one to use. The host removes a file that no entry has after a day.
"Replace file" in the drawer uploads one for the field it is in, and you save it like any other change. A file that is dropped while "Replace file" waits for one goes to that field.
Before you close the window or leave the environment while a file is being sent, the app asks whether to wait or to stop it. An operation that gives a file, such as `uploads.file`, has "Save as".

## What is read, and when

A host that supports `select` on `entries.find` gives a page's fields with its list. Older hosts give the fields of one entry for each request, and allow a
person so many requests a minute, so a large type takes minutes to read. The entries on the screen come first. The line over the grid says how many are read,
how many a filter can't decide yet, when reading goes on after a pause, how many entries couldn't be read, and whether the list was cut. A grey bar in a cell
means that it isn't read yet, and `null` that it has no value.

The app doesn't ask the host for news by itself. F5 reads what has changed.

## The project on this machine

"Project" in the top bar, or Alt+P, works without an environment too. Open a folder that has an `aronia.json` with Ctrl+Shift+O, or drop it on the window.
Opening it only reads it. "Start" runs the project's own `aronia dev`, and the app asks once for each folder before it runs any of its code.

The log keeps the latest lines, up to a fixed amount of memory. Ctrl+F finds in it, and F8 goes to the first error. When a build fails, the error stays at the top until
the file is fixed and saved. "Check the setup" runs `aronia doctor` and shows what it found, with the commands that fix it to copy.

"Content" (Ctrl+3) works with what is in the project's environment that is open. Writing the seed and resetting are only for a development or test host on this machine:

| | |
|---|---|
| Apply the seed, or another plan in the project's folder | tries the plan first and shows what each step would do |
| Write into the seed | shows the lines that go and come in the seed's files, and then writes them |
| Reset the content | deletes all content and applies the seed. Users, sign-ins and uploaded files stay. It needs admin rights |

Each has a review first. What deletes or overwrites something takes a click, and so does a plan that is too large to try. The seed of a reset is checked and not tried,
because the old content is in its way until the reset. While it runs, the page says what stopping would mean. When the content was deleted and the seed wasn't applied, it says
so and offers to apply the seed.

Closing the window first waits for a plan, a reset or a seed that is being written, and then stops the project. Closing it again ends the waiting. With an older CLI, a project goes on running if the app crashes, and the page says so. On Windows, `aronia dev` needs a CLI
with `--stop-on-stdin-end`.

On another host, a plan's files need a yes of their own before the plan can be tried, because trying it sends them.

## Between environments

A push copies published content from one environment to another. Start it in Sync's actions or in the palette, to or from the environment that is open. The review lists
the entries, the ones that are left out because they were changed where they go, and the files that are sent. It says whether the push is published at once or waits
for approval. Stopping it publishes nothing, and a new push goes on from there.

When a database was restored from another environment, a line in every place says so. "Adopt database" in Sync makes it this environment's own, after a review of what is lost.
"Fetch files" gets the files that pulled content is missing.

"Pull content from another environment" (Ctrl+P) copies published content from a source that the open host knows, after a review. It takes several steps, and says how far it is.

## Settings

The window's size, the theme, the columns, recent queries, the latest projects and the folders whose code may run are kept in `settings.json`, in the folder `aronia-devtools` under the platform's
configuration folder. The demo has a `demo.json` of its own. A missing or broken file gives the usual settings.

| Argument | |
|---|---|
| `--demo` | made-up content |
| `--config <folder>` | another folder for the settings |
| `--dark`, `--light` | the theme |
| `--size 1440x900` | the window's size |
| `--cpu`, `--gpu` | draw with the processor or the graphics card. Without either, a small window uses the processor, which takes less memory |
| `--bench` | with `--demo`: scroll 600 frames, print the cost and stop |

## The code

- `src/DevTools.Core` has the contract between the app and a host, the queries and the facets.
- `src/DevTools.Host` signs in, reads from a host and sends what a person agreed to.
- `src/DevTools` is the app. `Frame` has the window, the environments, the commands and the overlays. `Editing` has the editors and what isn't saved. `Content`, `Records`, `Operations` and `Project` are the places in it, and `Demo` the made-up content.
- `tests/DevTools.Ui.Tests` drives the real window without a screen, and takes pictures of it.

A new place implements `IPlace` and gives its commands. The shortcuts overlay and the command palette are drawn from those.

```sh
scripts/package.sh linux-x64 0.0.0                             # the native program, as it is downloaded
artifacts/package/aronia-devtools/aronia-devtools --demo --bench
dotnet run -c Release --project tests/DevTools.Ui.Tests       # the checks, and the pictures in artifacts/shots
```

## Licence

Aronia DevTools is licensed under [MPL-2.0](LICENSE), like [Aronia](https://github.com/oal/aronia). `src/DevTools.Host/Cli` and `src/DevTools.Core/Content` are copied from Aronia,
and the `SOURCE` file in each names the commit. Figtree and JetBrains Mono are under the SIL Open Font License, beside the fonts in `src/DevTools/Assets`.
A download has the licences of all it contains in `THIRD-PARTY-NOTICES.txt`. A new version is made by pushing a tag such as `v0.1.0`.
