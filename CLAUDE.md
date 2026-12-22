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

**The Mac app is the behavioural reference**, at its commit `681c381`
(its 0.3.5, 2026-12-19). Its repository is cloned beside this one
(`..\ProjectUtopia`, https://github.com/tacticalbadger/ProjectUtopia,
**private**). Read it; never add it as a remote here and never push to it.
Its working tree may be behind: `git fetch origin` there, then read from
`origin/main` (`git show origin/main:Sources/Utopia/DockView.swift`,
`git log --oneline 681c381..origin/main` for what is new since). Its
`docs/superpowers/specs` has the design of each larger thing. When
this file is silent, do what the Mac app does.

**A Windows version carries the Mac's number**, as Heracles does: this app
at 0.3.5 does what the Mac app does at 0.3.5, except for what "Parity with
the Mac app" below lists.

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
tools\e2e\test-panes.ps1                # the window, the panes' menus, resizing panes, extensions' pages
```

The last one opens windows and moves the pointer for about three minutes,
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
pointer and the real Alt key, for the handlers themselves. Two copies form an
alliance on one PC with `UTOPIA_ALLIANCE_PORT` and the `alliance:` steps;
`alliance:obey <file>` does the steps appended to a file, a line each.
This machine's clock steps backwards now and then: build with
`--no-incremental` (the scripts do).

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

Everything in the Mac app at 0.3.5 is here, except:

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
- `scripts/test-alliance.sh` has no Windows form. Its rules are the unit
  tests in `AllianceRulesTests.cs`; what two copies do together was
  checked by hand (see "Not verified").

## For the Mac repository

The core here is the Mac's at `681c381` (which differs from `2ecba21` in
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

Not checked, because this PC has no language server
and no second machine to hand, or because it needs a person:

- **Resizing in a pane window**: the dock there is the same class, and no
  check drags a line in one. **A hand on a mouse**: the real pointer was
  moved by the check, in three jumps. **A line beside an extension's
  page**: the page is a window of its own, which covers the handle's edge
  on its side, so the line is grasped from the other pane's side or on the
  line itself, and only the line's own point shows the accent colour. This
  was so for a plain drag before 0.3.5, and nobody has tried either.
  **A display that is not scaled by a whole number** (125 %, 150 %): the
  rules work in points and this PC is at 200 %.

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

**0.3.5 (2026-12-22): Alt-drag a line to resize one pane at a time**, level
with the Mac's 0.3.5 (its ten commits `2ecba21..681c381`). New here:
`Model\DockResize.cs` (the sizes of panes in points, the stretches of a
line, a stretch made a line of its own, a line moved while the panes beyond
it keep their size), the gesture, the accent colour on a stretch and the
dock following the drag in `Dock\DockView.cs`, five steps for a scripted
run (`drag`, `stretch`, `layout`, and with the real pointer `realdrag` and
`realhover`), `DockTests.cs`, and the "resizing" part of
`tools\e2e\test-panes.ps1`. A plain drag does what it did, and a layout
made with Alt is an ordinary layout, saved and read as before. The core is
unchanged but for its version number.

Tests: 72 in Rust, 286 in .NET (28 of them the layout's), 76 checks of the
extension host (`test-exthost.js`) and 67 of the app (`test-panes.ps1`, 27
of them resizing), all passing on the ARM64 build. **This PC has Node.js
now** (26.15), so both checks ran on it and not on the copy inside VS Code,
for the first time. The Rust tests were run before the core's version
number was changed, which is all that changed in it: a test program built
afresh asks about the firewall (Alliance's tests listen), and that question
is the owner's to answer.

The release is `v0.3.5` on this repository: **published 2026-12-22 as
build 6**, from commit `9871871`, with the installer, the disc image and
the archive for each processor, the feed and the checksums. `main` is ahead
of it by this note and by one sentence of `docs\release-notes\0.3.5.md`,
which was put right after the commit and before the feed was signed: the
release's notes and the feed have the sentence as it is now, and the
tagged commit has it as it was ("a pane is never made smaller than
before", which could be read as saying that no pane shrinks).

What was run of the packages, on the ARM64 PC they were built on: **all 67
checks of `test-panes.ps1` on each package's folder**, the x64 one under
Windows' emulation, with the real pointer and the Alt key in both. (For
0.3.4 that check could only be run on the development build.) **The
installers were not run**, as before: the owner's own copy is installed
here under the same id, and a trial install would take over its entry.

Every file on the release was compared with what was built (length and
SHA-256), and the tag is on `9871871`. And **a copy of the published 0.3.4
took the update**: on a trial folder, pointed at the published feed
(`--updater-feed`, without which a run on a settings folder of its own
looks for nothing), it found 0.3.5, and with Install Update pressed for it
fetched and verified it, put it in its own place and started again as
0.3.5 build 6. The clock stepped back seven minutes in the middle of that,
as the log's times show, and nothing minded.

The owner's installed copy will be offered 0.3.5 by its daily look, or from
Help > Check for Updates.

The owner still has to keep a copy of the update key:
`tools\update-key.ps1 -Export <file>`, into a password manager, then
delete the file.

Next, in the order that seems most useful: hold a conversation in Claude
Code's chat, with a picture and an edit; take the mends under "For the Mac
repository" to the Mac repository; run `rust-analyzer` and a debugger; form
an alliance with the Mac; port `scripts/test-alliance.sh` as a PowerShell
check under `tools\e2e`; a replace bar; a row for `nodePath` in Settings.
