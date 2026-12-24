# Utopia for Windows

A code editor for Windows, written in C# (the app, WPF on .NET 10) and Rust
(the core). It is the Windows edition of the Mac app
([ProjectUtopia](https://github.com/tacticalbadger/ProjectUtopia)) and
carries the Mac app's version number: Utopia 0.3.6 for Windows does what
Utopia 0.3.6 for the Mac does. The core is the Mac's own, built for Windows.

![The app's icon](app/Utopia/Icon/Utopia.png)

What makes it different from the editors it borrows from:

- **Workspaces, not windows.** Every folder or repository you open becomes a
  tab in one window. Switching (click, `Ctrl+1` to `Ctrl+9`, or `Ctrl+R`)
  swaps the whole context (files, layout, terminals) and leaves the one you
  left running exactly as it was. Point Utopia at the folder that holds your
  projects and every one of them is offered in the switcher.
- **Panes go anywhere.** Explorer, search, changes, the git graph, terminals,
  Claude, problems, the debugger and every open file are all tabs. Drag a tab
  onto another group, onto an edge of a group to split it, onto an edge of
  the window, or right out of the window, where it becomes a window of its
  own that takes more panes. Drag the line between two groups to resize
  them; hold `Alt` to move only the stretch of the line under the pointer
  and leave the panes beyond it as they are.
- **VS Code's themes and extensions.** Utopia reads VS Code's theme format
  directly, and runs VS Code extensions in an extension host of its own
  (which needs Node.js). The Extensions pane installs them from the Open VSX
  registry, and can switch on, one at a time, the extensions of a VS Code
  installed on the same PC. The web pages an extension draws, such as Claude
  Code's chat, open as panes: right-click in any pane and choose
  **Extensions**.
- **Code intelligence built in.** Utopia speaks the Language Server Protocol
  and starts the servers already on your PC (`rust-analyzer`, `clangd`,
  `gopls`, `pyright` and others).
- **Debugging.** Breakpoints, the call stack, variables and a console, through
  the Debug Adapter Protocol.
- **A git graph built in.** Branch lanes, labels, each commit's files and
  diff, and checkout, branch, cherry-pick, revert, reset, stash, fetch, pull
  and push.
- **Claude Code in a pane.** The Claude pane runs your own `claude` in the
  workspace folder. `Ctrl+Alt+K` sends it the current selection.
- **Every shortcut is yours.** The Keyboard Shortcuts pane lists every
  command; press the keys you want for it.
- **It keeps itself up to date** from this repository's releases.
- **Alliance: one machine works through another.** Utopia on the machine you
  work at shows where each app's port on another machine stands, and runs
  Claude Code there to bring it level. A PC can be the prime or a worker, and
  the other machine can be a Mac.

## Installing

Download from [Releases](https://github.com/tacticalbadger/Utopia-Windows/releases):
`win-x64` for most PCs, `win-arm64` for Windows on ARM.

- `Utopia-<version>-win-<arch>-setup.exe` installs it for you alone, with no
  administrator, and adds it to the Start menu.
- `Utopia-<version>-win-<arch>.iso` is a disc image holding the same
  installer and the app's folder.

The app is not code-signed: if Windows shows "Windows protected your PC",
choose **More info**, then **Run anyway**. It needs Windows 10 version 2004
or newer, or Windows 11. Git is needed for everything it does with a
repository, Claude Code for the Claude pane, and Node.js for extensions
that run code. The pages of extensions are drawn by Microsoft Edge WebView2,
which is part of Windows 11 and of most copies of Windows 10; a pane that
needs it says so where it is missing.

Settings and the list of workspaces are kept under `%APPDATA%\Utopia`, the
log, what is known about updates and what the web view keeps for the pages
of extensions under `%LOCALAPPDATA%\Utopia`.

## Updates

An installed copy looks for a new version once a day and from **Help >
Check for Updates**, shows what changed, downloads it, and replaces its own
folder when you agree or when you quit. It takes an update only if the feed
that announces it (`update-feed.json` on the newest release) was signed with
this repository's update key.

This repository is private. So a copy asks for the feed and the archive
first as anybody would, and when GitHub answers "not found", again through
the GitHub API with the sign-in the PC already has: the GitHub CLI's
(`gh auth token`) or Git's (Git Credential Manager). It never asks for a
password itself, and says so when it finds no sign-in.

## Extensions

Themes, language features, linters, formatters, debug adapters and tasks
work, and so do the web pages an extension draws. Right-click in any pane and
choose **Extensions**: the menu lists what each extension opens, its side bar
views and its other commands. A page opens in the group you clicked, is an
ordinary pane from then on, and is there again after a restart if its
extension can restore it. The Extensions pane has an **Open** button for the
same thing. Diffs an extension proposes open as panes too.

A page can read only the files its extension allows it, and opens links in
your browser.

Custom editors, tree views in the side bar, notebooks and the test explorer
do not appear. Such calls are accepted and ignored, so an extension that also
has language features still gives you those. The Output pane's "Extensions"
channel lists any part of the API an extension asked for that Utopia does not
have.

## Differences from the Mac app

- **Keys.** The Mac's Command is Ctrl, Option is Alt and Control+Command is
  Ctrl+Alt. A terminal that has the keyboard keeps Ctrl with a letter for
  the program in it, as a shell and Claude Code expect; the app's shortcuts
  with Shift, Alt, digits and function keys work there too.
- **Menus** are behind the button at the top left (`Alt+M`), so that the
  workspace tabs have the width of the window.
- **A terminal runs PowerShell** (PowerShell 7 if it is installed), or the
  shell named in Settings.
- **Alliance tells you things in the status bar**, and flashes the taskbar
  button when the app is not in front. The Mac uses system notifications.
- **A right-click in a terminal** copies or pastes, as in Windows' own
  console. With Ctrl it opens the pane's menu, which every other pane opens
  without.
- **Find and Replace** in a file replaces every match after asking; the Mac
  has a replace bar.

`CLAUDE.md` has the full list, with what has and has not been checked.

## Keyboard

Every shortcut can be changed in the Keyboard Shortcuts pane (`Ctrl+Alt+,`).

| Keys | Does |
| --- | --- |
| `Alt+M` | The menus |
| `Ctrl+R` | Switch workspace (the previous one is listed first) |
| `Ctrl+1` to `Ctrl+9` | Go to a workspace |
| `Ctrl+P` | Open a file by name (`name:42` goes to a line) |
| `Ctrl+Shift+P` | Command palette: every command, with its shortcut |
| `Ctrl+Shift+F` | Find in files |
| `Ctrl+\`, `Ctrl+Alt+\` | Split the active tab right, or down |
| `Alt`-drag a line between panes | Resize only the panes at that stretch of the line (see below) |
| `F12`, `Shift+F12` | Go to definition, find references |
| `F2`, `Ctrl+.`, `Alt+Shift+F` | Rename, quick fix, format |
| `Ctrl+Space` | Suggest completions |
| `F8`, `Shift+F8` | Next and previous problem |
| `F5`, `Shift+F5`, `F10`, `F11`, `Shift+F11`, `F9` | Start or continue, stop, step over, into, out, toggle breakpoint |
| `` Ctrl+` ``, `` Ctrl+Shift+` `` | Show the terminal, new terminal |
| `Ctrl+Alt+C`, `Ctrl+Alt+K` | Show Claude, send the selection to Claude |
| `Ctrl+Alt+T` | Choose a theme, with live preview |

### Resizing one pane at a time

Dragging a line between panes moves the whole line, and the panes on each
side share the change. Holding `Alt` changes only the panes that touch the
line where you drag it:

- Panes further away keep their size.
- Where a line arrives at the dragged line from both sides at the same place
  (a crossing), only the stretch on your side of the crossing moves. While
  `Alt` is held over a line, the stretch that would move is drawn in the
  accent colour, and it stays so for as long as it is dragged.
- A line being `Alt`-dragged snaps level with a line across from it, which
  makes a crossing. To make the Explorer wider than the pane below it,
  `Alt`-drag the line between those two until it snaps level with the line
  on the other side, then `Alt`-drag the line beside the Explorer.

Panes are rectangles that fill the window, so at a crossing one of the two
lines can be staggered, never both: staggering one makes the other move as a
single line there.

## Building

Needs Windows 10 or 11 (ARM64 or x64), the Rust toolchain (`rustup`, with
the `aarch64-pc-windows-msvc` and `x86_64-pc-windows-msvc` targets), the
.NET 10 SDK, and for packages Inno Setup 7.

```powershell
tools\build.ps1                         # the core and the app, for this PC
tools\build.ps1 test                    # the Rust tests, then the .NET tests
tools\build.ps1 run                     # start the build
tools\build.ps1 core package            # installer, disc image and archive
tools\build.ps1 core package -Arch x64  # and for the other processor
tools\build.ps1 feed                    # the signed feed that announces them
tools\publish.ps1                       # the GitHub release
```

The version is in `VERSION`; the build number is the commit count.

## Layout of the code

| Where | What |
| --- | --- |
| `core\` | The Rust core, as in the Mac repository, with the few changes Windows needed |
| `app\Utopia\` | The app: `MainWindow.cs` (the window), `Workspace.cs`, `Dock\` (panes, laid out by `Model\DockModel.cs` and `Model\DockResize.cs`, which need no window), `Panes\`, `Editor\`, `Terminal\`, `Code\` (language servers), `Debug\`, `Extensions\`, `Alliance\`, `Updates\` |
| `app\Utopia.Tests\` | The .NET tests |
| `Resources\exthost\` | The extension host, a Node program: the Mac's own files, with the few changes Windows needed |
| `tools\` | Build, package, key and release scripts, and the installer's script |
| `tools\e2e\` | Checks that run the real thing: `test-exthost.js` (the extension host, without the app) and `test-panes.ps1` (the window and how soon it opens, the panes' menus, resizing panes, a terminal and the window under load, and what extensions show) |
| `docs\release-notes\` | What each version's update window says |

## Checking a build without a person at the keyboard

Set `UTOPIA_RUN` to a list of steps separated by `;` and the app carries
them out after launch, for example
`open:C:\work\repo;wait:2;pane:gitGraph;capture:C:\temp\shot.png;quit`.
`UTOPIA_SUPPORT_DIR` points the run at a settings folder of its own, so that
it leaves yours alone. The steps are the Mac's, listed in
`app\Utopia\MainWindow.Run.cs`, with `alliance:` steps for two copies that
form an alliance on one PC (`UTOPIA_ALLIANCE_PORT` gives them a port).

How long the start took, and what kept the window waiting whenever it took
a fifth of a second or more to answer, are in the log
(`%LOCALAPPDATA%\Utopia\utopia.log`, or `utopia.log` in the settings folder
of such a run) as lines that begin `start:` and `ui: kept waiting`.

## Licence

Proprietary: see `LICENSE`. AvalonEdit, the text editing control, is its
authors' under the MIT License (`app\Utopia\Licenses\AvalonEdit.txt`), and
the WebView2 SDK is Microsoft's (`app\Utopia\Licenses\WebView2.txt`).
