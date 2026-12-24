# Writes a small picture into the log, for whoever cannot download the results.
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
