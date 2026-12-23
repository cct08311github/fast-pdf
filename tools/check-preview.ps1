# Shows PDF files through the preview handler on Windows: in a small stand-in for Outlook as a 64-bit and a 32-bit program,
# and in the real File Explorer. The self-test in check-windows.ps1 has registered the handler before.
param([Parameter(Mandatory)][string]$Program, [Parameter(Mandatory)][string]$Results)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $Results | Out-Null
$Results = (Resolve-Path $Results).Path
$library = (Resolve-Path (Join-Path (Split-Path $Program) 'FastPdfPreview.dll')).Path
$fixtures = (Resolve-Path "$PSScriptRoot/../tests/FastPdf.Tests/fixtures").Path
$handler = '{A6D26903-A572-40C1-AFE1-04F8976295EA}'

$registered = (Get-ItemProperty "HKCU:\Software\Classes\CLSID\$handler\InprocServer32").'(default)'
if ($registered -ne $library) { throw "The registered library is $registered." }
'EnableLUA: ' + (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System').EnableLUA

[IO.File]::WriteAllText("$Results\broken.pdf", 'This is not a PDF.')
$run = @"
`$ErrorActionPreference = 'Stop'
Add-Type -Path '$PSScriptRoot\preview-host.cs' -ReferencedAssemblies System.Windows.Forms, System.Drawing
[PreviewHost]::Run('$handler', @('$fixtures\A.pdf', '$fixtures\big.pdf', '$fixtures\features.pdf', '$fixtures\E_enc_user.pdf', '$Results\broken.pdf'), '$Results')
[PreviewHost]::Hurry('$handler', @('$fixtures\A.pdf', '$fixtures\big.pdf', '$fixtures\E_enc_user.pdf', '$Results\broken.pdf', '$fixtures\S_signed.pdf'), 100)
"@
Set-Content "$Results\run.ps1" $run -Encoding utf8BOM
$failed = @()
foreach ($shell in "$env:windir\System32", "$env:windir\SysWOW64") {
    "Host: $shell"
    & "$shell\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -STA -ExecutionPolicy Bypass -File "$Results\run.ps1" 2>&1 | ForEach-Object { "$_" } | Tee-Object "$Results\log.txt" -Append
    if ($LASTEXITCODE -ne 0) { $failed += $shell }
    Start-Sleep -Seconds 1
    Get-Process prevhost -ErrorAction SilentlyContinue | ForEach-Object { "Still running: prevhost $($_.Id), memory $([int]($_.WorkingSet64 / 1MB)) MB" }
}

. "$PSScriptRoot/show-picture.ps1"
Add-Type -AssemblyName System.Drawing
foreach ($name in 'A-64', 'big-64-end', 'big-64-zoomed', 'big-64-narrow', 'E_enc_user-64', 'broken-64') {
    if (Test-Path "$Results\$name.png") { Show-Picture $name ([System.Drawing.Image]::FromFile("$Results\$name.png")) }
}

# The real File Explorer, with its preview pane switched on.
$folder = "$env:TEMP\preview files"
New-Item -ItemType Directory -Force $folder | Out-Null
Copy-Item "$fixtures\A.pdf", "$fixtures\features.pdf", "$fixtures\big.pdf" $folder
$settings = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Modules\GlobalSettings'
New-Item "$settings\DetailsContainer", "$settings\Sizer" -Force | Out-Null
Set-ItemProperty "$settings\DetailsContainer" DetailsContainer ([byte[]](1, 0, 0, 0, 2, 0, 0, 0)) -Type Binary
Set-ItemProperty "$settings\Sizer" DetailsContainerSizer ([byte[]](0xF4, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0xD0, 2, 0, 0)) -Type Binary
Start-Process explorer.exe "/select,`"$folder\A.pdf`""
$used = $null
for ($i = 0; $i -lt 40 -and -not $used; $i++) {
    Start-Sleep -Milliseconds 500
    $used = Get-Process prevhost -ErrorAction SilentlyContinue | Where-Object { $_.Modules.FileName -contains $library }
}
Start-Sleep -Seconds 2
Add-Type -AssemblyName System.Windows.Forms
$screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
$picture = [System.Drawing.Bitmap]::new($screen.Width, $screen.Height)
[System.Drawing.Graphics]::FromImage($picture).CopyFromScreen($screen.Location, [System.Drawing.Point]::Empty, $screen.Size)
$picture.Save("$Results\explorer.png")
Show-Picture 'EXPLORER' $picture
if ($used) { "File Explorer shows the preview in prevhost $($used.Id)." } else { Write-Host 'File Explorer did not load the preview here.' }
if ($failed) { throw "The preview failed in $($failed -join ', ')." }
