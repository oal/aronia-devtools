# Between environments

The design of step 6 of [the plan](plan.md). The plan's rules for writing hold here too. This file goes when the step is built, after what still holds has moved there.

## Decisions

**1. The window writes only to the environment that is open.** The other environment in a push is a source, and is only read. So the red frame, the band and the typed name are always about the target. A push started from the source opens the target first, with the usual question about unsaved text. A class, `SourceFeed`, holds the source's session and offers three GETs: `system.status`, `sync.changes` and a file. Its handler lets nothing but a GET through. Only renewing its sign-in posts, to the host that gave the sign-in.

**2. Where each command goes**

| Command | In the window | Writes through |
|---|---|---|
| `env status` | "About the list" in a new place, Sync | Nothing |
| `env adopt` | An action in Sync, and in the palette | `Writer` |
| `sync files` | An action in Sync, and in the palette | `Writer` |
| `sync push` | An action in Sync, and in the palette | `Writer` |
| `apply` | The Project place's Content tab, as now, for the open environment | `CliRunner` |
| `tree` | "Pages" beside "Types" in Content's sidebar | Nothing |

All six make sense in a window. `tree --drafts` is left out, since unpublished pages are always shown, with a dot. So is `apply --no-wait`.

**3. Sync is a record list** from `sync.sources`. It has a row for each environment this one pulls from or that has pushed here, with the state, the times and a changeset that waits. Pull is one of its actions. Every host with `content.read` gets the place; a host without `sync.sources` says when it is opened that a newer version of Aronia can show it.

**4. A restored database is said in every place.** A strip under the top bar says where the database came from and that jobs, webhooks and email are off. `meta` already has `restored`, so only a restored host costs one request more, for the name. It is asked for again after each write while the host is restored. The strip opens Sync. On a production host the strip says that jobs, webhooks and email stay on.

**5. A push goes over HTTP and not through the CLI.** The CLI's push has no dry run, question or idempotency key. The host does answer a dry run of `sync.push`.

**6. A plan goes through the CLI.** The CLI has the code that reads plans, in the version that fits the host. Reset and writing the seed stay on this machine.

**7. Aronia doesn't need to change.**

## Pushing

"Push to another environment" and "Push here from another environment" list the project's other environments, or all known ones without a project. The first one opens the environment that is written to, and leads back afterwards. Neither can be used while the open database is a restored copy.

**The check** reads both databases' status, the target's cursor and then the source's feed. It tries the first page as a dry run at the target. Later pages can't be tried, because a page has to continue from the cursor the target has.

**It is refused before anything is sent** when the two have the same address or the same database id, or when either is restored. A restored copy has the original's id, and a host accepts a push to itself. Another schema, or a target that doesn't list the sender in `Aronia:Sync:PushFrom`, is refused by the host, and its hint is shown. A sync changeset that already waits for approval ends the check with a link to it.

**`ARONIA_TOKEN` stops a push.** It is one sign-in for every environment, and the CLI sends it to both sides. Here the source would get the token of the environment that is written to, so a source isn't opened while it is set.

**The review** says, in this order:

- where it comes from, and that this is only read
- the changeset it writes in
- the entries that are left out because the target changed them
- the entries to send, with title, type and whether they are published, not published or deleted at the source, and the groups that may see them when some aren't for everyone
- the files the target lacks, with sizes
- what couldn't be tried: later pages, and all steps when files are missing
- whether it is published at once or waits for approval. It is published only in development, by someone who may publish, and when no approval rule covers it

"Take local's version" is offered only when entries were left out, and "Send everything again" only when there is nothing to send or the host refuses the cursor. Either makes a new review. An entry that was left out isn't sent by the next push, since the cursor has passed it. The review says so.

The source's page doesn't say that an entry has become public, and the dry run doesn't either. The review can't show it. The changeset in admin does.

**There is nothing to send** when the source has published nothing since the last push, or when the target has all of it already or leaves all of it out. An entry that is the same in both isn't named by the host, and the review calls it "unchanged".

"Send everything again" beside an open sync changeset makes another one. The host then leaves out the entries that are in the old one, and the review says so.

**What was reviewed is what is sent.** The pages are kept in memory as bytes and sent as they are. Past 5,000 entries, 32 MB or 200 pages the review says how far it read, and the rest goes on under the same review, as a pull does.

**The run** sends a page, sends the files it lacks, sends the page again, and ends with `finish` until the host has no more. A file is first fetched whole to a private temporary folder, where its hash and length are checked while it comes, and only then sent. The folder goes when the source is closed. One that a crash left goes when a source is opened a day or more later.

- **Every step has a key of its own, and so has a page that is sent again after its files.** With the old key the host answers "files are missing" again from memory.
- A page may be 64 MB, a file is sent at most twice for a page, and a run takes at most 10,000 pages.
- A run ends after a step or a fetched file that took more than ten minutes, as other reviews do, and a new check goes on from there.
- An entry counts once, also when the source names it on several pages. One that the target takes out of the changeset at the end counts as left out, and not as written.
- When someone sends the changeset to review meanwhile, the run ends and says that the rest wasn't sent.
- When the environment is closed between two steps, nothing more is sent, and the outcome says how many steps were done.
- Every check opens the source anew. It is closed when the review is left, runs to an end or can't be run, and it stays open after a lost answer, until that has been asked for again.
- Closing the window, opening another environment or signing in again asks first while it is sent: wait, stop or stay. Waiting goes on only when the push ended as reviewed. After a stop, what was sent stays in the changeset and nothing is published.
- When the sign-in to the target ends during a check, the check is made again after signing in. A push that was being sent doesn't go on by itself.
- The outcome links to the changeset, or to the admin for approval, and has "Back to local".

## Applying a plan elsewhere

