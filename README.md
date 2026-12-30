# Aronia explorer (prototype)

A desktop tool for developers to look through the content of an Aronia host. This branch is a spike that answers one
question: which layout should it have? The code is throwaway. The content is made up and in memory, and nothing talks to a host.

```sh
dotnet run -c Release --project src/Explorer                  # add -- --variant B, --dark or --light
```

F1, F2 and F3 switch between the three, and F6 between light and dark.

- **A, workbench.** A tree of types, tabs, a grid and an inspector.
- **B, query line.** One line picks the type, filters and sorts. Tab completes. Each column shows its commonest values or a
  histogram, and a click on one filters by it. Space opens the entry below the grid.
- **C, trail.** Following a reference opens a pane to the right, and so does "Referenced by".

In the grid: arrows, Page Up and Down, Home and End, Ctrl+Home and Ctrl+End, Shift to select more rows, Ctrl+C to copy, Enter or a double click to
follow a reference. Drag a header's edge to resize a column, or double-click it to fit.

A query is `status:changed,draft words>1000 author:moe -kind:news no:hero sort:-updatedAt harbour`.

```sh
dotnet publish src/Explorer -c Release -r linux-x64 -p:PublishAot=true -o artifacts/aot
artifacts/aot/aronia-explorer --variant A --bench             # scrolls 600 frames in a window and prints the cost
dotnet run --project tools/Shots -- artifacts/shots           # pictures of each, and checks with pointer and key events
```

Figtree and JetBrains Mono are under the SIL Open Font License, beside the fonts in `src/Explorer/Assets`.
