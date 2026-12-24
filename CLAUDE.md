# Utopia (Windows) — working notes for Claude

Read this first on any machine. It is the handoff between sessions and
machines; memory files do not travel, this file does.
**Update the "Current state" section at the end in every commit** (write it
before committing, so the commit describes itself).

## What this is

Utopia is a code editor: workspaces as tabs in one window, panes that go
anywhere, VS Code's themes and extensions, language servers, a debugger, a
git graph, terminals, Claude Code in a pane, and Alliance (one machine
works through another). This repository is its native Windows app: a C#
(WPF) shell over the Rust core `utopia-core`.

**The Mac app is the behavioural reference**, at its commit `079900b`
(its 0.3.6, 2026-12-23). Its repository is cloned beside this one
(`..\ProjectUtopia`, https://github.com/tacticalbadger/ProjectUtopia,
**private**). Read it; never add it as a remote here and never push to it.
Its working tree may be behind: `git fetch origin` there, then read from
`origin/main` (`git show origin/main:Sources/Utopia/DockView.swift`,
`git log --oneline 079900b..origin/main` for what is new since). Its
`docs/superpowers/specs` has the design of each larger thing. When
this file is silent, do what the Mac app does.

**A Windows version carries the Mac's number**, as Heracles does: this app
at 0.3.6 does what the Mac app does at 0.3.6, except for what "Parity with
the Mac app" below lists. It may do more of the same kind: 0.3.6 here has
the Mac's one mend of a slow start and what was found here beside it.

**One branch: `main`.** The owner asked for the first port to be committed,
pushed and released (2026-12-14); after that, commit when the owner asks
and push when the owner says. A run started by Alliance (see the Mac's
README) is the owner's standing request to bring the app level with the
lead's new version, commit and push it, build the release and leave it on
GitHub as a **draft**, and publish nothing.

Owner, 2026-12-22, of this app and Heracles together: "utopia-windows and
heracles windows have both received some updates. get the apps to parity
and publish new builds". So 0.3.5 was ported, committed, pushed and
published the same day.

Owner, 2026-12-23: "utopia was updated on the mac with a few fixes. the
same needs to be done here on windows. opening utopia is slow, and
sometimes while using the app it lags. find the reason and fix it like a
senior dev. use as many agents as needed. commit, push, merge and publish
a new release when finished". So 0.3.6 is the Mac's 0.3.6 and what
measuring found here, published the same way.

## Decisions

Owner, 2026-12-14: "this app needs to be ported to windows, as with
heracles and toolbox, a new repo will need to be created and pushed up to
github. that repo should be Utopia-Windows ... it will need to follow the
same config as heracles/windows with amd64 and arm support. once it is
done, generate the installers and publish them as releases with the same
version as the current macOS releases".

So the decisions of the Heracles Windows port stand
(`..\Heracles-Windows\CLAUDE.md`): WPF on .NET 10 in C#, the Mac's Rust
core, PowerShell build and release scripts, an Inno Setup installer per
user, a disc image and an update archive for ARM64 and x64, a signed
update feed, nothing of the owner's own setup in git, the proprietary
licence, commits authored as `tacticalbadger`.

Claude's calls within that, each open to change:

- **The repository is private, as the Mac's is.** Heracles and Toolbox are
  public and so are their Mac repositories; ProjectUtopia is not, and a
  public port would publish what the owner keeps private. What follows
  from it is under "Updates".
- **The core is called through its own three C functions**, not UniFFI:
  `utopia_call(method, json)`, `utopia_highlight`,
  `utopia_set_event_handler` (`app\Utopia\Core\Core.cs`). The Mac calls
  the same three. So there are no generated bindings; "core" builds the
  DLL and nothing else.
- **The text editor is AvalonEdit** (MIT, from NuGet): the text box, its
  undo, its find panel. Colours come from the core as on the Mac
  (`SpanColorizer`), and the gutter, the marks under problems, completion,
  hovers and the rest are the app's own (`app\Utopia\Editor`).
- **The terminal is the app's own** (`app\Utopia\Terminal`): an emulator
  (`TerminalEmulator`), a view that draws it (`TerminalView`), and
  Windows' pseudo-console (`PseudoConsole`). The Mac uses SwiftTerm, which
  has no Windows form. Toolbox's choices do not fit here: its xterm.js
  page is a web view, which nothing of WPF can draw over (a pane dragged
  over a terminal could show no drop target), and its embedded Windows
  Terminal gives the app none of the bytes, which Alliance has to relay.
