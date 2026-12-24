<#
.SYNOPSIS
    Checks the window's bars, that the window opens without waiting for
    extensions or for the files that were open, the menus of the panes,
    resizing them by dragging the lines between them, a terminal that a
    program floods, that the window goes on answering under load, and the
    pages and diffs that extensions show.

.DESCRIPTION
        tools\e2e\test-panes.ps1 [-App <Utopia.exe>] [-Node <node.exe>] [-Keep]

    A copy of Utopia is started several times with a settings folder of its
    own and the extension in tools\e2e\fixtures, and driven by UTOPIA_RUN
    steps. It is the Mac's scripts/test-panes.sh, with the checks that only
    Windows needs.

    It opens Utopia windows on screen while it runs, moves the pointer for
    its clicks and for three drags of the lines between panes (and puts it
    back), holds the Alt key down for two of those drags and once more with
    the pointer resting on a line, and takes about three minutes. Leave the
    PC alone meanwhile: a window in front of Utopia's is not clicked, no key
    is sent unless Utopia's window is the one in front, and the check that
    needed either fails. It never clicks in a terminal, where a right-click
    pastes what is on the clipboard.

    -App    the build to check; build\app\win-<this PC> when not given
    -Node   the Node.js that runs the extensions. When not given: the one on
            the PATH, else the copy inside VS Code, which can act as one
    -Keep   leave the trial folder, and say where it is
#>
[CmdletBinding()]
param([string]$App = '', [string]$Node = '', [switch]$Keep)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2

$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if (-not $App) {
    $machine = [Environment]::GetEnvironmentVariable('PROCESSOR_ARCHITECTURE', 'Machine')
    $App = Join-Path $root "build\app\win-$(if ($machine -eq 'ARM64') { 'arm64' } else { 'x64' })\Utopia.exe"
}
if (-not (Test-Path $App)) { throw "there is no build at $App. Run: tools\build.ps1" }

$asNode = $false
if (-not $Node) {
    $found = Get-Command node -ErrorAction SilentlyContinue
    if ($found) { $Node = $found.Source }
    else {
        $Node = Join-Path $env:LOCALAPPDATA 'Programs\Microsoft VS Code\Code.exe'
        $asNode = $true
    }
}
if (-not (Test-Path $Node)) { throw 'Node.js was not found. Name it with -Node.' }

