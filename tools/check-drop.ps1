# Drags attachments onto the running program the way Outlook does, with the real mouse pointer, and checks which tabs come
# back after a restart. With -Without it checks that an older program does not react.
param([Parameter(Mandatory)][string]$Program, [Parameter(Mandatory)][string]$Results, [switch]$Without)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath "$PSScriptRoot\..").Path
$data = [IO.Path]::Combine([Environment]::GetFolderPath('LocalApplicationData'), 'FastPdf')
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $root -ine $env:GITHUB_WORKSPACE -or $data -ine "$env:LOCALAPPDATA\FastPdf" -or
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Results) -ine "$root\artifacts\results\drop" -or
    [IO.Path]::GetFullPath($Program) -ine "$root\artifacts\FastPdf\FastPdf.exe" -or
    (Test-Path -LiteralPath $Results) -or [Diagnostics.Process]::GetProcessesByName('FastPdf').Length) {
    throw 'Use a fresh GitHub-hosted Windows runner, the isolated build and a new output folder.'
}
$Results = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Results)
if ($PSVersionTable.PSVersion.Major -gt 5) {
    # The stand-in for Outlook needs Windows Forms of the .NET Framework.
    & "$env:windir\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -STA -ExecutionPolicy Bypass -File $PSCommandPath $Program $Results $(if ($Without) { '-Without' })
    if ($LASTEXITCODE -ne 0) { throw 'Dropping files failed.' }
    return
}
trap { Write-Host "$_ $($_.ScriptStackTrace)"; exit 1 }
New-Item -ItemType Directory -Path $Results | Out-Null
$Results = (Resolve-Path $Results).Path
$fixtures = (Resolve-Path "$PSScriptRoot\..\tests\FastPdf.Tests\fixtures").Path
$state = "$data\state.txt"
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
Add-Type -Path "$PSScriptRoot\drag-source.cs" -ReferencedAssemblies System.Windows.Forms, System.Drawing
. "$PSScriptRoot\show-picture.ps1"

function Start-Program {
    $run = Start-Process $Program -PassThru
    for ($i = 0; $i -lt 100 -and $run.MainWindowHandle -eq 0; $i++) { Start-Sleep -Milliseconds 100; $run.Refresh() }
    Start-Sleep -Seconds 1
    $run
}
function Stop-Program($Run) {
    $Run.CloseMainWindow() | Out-Null
    if (-not $Run.WaitForExit(8000)) { $Run.Kill(); throw 'The window did not close.' }
}
function Wait-Title($Run, [string]$Title) {
    for ($i = 0; $i -lt 50; $i++) {
        $Run.Refresh()
        if ($Run.MainWindowTitle -eq $Title) { return }
        Start-Sleep -Milliseconds 100
    }
    Save-Screen 'DROP-failed'
    throw "The title is '$($Run.MainWindowTitle)' instead of '$Title'."
}
function Save-Screen([string]$Name) {
    $screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $picture = New-Object System.Drawing.Bitmap $screen.Width, $screen.Height
    [System.Drawing.Graphics]::FromImage($picture).CopyFromScreen($screen.Location, [System.Drawing.Point]::Empty, $screen.Size)
    $picture.Save("$Results\$Name.png")
    Show-Picture $Name $picture
}

Remove-Item $state -ErrorAction SilentlyContinue
$run = Start-Program
$report = -join [char[]](0x9644, 0x4EF6)
$effect = [DragSource]::Drag($run.MainWindowHandle, @("$report 1.pdf"), @("$fixtures\A.pdf"), $true)
if ($Without) {
    Start-Sleep -Seconds 3
    $run.Refresh()
    "The older program: effect $effect, title '$($run.MainWindowTitle)'"
    if ($run.MainWindowTitle -ne 'FastPdf') { throw 'The older program did open the attachment.' }
    Stop-Program $run
    exit 0
}
Wait-Title $run "$report 1.pdf - FastPdf"
"An attachment as a stream opens (effect $effect)."
Start-Sleep -Seconds 1
Save-Screen 'DROP-attachment'
[DragSource]::Drag($run.MainWindowHandle, @('note.msg', '..\..\evil:?.pdf', 'con.pdf'), @("$fixtures\A.pdf", "$fixtures\features.pdf", "$fixtures\A.pdf"), $false) | Out-Null
Wait-Title $run 'evil__.pdf - FastPdf'
# The file in-use shows a second copy of the program that the folder is taken.
$copies = @(Get-ChildItem "$data\attachments" -Recurse -File | Where-Object Name -ne 'in-use')
if ($copies.Count -ne 3) { throw "There are $($copies.Count) copies." }
if ((Get-FileHash ($copies | Where-Object Name -eq 'evil__.pdf').FullName).Hash -ne (Get-FileHash "$fixtures\features.pdf").Hash) { throw 'The copy differs.' }
'Several attachments in memory open, under harmless names: ' + ($copies.Name -join ', ')

$folder = "$Results\drop files"
New-Item -ItemType Directory -Path "$folder\old" -Force | Out-Null
foreach ($name in 'kept', 'deleted', 'old\deleted too') { Copy-Item "$fixtures\A.pdf" "$folder\$name.pdf" }
foreach ($name in 'kept', 'deleted', 'old\deleted too') {
    [DragSource]::DragFile($run.MainWindowHandle, "$folder\$name.pdf") | Out-Null
    Wait-Title $run "$(Split-Path $name -Leaf).pdf - FastPdf"
}
'Files from a disk still open.'
[DragSource]::Drag($run.MainWindowHandle, @('note.msg'), @("$fixtures\A.pdf"), $true) | Out-Null
Start-Sleep -Seconds 1
Save-Screen 'DROP-refused'
[System.Windows.Forms.SendKeys]::SendWait('{ESC}')
Start-Sleep -Milliseconds 500
Stop-Program $run
if (Get-ChildItem "$data\attachments" -Recurse -File) { throw 'Copies of attachments were left behind.' }
$lines = Get-Content $state -Encoding UTF8
if ($lines -match 'attachments') { throw 'An attachment is remembered.' }
if (@($lines -match '^tab\t').Count -ne 3) { throw "Remembered: $lines" }

# Tabs of the next start: deleted files go, files on a server or drive that cannot be reached stay.
Remove-Item "$folder\deleted.pdf"
Remove-Item -LiteralPath "$folder\old\deleted too.pdf"
[IO.Directory]::Delete("$folder\old")
$tab = [char]9
$away = '\\no-such-server.invalid\share\away.pdf', 'Q:\folder\away too.pdf'
[IO.File]::WriteAllLines($state, [string[]](@($away | ForEach-Object { "tab$tab$_" }) + $lines))
$run = Start-Program
Wait-Title $run 'kept.pdf - FastPdf'
Save-Screen 'TABS-missing'
Start-Sleep -Seconds 5
Stop-Program $run
$tabs = @(Get-Content $state -Encoding UTF8 | Where-Object { $_ -match '^tab\t' } | ForEach-Object { $_.Substring(4) })
'Tabs after the restart: ' + ($tabs -join ', ')
# The folder can be written in a short and a long way, such as RUNNER~1.
if (Compare-Object ($tabs -replace '^.*\\drop files\\', '') (@('kept.pdf') + $away)) { throw 'The wrong tabs were closed.' }
Remove-Item $state
exit 0
