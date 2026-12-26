# Run last on the disposable Windows runner. The probe deliberately exits abnormally.
#Requires -Version 7.4
param([Parameter(Mandatory)][string]$Program, [Parameter(Mandatory)][string]$Probe, [Parameter(Mandatory)][string]$Results)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted') {
    throw 'Use a fresh GitHub-hosted Windows runner.'
}
$root = (Resolve-Path -LiteralPath "$PSScriptRoot\..").Path
$Program = [IO.Path]::GetFullPath($Program, $PWD.ProviderPath)
$Probe = [IO.Path]::GetFullPath($Probe, $PWD.ProviderPath)
$Results = [IO.Path]::GetFullPath($Results, $PWD.ProviderPath)
$data = [IO.Path]::Combine([Environment]::GetFolderPath('LocalApplicationData'), 'FastPdf')
if ($root -ine $env:GITHUB_WORKSPACE -or $Program -ine "$root\artifacts\FastPdf\FastPdf.exe" -or
    $Probe -ine "$root\artifacts\DiagnosticProbe\DiagnosticProbe.exe" -or $Results -ine "$root\artifacts\results\diagnostics" -or
    $data -ine "$env:LOCALAPPDATA\FastPdf") { throw 'Use only the local builds and test profile.' }
foreach ($path in $root, $data) {
    if ($path -notmatch '^[A-Za-z]:\\' -or [IO.DriveInfo]::new($path).DriveType -ne 'Fixed') { throw 'Local disks required.' }
}
foreach ($path in $root, "$root\artifacts", "$root\artifacts\results", "$root\artifacts\FastPdf", $Program,
                  "$root\artifacts\DiagnosticProbe", $Probe, $data) {
    if ([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected linked test path.' }
}
$session = "$data\active.session"
$errors = "$data\errors.log"
$timing = "$data\timing.log"
if (![IO.File]::Exists("$root\artifacts\results\preview\machine.ps1") -or ![IO.File]::Exists($timing) -or
    (Test-Path -LiteralPath $Results) -or (Test-Path -LiteralPath $session) -or (Test-Path -LiteralPath "$data\state.txt") -or
    [Diagnostics.Process]::GetProcessesByName('FastPdf').Length) { throw 'Run after the preview checks with no viewer or saved tabs.' }

$version = ([xml](Get-Content -LiteralPath "$root\Directory.Build.props" -Raw)).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid build version.' }
$folder = "$root\artifacts\diagnostics-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $folder, "$folder\probe" | Out-Null
$bad = "$folder\PrivateNameSecret.pdf"
$good = "$root\tests\FastPdf.Tests\fixtures\big.pdf"
[IO.File]::WriteAllText($bad, 'PrivateContentSecret')

function Start-TestChild([string]$Executable, [string]$Argument, [switch]$Writer) {
    $info = [Diagnostics.ProcessStartInfo]::new($Executable)
    $info.ArgumentList.Add($Argument)
    if ($Writer) {
        $info.ArgumentList.Add('--write')
        $info.RedirectStandardInput = $true
    }
    $info.UseShellExecute = $false
    $info.RedirectStandardError = $info.RedirectStandardOutput = $true
    $child = [Diagnostics.Process]::Start($info)
    # The runtime may print an unhandled exception, including its message. Never publish either stream.
    [void]$child.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
    [void]$child.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
    return $child
}

function Read-TestLog([string]$Path, [string]$Before = '') {
    if (![IO.File]::Exists($Path)) { return '' }
    $stream = [IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite, Delete')
    try {
        $text = [IO.StreamReader]::new($stream).ReadToEnd()
        if (!$text.StartsWith($Before, 'Ordinal')) { throw 'The test log was unexpectedly replaced.' }
        return $text.Substring($Before.Length)
    }
    finally { $stream.Dispose() }
}

function Wait-TestWindow([Diagnostics.Process]$Viewer, [string]$File, [scriptblock]$Ready) {
    $title = [IO.Path]::GetFileName($File) + ' - FastPdf'
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while ($watch.Elapsed.TotalSeconds -lt 15) {
        $Viewer.Refresh()
        if ($Viewer.HasExited) { throw 'The viewer exited unexpectedly.' }
        if ($Viewer.MainWindowHandle -ne 0 -and $Viewer.MainWindowTitle -ceq $title) {
            try { if (& $Ready) { return } }
            catch [IO.IOException] { } # A concurrent append can briefly hold the file.
        }
        Start-Sleep -Milliseconds 100
    }
    throw 'The expected window and diagnostic evidence did not appear in time.'
}

function Assert-PrivateDataAbsent([string]$Text) {
    if ($Text -match 'Private(Name|Content|Probe)Secret|[a-z]:[\\/]|\\\\|//|/Users/|/home/|\.pdf\b') {
        throw 'A diagnostic contains private data.'
    }
}

function Assert-Diagnostic([string]$Text, [string]$Kind, [string]$Stage, [string]$Type, [string]$PreviousStart) {
    Assert-PrivateDataAbsent $Text
    $lines = @($Text -split '\r?\n' | Where-Object { $_ -cmatch "\bkind=$Kind\b" -and $_ -cmatch "\bstage=$Stage\b" })
    if ($lines.Count -ne 1 -or $lines[0] -cnotmatch '^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?(?:Z|\+00:00)\s' -or
        $lines[0] -cnotmatch "\bversion=$([regex]::Escape($version))(\s|$)") { throw "Missing or invalid $Kind record." }
    if ($Type -and ($lines[0] -cnotmatch "\btype=$Type(\s|$)" -or $lines[0] -notmatch '\bhr=0x[0-9a-f]{8}(\s|$)' -or
        $lines[0] -cnotmatch '\bstack=\S+')) { throw "Incomplete $Kind exception details." }
    if ($Kind -ceq 'Fatal' -and $lines[0] -cnotmatch '\bstack=(?:rva\+[0-9A-F]+|[a-zA-Z_<>][\w.+<>`-]+)(?:\||\s|$)') {
        throw 'The fatal diagnostic has no usable frame.'
    }
    if ($PreviousStart -and $lines[0] -cnotmatch "\bpreviousStart=$([regex]::Escape($PreviousStart))(\s|$)") {
        throw 'The interrupted session did not match the terminated viewer.'
    }
}

$before = Read-TestLog $errors
$initialTiming = Read-TestLog $timing
$viewer = Start-TestChild $Program $bad
try {
    Wait-TestWindow $viewer $bad { (Read-TestLog $errors $before) -cmatch '\bkind=Handled stage=Open\b.*\n' }
    Assert-Diagnostic (Read-TestLog $errors $before) Handled Open PdfOpenException
    $window = $viewer.MainWindowHandle
    $previousTiming = Read-TestLog $timing
    $sender = Start-TestChild $Program $good
    try {
        if (!$sender.WaitForExit(10000) -or $sender.ExitCode -ne 0) { throw 'The valid file was not handed off.' }
    }
    finally {
        if (!$sender.HasExited) { [void]$sender.CloseMainWindow() }
        $sender.Dispose()
    }
    Wait-TestWindow $viewer $good {
        [IO.File]::Exists($session) -and (Read-TestLog $timing $previousTiming) -match 'open to first page \d+ ms \(300 pages,'
    }
    if ($viewer.MainWindowHandle -ne $window) { throw 'The original window did not recover.' }
    # Use the original process handle only, after proving that this window rendered the second file.
    $viewer.Kill()
    if (!$viewer.WaitForExit(5000) -or ![IO.File]::Exists($session)) { throw 'No interrupted session was left behind.' }
}
finally {
    if (!$viewer.HasExited) { [void]$viewer.CloseMainWindow() }
    $viewer.Dispose()
}

$stamp = [IO.File]::ReadAllBytes($session)
if ($stamp.Length -ne 16 -or [Text.Encoding]::ASCII.GetString($stamp, 0, 8) -cne 'FastPdf1') { throw 'The session marker is invalid.' }
$started = [DateTime]::new([BitConverter]::ToInt64($stamp, 8), [DateTimeKind]::Utc).ToString('O', [cultureinfo]::InvariantCulture)
$afterKill = Read-TestLog $errors
Assert-Diagnostic (Read-TestLog $errors $before) Handled Open PdfOpenException
$previousTiming = Read-TestLog $timing
$viewer = Start-TestChild $Program $good
try {
    Wait-TestWindow $viewer $good {
        [IO.File]::Exists($session) -and (Read-TestLog $errors $afterKill) -cmatch '\bkind=Interrupted\b' -and
            (Read-TestLog $timing $previousTiming) -match 'start to first page \d+ ms \(300 pages,'
    }
    if (!$viewer.CloseMainWindow() -or !$viewer.WaitForExit(10000) -or $viewer.ExitCode -ne 0) { throw 'Normal shutdown failed.' }
}
finally {
    if (!$viewer.HasExited) { [void]$viewer.CloseMainWindow() }
    $viewer.Dispose()
}
if (Test-Path -LiteralPath $session) { throw 'Normal shutdown left an active session.' }
Assert-Diagnostic (Read-TestLog $errors $afterKill) Interrupted Session -PreviousStart $started
Assert-PrivateDataAbsent (Read-TestLog $timing $initialTiming)

$child = Start-TestChild $Probe "$folder\probe"
try {
    if (!$child.WaitForExit(15000)) {
        $child.Kill()
        [void]$child.WaitForExit(3000)
        throw 'The isolated probe timed out.'
    }
    if ($child.ExitCode -eq 0) { throw 'The isolated probe did not fail.' }
}
finally { $child.Dispose() }
Assert-Diagnostic (Read-TestLog "$folder\probe\errors.log") Fatal Background InvalidOperationException

# Two separate native processes must share the rotation lock. Also check that a linked parent is refused.
New-Item -ItemType Directory -Path "$folder\shared", "$folder\destination\logs" -Force | Out-Null
New-Item -ItemType Junction -Path "$folder\link" -Target "$folder\destination" | Out-Null
[IO.File]::WriteAllBytes("$folder\shared\errors.log", [byte[]]::new(256 * 1024))
$writers = @()
try {
    foreach ($target in 'shared', 'shared', 'link\logs') {
        $writers += Start-TestChild $Probe "$folder\$target" -Writer
    }
    foreach ($writer in $writers) {
        $writer.StandardInput.WriteLine('start')
        $writer.StandardInput.Close()
    }
    foreach ($writer in $writers) {
        if (!$writer.WaitForExit(15000) -or $writer.ExitCode -ne 0) { throw 'A diagnostic writer failed.' }
    }
}
finally {
    foreach ($writer in $writers) {
        if (!$writer.HasExited) { $writer.Kill(); [void]$writer.WaitForExit(3000) }
        $writer.Dispose()
    }
}
$combined = Read-TestLog "$folder\shared\errors.log"
Assert-PrivateDataAbsent $combined
if ((Get-Item -LiteralPath "$folder\shared\errors.previous.log").Length -ne (256 * 1024) -or
    [regex]::Matches($combined, 'kind=Handled stage=Batch type=IOException\b').Count -ne 80 -or
    [regex]::Matches($combined, '\n').Count -ne 80 -or
    @(Get-ChildItem -LiteralPath "$folder\destination\logs" -Force).Count) {
    throw 'Concurrent rotation or the local directory check failed.'
}
New-Item -ItemType Directory -Path $Results | Out-Null
"FastPdf $version OK: handled open error, same-window recovery, interrupted session, clean exit, Native AOT fatal error, concurrent rotation, linked parent refused, privacy." |
    Tee-Object -FilePath "$Results\diagnostics.txt"