- **The pages of extensions are drawn by WebView2**
  (`app\Utopia\Extensions\WebviewPane.cs`), the engine that is part of
  Windows 11, where the Mac uses WebKit. The app carries only the SDK that
  reaches it (Microsoft's, BSD). A page has the Mac's origin,
  `utopia-webview://<extension>`, as a custom scheme, and
  `WebviewFiles.cs` decides what it may read. The script every page starts
  with (`WebviewBridge.cs`) and the table of colours (`WebviewTheme.cs`)
  are the Mac's text; what differs is said in comments there.
- **A web view is a window inside the app's, which nothing of WPF can draw
  over.** So while the app draws over its panes (`Overlays` in `Ui.cs`: a
  palette, the target of a drag) each page shows a picture of itself and
  stands aside. Anything new that is drawn over panes has to say so there.
  Menus, tooltips and completion are windows of their own and need nothing.
- **A right-click in a terminal still copies and pastes**, as Windows'
  console does; with Ctrl it opens the pane's menu. Every other pane opens
  that menu with a plain right-click (`DockGroupView.MakeMenu`).
- **A terminal runs PowerShell** (`pwsh` if installed, else Windows
  PowerShell) where the Mac runs the login shell; `shell` in the settings
  names another.
- **Shortcuts are Windows'**: the Mac's Command is Ctrl, Option is Alt,
  and Control+Command is Ctrl+Alt (`App.xaml.cs` has the list). A
  terminal that has the keyboard keeps Ctrl with a letter for the program
  in it (`Shortcut.IsTerminals`): a shell and Claude Code use Ctrl+C,
  Ctrl+R, Ctrl+P and the rest themselves.
- **The menus are behind one button** at the top left of the window
  (`Alt+M`), so that the workspace tabs have the width of the window, as
  they have in the Mac's title bar. Every command is in the command
  palette too.
- **Alliance tells the owner things in the status bar**, and flashes the
  taskbar button when the app is not in front. A toast needs the app to be
  registered with Windows, which only an installed copy is.
- **The pane layout's rules are in `app\Utopia\Model`** (`DockModel.cs`,
  `DockResize.cs`), with no view in them, where the Mac has a module of
  its own (`Sources/UtopiaDock`). `DockTests.cs` is the Mac's
  `DockChecks.swift`, check for check, with its layout and its numbers.
  **A split's sizes are worked out in one place** (`DockLayout.Sizes`),
  and a half point is rounded away from nothing there, as Swift rounds
  it: .NET's own rounding goes to the even number, and a pane would then
  be a point narrower here than on the Mac.
- **A drag with Alt is followed by the dock**, not by the handle that was
  pressed (`BeginIndividualDrag` in `DockView.cs`): the dock takes the
  mouse, because regrouping the panes replaces that handle and its split
  in the middle of the drag. The Mac follows the drag inside the press and
  has to keep the old views alive meanwhile; WPF needs nothing of the
  kind. **The stretch stays in the accent colour for as long as it is
  dragged**; on the Mac it goes when the panes are regrouped.
- **Letting go of Alt over a line does not call up the window's menu**
  (`KeyChanged` in `DividerHandle`). Windows gives Alt by itself to the
  menu, and the next key would have gone there after a look at a stretch.
- **The window is shown before anything is put in it** (`App.Open`, from
  0.3.6). The Mac shows its window with every pane in place. Here the
  window comes with its bars alone, and what was open is put back once it
  has been drawn, in the same breath where nothing is slow (some 70 ms
  later on this PC). A workspace's panes read files and start programs,
  and on a cold start, with every first read of a file checked by
  Windows, none of that may stand between starting the app and seeing
  it. Updates, Alliance and the grammars start after that again.
- **The window's thread reads two files at the start and no more**: the
  settings (`state.json`) and, where the theme is an extension's, its
  theme file. Everything else that asks the disk, the registry or
  Windows for something is asked on another thread: the manifests of
  extensions (`ExtensionCatalog`, which keeps what was last read and
  never scans on the window's thread; `ExtensionListChanged` says when a
  reading has come), the themes they bring (`ThemeManager.ReloadCatalog`,
  as the Mac at 0.3.6, and the chooser follows it where the Mac's reads
  them again each time it opens), the files that were open
  (`EditorPane.ReadsLater`, for a workspace being put back and for no
  other opening: whoever opens a file may go on to use its text), where
  Node is, this installation's id, extensions' settings and the starting
  of the extension host itself (`ExtensionHost.Start`,
  `Transport.StartAsync`), and the updater's two files. The settings and
  the core are read while Windows' look is, on a second thread (`App`'s
  constructor). **What is still asked on the window's thread, after it
  has been drawn**: the folder an Explorer lists, the starting of a
  terminal's shell, and Alliance's key when this PC accepts an alliance.
- **What was open waits a second, at most, for the extensions to be
  read**: a file is told its language as it is opened, and extensions
  bring languages. Read later than that, they are taught to the files
  opened afterwards, as when an extension is installed while files are
  open.
