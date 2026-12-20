<#
.SYNOPSIS
    Buduje wydanie PhoneCam dla Windows: natywną DLL wirtualnej kamery, aplikację
    (single-file, self-contained, win-x64) i instalator Inno Setup.

.DESCRIPTION
    Kroki:
      1. Zależności binarne (FFmpeg, platform-tools) – pobiera tools\fetch-deps.ps1, jeśli ich brak.
      2. PhoneCamVCam.dll (Release|x64) przez MSBuild z Visual Studio (znajdowany przez vswhere).
      3. dotnet publish src\PhoneCam.App -> dist\app (PhoneCam.exe + PhoneCamVCam.dll obok).
      4. Instalator: ISCC installer\PhoneCam.iss -> dist\installer (jeśli Inno Setup 6 jest zainstalowany).
    Skrypt można uruchomić z dowolnego katalogu. Każdy nieudany krok kończy skrypt błędem.

.PARAMETER RequireInstaller
    Traktuj brak Inno Setup jako błąd (domyślnie: ostrzeżenie i pominięcie kroku 4).

.PARAMETER SkipDeps
    Nie sprawdzaj i nie pobieraj zależności z kroku 1.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File windows\build-release.ps1
#>
[CmdletBinding()]
param(
    [switch]$RequireInstaller,
    [switch]$SkipDeps
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$Root = $PSScriptRoot
$Dist = Join-Path $Root 'dist'
$AppOut = Join-Path $Dist 'app'
$InstallerOut = Join-Path $Dist 'installer'
$NativeProject = Join-Path $Root 'native\PhoneCamVCam\PhoneCamVCam.vcxproj'
$NativeDll = Join-Path $Root 'native\x64\Release\PhoneCamVCam.dll'
$AppProject = Join-Path $Root 'src\PhoneCam.App\PhoneCam.App.csproj'
$IssFile = Join-Path $Root 'installer\PhoneCam.iss'

function Write-Step([string]$text) {
    Write-Host ''
    Write-Host "==> $text" -ForegroundColor Cyan
}

function Write-Ok([string]$text) {
    Write-Host "    OK: $text" -ForegroundColor Green
}

function Fail([string]$text) {
    Write-Host ''
    Write-Host "BŁĄD: $text" -ForegroundColor Red
    exit 1
}

function Invoke-Checked([string]$what, [scriptblock]$command) {
    & $command
    if ($LASTEXITCODE -ne 0) {
        Fail "$what zakończył się kodem $LASTEXITCODE."
    }
}

function Get-AppVersion {
    $props = Join-Path $Root 'Directory.Build.props'
    if (Test-Path $props) {
        [xml]$xml = Get-Content -LiteralPath $props -Raw
        $node = $xml.SelectSingleNode('//Version')
        if ($node -and $node.InnerText) { return $node.InnerText.Trim() }
    }
    return '1.0.0'
}

function Find-MSBuild {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path $vswhere)) {
        Fail "Nie znaleziono vswhere.exe. Zainstaluj Visual Studio 2022/2026 (albo Build Tools) z obciążeniem 'Programowanie aplikacji klasycznych w języku C++'."
    }
    # Najnowsza instalacja (także Build Tools) z kompilatorem C++ x64.
    $installPath = & $vswhere -latest -prerelease -products * `
        -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 Microsoft.Component.MSBuild `
        -property installationPath
    if (-not $installPath) {
        Fail "Visual Studio nie ma narzędzi C++ (komponent 'MSVC x64/x86 build tools'). Doinstaluj je w Visual Studio Installer."
    }
    $installPath = @($installPath)[0]
    $version = (& $vswhere -path $installPath -property installationVersion | Select-Object -First 1)
    $msbuild = Join-Path $installPath 'MSBuild\Current\Bin\MSBuild.exe'
    if (-not (Test-Path $msbuild)) {
        Fail "Nie znaleziono MSBuild.exe w $installPath."
    }
    # VS 2026 (18.x) -> toolset v145, VS 2022 (17.x) -> v143.
    $major = [int]($version.Split('.')[0])
    $toolset = if ($major -ge 18) { 'v145' } else { 'v143' }
    return [pscustomobject]@{ Path = $msbuild; Toolset = $toolset; Version = $version }
}

function Find-Iscc {
    $candidates = @(
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
    )
    foreach ($key in @('HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1',
                       'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1',
                       'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1')) {
        $item = Get-ItemProperty -Path $key -ErrorAction SilentlyContinue
        if ($item -and $item.PSObject.Properties['InstallLocation'] -and $item.InstallLocation) {
            $candidates += (Join-Path $item.InstallLocation 'ISCC.exe')
        }
    }
    $fromPath = Get-Command iscc.exe -ErrorAction SilentlyContinue
    if ($fromPath) { $candidates += $fromPath.Source }
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path $candidate)) { return $candidate }
    }
    return $null
}

