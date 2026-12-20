# Pobiera zależności binarne potrzebne do zbudowania PhoneCam (Windows):
#  - FFmpeg 8.1 (LGPL, shared) z BtbN/FFmpeg-Builds -> third_party\ffmpeg
#  - Android platform-tools (adb.exe + DLL) -> third_party\platform-tools
# Uruchom raz przed pierwszym buildem: powershell -ExecutionPolicy Bypass -File tools\fetch-deps.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$tp = Join-Path $root 'third_party'
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("phonecam-deps-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $tmp | Out-Null

try {
    $ffDir = Join-Path $tp 'ffmpeg'
    if (-not (Test-Path (Join-Path $ffDir 'avcodec-62.dll'))) {
        $zip = Join-Path $tmp 'ffmpeg.zip'
        $url = 'https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n8.1-latest-win64-lgpl-shared-8.1.zip'
        Write-Host "Pobieram FFmpeg: $url"
        Invoke-WebRequest -Uri $url -OutFile $zip -UseBasicParsing
        Expand-Archive $zip -DestinationPath (Join-Path $tmp 'ff') -Force
        $src = Get-ChildItem (Join-Path $tmp 'ff') -Directory | Select-Object -First 1
        New-Item -ItemType Directory -Force $ffDir | Out-Null
        Copy-Item (Join-Path $src.FullName 'bin\*.dll') $ffDir -Force
        Copy-Item (Join-Path $src.FullName 'LICENSE.txt') (Join-Path $ffDir 'LICENSE.txt') -Force
        Write-Host "FFmpeg OK"
    } else { Write-Host "FFmpeg już jest" }

    $ptDir = Join-Path $tp 'platform-tools'
    if (-not (Test-Path (Join-Path $ptDir 'adb.exe'))) {
        New-Item -ItemType Directory -Force $ptDir | Out-Null
        $sdkPt = Join-Path $env:LOCALAPPDATA 'Android\Sdk\platform-tools'
        if (Test-Path (Join-Path $sdkPt 'adb.exe')) {
            Write-Host "Kopiuję adb z Android SDK: $sdkPt"
            $from = $sdkPt
        } else {
            $zip = Join-Path $tmp 'pt.zip'
            $url = 'https://dl.google.com/android/repository/platform-tools-latest-windows.zip'
            Write-Host "Pobieram platform-tools: $url"
            Invoke-WebRequest -Uri $url -OutFile $zip -UseBasicParsing
            Expand-Archive $zip -DestinationPath (Join-Path $tmp 'pt') -Force
            $from = Join-Path $tmp 'pt\platform-tools'
        }
        foreach ($f in 'adb.exe','AdbWinApi.dll','AdbWinUsbApi.dll','NOTICE.txt') {
            Copy-Item (Join-Path $from $f) $ptDir -Force
        }
        Write-Host "platform-tools OK"
    } else { Write-Host "platform-tools już są" }
} finally {
    Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
}
