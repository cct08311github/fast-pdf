# Shows PDF files through the preview handler on Windows: in a small stand-in for Outlook as a 64-bit and a 32-bit program,
# and in the real File Explorer. The self-test in check-windows.ps1 has registered the handler before.
param([Parameter(Mandatory)][string]$Program, [Parameter(Mandatory)][string]$Results)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $Results | Out-Null
$Results = (Resolve-Path $Results).Path
$Program = (Resolve-Path $Program).Path
$library = (Resolve-Path (Join-Path (Split-Path $Program) 'FastPdfPreview.dll')).Path
$fixtures = (Resolve-Path "$PSScriptRoot/../tests/FastPdf.Tests/fixtures").Path
$handler = '{A6D26903-A572-40C1-AFE1-04F8976295EA}'

$registered = (Get-ItemProperty "HKCU:\Software\Classes\CLSID\$handler\InprocServer32").'(default)'
if ($registered -ne $library) { throw "The registered library is $registered." }
'EnableLUA: ' + (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System').EnableLUA

# Outlook 2019 only finds previewers that are registered for the whole computer, in the part that matches its own kind.
function Invoke-Program([string]$Command) {
    $run = Start-Process $Program -ArgumentList $Command -PassThru -Wait
    if ($run.ExitCode -ne 0) { throw "$Command ended with $($run.ExitCode)." }
}
$machineClasses = "HKLM:\SOFTWARE\Classes\CLSID\$handler", "HKLM:\SOFTWARE\Classes\WOW6432Node\CLSID\$handler"
$machineLists = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\PreviewHandlers', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\PreviewHandlers'

# The step that runs as administrator takes only the libraries of this build, but a company may sign them.
$copy = "$env:TEMP\changed copy"
$cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=FastPdf test' -CertStoreLocation Cert:\CurrentUser\My
foreach ($name in 'FastPdfPreview.dll', 'pdfium.dll') {
    Copy-Item (Split-Path $Program) $copy -Recurse
    $bytes = [IO.File]::ReadAllBytes("$copy\$name")
    $bytes[$bytes.Length / 2] = $bytes[$bytes.Length / 2] -bxor 1
    [IO.File]::WriteAllBytes("$copy\$name", $bytes)
    $run = Start-Process "$copy\FastPdf.exe" -ArgumentList '--install-preview' -PassThru -Wait
    if ($run.ExitCode -eq 0 -or (Test-Path "$env:ProgramFiles\FastPdf Preview") -or (Test-Path $machineClasses[0])) { throw "A changed $name was installed." }
    "A changed $name is refused with $('{0:X8}' -f $run.ExitCode)"
    Remove-Item $copy -Recurse -Force
}
Copy-Item (Split-Path $Program) $copy -Recurse
Get-Item "$copy\*.exe", "$copy\*.dll" | ForEach-Object {
    if (-not (Set-AuthenticodeSignature $_ $cert).SignerCertificate) { throw "$_ could not be signed." }
}
$run = Start-Process "$copy\FastPdf.exe" -ArgumentList '--install-preview' -PassThru -Wait
if ($run.ExitCode -ne 0) { throw "Signed libraries are refused with $('{0:X8}' -f $run.ExitCode)." }
'Signed libraries are accepted'
Remove-Item $copy -Recurse -Force
Remove-Item "Cert:\CurrentUser\My\$($cert.Thumbprint)"

Invoke-Program '--install-preview'
Invoke-Program '--install-preview'
$shared = foreach ($class in $machineClasses) { (Get-ItemProperty "$class\InprocServer32").'(default)' }
foreach ($path in $shared) {
    if ($path -notlike "$env:ProgramFiles\FastPdf Preview\*" -or (Get-FileHash $path).Hash -ne (Get-FileHash $library).Hash) { throw "The shared library is $path." }
}
foreach ($list in $machineLists) { if (-not (Get-ItemProperty $list).$handler) { throw "The previewer is missing in $list." } }
"Registered for the whole computer: $($shared -join ', ')"

[IO.File]::WriteAllText("$Results\broken.pdf", 'This is not a PDF.')
$run = @"
`$ErrorActionPreference = 'Stop'
Add-Type -Path '$PSScriptRoot\preview-host.cs' -ReferencedAssemblies System.Windows.Forms, System.Drawing
[PreviewHost]::Run('$handler', @('$fixtures\A.pdf', '$fixtures\big.pdf', '$fixtures\features.pdf', '$fixtures\E_enc_user.pdf', '$Results\broken.pdf'), '$Results')
[PreviewHost]::Hurry('$handler', @('$fixtures\A.pdf', '$fixtures\big.pdf', '$fixtures\E_enc_user.pdf', '$Results\broken.pdf', '$fixtures\S_signed.pdf'), 100)
"@
Set-Content "$Results\run.ps1" $run -Encoding utf8BOM
$failed = @()
$begin = Get-Date
foreach ($shell in "$env:windir\System32", "$env:windir\SysWOW64") {
    "Host: $shell"
    & "$shell\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -STA -ExecutionPolicy Bypass -File "$Results\run.ps1" 2>&1 | ForEach-Object { "$_" } | Tee-Object "$Results\log.txt" -Append
    if ($LASTEXITCODE -ne 0) { $failed += $shell }
    Start-Sleep -Seconds 1
    Get-Process prevhost -ErrorAction SilentlyContinue | ForEach-Object { "Still running: prevhost $($_.Id), memory $([int]($_.WorkingSet64 / 1MB)) MB" }
}

# With few rights, as File Explorer runs previews on an ordinary computer.
$low = "$env:TEMP\low rights"
New-Item -ItemType Directory -Force "$low\temp" | Out-Null
Copy-Item "$env:windir\System32\WindowsPowerShell\v1.0\powershell.exe" $low
& "$env:windir\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -Command "Add-Type -Path '$PSScriptRoot\preview-host.cs' -ReferencedAssemblies System.Windows.Forms, System.Drawing -OutputAssembly '$low\host.dll'"
Set-Content "$low\run.ps1" @"
`$ErrorActionPreference = 'Stop'
[void][Reflection.Assembly]::Load([IO.File]::ReadAllBytes('$low\host.dll'))
[PreviewHost]::Run('$handler', @('$fixtures\A.pdf', '$fixtures\big.pdf'), '$low\temp')
"@ -Encoding utf8BOM
& "$env:windir\System32\icacls.exe" $low /setintegritylevel '(OI)(CI)low' /T | Out-Null
$temp = $env:TEMP
$env:TEMP = $env:TMP = "$low\temp"
'Host with few rights'
& "$low\powershell.exe" -NoProfile -STA -ExecutionPolicy Bypass -File "$low\run.ps1" 2>&1 | ForEach-Object { "$_" } | Tee-Object "$Results\log-low.txt"
if ($LASTEXITCODE -ne 0 -or -not (Select-String 'rights level 4096' "$Results\log-low.txt")) { $failed += 'low rights' }
$env:TEMP = $env:TMP = $temp

. "$PSScriptRoot/show-picture.ps1"
Add-Type -AssemblyName System.Drawing
foreach ($name in 'A-64', 'big-64-end', 'big-64-zoomed', 'big-64-narrow', 'E_enc_user-64', 'broken-64') {
    if (Test-Path "$Results\$name.png") { Show-Picture $name ([System.Drawing.Image]::FromFile("$Results\$name.png")) }
}

# The real File Explorer, with its preview pane switched on.
$folder = "$env:TEMP\preview files"
New-Item -ItemType Directory -Force $folder | Out-Null
Copy-Item "$fixtures\A.pdf", "$fixtures\features.pdf", "$fixtures\big.pdf" $folder
Start-Process explorer.exe "`"$folder`""
$shell = New-Object -ComObject Shell.Application
$window = $null
for ($i = 0; $i -lt 40 -and -not $window; $i++) {
    Start-Sleep -Milliseconds 500
    $window = $shell.Windows() | Where-Object { $_.Document.Folder.Self.Path -like '*preview files' } | Select-Object -First 1
}
if (-not $window) { throw 'File Explorer did not open.' }
Add-Type -AssemblyName System.Windows.Forms
Add-Type -Namespace Win -Name Api -MemberDefinition '[DllImport("user32")] public static extern bool SetForegroundWindow(IntPtr window);'
function Save-Screen([string]$Name) {
    $screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $picture = [System.Drawing.Bitmap]::new($screen.Width, $screen.Height)
    [System.Drawing.Graphics]::FromImage($picture).CopyFromScreen($screen.Location, [System.Drawing.Point]::Empty, $screen.Size)
    $picture.Save("$Results\$Name.png")
    Show-Picture $Name $picture
}
function Select-File([string]$Name) {
    $selectOnlyShowFocus = 1 + 4 + 8 + 16
    $window.Document.SelectItem($window.Document.Folder.ParseName($Name), $selectOnlyShowFocus)
}
Start-Sleep -Seconds 2
Select-File 'A.pdf'
[Win.Api]::SetForegroundWindow([IntPtr]$window.HWND) | Out-Null
Start-Sleep -Milliseconds 500
[System.Windows.Forms.SendKeys]::SendWait('%p')
$used = $null
for ($i = 0; $i -lt 30 -and -not $used; $i++) {
    Start-Sleep -Milliseconds 500
    $used = Get-Process prevhost -ErrorAction SilentlyContinue | Where-Object { $_.Modules.FileName -contains $library }
}
Start-Sleep -Seconds 1
Save-Screen 'EXPLORER-A'
Select-File 'big.pdf'
Start-Sleep -Seconds 2
Save-Screen 'EXPLORER-big'
if ($used) {
    $level = (& "$env:windir\System32\whoami.exe" /groups | Select-String 'Mandatory Label') -replace '\s+', ' '
    "File Explorer shows the preview in prevhost $($used.Id -join ', '). This test itself runs with: $level"
}
else { $failed += 'File Explorer' }
$window.Quit()

# Without the part of the user, the registration for the whole computer must work alone.
Get-Process prevhost -ErrorAction SilentlyContinue | Stop-Process -Force
Remove-Item "HKCU:\Software\Classes\CLSID\$handler", 'HKCU:\Software\Classes\AppID\{86FD2740-71EF-4F4A-926E-E004C3D643C7}' -Recurse
New-Item -ItemType Directory -Force "$Results\machine" | Out-Null
Set-Content "$Results\machine.ps1" @"
`$ErrorActionPreference = 'Stop'
Add-Type -Path '$PSScriptRoot\preview-host.cs' -ReferencedAssemblies System.Windows.Forms, System.Drawing
[PreviewHost]::Run('$handler', @('$fixtures\A.pdf', '$fixtures\big.pdf'), '$Results\machine')
"@ -Encoding utf8BOM
foreach ($shell in "$env:windir\System32", "$env:windir\SysWOW64") {
    "Host with the registration of the computer only: $shell"
    & "$shell\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -STA -ExecutionPolicy Bypass -File "$Results\machine.ps1" 2>&1 | ForEach-Object { "$_" }
    if ($LASTEXITCODE -ne 0) { $failed += "computer only, $shell" }
}
Get-Process prevhost -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 1
Invoke-Program '--remove-preview'
foreach ($class in $machineClasses) { if (Test-Path $class) { $failed += "removing $class" } }
foreach ($list in $machineLists) { if ((Get-ItemProperty $list).$handler) { $failed += "removing from $list" } }
if (Test-Path "$env:ProgramFiles\FastPdf Preview") { $failed += 'removing the shared files' }

$crashes = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $begin; ProviderName = 'Application Error', '.NET Runtime', 'Windows Error Reporting' } -ErrorAction SilentlyContinue |
    Where-Object Message -Match 'prevhost|FastPdf'
if ($crashes) { $crashes | Format-List TimeCreated, Message | Out-String; $failed += 'crashes' } else { 'No crashes.' }
if ($failed) { throw "The preview failed in $($failed -join ', ')." }