The Content tab works for the open environment when it is one of the project's. The window asks the CLI who it is signed in as, and refuses when that isn't the window's person.

1. The private copy already has each file's hash. The window asks the host for each with a GET.
2. If the host has them all, the dry run and its review come at once.
3. If not, a page lists the files that trying the plan sends. The person agrees as in the plan's table, by click or by name. Then come the dry run and the plan's own review.
4. A stop or a failure while the files are sent says that some may have been sent, and offers the same files again until their review is too old. A refusal needs a new check.

So a plan with new files asks for production's name twice. When the host refuses because publishing needs approval, the page offers "Check again without publishing". The CLI gets 30 minutes when it sends files, instead of five.

## The other two that write

An action in Sync and in the palette goes straight to its review. Only a pull with several sources stops at its form first, to ask for one. On a restored host, Pull and Fetch files are still listed, and say why they are off.

**Fetch files.** The review shows what a dry run would fetch and how many are left. The host takes about 100 files or 15 seconds a call, and the window goes on with `after` under the same review. Enter agrees on this machine. A restored host refuses, and the action is off with that reason.

**Adopt.** The review shows the counts in `quieted`, and says in words that the tokens, connections and sessions of everyone else are revoked. "Keep credentials" is in the form. When the database is the host's own, the review says that there is nothing to adopt and can't be run. It never agrees by Enter, and neither does a push.

## The tree

Sites are the top rows. A branch is read when it is opened, 200 pages a time, with a row to read more. It follows the window's changeset. A click opens the entry in the drawer.

The tree is read only while it is shown. With one site, that site is open from the start. The keyboard stays in the tree when a page opens, and Enter once more goes into the page. A refresh reads each open branch again as far as it was read. After a save the row is changed without a request. From the seventh level each step in is 3 pixels, so that titles keep some room.

## When something goes wrong

| What | What happens |
|---|---|
| A lost answer | The step is sent once more with the same key. Then "It may have been carried out" and "Ask again", as now. The host never takes a page twice. |
| Stop, or a crash, in a push | Nothing is published before `finish`. The changeset stays open at the target, and the outcome links to it. A new push goes on from the target's cursor. |
| Stop while files are sent | The host removes files that nothing uses after a day. |
| Stop in a plan | As now: it only stops the waiting, and the plan may be applied all the same. |
| Someone else pushed in between | 409 `revisionMismatch`. The run ends and offers a new check. |
| An older host | An operation that isn't in the catalog is off, and says so. An answer without `Aronia-Dry-Run` ends the check, as now. |

## Packages

An attack is a review by someone who didn't write the package.

| | What | Files | Tests | Needs | Who |
|---|---|---|---|---|---|
| A | Steps under one review for pull and Fetch files, and adopt and push in `Consents` | `Core/SyncPull.cs` becomes `Steps.cs`, `Core/Operations.cs`, `Writing/Pull.cs` | `PullTests`, `ConsentTests`, new `FetchFilesTests` | | Opus, attack |
| B | Sync's list and status, `Restored` in the contract, demo data | new `Host/SyncListing.cs`, `Places.cs`, `DetailActions.cs`, `DemoListings.cs` | new `SyncListingTests`, `ListingShapeTests` | | Savant |
| C | The strip, the place and its actions | `Frame/MainWindow.cs`, `Frame/Commands.cs`, `Operations/Actions.cs` | new `SyncChecks`, `FrameChecks` | A, B | Opus |
| D | Push, without UI | new `Core/Push.cs`, `Writing/SourceFeed.cs`, `Writing/Push.cs`; `Writer.cs` | new `PushTests`, `PushAttackTests` with two fake hosts | A | Opus, attack |
| E | Push's choice of environment, review and outcome | `Operations/ReviewedCall.cs`, `ReviewView.cs`, `OutcomeView.cs`, demo | new `PushChecks` | C, D | Opus |
| F | Plans to other hosts, without UI | `Local/PlanWork.cs`, `PlanCopy.cs`, `CliRunner.cs`, `FakeCli` | `PlanWorkTests`, `PlanCopyTests`, `CliRunnerTests` | | Opus, attack |
| G | The page about files, and the band for each environment | `Project/PlanView.cs`, `ProjectPlace.cs` | `PlanChecks`, `ProjectChecks` | F | Opus |
| H | Reading the tree | new `Core/Pages.cs`, `Host/PageTree.cs`, demo | new `PageTreeTests` | | Savant |
| I | The tree in the sidebar | new `Content/PageList.cs`, `TypeList.cs`, `ContentPlace.cs` | new `PageChecks` | H | Opus |

A, B, F and H start together. Then C, D, G and I can run at the same time, and E is last.

In `plan.md`, F changes "Plans, resets and writing the seed are offered only in the first row".

## Attacks a review must try

1. Make the source receive anything but a GET, also by a redirect, a retry or a refreshed sign-in.
2. Push a database to itself: by `localhost` and `127.0.0.1`, through a proxy, and from a restored copy of the target.
3. Switch environment, sign out or close the window between two pages.
4. Change the source after the review.
5. Answer `missingBlobs` twice for one page, name a file the page doesn't have, and serve a file with other bytes or another length.
6. Lose the answer to a page, to a file and to `finish`, before and after the host has done it.
7. Push, publish or delete the sync changeset as someone else, between two steps.
8. Send a feed that never ends, has a page of 100 MB or gives the same cursor again.
9. Use a review of a push to staging on production, and a name typed for the files as consent to the plan.
10. Change a plan or a file after the files are sent. Give the CLI another person, no sign-in or another host behind the same name.
11. Press Enter on adopt and on push on this machine.
12. Answer a dry run without the header, and leave the operation out of the catalog.
13. Give an environment, a changeset or an entry a name with line breaks, or one that reads like another environment.