- **The package is not compiled ahead of time** ("ReadyToRun"). Measured
  for 0.3.6 on the ARM64 package, seven starts each in turn: the window
  was drawn no sooner (384 ms without, 386 with), and its thread was
  first idle 52 ms sooner (569 and 517), for 4 MB more once the 26 MB of
  Windows' own API is left out of it (it grows to 66 otherwise). The
  runtime's profiling of fresh code (`TieredPGO`) made no difference that
  could be told from chance. What the start costs is not the app's own
  code being compiled: a third of it is Windows' look being read
  (`ThemeMode` in `App.xaml`, some 80 ms), which every control here wears.
- **A terminal takes its program's output in turns, behind keys, clicks
  and drawing** (`OutputPump` in `Panes\TerminalPane.cs`): six
  milliseconds at a time, asked for at a priority below input's, with a
  megabyte at most waiting before the reader is held back. Taken all at
  once and at the ordinary priority, as it was through 0.3.5, a program
  that printed without end kept the whole window from answering for as
  long as it printed (measured: up to six seconds at a stretch). **The
  view draws at most once in sixteen milliseconds** (`Changed` in
  `TerminalView.cs`), where it drew for every piece that arrived, a
  thousand times a second. **The lines kept to scroll back to are a
  ring, and a line that leaves is used again** (`TerminalEmulator`): kept
  in a list, every line printed moved eight thousand others and made a
  new one. **What is typed is written to the program by a thread of its
  own** (`PseudoConsole.Write`): the pipe takes only what the console has
  read, and a megabyte pasted held the window for two seconds. The Mac's
  terminal is SwiftTerm, which has its own answers to all four.
- **What a worker keeps of a run's output, and what the prime keeps of
  it, is a ring too** (`RecentBytes` in `Alliance\Rules.cs`): laid out
  afresh for every piece, a second of a program's printing cost the
  worker's window most of a second.
- **What helper programs say is taken in turns too** (`Arrivals` in
  `Support\Arrivals.cs`, used by `Transport` in `Code\Sessions.cs` for
  language servers, debug adapters, the extension host and Alliance's
  links): eight milliseconds at a time. The first turn is asked for as
  any task is, so that a message is dealt with as soon as it was; a turn
  asked for because the last ran out with more waiting is asked for at
  the priority named for input, which gives way to keys, clicks and
  drawing. Each message used to be a task of its own ahead of all of
  those: 120 long messages and 4,000 printed lines kept the window from
  answering for three seconds. **A message longer than 64 KB is handed
  to the core by a thread of its own** (the whole text of a large file,
  sent at every pause in the typing), and what is sent after it goes the
  same way until that thread has caught up, so the order never changes;
  `Transport.Settle` waits for it before a program is ended or a link
  closed. The Mac was not measured for any of this.
- **A flood gives way to idle work as well**, on this PC: both kinds of
  turn stand above the priorities of work left for an idle moment (an
  editor goes to its line so, `Ui.Idle`), which would wait out a flood
  that kept the window's thread busy without a break. Measured with a
  terminal and an extension flooding together, such work waited 0 ms:
  the thread takes output in faster than a console gives it. Both parts
  of `test-panes.ps1` check it (`idle:`). If it ever fails, a turn asked
  for again belongs at the lowest priority there is.
- **A channel's text is added to where it is kept** (`OutputStore` in
  `Code\Intelligence.cs`), and the Output pane and the debug console take
  only what is new, 50 ms after the first change. Rebuilt whole for every
  line, 20,000 lines handed out 12.7 GB of memory.
- **After files change, the panes are told only of news**
  (`Model\GitChanges.cs`, `ReadGit` in `Workspace.cs`): if git says
  something it did not say before, if a file it lists as changed was
  written, or if git's own files changed. Git rests twice as long as its
  last answer took (a quarter of a second to ten) between askings made
  because files changed; asked outright it answers at once. More than
  5,000 changed paths are passed on as "anything may have changed". **The
  Explorer reads again only the open folders something changed in**
  (`FilesChanged` in `ExplorerPane.cs`). Before, every batch of changes
  read the git graph and every folder ever opened again, a few times a
  second for as long as a build ran.
- **Quick Open looks for files off the window's thread**
  (`ShowQuickOpen`, `PaletteController.ShowAsync`). Return pressed before
  the list for what was typed has come chooses from that list when it
  comes, or after two seconds from what is shown.
- **What is installed is looked at again when the Extensions pane
  opens** (`ExtensionCatalog.LookAgain`): the folder's own date is asked
  for off the window's thread, and if it has changed the folder is read
  again. Nothing that runs is restarted for it. Through 0.3.5 the date
  was asked for on the window's thread at every asking.
- **The watchdog asks the window's thread at the priority `Loaded`**
  (`Perf.Watch`), the lowest that Windows Presentation Foundation never
  puts off. One lower, at the priority named for input, a task also
  waits for as long as input is waiting to be read, and every key in a
  palette logged a wait of 60 to 125 ms with nothing held up.
  `UTOPIA_WAITS_MS` names a threshold other than 200 ms, for hunting
  what is shorter. `Perf.Doing` names what the thread was at, and
  `Perf.Count` counts things that cost (`did[label]` after `waits:`).
