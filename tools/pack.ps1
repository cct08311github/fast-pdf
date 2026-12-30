# Builds the program folder and the zip file that people download. The page tool qpdf comes from its own release page,
# and the networks that read scans from the package RapidOCR. Both are only accepted when their checksums match.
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

# Restored as locked, without -r: that would also retarget the portable projects and change their lock files. Both
# projects name win-x64 themselves, so publishing needs no further restore.
foreach ($project in 'FastPdf.Preview', 'FastPdf.App') {
    dotnet restore "$root/src/$project" --locked-mode
    if ($LASTEXITCODE -ne 0) { throw "The locked restore of $project failed." }
}

# The preview comes first, because the program only installs exactly these two libraries for the whole computer.
dotnet publish "$root/src/FastPdf.Preview" -c Release -r win-x64 --no-restore -o "$Output/preview"
if ($LASTEXITCODE -ne 0) { throw 'The build of the preview failed.' }
$prints = "-p:PreviewFingerprint=$(Get-Fingerprint "$Output/preview/FastPdfPreview.dll")", "-p:PdfiumFingerprint=$(Get-Fingerprint "$Output/preview/pdfium.dll")"
dotnet publish "$root/src/FastPdf.App" -c Release -r win-x64 --no-restore -o $folder @prints
if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }
Copy-Item "$Output/preview/FastPdfPreview.dll" $folder
Remove-Item "$folder/*.pdb"

$download = "$Output/$qpdf.zip"
if (-not (Test-Path $download)) { Invoke-WebRequest "https://github.com/qpdf/qpdf/releases/download/v12.4.4/$qpdf.zip" -OutFile $download }
if ((Get-FileHash $download -Algorithm SHA256).Hash -ne $qpdfHash) { Remove-Item $download; throw 'The qpdf download does not have the expected checksum.' }
Expand-Archive $download "$Output/qpdf" -Force
New-Item -ItemType Directory -Force "$folder/qpdf" | Out-Null
Copy-Item "$Output/qpdf/$qpdf/bin/qpdf.exe", "$Output/qpdf/$qpdf/bin/*.dll" "$folder/qpdf"

# Everything for reading scans is in one folder. Windows has an older onnxruntime.dll, and maybe an older C++ runtime, so
# the program loads these files by their full names.
$ocr = "$folder/ocr"
New-Item -ItemType Directory -Force $ocr | Out-Null
Move-Item "$folder/onnxruntime.dll" $ocr -Force
Remove-Item "$folder/onnxruntime*", "$folder/*.lib"
$models = "$Output/rapidocr-3.10.1.zip"
$modelsAt = 'https://files.pythonhosted.org/packages/95/6b/9867b4316ef83931a631470c9a79145a4f1206866085363b012b7bf58c75/rapidocr-3.10.1-py3-none-any.whl'
if (-not (Test-Path $models)) { Invoke-WebRequest $modelsAt -OutFile $models }
if ((Get-FileHash $models -Algorithm SHA256).Hash -ne '2ee479ab844a802aaffb22b8dd3ae05b5a5f73094578cfdd533c16bf8431a31d') { Remove-Item $models; throw 'The download with the networks does not have the expected checksum.' }
Expand-Archive $models "$Output/rapidocr" -Force
Copy-Item "$Output/rapidocr/rapidocr/models/PP-OCRv6_det_small.onnx", "$Output/rapidocr/rapidocr/models/PP-OCRv6_rec_small.onnx" $ocr
$studio = & "${env:ProgramFiles(x86)}/Microsoft Visual Studio/Installer/vswhere.exe" -latest -products * -find 'VC/Redist/MSVC/*/x64/Microsoft.VC*.CRT/msvcp140.dll'
$runtime = $studio | Sort-Object { [version](Get-Item $_).VersionInfo.FileVersionRaw } | Select-Object -Last 1
if (-not $runtime) { throw 'Visual Studio does not have the C++ runtime to distribute.' }
foreach ($name in 'vcruntime140', 'vcruntime140_1', 'msvcp140', 'msvcp140_1') { Copy-Item "$(Split-Path $runtime)/$name.dll" $ocr }
Get-ChildItem $ocr | ForEach-Object { "$($_.Name) $($_.VersionInfo.FileVersion) $($_.Length)" }

Copy-Item "$root/tools/使用說明.txt" $folder
Copy-Item "$root/licenses" "$folder/licenses" -Recurse -Force
Copy-Item "$root/fast-common/LICENSE" "$folder/licenses/Fast.Protocol-LICENSE.txt"
Copy-Item "$root/LICENSE" "$folder/LICENSE.txt"

$version = ([xml](Get-Content "$root/Directory.Build.props")).Project.PropertyGroup.Version
if ($version -cnotmatch '^(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){3}\z') { throw "The version $version does not have four numbers." }
$zip = "$Output/FastPdf-$version-win-x64.zip"
Compress-Archive $folder $zip -Force
"$((Get-FileHash $zip -Algorithm SHA256).Hash.ToLower())  FastPdf-$version-win-x64.zip" | Set-Content "$zip.sha256"
Copy-Item "$root/tools/release-notes.md" $Output
Set-Content "$Output/version.txt" $version -NoNewline
Get-ChildItem $folder -Recurse -File | Where-Object FullName -NotLike '*licenses*' | Format-Table Name, Length
Get-Item $zip | Format-Table Name, Length
