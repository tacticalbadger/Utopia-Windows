<#
.SYNOPSIS
    Checks the window's bars, the menus of the panes, and the pages and diffs
    that extensions show.

.DESCRIPTION
        tools\e2e\test-panes.ps1 [-App <Utopia.exe>] [-Node <node.exe>] [-Keep]

    A copy of Utopia is started several times with a settings folder of its
    own and the extension in tools\e2e\fixtures, and driven by UTOPIA_RUN
    steps. It is the Mac's scripts/test-panes.sh, with the checks that only
    Windows needs.

    It opens Utopia windows on screen while it runs, moves the pointer for
    its clicks (and puts it back), and takes about two minutes. Leave the PC
    alone meanwhile: a window in front of Utopia's is not clicked, and the
    check that needed the click fails. It never clicks in a terminal, where a
    right-click pastes what is on the clipboard.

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

# Carries the steps out in a fresh copy, and keeps what it logged.
function Invoke-Steps([string]$steps) {
    $log = Join-Path $support 'utopia.log'
    if (Test-Path $log) { Remove-Item $log }
    $set = @{ UTOPIA_SUPPORT_DIR = $support; UTOPIA_RUN = "$steps;quit" }
    if ($asNode) { $set['ELECTRON_RUN_AS_NODE'] = '1' }
    $before = @{}
    foreach ($name in $set.Keys) {
        $before[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        [Environment]::SetEnvironmentVariable($name, $set[$name], 'Process')
    }
    try { $process = Start-Process -FilePath $App -PassThru }
    finally { foreach ($name in $set.Keys) { [Environment]::SetEnvironmentVariable($name, $before[$name], 'Process') } }
    if (-not $process.WaitForExit(90000)) {
        $process.Kill()
        Write-Host '  (stopped: it did not quit by itself)'
    }
    $script:lines = @(Get-Content $log -Encoding UTF8)
}

function Assert-Logged([string]$what, [string]$pattern) { Write-Result $what (@($script:lines -match $pattern).Count -gt 0) }
function Assert-Absent([string]$what, [string]$pattern) { Write-Result $what (@($script:lines -match $pattern).Count -eq 0) }
function Get-LastState { return [string](@($script:lines -match 'run: state ') | Select-Object -Last 1) }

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

    Write-Host 'menus'
    $fixture = 'Extensions > \[Webview Fixture \| Open Fixture \| Show Fixture: Side View \| More Commands > \[Fixture: Show a Diff\] \| Manage Extensions'
    Invoke-Steps ('frame:60,40,1300,860;wait:2.5;rightclick:60,103;rightclick:150,560;rightclick:1150,250;rightclick:560,49;pane:settings;wait:1;rightclick:600,200;' +
        'file:a.txt;wait:1;rightclick:600,250;pane:sourceControl;wait:1;rightclick:120,130;pane:output;wait:1;rightclick:600,720')
    foreach ($place in @(
            @('60,103', 'a file in the explorer'), @('150,560', "the explorer's empty part"), @('1150,250', 'the Claude pane'), @('560,49', 'the tab bar'),
            @('600,200', 'the settings'), @('600,250', 'the editor'), @('120,130', 'the commit message'), @('600,720', 'the output'))) {
        Assert-Logged "extensions are offered in $($place[1])" "menu at $($place[0]): .*$fixture"
    }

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
