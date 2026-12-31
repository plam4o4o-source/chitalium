<#
.SYNOPSIS
  Спира при библиотека (пряка или косвена) с известна уязвимост според базата на NuGet/GitHub Advisory.
  Ако проверката не може да се изпълни (няма връзка, променен формат), това също е грешка, а не „няма уязвимости“.
#>
$ErrorActionPreference = 'Stop'
$json = dotnet list Chitalium.slnx package --vulnerable --include-transitive --format json
if ($LASTEXITCODE -ne 0) { throw "Проверката за уязвимости не беше изпълнена: $json" }
$report = ($json -join "`n") | ConvertFrom-Json
if (-not $report.projects) { throw "Отчетът за уязвимости е празен." }

$found = foreach ($project in $report.projects) {
    foreach ($framework in $project.frameworks) {
        foreach ($package in @($framework.topLevelPackages) + @($framework.transitivePackages)) {
            foreach ($v in $package.vulnerabilities) {
                [pscustomobject]@{ Package = "$($package.id) $($package.resolvedVersion)"; Severity = $v.severity; Advisory = $v.advisoryurl }
            }
        }
    }
}
$found = @($found | Sort-Object Package, Advisory -Unique)
if ($found.Count -gt 0) {
    $found | Format-Table -AutoSize | Out-String | Write-Host
    throw "Библиотеки с известни уязвимости: $($found.Count)."
}
Write-Host "Проверени проекти: $(@($report.projects).Count). Няма библиотеки с известни уязвимости."
