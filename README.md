<img src="docs/images/icon.png" width="96" alt="">

# Aronia DevTools

A desktop app for developers who work with [Aronia](https://github.com/oal/aronia), the CMS for .NET. It does much of what the `aronia` CLI does, in a window: find
and compare content, edit it in a changeset, run the host's operations and move content between environments. It runs on Windows, macOS and Linux.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/content-dark.png">
  <img src="docs/images/content.png" alt="The articles that match a query in a grid, and below it the fields, JSON, references and history of the selected one">
</picture>

## What it does

- **Finds content.** One line filters and sorts a type's entries, such as `article status:changed words>1000 sort:-updatedAt`. An entry opens with its fields, JSON, references and history.
- **Edits in changesets.** Change a field, set one field in up to 500 entries, or make a new entry or translation. All of it is saved as drafts.
- **Runs operations.** Every operation the host has is listed, and those the app can run have a form.
- **Shows the rest of the host.** Changesets, schema, jobs, event handlers, webhooks, redirects and sync each have a list.
- **Moves content.** Push published content to another environment, or pull it from one.
- **Runs a project.** Start `aronia dev`, read its log, and apply or write the seed.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/changeset-dark.png">
  <img src="docs/images/changeset.png" alt="A list of changesets, and the fields of one before and after, with a conflict">
</picture>

Before an operation changes anything, the host tries it and you see the result. On production you also type the environment's name.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/review-dark.png">
  <img src="docs/images/review.png" alt="The review of an operation on production, with a red banner and a field for the environment name">
</picture>

The [guide](docs/guide.md) describes each part, the query line and the shortcuts.

## Installing

Take the file for your system from [Releases](https://github.com/oal/aronia-devtools/releases). None needs .NET. They aren't signed yet, so Windows and macOS warn the first time.

| System | |
|---|---|
| Windows (x64) | Unpack `win-x64.zip` and start `aronia-devtools.exe`. If Windows says that it protected your PC, choose "More info" and "Run anyway" |
| macOS 14 or later (Apple silicon) | Unpack `osx-arm64.zip`, move Aronia DevTools to Applications and open it. When macOS stops it, go to System Settings, Privacy & Security, and choose "Open Anyway" |
| Linux (x64) | Unpack `linux-x64.tar.gz` and start `aronia-devtools`. It needs glibc 2.35 or later, X11 or XWayland, and fontconfig |

`SHA256SUMS` has the checksum of each file. There are no automatic updates.

## Getting started

To look around without a host, start it with `--demo`. It shows made-up content and uses no network.

For your own content, start it and press Ctrl+O, or Cmd+O on macOS. It lists the environments that the `aronia` CLI knows, uses the CLI's sign-ins, and offers to sign in when there is none.
F1 lists the shortcuts.

## Building it

With the .NET 10 SDK:

```sh
dotnet run -c Release --project src/DevTools                  # the app
dotnet run -c Release --project src/DevTools -- --demo        # with made-up content
dotnet run -c Release --project tests/DevTools.Host.Tests     # the tests of what talks to a host
dotnet run -c Release --project tests/DevTools.Ui.Tests       # the tests of the window, with pictures in artifacts/shots
scripts/package.sh linux-x64 0.0.0                            # the native program, as it is downloaded
```

It is written in C# with [Avalonia](https://avaloniaui.net), without XAML, and compiles to a native program.

| Folder | |
|---|---|
| `src/DevTools.Core` | the contract between the app and a host, the queries and the facets |
| `src/DevTools.Host` | signs in, reads from a host and sends what a person agreed to |
| `src/DevTools` | the app. `Frame` has the window, the environments and the commands, `Editing` the editors, and `Demo` the made-up content |

A new place in the top bar implements `IPlace` and gives its commands. The shortcuts overlay and the command palette are drawn from those. [docs/plan.md](docs/plan.md) has the goal and the decisions.

## Licence

Aronia DevTools is licensed under [MPL-2.0](LICENSE), like [Aronia](https://github.com/oal/aronia). `src/DevTools.Host/Cli` and `src/DevTools.Core/Content` are copied from Aronia,
and the `SOURCE` file in each names the commit. Figtree and JetBrains Mono are under the SIL Open Font License, beside the fonts in `src/DevTools/Assets`.
A download has the licences of all it contains in `THIRD-PARTY-NOTICES.txt`. A new version is made by pushing a tag such as `v0.1.0`.