- **Paths**: a file is always written Windows' way with a capital drive
  letter (`Paths.Canonical`), because panes are told apart by it; a path
  inside a workspace is written with "/" as git writes one, and the core
  gives them that way on Windows too (`fsops::slashed`).

## Conventions

- Commit messages end with the co-author line for the Claude model doing
  the work.
- Before committing: scan the diff for keys and tokens, make sure no
  temporary probe code is left, run the tests, and update **Current state**.
- Never commit `core/target/`, `build/`, `app/**/bin|obj` or `app/runtimes/`.
- **Nothing of the owner's own setup goes in git**: no real names, account
  emails, hostnames, employer, or paths under the profile folder. Use
  `corp.example`, `jdoe`, `ACME` in docs, tests and fixtures, and write
  "the owner" in these notes. Builds must not carry the build machine's
  paths (the build scripts rewrite them and the package step refuses a
  build that still names the profile folder).
- **The licence is proprietary** (`LICENSE`), as for every repository on
  the account. Third-party components keep their own licences
  (`app\Utopia\Licenses`).
- Scripts are PowerShell (`.ps1`, CRLF, ASCII). Everything else is LF.
- Never run the app on the owner's real settings in a check:
  `UTOPIA_SUPPORT_DIR` points it at another folder.
- Never stop every `Utopia` process: filter by the build's path.
- Core changes are written so the Mac repository can take them unchanged,
  and listed under "For the Mac repository".

- C# is written without XAML (only `App.xaml`): every view is code. Icons
  are glyphs of Segoe Fluent Icons, written as `\uXXXX` escapes
  (`Icons` in `Theme.cs`), never as the characters themselves.

## Toolchain and commands

Windows 10 or 11, ARM64 or x64. `rustup` with the
`aarch64-pc-windows-msvc` and `x86_64-pc-windows-msvc` targets, the .NET 10
SDK, Inno Setup 7 (`winget install --id JRSoftware.InnoSetup.7 -e --custom
/CURRENTUSER`). No GitHub CLI and no Node.js are needed to build.

```powershell
tools\build.ps1                         # core and app, for this PC
tools\build.ps1 test                    # cargo test, then dotnet test
tools\build.ps1 app -Restart            # rebuild and relaunch
tools\build.ps1 core package            # build\release: setup.exe, .iso, .zip
tools\build.ps1 core package -Arch x64
tools\build.ps1 feed                    # the signed update-feed.json
tools\publish.ps1 -DryRun               # every check, nothing sent
tools\publish.ps1                       # the release (draft, files, publish)
tools\make-icon.ps1                     # only after changing the icon
node tools\e2e\test-exthost.js          # the extension host, without the app
tools\e2e\test-panes.ps1                # the window and its opening, menus, resizing, a terminal, load, pages
```

The last one opens windows and moves the pointer for about six minutes,
and holds the Alt key down three times, each time only after finding that
its own window is the one in front.
Extensions need Node.js, and where there is none the copy inside VS Code
does: `ELECTRON_RUN_AS_NODE=1` and `Code.exe` in place of `node` (the panes
check finds it by itself; a trial run needs that variable and `nodePath` in
its `state.json`). Without the variable `Code.exe` opens VS Code.

**Never right-click a terminal in a check**: it pastes the clipboard, which
is the owner's and may be a command. And send no keys without asking first
which window is in front: the owner's own Utopia may be.

A check of the app itself: `UTOPIA_SUPPORT_DIR=<a new folder>` and
`UTOPIA_RUN=<steps>` (`app\Utopia\MainWindow.Run.cs` lists the steps; they
log to `utopia.log` in that folder as `run: ...`). `capture:<png>` is a
picture of the window, `termtype:`/`termtext` type into and read a
terminal, `panes` and `status` say what is open. `layout:<label>` says the
tree of panes in words and where each group is, `stretch:x,y` the part of
a line a drag with Alt there would move, and `drag:x1,y1,x2,y2` (with
`,alt`) drags a line without touching the pointer: it calls what the
mouse's handlers call. `realdrag:` and `realhover:x,y` use the real
pointer and the real Alt key, for the handlers themselves. `termstats:<label>`
says what the terminals have cost the window's thread since it was last
asked (bytes taken in, turns, drawings, and how promptly the thread
answered), `termtypeall:` types into every terminal, `termpaste:N` pastes
N kilobytes and says how long the call kept the thread, and
`memory:<label>` tidies the memory and says how much is held and how many
panes of each kind are still alive. `idle:<label>` says how long work
left for an idle moment waited, `expand:<folder>` opens a folder in the
Explorer, `exthost:run <command> <numbers>` runs a command of an
extension's (the fixture's `fixture.flood` and `fixture.problems` make
the loads), and `extension:installed <label>` says which extensions
Utopia has itself, as last read. Two copies form an
alliance on one PC with `UTOPIA_ALLIANCE_PORT` and the `alliance:` steps;
`alliance:obey <file>` does the steps appended to a file, a line each.
This machine's clock steps backwards now and then: build with
`--no-incremental` (the scripts do).

