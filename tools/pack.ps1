# Builds the program folder and the zip file that people download. The page tool qpdf comes from its own release page
# and is only accepted when its checksum matches.
param([string]$Output = 'artifacts')
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$folder = "$Output/FastPdf"
$qpdf = 'qpdf-12.4.4-msvc64'
$qpdfHash = '1923ff288877af3ed67dcf3cfa2ef17eebb7e7b230f6775beeb2aa85dbd6cdad'

# The same as OriginalFiles.Fingerprint: a checksum that stays the same when somebody signs the file.
function Get-Fingerprint([string]$Path) {
    $file = [IO.File]::ReadAllBytes((Resolve-Path $Path).Path)
    $header = [BitConverter]::ToInt32($file, 0x3C) + 24
    if ([BitConverter]::ToUInt16($file, $header) -ne 0x20B) { throw "$Path is not a 64-bit library." }
    $end = [BitConverter]::ToUInt32($file, $header + 144)
    if ($end -eq 0) { $end = $file.Length }
    $plain = [byte[]]::new(($end + 7) -band -bnot 7)
    [Array]::Copy($file, $plain, $end)
    [Array]::Clear($plain, $header + 64, 4)
    [Array]::Clear($plain, $header + 144, 8)
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($plain))
}

# The preview comes first, because the program only installs exactly these two libraries for the whole computer.
dotnet publish "$root/src/FastPdf.Preview" -c Release -r win-x64 -o "$Output/preview"
if ($LASTEXITCODE -ne 0) { throw 'The build of the preview failed.' }
$prints = "-p:PreviewFingerprint=$(Get-Fingerprint "$Output/preview/FastPdfPreview.dll")", "-p:PdfiumFingerprint=$(Get-Fingerprint "$Output/preview/pdfium.dll")"
dotnet publish "$root/src/FastPdf.App" -c Release -r win-x64 -o $folder @prints
if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }
Copy-Item "$Output/preview/FastPdfPreview.dll" $folder
Remove-Item "$folder/*.pdb"

$download = "$Output/$qpdf.zip"
if (-not (Test-Path $download)) { Invoke-WebRequest "https://github.com/qpdf/qpdf/releases/download/v12.4.4/$qpdf.zip" -OutFile $download }
if ((Get-FileHash $download -Algorithm SHA256).Hash -ne $qpdfHash) { Remove-Item $download; throw 'The qpdf download does not have the expected checksum.' }
Expand-Archive $download "$Output/qpdf" -Force
New-Item -ItemType Directory -Force "$folder/qpdf" | Out-Null
Copy-Item "$Output/qpdf/$qpdf/bin/qpdf.exe", "$Output/qpdf/$qpdf/bin/*.dll" "$folder/qpdf"

Copy-Item "$root/tools/使用說明.txt" $folder
Copy-Item "$root/licenses" "$folder/licenses" -Recurse -Force
Copy-Item "$root/LICENSE" "$folder/LICENSE.txt"

$version = ([xml](Get-Content "$root/Directory.Build.props")).Project.PropertyGroup.Version
$zip = "$Output/FastPdf-$version-win-x64.zip"
Compress-Archive $folder $zip -Force
"$((Get-FileHash $zip -Algorithm SHA256).Hash.ToLower())  FastPdf-$version-win-x64.zip" | Set-Content "$zip.sha256"
Copy-Item "$root/tools/release-notes.md" $Output
Set-Content "$Output/version.txt" $version -NoNewline
Get-ChildItem $folder -Recurse -File | Where-Object FullName -NotLike '*licenses*' | Format-Table Name, Length
Get-Item $zip | Format-Table Name, Length