$work = Join-Path ([System.IO.Path]::GetTempPath()) ('utopia-panes-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$support = Join-Path $work 'support'
$folder = Join-Path $work 'folder'
$other = Join-Path $work 'other'
New-Item -ItemType Directory -Force (Join-Path $support 'extensions'), $folder, $other | Out-Null
Copy-Item -Recurse (Join-Path $PSScriptRoot 'fixtures\webview-extension') (Join-Path $support 'extensions\utopia-checks.webview-fixture-1.0.0')
[System.IO.File]::WriteAllText((Join-Path $folder 'a.txt'), "one`ntwo`n")
[System.IO.File]::WriteAllText((Join-Path $support 'state.json'), (@{ settings = @{ nodePath = $Node } } | ConvertTo-Json))
& git -C $folder init -q

. (Join-Path $PSScriptRoot 'slow-file.ps1')

$script:failed = 0
$script:count = 0
$script:lines = @()

function Write-Result([string]$what, [bool]$ok) {
    $script:count++
    if ($ok) { Write-Host "  ok    $what" }
    else {
        $script:failed++
        Write-Host "  FAIL  $what" -ForegroundColor Red
    }
}

# Carries the steps out in a fresh copy, and keeps what it logged. -Settings
# names a settings folder other than the usual one, and -HomeDir a folder for
# the copy to take as the home folder, where VS Code keeps its extensions.
# -Meanwhile is done beside the copy once its log has a line that matches
# -When, and -Seconds is how long the copy is given to quit by itself.
function Invoke-Steps([string]$steps, [string]$Settings = $support, [string]$HomeDir = '', [scriptblock]$Meanwhile = $null, [string]$When = '', [int]$Seconds = 90) {
    $log = Join-Path $Settings 'utopia.log'
    if (Test-Path $log) { Remove-Item $log }
    $set = @{ UTOPIA_SUPPORT_DIR = $Settings; UTOPIA_RUN = "$steps;quit" }
    if ($HomeDir) { $set['UTOPIA_HOME_DIR'] = $HomeDir }
    if ($asNode) { $set['ELECTRON_RUN_AS_NODE'] = '1' }
    $before = @{}
    foreach ($name in $set.Keys) {
        $before[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        [Environment]::SetEnvironmentVariable($name, $set[$name], 'Process')
    }
    try { $process = Start-Process -FilePath $App -PassThru }
    finally { foreach ($name in $set.Keys) { [Environment]::SetEnvironmentVariable($name, $before[$name], 'Process') } }
    $waited = [System.Diagnostics.Stopwatch]::StartNew()
    if ($Meanwhile) {
        while (-not $process.HasExited -and $waited.Elapsed.TotalSeconds -lt $Seconds) {
            if ((Test-Path $log) -and @(@(Get-Content $log -Encoding UTF8) -match $When).Count -gt 0) {
                & $Meanwhile
                break
            }
            Start-Sleep -Milliseconds 200
        }
    }
    if (-not $process.WaitForExit([Math]::Max(1000, $Seconds * 1000 - [int]$waited.ElapsedMilliseconds))) {
        $process.Kill()
        Write-Host '  (stopped: it did not quit by itself)'
    }
    $script:lines = @(Get-Content $log -Encoding UTF8)
}

function Assert-Logged([string]$what, [string]$pattern) { Write-Result $what (@($script:lines -match $pattern).Count -gt 0) }
function Assert-Absent([string]$what, [string]$pattern) { Write-Result $what (@($script:lines -match $pattern).Count -eq 0) }
function Get-LastState { return [string](@($script:lines -match 'run: state ') | Select-Object -Last 1) }

# Makes a file slow to open (slow-file.ps1 says how). Whatever checks files on
# this PC reads one that was just written, so it is read here first, and that
# reading is not the one that is made to wait.
function Hold-File([string]$path, [int]$Milliseconds = -1) {
    [void][System.IO.File]::ReadAllBytes($path)
    Start-Sleep -Milliseconds 300
    return New-SlowFile $path -Milliseconds $Milliseconds
}

# The longest the window was kept waiting, in milliseconds, as a
# "waits:<label>" step said it; a very long time if the step said nothing.
function Get-LongestWait([string]$label) {
    $line = [string](@($script:lines -match "run: waits\[$label\] ") | Select-Object -Last 1)
    if ($line -match 'longest=(\d+) ms') { return [int]$Matches[1] }
    return 1000000
}

# Two that must be the same, and two that must not be.
function Assert-Same([string]$what, $got, $wanted) {
    $ok = ("$got" -ne '') -and ("$got" -ne '-1') -and ("$got" -ceq "$wanted")
    Write-Result $what $ok
    if (-not $ok) { Write-Host "        got '$got', wanted '$wanted'" }
}
function Assert-Differ([string]$what, $one, $other) {
    $ok = ("$one" -ne '') -and ("$other" -ne '') -and ("$one" -ne '-1') -and ("$other" -ne '-1') -and ("$one" -cne "$other")
    Write-Result $what $ok
    if (-not $ok) { Write-Host "        got '$one' and '$other'" }
}

# What a "layout:<label>" step said: the tree's shape, then " | ", then each
# group as kind=x,y,width,height.
function Get-Said([string]$label) {
    $line = [string](@($script:lines -match "run: layout\[$label\] ") | Select-Object -Last 1)
    if ($line -match "run: layout\[$label\] (.*)$") { return $Matches[1] }
    return ''
}
function Get-Shape([string]$said) { return ($said -split ' \| ')[0] }
# Number N of the group whose first pane is of that kind (1 x, 2 y, 3 width,
# 4 height), and -1 when there is no such group.
function Get-Part([string]$said, [string]$kind, [int]$n) {
    if ($said -match " $kind=([0-9,]+)") { return [int](($Matches[1] -split ',')[$n - 1]) }
    return -1
}

# How many times the window was kept waiting for a fifth of a second or more
# during a part of a run that ended with "waits:<label>"; -1 when it was not said.
function Get-Waits([string]$label) {
    $line = [string](@($script:lines -match "run: waits\[$label\] ") | Select-Object -Last 1)
    if ($line -match 'count=(\d+)') { return [int]$Matches[1] }
    return -1
}
# How often something that costs was done in that part ("git status", "graph
# read", "folders listed", "file batches", "allocated"); 0 when it was not.
function Get-Did([string]$label, [string]$what) {
    $line = [string](@($script:lines -match "run: did\[$label\] ") | Select-Object -Last 1)
    if ($line -match "$what=(\d+)") { return [int]$Matches[1] }
    return 0
}

try {
    Write-Host 'window'
    Invoke-Steps ("open:$folder;frame:60,40,1000,700;chrome:small;frame:60,40,1300,900;chrome:grown;minimize;wait:1.5;frame:60,40,1000,700;" +
        'restore;wait:1.5;chrome:shrunk;zoom;wait:1;chrome:zoomed;zoom;wait:1;chrome:back')
    foreach ($name in 'small', 'grown', 'shrunk', 'zoomed', 'back') {
        $line = [string](@($script:lines -match "chrome\[$name\]") | Select-Object -First 1)
        $fits = $line -match 'inside=(\d+) bar=(\d+) dock=(\d+)\+(\d+) status=(\d+)\+(\d+)' -and [int]$Matches[2] -ge 28 -and [int]$Matches[2] -le 40 -and
            [int]$Matches[3] -eq [int]$Matches[2] -and [Math]::Abs([int]$Matches[3] + [int]$Matches[4] - [int]$Matches[5]) -le 1 -and
            [Math]::Abs([int]$Matches[5] + [int]$Matches[6] - [int]$Matches[1]) -le 1
        Write-Result "the bar is one line high and the rest fits: $name" $fits
    }

    # Finding the themes that extensions bring means opening every extension's
    # manifest, and a first read of one can be held up for a long time (by
    # software that checks files as they are opened, for one). Here the
    # manifest is held by slow-file.ps1: whoever opens it waits.
    Write-Host 'opening'
    $opening = Join-Path $work 'opening'
    $homeDir = Join-Path $work 'home'
    $slow = Join-Path $homeDir '.vscode\extensions\utopia-checks.slow-theme-1.0.0'
    New-Item -ItemType Directory -Force $opening, (Join-Path $slow 'themes') | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $slow 'themes\slow.json'), '{}')
    $manifest = Join-Path $slow 'package.json'
    [System.IO.File]::WriteAllText($manifest, '{"name":"slow-theme","publisher":"utopia-checks","version":"1.0.0","contributes":{"themes":[{"label":"Slow Fixture Theme","uiTheme":"vs-dark","path":"./themes/slow.json"}]}}')
    $held = Hold-File $manifest
    Invoke-Steps 'chrome:up;themes:early;waits:early' -Settings $opening -HomeDir $homeDir
    $asked = $held.Asked
    $held.Release()
    Assert-Logged 'the window opens while an extension''s themes cannot be read' 'chrome\[up\]'
    Write-Result 'and the app was trying to read them meanwhile' $asked
    Assert-Logged 'with the built-in themes on offer' 'themes\[early\] .*Utopia Dark'
    Assert-Absent 'and the extension''s not yet' 'themes\[early\] .*Slow Fixture Theme'
    Write-Result 'nothing kept the window waiting for them' ((Get-LongestWait 'early') -lt 1500)
    Assert-Logged 'the log says how long the start took' 'start: the window was shown after [0-9,]+ ms \(before the app '
    $held = Hold-File $manifest -Milliseconds 5000
    Invoke-Steps 'palette:themes;themes:before;wait:8;themes:after;dismiss' -Settings $opening -HomeDir $homeDir
    $held.Release()
    Assert-Logged 'the built-in themes are listed before the extension''s can be read' 'themes\[before\] .*Utopia Dark'
    Assert-Absent 'and the extension''s are not' 'themes\[before\] .*Slow Fixture Theme'
    Assert-Logged 'they are listed once they have been read' 'themes\[after\] .*Slow Fixture Theme'
    $chooser = @($script:lines | ForEach-Object { if ($_ -match 'themes\[(before|after)\] .*\(the chooser lists (\d+)\)') { [int]$Matches[2] } })
    Write-Result 'the theme chooser, open all the while, lists them as they arrive' ($chooser.Count -eq 2 -and $chooser[0] -gt 0 -and $chooser[1] -gt $chooser[0])
    # The same of what Windows read before its window as well: the manifest of
    # an extension Utopia has installed itself, and a file that was open.
    $own = Join-Path $opening 'extensions\utopia-checks.webview-fixture-1.0.0'
    New-Item -ItemType Directory -Force (Join-Path $opening 'extensions') | Out-Null
    Copy-Item -Recurse (Join-Path $PSScriptRoot 'fixtures\webview-extension') $own
    $late = Join-Path $folder 'late.txt'
    [System.IO.File]::WriteAllText($late, "read at last`n")
    Invoke-Steps "open:$folder;wait:1;file:late.txt;wait:1" -Settings $opening -HomeDir $homeDir
    $heldManifest = Hold-File (Join-Path $own 'package.json') -Milliseconds 6000
    $heldFile = Hold-File $late -Milliseconds 5000
    Invoke-Steps 'chrome:held;logline:1;waits:held;wait:7;logline:1' -Settings $opening -HomeDir $homeDir
    $askedManifest = $heldManifest.Asked; $askedFile = $heldFile.Asked
    $heldManifest.Release(); $heldFile.Release()
    Assert-Logged 'the window opens while an installed extension cannot be read' 'chrome\[held\]'
    Write-Result 'and while a file that was open cannot be' ($askedManifest -and $askedFile -and @($script:lines -match 'late\.txt line 1: \[\]$').Count -gt 0)
    Write-Result 'neither kept the window waiting' ((Get-LongestWait 'held') -lt 1500)
    Assert-Logged 'the file is shown once it has been read' 'late\.txt line 1: \[read at last\]$'
    Remove-Item $late
    # An extension put in the folder by hand while the app runs: what is installed
    # is kept as it was read, and looked at again when the Extensions pane is opened.
    Invoke-Steps 'extension:installed before;wait:4;extension:installed unseen;pane:extensions;wait:2;extension:installed after' -Settings $opening -HomeDir $homeDir -Meanwhile {
        $copy = Join-Path $opening 'extensions\utopia-checks.by-hand-1.0.0'
        Copy-Item -Recurse $own $copy
        $text = [System.IO.File]::ReadAllText((Join-Path $copy 'package.json'))
        [System.IO.File]::WriteAllText((Join-Path $copy 'package.json'), $text.Replace('"name": "webview-fixture"', '"name": "by-hand"'))
    } -When 'run: installed\[before\]'
    Assert-Absent 'an extension put in the folder by hand is not looked for at every turn' 'installed\[(before|unseen)\] .*utopia-checks\.by-hand'
    Assert-Logged 'it is found when the Extensions pane is opened' 'installed\[after\] .*utopia-checks\.by-hand'
    Remove-Item -Recurse -Force (Join-Path $opening 'extensions\utopia-checks.by-hand-1.0.0')

    Write-Host 'menus'
    $fixture = 'Extensions > \[Webview Fixture \| Open Fixture \| Show Fixture: Side View \| More Commands > \[Fixture: Show a Diff\] \| Manage Extensions'
    Invoke-Steps ('frame:60,40,1300,860;wait:2.5;rightclick:60,103;rightclick:150,560;rightclick:1150,250;rightclick:560,49;pane:settings;wait:1;rightclick:600,200;' +
        'file:a.txt;wait:1;rightclick:600,250;pane:sourceControl;wait:1;rightclick:120,130;pane:output;wait:1;rightclick:600,720')
    foreach ($place in @(
            @('60,103', 'a file in the explorer'), @('150,560', "the explorer's empty part"), @('1150,250', 'the Claude pane'), @('560,49', 'the tab bar'),
            @('600,200', 'the settings'), @('600,250', 'the editor'), @('120,130', 'the commit message'), @('600,720', 'the output'))) {
        Assert-Logged "extensions are offered in $($place[1])" "menu at $($place[0]): .*$fixture"
    }

    Write-Host 'resizing'
    $resize = Join-Path $work 'resize'
    New-Item -ItemType Directory -Force $resize | Out-Null
    $sized = 'frame:60,60,1400,900;wait:2'
    Invoke-Steps "open:$folder;$sized;dragdrop:claude,996,700;pane:search;split:down;wait:1;layout:built" -Settings $resize
    $built = Get-Said 'built'
    Assert-Same 'there is a layout to resize' (Get-Shape $built) 'row(column(explorer+sourceControl, search), column(gitGraph, row(terminal, claude)))'
    # x is the line beside the explorer; y1 the line under it; y2 the line under the git graph.
    $x = Get-Part $built 'explorer' 3
    $y1 = (Get-Part $built 'search' 2) - 1
    $y2 = (Get-Part $built 'terminal' 2) - 1
    $high = (Get-Part $built 'search' 2) + (Get-Part $built 'search' 4)
    Invoke-Steps ("$sized;stretch:$x,200;stretch:150,300;drag:$x,300,$($x + 40),300;layout:plain;drag:$($x + 40),300,$x,300,alt;layout:held;" +
        "drag:150,$y1,150,$y1,alt;layout:clicked;drag:150,$y1,150,$($y2 - 3),alt;layout:level;drag:$x,200,$x,200,alt;layout:pressed;" +
        "drag:$x,200,$($x + 1),200,alt;layout:nudged;stretch:$x,200;drag:$x,200,$($x - 30),200,alt;layout:stretch;drag:150,300,150,400,alt") -Settings $resize
    $plain = Get-Said 'plain'; $held = Get-Said 'held'; $clicked = Get-Said 'clicked'; $level = Get-Said 'level'
    $pressed = Get-Said 'pressed'; $nudged = Get-Said 'nudged'; $stretch = Get-Said 'stretch'
    Assert-Logged 'with no crossing, Alt would move the whole line' "stretch at $x,200 = $($x - 1),0,3,$high`$"
    Assert-Logged 'away from a line it would move nothing' 'stretch at 150,300 = none$'
    Assert-Logged 'at a crossing it would move the stretch alone' "stretch at $x,200 = $($x - 1),0,3,$y2`$"
    Assert-Same 'a plain drag moves the line' (Get-Part $plain 'explorer' 3) ($x + 40)
    Assert-Differ 'and shares the change with the pane beyond' (Get-Part $plain 'claude' 3) (Get-Part $built 'claude' 3)
    Assert-Same 'a drag with Alt moves the line' (Get-Part $held 'explorer' 3) $x
    Assert-Same 'and leaves the pane beyond as it was' (Get-Part $held 'claude' 3) (Get-Part $plain 'claude' 3)
    Assert-Same 'a click with Alt changes nothing' $clicked $held
    Assert-Same 'a line snaps level with the one across' (Get-Part $level 'search' 2) (Get-Part $level 'terminal' 2)
    Assert-Same 'a click with Alt at a crossing regroups nothing' $pressed $level
    Assert-Same 'nor does a drag of one point' $nudged $level
    Assert-Same 'a stretch moves by itself' (Get-Part $stretch 'explorer' 3) ($x - 30)
    Assert-Same 'the pane below it keeps its width' (Get-Part $stretch 'search' 3) $x
    Assert-Same 'and the one beside that stays where it was' (Get-Part $stretch 'terminal' 1) (Get-Part $level 'terminal' 1)
    Assert-Same 'the panes are regrouped round the stretch' (Get-Shape $stretch) 'column(row(explorer+sourceControl, gitGraph), row(search, terminal, claude))'
    Assert-Logged 'a drag that begins away from a line is no drag' 'drag 150,300,150,400,alt: there is no line there$'
    Invoke-Steps "$sized;layout:again" -Settings $resize
    Assert-Same 'the sizes are there after a restart' (Get-Said 'again') $stretch
    # The same with the real pointer and the real Alt key, which is what the
    # steps above go round: the line beside the explorer back level with the
    # one below it, the stretch under the explorer by itself, and a plain drag.
    Invoke-Steps ("$sized;realhover:$($x - 30),200;wait:1.5;realdrag:$($x - 30),200,$($x - 2),200,alt;wait:2;layout:snapped;realdrag:150,$y2,150,$($y2 + 50),alt;wait:2;layout:regrouped;" +
        "realdrag:$x,300,$($x + 20),300;wait:2;layout:plainly") -Settings $resize
    $snapped = Get-Said 'snapped'; $regrouped = Get-Said 'regrouped'; $plainly = Get-Said 'plainly'
    Assert-Absent 'the real pointer had the window to itself' 'real(drag|hover) .* nothing was pressed'
    Assert-Logged 'the real Alt key held over a line shows its stretch, and let go stops showing it' "realhover $($x - 30),200: resting=False, with Alt=True, after=False`$"
    Assert-Same 'dragged with the real Alt key held, a line snaps level' (Get-Part $snapped 'explorer' 3) $x
    Assert-Same 'and regroups nothing where it has no crossing' (Get-Shape $snapped) (Get-Shape $stretch)
    Assert-Same 'at a crossing it regroups the panes round its stretch' (Get-Shape $regrouped) (Get-Shape $built)
    Assert-Same 'the stretch has moved' (Get-Part $regrouped 'explorer' 4) ($y2 + 50)
    Assert-Same 'and the pane across from it has not' (Get-Part $regrouped 'gitGraph' 4) (Get-Part $snapped 'gitGraph' 4)
    Assert-Same 'a plain drag with the real pointer moves the line' (Get-Part $plainly 'explorer' 3) ($x + 20)
    Assert-Differ 'and shares the change with the pane beyond' (Get-Part $plainly 'claude' 3) (Get-Part $regrouped 'claude' 3)

    Write-Host 'terminal'
    # A program that prints without end, as fast as a console takes it: four
    # thousand lines in each piece, until a key is typed. It is PowerShell's
    # own, so the check needs nothing a PC may lack. Before 0.3.6 its output
    # was taken in ahead of every key and click, and the window stood still
    # for seconds.
    $loud = Join-Path $work 'loud'
    $loudSettings = Join-Path $work 'loud-settings'
    New-Item -ItemType Directory -Force $loud, $loudSettings | Out-Null
    $flood = Join-Path $work 'flood.ps1'
    [System.IO.File]::WriteAllText($flood, @'
$line = 'line {0:d7} ' + ('x' * 100)
$block = [System.Text.Encoding]::ASCII.GetBytes(((1..4000 | ForEach-Object { $line -f $_ }) -join "`r`n") + "`r`n")
$out = [Console]::OpenStandardOutput()
$n = 0
while (-not [Console]::KeyAvailable -and $n -lt 2000) { $n++; $out.Write($block, 0, $block.Length) }
$key = if ([Console]::KeyAvailable) { [Console]::ReadKey($true).KeyChar } else { '-' }
[Console]::Out.WriteLine("FLOOD-STOPPED by '$key' after $n blocks")
'@)
    # The path is typed with "/": a step reads "\n" as the Return key, wherever it stands.
    Invoke-Steps ("open:$loud;frame:60,60,1400,900;wait:5;termstats:quiet;" +
        "termtype:powershell -NoProfile -ExecutionPolicy Bypass -File `"$($flood.Replace('\', '/'))`"\n;wait:4;idle:flooding;termstats:flooding;" +
        'termtype:q;wait:4;termstats:stopped;termtext;termpaste:256;wait:1') -Settings $loudSettings
    $flooding = [string](@($script:lines -match 'run: termstats\[flooding\] ') | Select-Object -Last 1)
    $took = $null
    if ($flooding -match ' over=(\d+) ms bytes=(\d+) .* draws=(\d+) .* slowest=(\d+) ms') {
        $took = @{ Over = [double]$Matches[1]; Bytes = [double]$Matches[2]; Draws = [double]$Matches[3]; Slowest = [int]$Matches[4] }
    }
    Write-Result 'a program printed a flood in the terminal' ($took -and $took.Bytes -ge 8MB)
    Write-Result 'the window went on answering while it came' ($took -and $took.Slowest -lt 150)
    # What is left for when the window has nothing else to do (an editor goes to its line so) is not left until the flood is over.
    $idle = [string](@($script:lines -match 'run: idle\[flooding\] came after \d+ ms') | Select-Object -Last 1)
    Write-Result 'nor did what is left for an idle moment wait for the flood to end' ($idle -match 'after (\d+) ms' -and [int]$Matches[1] -lt 250)
    Write-Result 'and the terminal was drawn no more often than a display shows' ($took -and $took.Draws * 1000 / $took.Over -le 75)
    Assert-Logged 'a key typed while it came reached the program, which stopped' "run: terminal .*FLOOD-STOPPED by 'q' after \d+ blocks"
    Assert-Absent 'nothing waited a fifth of a second for the terminal' 'ui: kept waiting .*OutputPump'
    # What is typed is written to the program off the window's thread. Written from it, a quarter of a megabyte
    # pasted held the window for more than half a second, and a megabyte for two.
    $pasted = [string](@($script:lines -match 'run: termpaste 256 KB took \d+ ms') | Select-Object -Last 1)
    Write-Result 'a large paste does not hold the window' ($pasted -match 'took (\d+) ms' -and [int]$Matches[1] -lt 100)

    # What made the window stop answering, each made again here: a flood of
    # messages and of printed lines from an extension, problems reported for
    # hundreds of files, and thousands of files changing as a build changes them.
    Write-Host 'load'
    $loaded = Join-Path $work 'load'
    $busy = Join-Path $work 'busy'
    New-Item -ItemType Directory -Force (Join-Path $loaded 'extensions'), (Join-Path $busy 'src') | Out-Null
    Copy-Item -Recurse (Join-Path $PSScriptRoot 'fixtures\webview-extension') (Join-Path $loaded 'extensions\utopia-checks.webview-fixture-1.0.0')
    [System.IO.File]::WriteAllText((Join-Path $loaded 'state.json'), (@{ settings = @{ nodePath = $Node } } | ConvertTo-Json))
    [System.IO.File]::WriteAllText((Join-Path $busy '.gitignore'), "out/`n")
    foreach ($name in 'one', 'two', 'three') { [System.IO.File]::WriteAllText((Join-Path $busy "src\$name.txt"), "$name`n") }
    # Told to leave line endings alone, or it says of each file that it would change them.
    & git -C $busy init -q
    & git -C $busy -c core.autocrlf=false add -A
    & git -C $busy -c core.autocrlf=false -c user.name=jdoe -c user.email=jdoe@corp.example commit -q -m 'Three files'
    # Files made, written again and removed for seven seconds: in a folder git
    # ignores, and in one it has not seen before.
    $script:churned = 0
    $churn = {
        $clock = [System.Diagnostics.Stopwatch]::StartNew()
        $round = 0
        while ($clock.Elapsed.TotalSeconds -lt 7) {
            foreach ($top in 'out', 'fresh') {
                $dir = Join-Path $busy "$top\d$($round % 10)"
                New-Item -ItemType Directory -Force $dir | Out-Null
                for ($i = 0; $i -lt 150; $i++) {
                    $file = Join-Path $dir "f${round}_$i.o"
                    [System.IO.File]::WriteAllText($file, 'made')
                    [System.IO.File]::AppendAllText($file, ' and written again')
                    if ($i % 3 -eq 0) { [System.IO.File]::Delete($file) }
                    $script:churned++
                }
            }
            $round++
        }
    }
    Invoke-Steps ("open:$busy;frame:60,40,1300,860;wait:4;pane:gitGraph;pane:sourceControl;pane:explorer;expand:src;extension:open utopia-checks.webview-fixture;wait:5;waits:settled;" +
        'exthost:run fixture.flood 120 400000 4000;wait:1;idle:flood;wait:10;waits:flood;output:Fixture;exthost:run fixture.flood 0 1 20000;wait:8;waits:lines;' +
        'exthost:run fixture.problems 600 5 3;wait:6;waits:problems;waits:before-churn;wait:14;waits:churn;' +
        'palette:files;type:three;wait:1.5;choose:0;wait:1;extension:state') -Settings $loaded -Meanwhile $churn -When 'run: waits\[before-churn\]' -Seconds 150
    Assert-Same 'a page sent a long conversation again and again, with lines printed by the thousand, does not keep the window waiting' (Get-Waits 'flood') 0
    Assert-Logged 'and the page heard and answered every one' 'output\[Fixture\] .*flood answered 120 of 120'
    $idle = [string](@($script:lines -match 'run: idle\[flood\] came after \d+ ms') | Select-Object -Last 1)
    Write-Result 'and what is left for an idle moment was not left until they had all come' ($idle -match 'after (\d+) ms' -and [int]$Matches[1] -lt 250)
    Assert-Same 'twenty thousand lines printed at once do not either' (Get-Waits 'lines') 0
    Write-Result "and cost no more memory than they hold ($(Get-Did 'lines' 'allocated') MB handed out)" ((Get-Did 'lines' 'allocated') -lt 1500)
    Assert-Same 'problems reported for six hundred files, three times over, do not keep it waiting' (Get-Waits 'problems') 0
    Write-Result "files changed as a build changes them ($script:churned of them, in $(Get-Did 'churn' 'file batches') batches)" ($script:churned -ge 1500 -and (Get-Did 'churn' 'file batches') -ge 3)
    Assert-Same 'and the window was not kept waiting' (Get-Waits 'churn') 0
    Write-Result "the git graph was not read again for each batch of them ($(Get-Did 'churn' 'graph read') times)" ((Get-Did 'churn' 'graph read') -le 3)
    Write-Result "nor every open folder of the explorer ($(Get-Did 'churn' 'folders listed') listings)" ((Get-Did 'churn' 'folders listed') -le 8)
    Assert-Logged 'Quick Open still finds a file and opens it' 'state .*editor\*=three\.txt'
    # And what git does say is still heard: a file it follows changed, changed
    # again (git says the same of it, but a diff of it would be out of date),
    # and a commit made by another program.
    $news = {
        Start-Sleep -Seconds 2
        [System.IO.File]::WriteAllText((Join-Path $busy 'src\one.txt'), "one, changed`n")
        Start-Sleep -Milliseconds 6700
        [System.IO.File]::WriteAllText((Join-Path $busy 'src\one.txt'), "one, changed again`n")
        Start-Sleep -Milliseconds 6700
        & git -C $busy -c core.autocrlf=false -c user.name=jdoe -c user.email=jdoe@corp.example commit -q -a -m 'One, changed'
    }
    Invoke-Steps 'wait:4;pane:gitGraph;pane:sourceControl;wait:2;waits:quiet;wait:6;waits:edited;status;wait:6;waits:edited-again;wait:6;waits:committed;status' -Settings $loaded -Meanwhile $news -When 'run: waits\[quiet\]' -Seconds 120
    # What the status bar said after the change and after the commit. The new
    # folder the files were made in is a change too, from first to last.
    $bars = @($script:lines -match 'run: status bar: ')
    Write-Result 'a change to a file git follows is told to the panes' ((Get-Did 'edited' 'git told') -ge 1)
    Write-Result 'and the status bar says so' ($bars.Count -eq 2 -and $bars[0] -match '\| 2 changes \|')
    Write-Result 'a second change to it is told too, though git says the same of it' ((Get-Did 'edited-again' 'git told') -ge 1)
    Write-Result 'a commit made by another program is seen, and the git graph read again' ((Get-Did 'committed' 'graph read') -ge 1)
    Write-Result 'and the status bar no longer counts the file' ($bars.Count -eq 2 -and $bars[1] -match '\| 1 change \|')

    Write-Host 'pages'
    $page = "extension:page return [fixture.opened, document.getElementById('said').textContent, document.getElementById('picture').naturalWidth > 0, " +
        "document.getElementById('outside').naturalWidth > 0, fixture.secure, document.body.className]"
    $covers = "extension:page return [document.hidden]"
    # Where the page's link is: its middle, in the page.
    $link = "extension:page return ['link', location.pathname, document.getElementById('link').getBoundingClientRect().top > 0]"
    Invoke-Steps ("wait:2.5;file:a.txt;rightclick:600,250,Extensions>Open Fixture;wait:4;extension:state;$page;output:Fixture;rightclick:600,300;click:365,200;wait:1;$link;" +
        "palette:commands;wait:1;$covers;dismiss;wait:1;extension:page return ['after', document.hidden];" +
        "theme:builtin:utopia-light;wait:1;extension:page return ['light', document.body.className, getComputedStyle(document.documentElement).getPropertyValue('--vscode-editor-background')];" +
        'theme:builtin:utopia-dark;wait:1;tearoff:webview;wait:2;extension:page return [''torn off'', fixture.received.length];gather;wait:2;extension:page return [''gathered'', fixture.received.length];extension:restart;wait:6;' +
        "$page;output:Extensions")
    Assert-Logged 'a page opens in the group that was clicked' 'state .*editor=a\.txt, webview\*=Fixture, Renamed'
    Assert-Logged 'it runs, reads its own files and no others' 'page\[Fixture, Renamed\] \[1,"The extension said: welcome to panel",true,false,true,"vscode-dark"\]'
    Assert-Logged 'what it says reaches the extension' 'panel echo welcome to panel bytes 9,8'
    Assert-Logged 'a page has the menu too' "menu at 600,300: .*$fixture"
    Assert-Logged 'a link in a page goes to the browser' 'opens outside: https://example\.com/'
    Assert-Logged 'and the page stays' 'page\[Fixture, Renamed\] \["link","/page/\d+",true\]'
    Assert-Logged 'a page stands aside for a palette' 'page\[Fixture, Renamed\] \[true\]'
    Assert-Logged 'and comes back after it' 'page\[Fixture, Renamed\] \["after",false\]'
    Assert-Logged 'a page follows the theme' 'page\[Fixture, Renamed\] \["light","vscode-light","#[0-9a-f]{6}"\]'
    Assert-Logged 'a page goes on in a window of its own' 'page\[Fixture, Renamed\] \["torn off",1\]'
    Assert-Logged 'and when it is brought back' 'page\[Fixture, Renamed\] \["gathered",1\]'
    Assert-Logged 'it is there again when the extensions are restarted, with what it saved' 'page\[Fixture, Renamed\] \[2,'
    Assert-Absent 'nothing went wrong in a page' '\[webview\] '

    Invoke-Steps ("wait:5;$page;rightclick:150,560,Extensions>Show Fixture: Side View;wait:2;extension:state;" +
        'rightclick:600,300,Extensions>More Commands>Fixture: Show a Diff;wait:2;extension:state;' +
        'rightclick:600,300,Extensions>Fixture: Close the Diff;wait:1.5;output:Fixture;extension:state')
    Assert-Logged 'it is there again when Utopia is restarted, with what it saved' 'page\[Fixture, Renamed\] \[3,'
    Assert-Logged 'a side view opens where it was asked for' 'state .*explorer=Explorer.*extensionView\*=Side View'
    Assert-Logged 'a diff opens' 'state .*extensionDiff\*=a\.txt \(proposed\)'
    Assert-Logged 'and its extension can close it' 'diff closed=true left=false'
    Write-Result 'and it is gone' ((Get-LastState) -and (Get-LastState) -notmatch 'extensionDiff')

    # The page is closed first, so that it is a new web view that arrives under the palette.
    $hidden = 'extension:page return [''under'', document.hidden]'
    $shown = 'extension:page return [''back'', document.hidden]'
    Invoke-Steps ("wait:4;extension:open utopia-checks.webview-fixture;wait:1;extension:close;wait:1;palette:commands;exthost:run fixture.open;wait:3;$hidden;dismiss;wait:1;$shown;" +
        "tearoff:explorer;wait:1;floatback:explorer;wait:1;extension:open utopia-checks.webview-fixture;wait:1;extension:page return ['dragged', document.hidden];" +
        "open:$other;wait:2;extension:borrow nothing.here;wait:6;open:$folder;wait:3;extension:page return ['returned', document.hidden, document.body.className]")
    Assert-Logged 'a page that arrives while a palette is open waits for it' 'page\[Fixture, Renamed\] \["under",true\]'
    Assert-Logged 'and is shown after it' 'page\[Fixture, Renamed\] \["back",false\]'
    Assert-Logged 'a drag that empties a pane window ends' 'pane windows now 0, drawing over panes: False'
    Assert-Logged 'and pages are there after it' 'page\[Fixture, Renamed\] \["dragged",false\]'
    Assert-Logged 'extensions restarted behind another workspace show their pages on return' 'page\[.+\] \["returned",false,"vscode-dark"\]'

    Invoke-Steps "wait:4;extension:state;pane:output;wait:1;rightclick:600,720,Extensions>Manage Extensions$([char]0x2026);wait:1;extension:state"
    Assert-Logged 'a page keeps its name after a restart' 'state .*webview\*?=Fixture, Renamed'
    Assert-Logged 'the menu leads to the Extensions pane' 'state .*extensions\*=Extensions'
    Assert-Absent 'nothing went wrong' ' error '
    Write-Result 'extensions had their moment to finish' (Test-Path (Join-Path $support 'extension-storage\global\utopia-checks.webview-fixture\goodbye'))
}
finally {
    if ($Keep) { Write-Host "kept: $work" }
    else {
        # The web view's own processes let go of their files a moment after the app has gone.
        for ($try = 0; $try -lt 20 -and (Test-Path $work); $try++) {
            try { Remove-Item -Recurse -Force $work -ErrorAction Stop } catch { Start-Sleep -Milliseconds 500 }
        }
    }
}

Write-Host ''
if ($script:failed -eq 0) { Write-Host "All $($script:count) checks passed" }
else {
    Write-Host "$($script:failed) of $($script:count) checks failed"
    exit 1
}