**How long the start took, and what kept the window waiting, are in the
log** (`Support\Perf.cs`), on the owner's PC as on a trial: `start: the
window was shown after N ms (before the app .., the look of Windows ..,
...)`, then when it was drawn, when what was open was put back, when the
extensions were ready and a terminal had its first words; and `ui: kept
waiting N ms: <what>` whenever the window's thread took a fifth of a
second or more to answer. **A slow start is read there first.**
`waits:<label>` in a scripted run says how many such waits there were
since it was last asked, and `themes:<label>` the themes on offer.
`tools\e2e\slow-file.ps1` makes a file slow to open, as software that
checks files does: the next program to open it waits until it is let go.
`UTOPIA_HOME_DIR`, taken only in a run on a settings folder of its own,
names the folder where VS Code's extensions are looked for.

## Updates

The Heracles design: `tools\update-config.json` names the repository, the
feed's address and the public half of the update key; "package" writes the
last two beside the program as `Utopia.update.json`; "feed" signs
`update-feed.json` with the private half, which is in the Windows
credential store of the account that makes releases
(`utopia-windows-update-key`) and nowhere else. **There is one key. Never
make a second while the first exists; a lost key means every installed
copy is replaced by hand.** `tools\update-key.ps1 -Export <file>` writes it
out for safe keeping.

What is this repository's own, because it is private: GitHub answers "not
found" to a stranger for the feed and for the archives. So the app
(`Updates\Updater.cs`, `Support\GitHub.cs`) and the scripts
(`Save-PublishedFeed` in `tools\update-signing.ps1`) ask as anybody would
first, and on 404 again through the API with the sign-in the PC has
(`gh auth token`, else `git credential fill`, never a prompt). If the
repository is ever made public, nothing needs changing.

## Parity with the Mac app

Everything in the Mac app at 0.3.6 is here, except:

- Alliance's notices are not system notifications (see Decisions).
- Find and Replace in a file asks for both texts and replaces every match;
  the Mac has a replace bar.
- `nodePath` (where Node is, for the extension host) is read from
  `state.json` but has no row in Settings.
- An extension's `env.openExternal` opens http, https and mailto addresses
  only.
- A part of the saved Alliance state that cannot be read costs the whole
  of `state.json` (it is kept as `state.unreadable.json`); the Mac drops
  only that part. It takes editing the file by hand to get there.
- The Mac's `update.offer` core method is not used: the Windows update
  design is Heracles' (a signed feed), not the Mac's (GitHub's API and a
  code signature).
- The Mac's mends of the window's top strip (its height after a resize) and
  of programs an extension was unpacked with (their permission to run) have
  no counterpart: the first is laid out by WPF (and checked), the second
  does not exist on Windows. `vsix.repair` is in the core and not called.
- Reset Layout keeps extensions' pages and diffs open, as it does files; the
  Mac drops their tabs.
- Of an extension's tab icon in SVG, the plain shapes are drawn
  (`SvgIcon.cs`); masks, text and gradients are not.
- Of the Mac's checks of resizing, one has no counterpart: that the views a
  drag began in last until it ends. It guards a fault of the Mac's own
  making (a view let go while its press is still being followed), which
  cannot happen where the dock follows the drag (see Decisions).
- The Mac's check of opening makes an extension's manifest a pipe. Windows
  has no pipe that is a file in a folder, so here the manifest is held
  under an exclusive opportunistic lock (`tools\e2e\slow-file.ps1`),
  which makes whoever opens it wait just the same.
- The theme chooser lists what is known and follows a reading made off
  the window's thread; the Mac's reads every manifest again, on its main
  thread, each time it opens. And the window is shown before its panes
  (see Decisions).
- What 0.3.6 mends beyond the themes was found by measuring here, and the
  Mac was not measured for it: helper programs' messages, the output
  channels, git after files change and Quick Open (see Decisions; "For
  the Mac repository" has what was read in its Swift). The terminal is
  this app's own, so its mends have no counterpart there.
- `scripts/test-alliance.sh` has no Windows form. Its rules are the unit
  tests in `AllianceRulesTests.cs`; what two copies do together was
  checked by hand (see "Not verified").

## For the Mac repository

The core here is the Mac's at `079900b` (which differs from `2ecba21` in
its version number alone) with these changes, each written
so that the Mac repository can take it as it is:

- `Cargo.toml`: `cdylib` among the crate types, for the DLL.
- `fsops.rs`: `slashed(path)`, a relative path written with "/" on every
  system; `fuzzy.rs` and `search.rs` use it.
- `git.rs`: Homebrew's folders are added to PATH only off Windows, and git
  is started without a console window (`rpc::quiet`).
- `rpc.rs`: `quiet` (no console window for a helper program), `end` (a
  helper is ended with the programs it started, by `taskkill /T` on
  Windows), `login_env` on Windows is the process's own environment, and
  the tests use `cmd` where there is no `/bin/sh`.
- `alliance.rs`: two tests take "connection reset" as well as "closed".

And the extension host (`Resources\exthost`; the published Windows 0.3.3
has none of this):

- `types.js`: `Uri.fsPath` on Windows is `c:\folder\file`, as VS Code
  gives it, where the Mac's returned the URI's path (`/c:/folder/file`),
  which no program on Windows can open. Unchanged on other systems.
- `host.js`: globs are matched against paths written with "/"
  (`slashed`), and a file is found to be inside a workspace folder by the
  system's own separator. Which extension asks for `vscode` is told by its
  folder without regard to capitals on Windows (`inside`), and `env.shell`
  there is `ComSpec`.
- `views.js`: the address of a file on another computer keeps that
  computer's name (`/file//server/share/...`). Nothing changes where a file
  has no such name.

