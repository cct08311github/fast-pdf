# Runs the published program on Windows: self-test of all functions, screenshots, printing to a file, start-up time,
# handing a second file to the running window, and tabs that come back after a restart.
#Requires -Version 7.4
param([Parameter(Mandatory)][string]$Program, [Parameter(Mandatory)][string]$Results, [ValidateRange(1, 100)][int]$Starts = 21,
    [string]$ReferenceProgram, [switch]$Isolated)
$ErrorActionPreference = 'Stop'
# This test registers the viewer, captures the desktop and writes the test user's settings.
if (-not $IsWindows -or ($env:GITHUB_ACTIONS -cne 'true' -and !$Isolated)) {
    throw 'Use a fresh Windows runner or pass -Isolated inside a disposable Windows VM.'
}
$profileFolder = [IO.Path]::Combine([Environment]::GetFolderPath('LocalApplicationData'), 'FastPdf')
if ($profileFolder -ine "$env:LOCALAPPDATA\FastPdf" -or $profileFolder -notmatch '^[A-Za-z]:\\' -or
    [IO.DriveInfo]::new($profileFolder).DriveType -ne 'Fixed' -or
    (Test-Path -LiteralPath $profileFolder) -or [Diagnostics.Process]::GetProcessesByName('FastPdf').Length) {
    throw 'Use a fresh local profile without FastPdf settings or processes.'
}
$Program = (Resolve-Path $Program).Path
if ($ReferenceProgram) {
    $ReferenceProgram = (Resolve-Path -LiteralPath $ReferenceProgram).Path
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($ReferenceProgram)
    $referenceVersion = '{0}.{1}.{2}' -f $info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart
}
New-Item -ItemType Directory -Force $Results | Out-Null
$Results = (Resolve-Path $Results).Path
foreach ($name in 'normal', 'graphics', 'startup.txt', 'startup-first.log', 'startup-normal.log', 'startup-normal-reference.log', 'startup-graphics.log', 'startup-graphics-reference.log') {
    if (Test-Path -LiteralPath (Join-Path $Results $name)) { throw 'Use a fresh folder for this run.' }
}
$fixtures = (Resolve-Path "$PSScriptRoot/../tests/FastPdf.Tests/fixtures").Path
$log = "$profileFolder\timing.log"
$state = "$profileFolder\state.txt"
$env:FASTPDF_TEST_REGISTER = '1'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing

function Invoke-SelfTest([string]$Folder) {
    $test = Start-Process $Program -PassThru -ArgumentList '--selftest', "`"$Folder`"", "`"$fixtures\A.pdf`"", "`"$fixtures\features.pdf`"", "`"$fixtures\big.pdf`""
    for ($i = 0; $i -lt 360 -and -not (Test-Path "$Folder/ready.txt") -and -not $test.HasExited; $i++) { Start-Sleep -Milliseconds 500 }
    $screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $picture = [System.Drawing.Bitmap]::new($screen.Width, $screen.Height)
    [System.Drawing.Graphics]::FromImage($picture).CopyFromScreen($screen.Location, [System.Drawing.Point]::Empty, $screen.Size)
    $picture.Save("$Folder/screen.png")
    if (-not $test.WaitForExit(60000)) { $test.Kill(); throw 'The self-test did not finish.' }
    Get-Content "$Folder/result.txt", "$Folder/timing.log"
    if ($test.ExitCode -ne 0 -or (Get-Content "$Folder/result.txt")[-1] -ne 'OK') { throw 'The self-test failed.' }
}

# The program makes its folder on the first start. Until then deleting a file in it would fail.
function Remove-Existing([string[]]$Paths) {
    foreach ($path in $Paths) { if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path } }
}

# Each launch must have released its pipe before the next one starts.
function Close-TestViewer([Diagnostics.Process]$Viewer) {
    $Viewer.CloseMainWindow() | Out-Null
    if (-not $Viewer.WaitForExit(5000)) { $Viewer.Kill(); throw 'The window did not close.' }
    if ($Viewer.ExitCode -ne 0) { throw "The viewer exited with code $($Viewer.ExitCode)." }
}

function Measure-OneStart([string]$Viewer, [string]$Name) {
    Remove-Existing $log, $state
    $run = Start-Process $Viewer -PassThru -ArgumentList "`"$fixtures\big.pdf`""
    for ($i = 0; $i -lt 100; $i++) {
        Start-Sleep -Milliseconds 100
        if ((Test-Path $log) -and (Select-String 'start-up stages' $log) -and (Select-String 'start to first page' $log)) { break }
    }
    Close-TestViewer $run
    $times = @(Select-String 'start to first page (\d+) ms \(300 pages' $log)
    if ($times.Count -ne 1) { throw "$Name did not open the expected document exactly once." }
    if (Select-String 'protections refused' $log) { throw 'Windows refused a protection.' }
    Get-Content $log | Add-Content "$Results/startup-$Name.log"
    return [int]$times[0].Matches[0].Groups[1].Value
}

