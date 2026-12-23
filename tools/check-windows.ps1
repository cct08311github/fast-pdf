# Runs the published program on Windows: self-test of all functions, screenshots, printing to a file, start-up time,
# handing a second file to the running window, and tabs that come back after a restart.
param([Parameter(Mandatory)][string]$Program, [Parameter(Mandatory)][string]$Results, [int]$Starts = 9)
$ErrorActionPreference = 'Stop'
$Program = (Resolve-Path $Program).Path
New-Item -ItemType Directory -Force $Results | Out-Null
$Results = (Resolve-Path $Results).Path
$fixtures = (Resolve-Path "$PSScriptRoot/../tests/FastPdf.Tests/fixtures").Path
$log = "$env:LOCALAPPDATA\FastPdf\timing.log"
$state = "$env:LOCALAPPDATA\FastPdf\state.txt"
$env:FASTPDF_TEST_REGISTER = '1'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing

function Invoke-SelfTest([string]$Folder) {
    $test = Start-Process $Program -PassThru -ArgumentList '--selftest', "`"$Folder`"", "`"$fixtures\A.pdf`"", "`"$fixtures\features.pdf`"", "`"$fixtures\big.pdf`""
    for ($i = 0; $i -lt 240 -and -not (Test-Path "$Folder/ready.txt") -and -not $test.HasExited; $i++) { Start-Sleep -Milliseconds 500 }
    $screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $picture = [System.Drawing.Bitmap]::new($screen.Width, $screen.Height)
    [System.Drawing.Graphics]::FromImage($picture).CopyFromScreen($screen.Location, [System.Drawing.Point]::Empty, $screen.Size)
    $picture.Save("$Folder/screen.png")
    if (-not $test.WaitForExit(60000)) { $test.Kill(); throw 'The self-test did not finish.' }
    Get-Content "$Folder/result.txt", "$Folder/timing.log"
    if ((Get-Content "$Folder/result.txt")[-1] -ne 'OK') { throw 'The self-test failed.' }
}

function Measure-Start([string]$Name) {
    Remove-Item $log, $state -ErrorAction SilentlyContinue
    foreach ($n in 1..$Starts) {
        $run = Start-Process $Program -PassThru -ArgumentList "`"$fixtures\big.pdf`""
        for ($i = 0; $i -lt 100; $i++) {
            Start-Sleep -Milliseconds 100
            if ((Test-Path $log) -and @(Select-String 'start-up stages' $log).Count -ge $n) { break }
        }
        $run.CloseMainWindow() | Out-Null
        if (-not $run.WaitForExit(5000)) { $run.Kill(); throw 'The window did not close.' }
    }
    Copy-Item $log "$Results/startup-$Name.log"
    $times = @(Select-String 'start to first page (\d+)' $log | ForEach-Object { [int]$_.Matches[0].Groups[1].Value })
    if ($times.Count -ne $Starts) { throw "Only $($times.Count) of $Starts starts were measured." }
    if (Select-String 'protections refused' $log) { throw 'Windows refused a protection.' }
    $sorted = $times | Sort-Object
    "$Name drawing, start to first page over $Starts starts: median $($sorted[[int](($Starts - 1) / 2)]) ms, lowest $($sorted[0]), highest $($sorted[-1])" |
        Tee-Object "$Results/startup.txt" -Append
    Get-Content $log -Tail 1
}

$printer = Get-Printer -ErrorAction SilentlyContinue | Where-Object Name -eq 'Microsoft Print to PDF'
if ($printer) { $env:FASTPDF_TEST_PRINTER = $printer.Name } else { Write-Host 'No PDF printer here, so printing is not tested.' }
Invoke-SelfTest "$Results"
Measure-Start 'normal'
$env:FASTPDF_TEST_PRINTER = ''
$env:FASTPDF_DRAWING = 'graphics'
Invoke-SelfTest "$Results/graphics"
Measure-Start 'graphics'
$env:FASTPDF_DRAWING = ''

# A second start must hand its file to the running window and end by itself.
Remove-Item $log
$first = Start-Process $Program -PassThru -ArgumentList "`"$fixtures\A.pdf`""
Start-Sleep -Seconds 3
$second = Start-Process $Program -PassThru -ArgumentList "`"$fixtures\big.pdf`""
if (-not $second.WaitForExit(5000)) { $second.Kill(); $first.Kill(); throw 'The second start opened its own window.' }
Start-Sleep -Seconds 1
$first.CloseMainWindow() | Out-Null
if (-not $first.WaitForExit(5000)) { $first.Kill() }
$handed = Select-String 'open to first page.*300 pages' $log
if (-not $handed) { throw 'The running window did not open the second file.' }
"Second file: $($handed.Line)" | Tee-Object "$Results/startup.txt" -Append

# A start without files must bring back both tabs, with the last one open.
Remove-Item $log
if (@(Select-String '^tab\t' $state).Count -ne 2) { throw 'The open tabs were not remembered.' }
$again = Start-Process $Program -PassThru
Start-Sleep -Seconds 3
$again.CloseMainWindow() | Out-Null
if (-not $again.WaitForExit(5000)) { $again.Kill(); throw 'The window did not close.' }
if (-not (Select-String 'start to first page.*300 pages' $log)) { throw 'The last tab did not come back.' }
'Tabs came back after a restart.' | Tee-Object "$Results/startup.txt" -Append

# Small pictures in the log, for whoever cannot download the results: the window, and the printed page opened again.
function Show-Picture([string]$Name, [System.Drawing.Image]$Picture) {
    $codec = [System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object MimeType -eq 'image/jpeg'
    $quality = [System.Drawing.Imaging.EncoderParameters]::new(1)
    $quality.Param[0] = [System.Drawing.Imaging.EncoderParameter]::new([System.Drawing.Imaging.Encoder]::Quality, 55L)
    $memory = [System.IO.MemoryStream]::new()
    $Picture.Save($memory, $codec, $quality)
    Write-Host "::group::$Name"
    [Convert]::ToBase64String($memory.ToArray(), 'InsertLineBreaks') -split "`r`n" | ForEach-Object { Write-Host "$Name|$_" }
    Write-Host '::endgroup::'
}
Show-Picture 'WINDOW' ([System.Drawing.Image]::FromFile("$Results/screen.png"))
foreach ($name in 'annotations', 'organize') { Show-Picture $name.ToUpper() ([System.Drawing.Image]::FromFile("$Results/picture-$name.png")) }
if (Test-Path "$Results/printed.pdf") {
    $viewer = Start-Process $Program -PassThru -ArgumentList "`"$Results\printed.pdf`""
    Start-Sleep -Seconds 3
    $screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $picture = [System.Drawing.Bitmap]::new($screen.Width, $screen.Height)
    [System.Drawing.Graphics]::FromImage($picture).CopyFromScreen($screen.Location, [System.Drawing.Point]::Empty, $screen.Size)
    $viewer.CloseMainWindow() | Out-Null
    Show-Picture 'PRINTED' $picture
}
