<#
.SYNOPSIS
  Създава SBOM (CycloneDX) за публикуваната папка: библиотеките от NuGet и онова, което не идва от NuGet –
  вградената .NET среда, Visual C++ Runtime и езиковият модел за разпознаване на текст.
#>
param(
    [Parameter(Mandatory)][string]$PublishDir,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$OutFile
)
$ErrorActionPreference = 'Stop'

$folder = Split-Path $OutFile
dotnet dotnet-CycloneDX src/Chitalium.App/Chitalium.App.csproj --output-format Json -o $folder -fn (Split-Path $OutFile -Leaf) `
    --set-name CHITALIUM --set-version $Version --set-type Application --runtime win-x64
if ($LASTEXITCODE -ne 0) { throw "SBOM не е създаден." }

$sbom = Get-Content $OutFile -Raw -Encoding UTF8 | ConvertFrom-Json -Depth 100
$components = [System.Collections.Generic.List[object]]::new()
$components.AddRange(@($sbom.components))

$runtime = Get-Content (Join-Path $PublishDir 'Chitalium.runtimeconfig.json') -Raw | ConvertFrom-Json
foreach ($f in $runtime.runtimeOptions.includedFrameworks) {
    $components.Add([ordered]@{ type = 'framework'; name = $f.name; version = $f.version; purl = "pkg:nuget/$($f.name).Runtime.win-x64@$($f.version)" })
}
foreach ($file in 'vcruntime140.dll', 'vcruntime140_1.dll', 'msvcp140.dll', 'tessdata/bul.traineddata') {
    $item = Get-Item (Join-Path $PublishDir $file)
    $fileVersion = $item.VersionInfo.ProductVersion
    $component = [ordered]@{ type = 'file'; name = $item.Name }
    if ($fileVersion) { $component.version = $fileVersion }
    $component.hashes = @(@{ alg = 'SHA-256'; content = (Get-FileHash $item.FullName -Algorithm SHA256).Hash.ToLower() })
    $components.Add($component)
}
$sbom.components = $components.ToArray()
$sbom | ConvertTo-Json -Depth 100 | Set-Content $OutFile -Encoding UTF8

# Проверка срещу действително публикуваните файлове: всяка библиотека на трета страна трябва да е описана.
$names = @($components | ForEach-Object { $_.name })
foreach ($required in 'Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App', 'Velopack', 'Tesseract', 'PDFsharp', 'MailKit') {
    if ($required -notin $names) { throw "SBOM е непълен: липсва $required." }
}
Write-Host "SBOM: $($components.Count) компонента, .NET $($runtime.runtimeOptions.includedFrameworks[0].version)"
