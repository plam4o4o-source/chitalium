# Копира docs/releases/README.md в хранилището с версиите, ако е променен. Пуска се от release.yml след публикуване.
param(
  [Parameter(Mandatory)] [string] $Repo,
  [Parameter(Mandatory)] [string] $Version,
  [string] $File = 'docs/releases/README.md'
)
$ErrorActionPreference = 'Stop'
$path = "repos/$Repo/contents/README.md"
$current = gh api $path | ConvertFrom-Json
if ($LASTEXITCODE -ne 0) { throw "README.md в $Repo не може да бъде прочетен." }

# Git за Windows може да е сменил края на редовете при изтеглянето.
$text = [IO.File]::ReadAllText((Resolve-Path $File)).Replace("`r`n", "`n")
$content = [Convert]::ToBase64String([Text.UTF8Encoding]::new($false).GetBytes($text))
if (($current.content -replace '\s') -eq $content) { Write-Host 'Описанието е същото.'; return }

$body = Join-Path ([IO.Path]::GetTempPath()) "readme-$([guid]::NewGuid().ToString('N')).json"
try {
  @{ message = "Описание за CHITALIUM $Version"; content = $content; sha = $current.sha } | ConvertTo-Json | Set-Content $body -Encoding utf8NoBOM
  gh api -X PUT $path --input $body --silent
  if ($LASTEXITCODE -ne 0) { throw "README.md в $Repo не е обновен. Копирайте $File ръчно." }
} finally { Remove-Item $body -Force -ErrorAction SilentlyContinue }
Write-Host "Описанието в $Repo е обновено."
