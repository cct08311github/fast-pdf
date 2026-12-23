# Runs the published program on Windows: self-test, screenshot, printing to a file and start-up time.
param([Parameter(Mandatory)][string]$Program, [Parameter(Mandatory)][string]$Results, [int]$Starts = 9)
$ErrorActionPreference = 'Stop'
$Program = (Resolve-Path $Program).Path
New-Item -ItemType Directory -Force $Results | Out-Null
$Results = (Resolve-Path $Results).Path
$fixtures = (Resolve-Path "$PSScriptRoot/../tests/FastPdf.Tests/fixtures").Path

$printer = Get-Printer -ErrorAction SilentlyContinue | Where-Object Name -eq 'Microsoft Print to PDF'
if ($printer) { $env:FASTPDF_TEST_PRINTER = $printer.Name } else { Write-Host 'No PDF printer here, so printing is not tested.' }

$test = Start-Process $Program -PassThru -ArgumentList '--selftest', "`"$Results`"", "`"$fixtures\A.pdf`"", "`"$fixtures\big.pdf`""
for ($i = 0; $i -lt 120 -and -not (Test-Path "$Results/ready.txt") -and -not $test.HasExited; $i++) { Start-Sleep -Milliseconds 500 }
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
$picture = [System.Drawing.Bitmap]::new($screen.Width, $screen.Height)
[System.Drawing.Graphics]::FromImage($picture).CopyFromScreen($screen.Location, [System.Drawing.Point]::Empty, $screen.Size)
$picture.Save("$Results/screen.png")
if (-not $test.WaitForExit(60000)) { $test.Kill(); throw 'The self-test did not finish.' }
Get-Content "$Results/result.txt", "$Results/timing.log"
if ((Get-Content "$Results/result.txt")[-1] -ne 'OK') { throw 'The self-test failed.' }

$log = "$env:LOCALAPPDATA\FastPdf\timing.log"
Remove-Item $log -ErrorAction SilentlyContinue
foreach ($n in 1..$Starts) {
    $run = Start-Process $Program -PassThru -ArgumentList "`"$fixtures\big.pdf`""
    for ($i = 0; $i -lt 100; $i++) {
        Start-Sleep -Milliseconds 100
        if ((Test-Path $log) -and @(Select-String 'start-up stages' $log).Count -ge $n) { break }
    }
    $run.CloseMainWindow() | Out-Null
    if (-not $run.WaitForExit(5000)) { $run.Kill(); throw 'The window did not close.' }
}
Copy-Item $log "$Results/startup.log"
$times = Select-String 'start to first page (\d+)' $log | ForEach-Object { [int]$_.Matches[0].Groups[1].Value }
if (@($times).Count -ne $Starts) { throw "Only $(@($times).Count) of $Starts starts were measured." }
$sorted = $times | Sort-Object
"Start to first page over $Starts starts: median $($sorted[[int](($Starts - 1) / 2)]) ms, lowest $($sorted[0]), highest $($sorted[-1])" |
    Tee-Object "$Results/startup.txt"
Get-Content $log -Tail 4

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