function Measure-Start([string]$Name) {
    $view = "$profileFolder\view.txt"
    # The self-test leaves no settings. An untimed start saves the window size, which the page drawn during startup needs.
    if (!(Test-Path -LiteralPath $view)) { $null = Measure-OneStart $Program 'first' }
    $settings = [IO.File]::ReadAllText($view)
    $viewers = @{ candidate = $Program }
    if ($ReferenceProgram) { $viewers.reference = $ReferenceProgram }
    $times = @{ candidate = @(); reference = @() }
    foreach ($n in 1..$Starts) {
        # Alternate which binary goes first. Start each run with the same window size and no saved tabs.
        $order = if ($n % 2) { 'candidate','reference' } else { 'reference','candidate' }
        foreach ($which in $order) {
            if (!$viewers.ContainsKey($which)) { continue }
            [IO.File]::WriteAllText($view, $settings)
            $label = if ($which -eq 'candidate') { $Name } else { "$Name-reference" }
            $times[$which] += Measure-OneStart $viewers[$which] $label
        }
    }
    $median = @{}
    foreach ($which in $viewers.Keys) {
        $sorted = @($times[$which] | Sort-Object)
        $median[$which] = $sorted[[int][Math]::Floor($Starts / 2)]
        "$which $Name drawing, start to first page over $Starts starts: median $($median[$which]) ms, lowest $($sorted[0]), highest $($sorted[-1]), samples $($times[$which] -join ',')" |
            Tee-Object "$Results/startup.txt" -Append
    }
    if ($ReferenceProgram) {
        "$Name median difference from ${referenceVersion}: $($median.candidate - $median.reference) ms" | Tee-Object "$Results/startup.txt" -Append
    }
    $used = @(Select-String 'early page used' -LiteralPath "$Results/startup-$Name.log").Count
    "$Name candidate used the page drawn during startup in $used of $Starts runs." | Tee-Object "$Results/startup.txt" -Append
    if ($ReferenceProgram -and $used -eq 0) { throw "The $Name comparison never used the page drawn during startup." }
}

$printer = Get-Printer -ErrorAction SilentlyContinue | Where-Object Name -eq 'Microsoft Print to PDF'
if ($printer) { $env:FASTPDF_TEST_PRINTER = $printer.Name } else { Write-Host 'No PDF printer here, so printing is not tested.' }
$normal = "$Results\normal"
Invoke-SelfTest $normal
# A second run must refuse this completed result without changing it.
$previous = (Get-FileHash -LiteralPath "$normal\result.txt").Hash
$blocked = Start-Process $Program -PassThru -ArgumentList '--selftest', "`"$normal`"", "`"$fixtures\A.pdf`""
if (!$blocked.WaitForExit(10000)) { $blocked.Kill(); throw 'A non-empty self-test folder was accepted.' }
if ($blocked.ExitCode -ne 2 -or (Get-FileHash -LiteralPath "$normal\result.txt").Hash -ne $previous) {
    throw 'The self-test did not protect an earlier result.'
}
Write-Host 'Non-empty self-test folder refused. Earlier result unchanged.'
Measure-Start 'normal'
$env:FASTPDF_TEST_PRINTER = ''
$env:FASTPDF_DRAWING = 'graphics'
Invoke-SelfTest "$Results/graphics"
Measure-Start 'graphics'
$env:FASTPDF_DRAWING = ''

# A second start must hand its file to the running window and end by itself.
Remove-Item -LiteralPath $log, $state
$first = Start-Process $Program -PassThru -ArgumentList "`"$fixtures\A.pdf`""
Start-Sleep -Seconds 3
$second = Start-Process $Program -PassThru -ArgumentList "`"$fixtures\big.pdf`""
if (-not $second.WaitForExit(5000)) { $second.Kill(); $first.Kill(); throw 'The second start opened its own window.' }
if ($second.ExitCode -ne 0 -or $first.HasExited) { throw 'File handoff failed.' }
Start-Sleep -Seconds 1
Close-TestViewer $first
$handed = Select-String 'open to first page.*300 pages' $log
if (-not $handed) { throw 'The running window did not open the second file.' }
"Second file: $($handed.Line)" | Tee-Object "$Results/startup.txt" -Append

