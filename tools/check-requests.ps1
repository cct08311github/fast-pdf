# Run before the other UI checks on a fresh Windows runner. Never reuse a profile or an open viewer.
#Requires -Version 7.4
param([Parameter(Mandatory)][string]$Program, [Parameter(Mandatory)][string]$Results)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or $env:GITHUB_ACTIONS -cne 'true') { throw 'Use a fresh Windows Actions runner.' }
$root = (Resolve-Path "$PSScriptRoot\..").Path
$Program = [IO.Path]::GetFullPath($Program, $PWD.ProviderPath)
$Results = [IO.Path]::GetFullPath($Results, $PWD.ProviderPath)
if ($Program -ine "$root\artifacts\FastPdf\FastPdf.exe" -or -not $Results.StartsWith("$root\artifacts\", 'OrdinalIgnoreCase')) {
    throw 'Use the local build and an output directory under artifacts.'
}
$data = [IO.Path]::Combine([Environment]::GetFolderPath('LocalApplicationData'), 'FastPdf')
foreach ($path in $root, $data) {
    if ($path -notmatch '^[A-Za-z]:\\' -or [IO.DriveInfo]::new($path).DriveType -ne 'Fixed') {
        throw 'The build and the test profile must be on local disks.'
    }
}
if ((Test-Path -LiteralPath $data) -or [Diagnostics.Process]::GetProcessesByName('FastPdf').Length) {
    throw 'A FastPdf profile or process already exists.'
}

Add-Type -Path "$PSScriptRoot\request-client.cs"
$version = ([xml](Get-Content "$root\Directory.Build.props" -Raw)).Project.PropertyGroup.Version
$fixtures = "$root\tests\FastPdf.Tests\fixtures"
$folder = "$root\artifacts\requests-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $folder | Out-Null
New-Item -ItemType Directory -Force $Results | Out-Null
$kept = "$folder\文件 1.pdf"
$temporary = "$folder\暫存 2.pdf"
$locked = "$folder\需要密碼 3.pdf"
Copy-Item "$fixtures\features.pdf" $kept
Copy-Item "$fixtures\A.pdf" $temporary
Copy-Item "$fixtures\E_enc_user.pdf" $locked

New-Item -ItemType Directory $data | Out-Null
[RequestClient]::Check($Program, $version, $data, $kept, $temporary, $locked)
if (@(Get-ChildItem -LiteralPath $folder -Force).Count -ne 3 -or
    (Get-FileHash $kept).Hash -ne (Get-FileHash "$fixtures\features.pdf").Hash -or
    (Get-FileHash $locked).Hash -ne (Get-FileHash "$fixtures\E_enc_user.pdf").Hash -or
    (Get-FileHash $temporary).Hash -ne (Get-FileHash "$fixtures\A.pdf").Hash) {
    throw 'A request changed the input files or created output.'
}
# Only clean a successful run. A failed process can leave a session marker and the original failure must stay visible.
if ([Diagnostics.Process]::GetProcessesByName('FastPdf').Length) { throw 'FastPdf is still running.' }
foreach ($name in 'errors.log', 'errors.previous.log', 'active.session', 'recovery.session') {
    if (Test-Path -LiteralPath "$data\$name") { throw 'Normal requests, refusals or password cancellation left unexpected diagnostics.' }
}
foreach ($name in 'state.txt', 'timing.log', 'view.txt') { [IO.File]::Delete("$data\$name") }
[IO.Directory]::Delete($data)
"FastPdf $version OK: capabilities, refusal codes, answer length, show, page 2, temporary, restart, tool windows, password cancellation, unchanged files." |
    Tee-Object "$Results\requests.txt"
