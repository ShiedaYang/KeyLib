param([Parameter(Mandatory = $true)][string]$WixBin)
$ErrorActionPreference = 'Stop'
$WixBin = (Resolve-Path -LiteralPath $WixBin).Path
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'bin\release'
$work = Join-Path $out 'work'
$payload = Join-Path $work 'payload'
$icon = Join-Path $root 'assets\KeyLib.ico'
foreach ($tool in 'candle.exe','light.exe','WixUIExtension.dll') {
    if (!(Test-Path -LiteralPath (Join-Path $WixBin $tool))) { throw "WiX 3 is missing $tool" }
}
New-Item -ItemType Directory -Path $work -Force | Out-Null
& (Join-Path $root 'Build.ps1') -Destination $payload
$info = (Get-Item -LiteralPath "$payload\KeyLib.exe").VersionInfo
$version = [version]$info.FileVersion
$base = "KeyLib-v$($info.ProductVersion)-win-x64"
$zip = Join-Path $out "$base-portable.zip"
$msi = Join-Path $out "$base-setup.msi"

# Package only the release payload. Never recurse through a user's installation.
$files = foreach ($file in 'KeyLib.exe','libsodium.dll','libsodium-LICENSE.txt','README.md','LICENSE') {
    (Get-Item -LiteralPath (Join-Path $payload $file)).FullName
}
Compress-Archive -LiteralPath $files -DestinationPath $zip -Force
$license = Get-Content -LiteralPath "$payload\LICENSE" -Raw -Encoding UTF8
$rtf = '{\rtf1\ansi\deff0{\fonttbl{\f0 Segoe UI;}}\f0\fs18 ' +
    ($license.Replace('\','\\').Replace('{','\{').Replace('}','\}') -replace '\r?\n', '\par ') + '}'
[IO.File]::WriteAllText("$work\License.rtf", $rtf, [Text.Encoding]::ASCII)

Add-Type -AssemblyName System.Drawing
function New-SetupArtwork([string]$name, [int]$height, [Drawing.Rectangle]$logo) {
    $image = [Drawing.Bitmap]::new(493, $height, [Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $graphics = [Drawing.Graphics]::FromImage($image)
    $mark = [Drawing.Icon]::new($icon, 128, 128)
    try {
        $graphics.Clear([Drawing.Color]::White)
        if ($height -gt 100) {
            $tint = [Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(237,243,255))
            try { $graphics.FillRectangle($tint, 0, 0, 158, $height) } finally { $tint.Dispose() }
        }
        $graphics.DrawIcon($mark, $logo)
        $image.Save("$work\$name.bmp", [Drawing.Imaging.ImageFormat]::Bmp)
    } finally { $mark.Dispose(); $graphics.Dispose(); $image.Dispose() }
}
New-SetupArtwork Dialog 312 ([Drawing.Rectangle]::new(31,108,96,96))
New-SetupArtwork Banner 58 ([Drawing.Rectangle]::new(437,9,40,40))

& "$WixBin\candle.exe" -nologo -arch x64 "-dVersion=$($version.ToString(3))" "-dPayload=$payload" "-dWork=$work" "-dIcon=$icon" -out "$work\KeyLib.wixobj" "$PSScriptRoot\KeyLib.wxs"
if ($LASTEXITCODE -ne 0) { throw 'MSI compilation failed.' }
& "$WixBin\light.exe" -nologo -spdb -cultures:zh-cn -ext "$WixBin\WixUIExtension.dll" -out $msi "$work\KeyLib.wixobj"
if ($LASTEXITCODE -ne 0) { throw 'MSI linking failed.' }
$checksums = foreach ($file in $msi,$zip) {
    '{0}  {1}' -f (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant(), [IO.Path]::GetFileName($file)
}
$checksums | Set-Content -LiteralPath "$out\SHA256SUMS.txt" -Encoding Ascii
$checksums