# A start without files must bring back both tabs, with the last one open.
Remove-Item -LiteralPath $log
if (@(Select-String '^tab\t' $state).Count -ne 2) { throw 'The open tabs were not remembered.' }
$again = Start-Process $Program -PassThru
Start-Sleep -Seconds 3
Close-TestViewer $again
if (-not (Select-String 'start to first page.*300 pages' $log)) { throw 'The last tab did not come back.' }
'Tabs came back after a restart.' | Tee-Object "$Results/startup.txt" -Append

# Many files opened at once, as from Explorer: one window takes them all and every other launch ends by itself.
Remove-Item -LiteralPath $log, $state
# Results may contain files from an earlier run. Only clean up this run's copies.
$many = (New-Item -ItemType Directory -Path "$Results/many-$([guid]::NewGuid().ToString('N'))").FullName
$files = 1..15 | ForEach-Object { Copy-Item -LiteralPath "$fixtures\A.pdf" -Destination "$many\many-$_.pdf" -PassThru }
# Filled by the launches themselves, so that all can be stopped even when one of them does not start.
$runs = [Collections.Concurrent.ConcurrentBag[Diagnostics.Process]]::new()
try {
    $files | ForEach-Object -ThrottleLimit 15 -Parallel {
        $start = [Diagnostics.ProcessStartInfo]::new($using:Program, "`"$($_.FullName)`"")
        $start.UseShellExecute = $true
        # This keeps the handle, so the exit code is there even when the process has already ended.
        ($using:runs).Add([Diagnostics.Process]::Start($start))
    }
    if ($runs.Count -ne 15) { throw "Only $($runs.Count) of 15 launches started." }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 500
        $left = [Diagnostics.Process]::GetProcessesByName('FastPdf').Length
        $tabs = @(Select-String '^tab\t.*\\many-\d+\.pdf$' $state -ErrorAction SilentlyContinue).Count
    } until (($left -eq 1 -and $tabs -eq 15) -or $clock.Elapsed.TotalSeconds -ge 60)
    $open = @($runs | Where-Object { -not $_.HasExited })
    if ($left -ne 1 -or $open.Count -ne 1) { throw "Opening 15 files left $left processes." }
    if (@($runs | Where-Object { $_.HasExited -and $_.ExitCode -ne 0 }).Count) { throw 'A launch failed while 15 files were opened.' }
    Close-TestViewer $open[0]
    $tabs = @(Select-String '^tab\t.*\\many-\d+\.pdf$' $state).Count
    if ($tabs -ne 15) { throw "Only $tabs of 15 files were opened." }
    $opened = @(Get-Content -LiteralPath $state | Where-Object { $_ -match '^tab\t' } | ForEach-Object { $_.Substring(4) })
    if ($opened.Count -ne 15 -or (Compare-Object -ReferenceObject $files.FullName -DifferenceObject $opened)) {
        throw 'The remembered paths do not match all 15 distinct inputs.'
    }
}
finally {
    $runs | Where-Object { -not $_.HasExited } | ForEach-Object { $_.Kill(); $null = $_.WaitForExit(5000) }
}
# No page has to be done before the window closes, so there may be no log.
[IO.File]::Delete($log)
[IO.File]::Delete($state)
foreach ($file in $files) { [IO.File]::Delete($file.FullName) }
[IO.Directory]::Delete($many)
'15 files opened at once arrived in one window.' | Tee-Object "$Results/startup.txt" -Append

# Small pictures in the log, for whoever cannot download the results: the window, and the printed page opened again.
. "$PSScriptRoot/show-picture.ps1"
Show-Picture 'WINDOW' ([System.Drawing.Image]::FromFile("$normal/screen.png"))
foreach ($name in 'annotations', 'organize', 'edit-line', 'edit-cover', 'edited', 'edit-image', 'watermarks', 'watermark-text', 'form', 'stamps', 'stamp-text', 'stamp-placed', 'read-scans', 'read-search', 'batch', 'meeting-laser', 'meeting-lens', 'meeting-pen', 'inbox', 'inbox-main') { Show-Picture $name.ToUpper() ([System.Drawing.Image]::FromFile("$normal/picture-$name.png")) }
if ($printer -and !(Test-Path -LiteralPath "$normal/printed.pdf")) { throw 'The print file is missing.' }
if (Test-Path "$normal/printed.pdf") {
    $viewer = Start-Process $Program -PassThru -ArgumentList "`"$normal\printed.pdf`""
    Start-Sleep -Seconds 3
    $screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $picture = [System.Drawing.Bitmap]::new($screen.Width, $screen.Height)
    [System.Drawing.Graphics]::FromImage($picture).CopyFromScreen($screen.Location, [System.Drawing.Point]::Empty, $screen.Size)
    Close-TestViewer $viewer
    Show-Picture 'PRINTED' $picture
}
