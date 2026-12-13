<#
.SYNOPSIS
  Подготвя публикуваната папка за разпознаване на текст (OCR):
  - копира Microsoft Visual C++ Runtime (x64) до Chitalium.exe, за да работи OCR и на компютри без инсталиран VC++ Redistributable;
  - премахва 32-битовите библиотеки на Tesseract (програмата е само 64-битова);
  - проверява, че библиотеките и езиковият модел са на място.
  Файловете на VC++ Runtime са от Visual Studio на машината за компилиране и се разпространяват по условията на Microsoft
  за „Visual C++ Redistributable“ (app-local deployment).
#>
param([Parameter(Mandatory)][string]$PublishDir)
$ErrorActionPreference = 'Stop'

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path $vswhere)) { throw "Не е намерен vswhere.exe – няма Visual Studio на машината." }
$vs = & $vswhere -latest -products * -property installationPath
if (-not $vs) { throw "Не е намерена инсталация на Visual Studio." }

$crt = Get-ChildItem -Path (Join-Path $vs 'VC\Redist\MSVC') -Directory |
    Where-Object { $_.Name -match '^\d+\.' } | Sort-Object { [version]$_.Name } -Descending |
    ForEach-Object { Get-ChildItem -Path (Join-Path $_.FullName 'x64') -Directory -Filter 'Microsoft.VC14*.CRT' -ErrorAction SilentlyContinue } |
    Select-Object -First 1
if (-not $crt) { throw "Не е намерена папката Microsoft.VC14x.CRT (x64) във Visual Studio." }

foreach ($dll in 'vcruntime140.dll', 'vcruntime140_1.dll', 'msvcp140.dll') {
    $src = Join-Path $crt.FullName $dll
    if (-not (Test-Path $src)) { throw "Липсва $src" }
    Copy-Item $src -Destination $PublishDir -Force
}
Write-Host "VC++ Runtime от $($crt.FullName)"

$x86 = Join-Path $PublishDir 'x86'
if (Test-Path $x86) { Remove-Item $x86 -Recurse -Force }

foreach ($f in 'x64\tesseract50.dll', 'x64\leptonica-1.82.0.dll', 'tessdata\bul.traineddata', 'vcruntime140.dll', 'vcruntime140_1.dll', 'msvcp140.dll') {
    if (-not (Test-Path (Join-Path $PublishDir $f))) { throw "Липсва $f в $PublishDir – OCR няма да работи." }
}
Write-Host "OCR файловете са на място."
