# Downloads the yt-dlp, ffmpeg and aria2 binaries that ship next to the app (into Tools\).
# Sources:
#   yt-dlp : https://github.com/yt-dlp/yt-dlp/releases          (yt-dlp.exe)
#   ffmpeg : https://github.com/yt-dlp/FFmpeg-Builds/releases   (win64 gpl, the build yt-dlp recommends)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$Root = Split-Path -Parent $PSScriptRoot
$Tools = Join-Path $Root 'Tools'
New-Item -ItemType Directory -Force $Tools | Out-Null

$YtDlpUrl = if ($env:YTDLP_URL) { $env:YTDLP_URL } else { 'https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe' }
$FfmpegUrl = if ($env:FFMPEG_URL) { $env:FFMPEG_URL } else { 'https://github.com/yt-dlp/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip' }

$ytdlp = Join-Path $Tools 'yt-dlp.exe'
if (-not (Test-Path $ytdlp)) {
    Write-Host '-> downloading yt-dlp...'
    Invoke-WebRequest $YtDlpUrl -OutFile $ytdlp
}

$ffmpeg = Join-Path $Tools 'ffmpeg.exe'
if (-not (Test-Path $ffmpeg)) {
    Write-Host '-> downloading ffmpeg...'
    $zip = Join-Path $Tools 'ffmpeg.zip'
    $unpack = Join-Path $Tools '_ffmpeg'
    Invoke-WebRequest $FfmpegUrl -OutFile $zip
    if (Test-Path $unpack) { Remove-Item -Recurse -Force $unpack }
    Expand-Archive $zip -DestinationPath $unpack
    Copy-Item (Get-ChildItem $unpack -Recurse -Filter ffmpeg.exe | Select-Object -First 1).FullName $ffmpeg
    Remove-Item -Recurse -Force $unpack, $zip
}

# aria2 v1.37.0. Check the archive against the SHA-256 published in the WinGet manifest.
$Aria = Join-Path $Tools 'aria2c.exe'
if (-not (Test-Path -LiteralPath $Aria)) {
    $archive = Join-Path $Tools 'aria2.zip'
    $name = 'aria2-1.37.0-win-64bit-build1'
    $uri = "https://github.com/aria2/aria2/releases/download/release-1.37.0/$name.zip"
    Invoke-WebRequest $uri -OutFile $archive
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne '67D015301EEF0B612191212D564C5BB0A14B5B9C4796B76454276A4D28D9B288') {
        throw 'aria2 checksum mismatch'
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zipFile = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        [IO.Compression.ZipFileExtensions]::ExtractToFile($zipFile.GetEntry("$name/aria2c.exe"), $Aria, $false)
        [IO.Compression.ZipFileExtensions]::ExtractToFile($zipFile.GetEntry("$name/COPYING"), (Join-Path $Tools 'aria2-COPYING.txt'), $true)
    } finally { $zipFile.Dispose() }
    Remove-Item -LiteralPath $archive
}
Write-Host 'Tools ready:'
& $Aria --version | Select-Object -First 1
& $ytdlp --version
& $ffmpeg -version | Select-Object -First 1
