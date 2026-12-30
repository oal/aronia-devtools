# Notes for coding agents

A desktop tool for developers to look through an Aronia host's content. `src/Explorer.Core` is the contract (`Contracts.cs`), the query
line and the facets. `src/Explorer.Host` talks to the host and holds the data. `src/Explorer` is the Avalonia UI. The UI and the host side know only Core, except for
the one line that starts the app with the real environments. Change `Contracts.cs` on purpose, and say so.

- **It only reads.** No request that changes anything on a host, except signing in. `HostSession` refuses any other method than GET.
- **Fast and small is the feature.** No control per row or cell, no work on the UI thread that grows with the network, no polling. Every project stays safe for
  native AOT: no reflection, JSON through `Utf8JsonReader`, `JsonDocument` or source generation.
- **Never show part of the data as if it were all of it.** Say how much is loaded, and how many rows a query couldn't decide yet.
- The code under `src/Explorer.Host/Cli` is copied from the Aronia CLI by `scripts/copy-cli.sh`. Don't edit it here.
- Tests never talk to a real host. No token, real site name or real content goes into the repository, tests and pictures included.
- UI is built in C#, without XAML. Warnings are errors.
- The three layouts it was chosen from are on the branch `spike/gui`.
