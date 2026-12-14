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

**The Mac app is the behavioural reference**, at its commit `9b65367`
(its 0.3.3, 2026-12-14). Its repository is cloned beside this one
(`..\ProjectUtopia`, https://github.com/tacticalbadger/ProjectUtopia,
**private**). Read it; never add it as a remote here and never push to it.
Its working tree may be behind: `git fetch origin` there, then read from
`origin/main` (`git show origin/main:Sources/Utopia/DockView.swift`,
`git log --oneline 9b65367..origin/main` for what is new since). When
this file is silent, do what the Mac app does.

**A Windows version carries the Mac's number**, as Heracles does: this app
at 0.3.3 does what the Mac app does at 0.3.3, except for what "Parity with
the Mac app" below lists.

**One branch: `main`.** The owner asked for the first port to be committed,
pushed and released (2026-12-14); after that, commit when the owner asks
and push when the owner says. A run started by Alliance (see the Mac's
README) is the owner's standing request to bring the app level with the
lead's new version, commit and push it, build the release and leave it on
GitHub as a **draft**, and publish nothing.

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
```

A check of the app itself: `UTOPIA_SUPPORT_DIR=<a new folder>` and
`UTOPIA_RUN=<steps>` (`app\Utopia\MainWindow.Run.cs` lists the steps; they
log to `utopia.log` in that folder as `run: ...`). `capture:<png>` is a
picture of the window, `termtype:`/`termtext` type into and read a
terminal, `panes` and `status` say what is open. Two copies form an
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

Everything in the Mac app at 0.3.3 is here, except:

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
- `scripts/test-alliance.sh` has no Windows form. Its rules are the unit
  tests in `AllianceRulesTests.cs`; what two copies do together was
  checked by hand (see "Not verified").

## For the Mac repository

The core here is the Mac's at `9b65367` with these changes, each written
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

And the extension host (`Resources\exthost`), changed after the 0.3.3
release was built, so the published 0.3.3 has the Mac's files as they
were:

- `types.js`: `Uri.fsPath` on Windows is `c:\folder\file`, as VS Code
  gives it, where the Mac's returned the URI's path (`/c:/folder/file`),
  which no program on Windows can open. Unchanged on other systems.
- `host.js`: globs are matched against paths written with "/"
  (`slashed`), and a file is found to be inside a workspace folder by the
  system's own separator.

## Not verified

Checked on this PC (Windows 11 on ARM64), by scripted runs on trial
folders and by looking at pictures of the window: the window, workspaces,
the dock (tear off, split, gather), explorer, editor with colours, search,
changes and diffs, the git graph, a PowerShell and a cmd terminal, the
palettes, settings, theme switching, the keyboard pane, and Alliance
between two copies on one PC (forming with the six digits, a counterpart,
a program started on the worker and shown on the prime, typing into it,
ending it, leaving). The Rust tests (72) and the .NET tests (229) pass.

Not checked, because this PC has no Node.js, no language server and no
second machine to hand, or because it needs a person:

- **The extension host**: never run on Windows. Reading it found that
  `Uri.fsPath` gave `/c:/...` on Windows, so in the published 0.3.3 an
  extension that opens a file by its path will fail. That is mended on
  `main` (see "For the Mac repository"), unrun: the mend goes out with the
  next release, once somebody has run an extension with Node.js here. The
  rest of the two files has been skimmed for "/" only, not read through.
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

**0.3.3, the first Windows version (2026-12-14).** The whole Mac app is
ported: see "Parity with the Mac app" for what differs and "Not verified"
for what nobody has tried yet. Packages for ARM64 and x64 are made by
`tools\build.ps1`, and the release is `v0.3.3` on this repository:
**published 2026-12-14 as build 2**, from commit `7d089a5`, with the
installer, the disc image and the archive for each processor, the feed
and the checksums. `main` is ahead of it by the mend to the extension
host's paths (see "For the Mac repository"); nothing else.

What was run of the packages, on the ARM64 PC they were built on: both
folders were started on a trial settings folder and passed the same
scripted run (a workspace, a file with its colours, a command typed into
a terminal, a search), the x64 one under Windows' emulation; it has not
run on an x64 PC. The ARM64 installer was run silently into a folder of
its own and uninstalled again: the files, the Start menu entry and the
key under "Installed apps" came and went, and nothing was left. The
app's signed-in call to GitHub's API was run against this repository
(`github:` in `UTOPIA_RUN`).

After the release was out: every file on it was compared with what was
built (its length and its SHA-256 as GitHub gives them, and the ARM64
installer fetched whole), and the packaged ARM64 copy was pointed at the
published feed (`--updater-feed`, on a trial folder): the address
answered "not found", it asked again with this PC's sign-in, took the
feed's signature, and said it is the newest version there is. No copy has
yet updated itself from a published release: there has only been one. The
next release is the first that an installed copy will be offered, so
watch that one happen (Heracles has `tools\e2e\check-update.ps1` and
`check-published-update.ps1` to port for it).

The owner still has to keep a copy of the update key:
`tools\update-key.ps1 -Export <file>`, into a password manager, then
delete the file.

Next, in the order that seems most useful: run the extension host with
Node.js (its paths were mended unrun) and read the rest of `host.js`; run
`rust-analyzer` and a debugger;
form an alliance with the Mac; port `scripts/test-alliance.sh` as a
PowerShell check under `tools\e2e`; a replace bar; a row for `nodePath` in
Settings.
