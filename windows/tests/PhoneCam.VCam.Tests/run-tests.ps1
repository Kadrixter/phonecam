<#
.SYNOPSIS
    Buduje natywne projekty wirtualnej kamery (PhoneCamVCam.dll + PhoneCamVCamTest.exe)
    i uruchamia testy PhoneCam.VCam.Tests. Nic nie rejestruje w systemie.
.PARAMETER Configuration
    Release (domyślnie) albo Debug (debugowy CRT – dodatkowe kontrole sterty).
#>
[CmdletBinding()]
param([ValidateSet('Release', 'Debug')][string]$Configuration = 'Release')

$ErrorActionPreference = 'Stop'
$windows = Resolve-Path (Join-Path $PSScriptRoot '..\..')

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path $vswhere)) { Write-Host 'BŁĄD: brak vswhere.exe – zainstaluj Visual Studio z narzędziami C++.' -ForegroundColor Red; exit 1 }
$vs = & $vswhere -latest -prerelease -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath | Select-Object -First 1
if (-not $vs) { Write-Host 'BŁĄD: Visual Studio nie ma narzędzi C++ x64.' -ForegroundColor Red; exit 1 }
$version = & $vswhere -path $vs -property installationVersion | Select-Object -First 1
$toolset = if ([int]$version.Split('.')[0] -ge 18) { 'v145' } else { 'v143' }
$msbuild = Join-Path $vs 'MSBuild\Current\Bin\MSBuild.exe'

foreach ($project in @('native\PhoneCamVCam\PhoneCamVCam.vcxproj', 'native\PhoneCamVCamTest\PhoneCamVCamTest.vcxproj')) {
    Write-Host "==> Budowanie $project ($Configuration|x64)" -ForegroundColor Cyan
    & $msbuild (Join-Path $windows $project) /nologo /m /v:minimal "/p:Configuration=$Configuration" /p:Platform=x64 "/p:PlatformToolset=$toolset"
    if ($LASTEXITCODE -ne 0) { Write-Host "BŁĄD: kompilacja $project nie powiodła się." -ForegroundColor Red; exit 1 }
}

Write-Host '==> dotnet test PhoneCam.VCam.Tests' -ForegroundColor Cyan
$env:PHONECAM_VCAM_NATIVE_CONFIG = $Configuration
try {
    & dotnet test (Join-Path $PSScriptRoot 'PhoneCam.VCam.Tests.csproj') --nologo
    if ($LASTEXITCODE -ne 0) { Write-Host 'BŁĄD: testy nie przeszły.' -ForegroundColor Red; exit 1 }
}
finally {
    Remove-Item Env:\PHONECAM_VCAM_NATIVE_CONFIG -ErrorAction SilentlyContinue
}
Write-Host 'Testy wirtualnej kamery: OK' -ForegroundColor Green