- Mended in both files, and as wrong on the Mac (found by a review here, each
  with a check in `test-exthost.js`): a view starts its extension although
  the extension does not say `onView` (VS Code has not asked for it since
  1.74); a page waits for its own extension to start and not for all of
  them; a view closed while its extension starts can be opened again; a diff
  has both texts as they are now; `workspace.fs` copies and moves to and
  from an extension's own file system; a tab's icon is the one for the
  theme in use.

Three more are in the Mac's Swift, by reading it, and mended here in C#: an
extension that closes "the active editor" closes a terminal if that is the
active pane (`ActiveDocument`); a change of a tab's title or unsaved mark is
not told to the extensions (`PaneChanged`); and a page whose extensions were
restarted while another workspace was in front stays empty on return
(`Loaded` in `WebviewPane`).


Found for 0.3.6 by making files slow to open here, and the same in the
Mac's Swift by reading it (not measured on a Mac). Its 0.3.6 took the
themes off the main thread; these are still on it before the first window
or just after:

- `ExtensionCatalog.registerLanguages()` in `App.swift` reads the manifest
  of every installed extension before the window is made. One manifest
  held for three seconds held the window here for three seconds.
- A file that was open is read on the main thread as its pane is made
  (`Data(contentsOf:)` in `EditorPane.swift`), for every group that shows
  a file.
- The extension host's start reads this installation's id and extensions'
  settings and starts Node on the main thread (`ExtensionHost.start`),
  just after the window is shown and before it is first drawn.
- The theme chooser, and the installing and removing of an extension,
  still call `reloadCatalog()`, which reads every manifest on the main
  thread: the wait the first window had, at those moments.

And the tests, `tools\e2e\test-exthost.js` with its fixture: they run on
both systems, and the picture a page must not see is a real one. The Mac's
check asks for `/etc/hosts` as a picture, which would not show even if the
page were allowed to read it.

## Not verified

Checked on this PC (Windows 11 on ARM64), by scripted runs on trial
folders and by looking at pictures of the window: the window, workspaces,
the dock (tear off, split, gather), explorer, editor with colours, search,
changes and diffs, the git graph, a PowerShell and a cmd terminal, the
palettes, settings, theme switching, the keyboard pane, and Alliance
between two copies on one PC (forming with the six digits, a counterpart,
a program started on the worker and shown on the prime, typing into it,
ending it, leaving).

Checked for 0.3.4, the same way: the extension host (on VS Code's Node 24),
pages in tabs and as side views, their files, messages, links, menus and
themes, pages without scripts, diffs, pages after a restart of the
extensions and of the app, a page torn off and gathered, a palette and a
drag over a page, real typing in a page with the app's shortcuts from
inside it, and a page whose renderer, or whose whole engine, was ended under
it. Claude Code's own extension (2.1.337, the one in this PC's VS Code)
opens its chat and shows its sign-in page.

Checked for 0.3.5: the layout's rules by the Mac's own checks (28 tests),
and in the real window by `test-panes.ps1`: the stretch a drag with Alt
would move, a plain drag, a drag with Alt on a line with no crossing and
on one stretch of a line with one, the snap, a click and a drag of one
point that change nothing, and the sizes after a restart; then the same
with the real pointer and the real Alt key (the colour on a line while Alt
is held and gone when it is let go, a snap, a regrouping, a plain drag).
The colour was looked at in a picture.