$version = Get-AppVersion
Write-Host "PhoneCam $version – budowanie wydania (katalog: $Root)" -ForegroundColor White

# ---- 1. Zależności -------------------------------------------------------------------------
if (-not $SkipDeps) {
    Write-Step '1/4 Zależności binarne (FFmpeg, Android platform-tools)'
    $ffmpegOk = Test-Path (Join-Path $Root 'third_party\ffmpeg\avcodec-*.dll')
    $adbOk = Test-Path (Join-Path $Root 'third_party\platform-tools\adb.exe')
    if (-not ($ffmpegOk -and $adbOk)) {
        Write-Host '    Brak części zależności – uruchamiam tools\fetch-deps.ps1'
        & (Join-Path $Root 'tools\fetch-deps.ps1')
        if (-not ((Test-Path (Join-Path $Root 'third_party\ffmpeg\avcodec-*.dll')) -and
                  (Test-Path (Join-Path $Root 'third_party\platform-tools\adb.exe')))) {
            Fail 'Nie udało się przygotować zależności w third_party (FFmpeg / adb).'
        }
    }
    Write-Ok 'third_party\ffmpeg i third_party\platform-tools są na miejscu'
} else {
    Write-Step '1/4 Zależności binarne – pominięte (-SkipDeps)'
}

# ---- 2. Natywna DLL wirtualnej kamery ------------------------------------------------------
Write-Step '2/4 PhoneCamVCam.dll (C++, Release|x64)'
$msbuild = Find-MSBuild
Write-Host "    MSBuild: $($msbuild.Path) (VS $($msbuild.Version), toolset $($msbuild.Toolset))"
Invoke-Checked 'MSBuild PhoneCamVCam' {
    & $msbuild.Path $NativeProject /nologo /m /v:minimal /t:Rebuild `
        /p:Configuration=Release /p:Platform=x64 "/p:PlatformToolset=$($msbuild.Toolset)"
}
if (-not (Test-Path $NativeDll)) { Fail "Po kompilacji brak pliku $NativeDll." }
Write-Ok $NativeDll

# ---- 3. Aplikacja ----------------------------------------------------------------------------
Write-Step '3/4 Aplikacja PhoneCam.exe (dotnet publish, single-file, self-contained, win-x64)'
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Fail 'Nie znaleziono polecenia dotnet. Zainstaluj .NET SDK 8 lub nowszy: winget install Microsoft.DotNet.SDK.8'
}
if (Test-Path $AppOut) { Remove-Item -LiteralPath $AppOut -Recurse -Force }
Invoke-Checked 'dotnet publish' {
    & dotnet publish $AppProject -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -o $AppOut --nologo
}
$exe = Join-Path $AppOut 'PhoneCam.exe'
if (-not (Test-Path $exe)) { Fail "Publish nie utworzył $exe." }

# DLL musi leżeć obok exe (poza paczką single-file) – instalator rejestruje ją w COM.
Copy-Item -LiteralPath $NativeDll -Destination (Join-Path $AppOut 'PhoneCamVCam.dll') -Force
Write-Ok "$exe ($([math]::Round((Get-Item $exe).Length / 1MB, 1)) MB) + PhoneCamVCam.dll"

# ---- 4. Instalator ---------------------------------------------------------------------------
Write-Step '4/4 Instalator (Inno Setup 6)'
$iscc = Find-Iscc
if (-not $iscc) {
    $message = "Nie znaleziono Inno Setup 6 (ISCC.exe) – instalator nie został zbudowany.`n" +
               "    Zainstaluj go poleceniem:  winget install JRSoftware.InnoSetup`n" +
               "    (albo pobierz z https://jrsoftware.org/isdl.php) i uruchom skrypt ponownie.`n" +
               "    Aplikacja gotowa do ręcznego uruchomienia: $AppOut"
    if ($RequireInstaller) { Fail $message }
    Write-Warning $message
    Write-Host ''
    Write-Host "Gotowe (bez instalatora). Wynik: $AppOut" -ForegroundColor Yellow
    exit 0
}
Write-Host "    ISCC: $iscc"
New-Item -ItemType Directory -Force -Path $InstallerOut | Out-Null
Invoke-Checked 'ISCC' {
    & $iscc /Q "/DMyAppVersion=$version" "/DDistDir=$Dist" "/O$InstallerOut" $IssFile
}
$setup = Get-ChildItem -LiteralPath $InstallerOut -Filter 'PhoneCam-Setup-*.exe' |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $setup) { Fail "ISCC nie utworzył instalatora w $InstallerOut." }
Write-Ok $setup.FullName

Write-Host ''
Write-Host 'Gotowe.' -ForegroundColor Green
Write-Host "  Aplikacja:  $AppOut"
Write-Host "  Instalator: $($setup.FullName)"
