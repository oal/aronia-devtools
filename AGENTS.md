# Notes for coding agents

Aronia DevTools: a desktop tool in which developers do much of what the `aronia` CLI does. **[docs/plan.md](docs/plan.md) has the goal, the decisions and the
order of work. Read it before you add anything**, and change it in the same commit when a decision changes. `src/DevTools.Core` is the contract (`Contracts.cs`,
and `Operations.cs` for what writes), the query line and the facets. `src/DevTools.Host` talks to the host and holds the data. `src/DevTools` is the Avalonia UI.
The UI and the host side know only Core, except for the one line that starts the app with the real environments and the
demo, which draws its answers with `Answers`. Change the contract on purpose, and say so.

- **Nothing is written without a review** that the host answered as a dry run and a person agreed to ([the rules](docs/plan.md#rules-for-writing-from-step-3-on)). The exceptions are the draft of
  an entry in a changeset (`Writing/Saving.cs`), and an upload, whose review comes from the file (`Writing/Uploads.cs`). Only `Writer` sends calls that write, and everything else is a GET. `Writer` and `TokenSource` have attack tests: change them with a test that failed first, and have someone else review it.
- **Fast and small is the feature.** No control per row or cell, no work on the UI thread that grows with the network, no polling. Every project stays safe for
  native AOT: no reflection, JSON through `Utf8JsonReader`, `JsonDocument` or source generation.
- **Never show part of the data as if it were all of it.** Say how much is loaded, and how many rows a query couldn't decide yet.
- The code under `src/DevTools.Host/Cli` is copied from the Aronia CLI by `scripts/copy-cli.sh`. Don't edit it here.
- Tests never talk to a real host.
- **The repository is public with its whole history.** No token, customer, real site, private project, real content or path from someone's machine goes
  into a file, a picture, a commit message, a branch name, an issue or a pull request. Use `example.com` and made-up content. A later commit doesn't take it out again.
- `.github/workflows/checks.yml` runs every test on Linux, macOS and Windows, and opens the native program there. It has no secrets and a token that only reads. Use only
  GitHub's own actions, pinned to a commit. `release.yml` makes the downloads for a tag, and is the only one that may write.
- What a person sees is described in [docs/guide.md](docs/guide.md). The README stays short. `ReadmeShots` takes its pictures, and you copy them to `docs/images`.
- UI is built in C#, without XAML. Warnings are errors.
- The three layouts it was chosen from are on the branch `spike/gui`.