Checked for 0.3.6, the start: on a trial folder with the nine extensions
the owner's copy has and a workspace with an Explorer, a file, a terminal,
the git graph, the settings, a page and Claude's pane, eight starts each
of the code before and after in turn. The window was drawn after 639 ms
before and 376 after (the least 613 and 361), and its thread was first
idle, with everything put back, after 641 and 544. With a file held for
three seconds by `slow-file.ps1`, the window was drawn after 3,454 ms
before (an installed extension's manifest), 3,324 (a file that was
open) and 3,716 (the installation's id, read as the extension host
starts), and after 376 to 406 ms now for each of them, with no wait of
the window's thread. `test-panes.ps1` has these as its "opening" part
(16 checks, with an extension put in the folder by hand).

Checked for 0.3.6, of the terminal: a program printing two million lines
in a small pane and in one of 180 by 47, three terminals printing at once
with the window resized meanwhile, a full-screen repaint sixty times a
second, a line of three million characters, a paste of eight megabytes,
and the real pointer moved about while a terminal floods; and that panes
opened and closed many times are let go (`memory:`). `test-panes.ps1`
floods a terminal and pastes into it at every run.

Checked for 0.3.6, in use: an extension's page sending 120 messages of
400 KB while 4,000 lines are printed (one wait of 2,967 ms before, none
after), 20,000 lines to one channel (12.7 GB handed out before, about 60
MB after), 12,000 files churned in a folder git ignores beside a tree of
15,000 it has not seen, in a workspace of 50,000 files (17 readings of
the git graph and 60 folder listings in 20 batches before; 3 and 10 in
the whole run after), and files of 4.9 and 6.7 MB typed into and opened
(71 to 376 ms on the window's thread before, under 50 after).
`test-panes.ps1` has these as its "load" part (16 checks), with a change
and a commit made outside the app that the panes must still hear of.
Loads that showed nothing: a copy left alone for half a minute, a git
graph of 3,000 commits, a search over 30,000 files, an Explorer with 300
folders, a Python and a YAML file with the owner's nine extensions awake,
1,800 reports of problems.

Checked for 0.3.6, of the three together (they were made apart, by three
agents, and merged): a terminal and an extension flooding at once, with
no wait of the window's thread, work left for an idle moment answered in
0 ms, every message answered and the terminal stopped by its key; and
six starts on the trial folder, the window drawn after 359 to 404 ms and
its thread first idle, with everything put back, after 487 to 562.

Not checked, because this PC has no language server
and no second machine to hand, or because it needs a person:

- **A terminal's output on a worker and on its prime under load**: the
  rings were timed by themselves, and no run on another machine was
  flooded. **Claude Code itself printing**: the loads were programs
  written to print as it does.
- **What the owner's lag was**: their workspace is small, and a trial has
  no sign-in for Claude Code, so their session could not be made again.
  What fits it is a terminal or Claude's pane printing, and an extension
  saying a great deal; `ui: kept waiting` in the installed copy's log
  will name whatever is left.
- **Alliance with long messages**: `Transport.Settle` is in the unit
  tests, and no two copies were run with it. **A language server that
  is not an extension's**: none is on this PC. **What is still on the
  window's thread and was measured**: the starting of a helper program
  (95 ms, once each), the listing of a folder (145 ms for one of 20,000
  entries), a palette's first drawing (54 ms), and `Git.RunSync` in
  `AlliancePrime`.
- **Resizing in a pane window**: the dock there is the same class, and no
  check drags a line in one. **A hand on a mouse**: the real pointer was
  moved by the check, in three jumps. **A line beside an extension's
  page**: the page is a window of its own, which covers the handle's edge
  on its side, so the line is grasped from the other pane's side or on the
  line itself, and only the line's own point shows the accent colour. This
  was so for a plain drag before 0.3.5, and nobody has tried either.
  **A display that is not scaled by a whole number** (125 %, 150 %): the
  rules work in points and this PC is at 200 %.

- **A cold start**: the first start after the PC is switched on, or after
  Windows Defender has new definitions, when every file the app opens is
  read from the disk and checked. It cannot be had on demand without an
  administrator, and a fresh copy of the package started only 100 ms
  slower than a warm one, so nothing here says what the owner's slow
  start cost or how much of it is gone. What is known is what no longer
  waits for a file (above), and that the runtime's own files (200 MB,
  254 of them, of which a start loads perhaps a third) and the app's
  being unsigned are still checked by Windows before any of the app's
  code runs. **The log of the installed copy will say**: `start:` gives
  the time before the app's own code and each step after it.
- **A file put back that is slow for longer than a person waits**: its
  pane is empty and takes no typing until it has been read, which a
  check saw for five seconds; nobody has looked at it.
- **A conversation in Claude Code's chat**: the trial had no sign-in, so
  nothing was asked of it, no picture pasted into it, and no edit of its
  shown as a diff (the fixture's diff was).
- **Extensions that were not tried**: only the fixture and Claude Code were.
- **A PC without WebView2**: the pane says what is missing and where to get
  it, which nobody has seen happen.
- **Language servers and the debugger**: the code is the Mac's logic, and
  no server or adapter has been run against it here.
- **Claude Code itself in the Claude pane and as a worker's run**: a
  stand-in program was used (`cmd`), not `claude`.
- **An alliance with a Mac**: the records have the Mac's names (tested),
  the handshake is the core's own on both sides, but no Mac was on the
  other end. Nor has a run started by itself from GitHub's releases.
- **Dragging a pane with a real mouse**, dictation, an input method editor,
  a screen reader, a high-contrast theme, several monitors of different
  scaling.
- **x64**: built on ARM64. See "Current state" for what was run of it.

## Current state (update in every commit)

**0.3.6 (2026-12-23): the window opens sooner, and goes on answering
while programs print and extensions talk.** Level with the Mac's 0.3.6
(its two commits `681c381..079900b`: the themes extensions bring are read
after the window is shown), with what measuring found here beside it. The
measuring came first (`Support\Perf.cs`: the `start:` and `ui: kept
waiting` lines of the log). Then three agents worked apart, each in a
worktree of its own, on the start, on the terminal and drawing, and on
use under load; their branches were merged and checked together, and the
whole is one commit on `main`.

What it found and mended, each with its numbers under "Not verified" and
its reasons under "Decisions":

- **The start**: the window waited for the manifest of every extension
  (themes, as on the Mac, and languages), for each file that was open,
  and for the extension host's start. None of them is on its thread now,
  and the window is shown before its panes. Drawn after 639 ms before and
  some 375 after on the trial folder; with a file held for three seconds,
  after 3.3 to 3.7 s before and under 0.41 s after.
- **A terminal**: output taken in turns behind input, drawn at most once
  a frame, scrollback a ring, typing written by a thread of its own. A
  flood that kept the window still for up to six seconds leaves it
  answering in a millisecond.
- **Use under load**: helper programs' messages in turns, long ones
  handed over off the window's thread, a channel's text added in place,
  the panes told of git's news only, the Explorer reading only what
  changed, Quick Open off the window's thread.

**The slow start the owner sees was not made again here**: a warm start
was 0.6 s before any of this, and the first start after the PC is
switched on cannot be had on demand. The Mac's was half a minute and
more, from software that checks files as they are opened, and this PC
has Windows Defender doing that and some 65 extensions: the same cause
is the likely one, and it is gone, but nobody has timed it. The
installed copy's log will say (`start:`).

Tests: 310 in .NET (24 new: `TerminalLoadTests.cs`, `LagTests.cs`), 76
checks of the extension host (`test-exthost.js`) and 106 of the app
(`test-panes.ps1`: 16 of opening, 7 of a terminal and 16 of load are
new), all passing on the ARM64 build. **The 72 Rust tests were not run**:
the core is as it was but for its version number, and a test program
built afresh asks about the firewall (Alliance's tests listen), which is
the owner's to answer.

The release is `v0.3.6` on this repository: **published 2026-12-24 as
build 8**, from commit `952c6ac`, with the installer, the disc image and
the archive for each processor, the feed and the checksums. `main` is
ahead of it by this note.

What was run of the packages, on the ARM64 PC they were built on: **all
106 checks of `test-panes.ps1` on each package's folder**, the x64 one
under Windows' emulation, where the limits of the terminal and load parts
held as well; and four starts of each on the trial folder, the ARM64
package's window drawn after 351 to 474 ms and the x64 one's, emulated,
after 838 to 856 (one of those four logged a wait of 207 ms, which was
not looked into). **The installers were not run**, as before: the
owner's own copy is installed here under the same id, and a trial
install would take over its entry.

Every file on the release was compared with what was built (length and
SHA-256), and the tag is on `952c6ac`. And **a copy of the published
0.3.5 took the update**: on a trial folder, pointed at the published feed
(`--updater-feed`), it found 0.3.6, fetched and verified it with Install
Update pressed for it, and with Install and Restart pressed put it in
its own place and started again as 0.3.6 build 8. That start, of files
written a second before, is the nearest to a cold one that was had: the
window was drawn after 696 ms, 300 of them before the app's own code
ran, where a warm start has 70.

The owner's installed copy will be offered 0.3.6 by its daily look, or
from Help > Check for Updates.

The branch `perf-0.3.6` is kept on this PC and not pushed: the measuring,
the three agents' commits and the merges, 18 commits whose tree is that
of `952c6ac`. The agents' worktrees and their branches are gone.

The owner still has to keep a copy of the update key:
`tools\update-key.ps1 -Export <file>`, into a password manager, then
delete the file.

Next, in the order that seems most useful: read `start:` and `ui: kept
waiting` in the owner's own log after a day of use, and mend what they
name; hold a conversation in Claude Code's chat, with a picture and an
edit; take the mends under "For the Mac repository" to the Mac
repository; run `rust-analyzer` and a debugger; form an alliance with
the Mac; port `scripts/test-alliance.sh` as a PowerShell check under
`tools\e2e`; a replace bar; a row for `nodePath` in Settings.
