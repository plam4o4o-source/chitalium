# Обновяване от публикуваната 2.5.1 – последната версия, която влизаше без парола. Инсталира се истинският инсталатор,
# данните са от демонстрационния ѝ режим (синтетични), а обновяването се прави от нейния собствен код.
# Проверява се: нито един запис не е променен; работещите без парола влизат без парола и се питат веднъж;
# паролите, записани от 2.5.1, продължават да важат.
param(
  [Parameter(Mandatory)] [string]$PublishDir,
  [Parameter(Mandatory)] [string]$Version
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # лентата забавя изтеглянето многократно
. "$PSScriptRoot/UiAutomation.ps1"

$published = 'https://github.com/plam4o4o-source/chitalium-releases/releases/download/v2.5.1'
$files = @{
  'Chitalium-stable-Setup.exe'        = '7712258e4dea0c00d34f35e5b3343131cb89ade9a43361bf3b5082e67d4f3c1a'
  'Chitalium-2.5.1-stable-full.nupkg' = '4d84bd02720f2f375fd627ea240dd290daa62f77bc96b16d71840b60810b8a00'
}
$root = Join-Path $env:LOCALAPPDATA 'Chitalium'
$data = Join-Path $env:LOCALAPPDATA 'ChitaliumData'
$db = Join-Path $data 'chitalium.db'
$exe = Join-Path $root 'current\Chitalium.exe'
$work = New-Item -ItemType Directory -Force (Join-Path $pwd 'upgrade')
$snapshot = "$PSScriptRoot/db_snapshot.py"

function Invoke-Snapshot { python $snapshot @args; if ($LASTEXITCODE -ne 0) { throw "Проверката на данните не мина: $($args[0])" } }
function Stop-App { Get-Process Chitalium -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 2 }
function Installed-Version { ([xml](Get-Content (Join-Path $root 'current\sq.version'))).package.metadata.version }
function Start-App([string]$Step) {
  Start-Process $exe
  Start-Sleep 2
  if (-not (Get-Process Chitalium -ErrorAction SilentlyContinue)) { throw "${Step}: програмата не стартира." }
}
function Assert-Opened([string]$Step) {
  Wait-AppElement 'SearchBox' 60 | Out-Null
  Start-Sleep 5
  if (-not (Get-Process Chitalium -ErrorAction SilentlyContinue)) { throw "${Step}: програмата се затвори." }
  Write-Host "✔ $Step"
}
function Enter-App([string]$Password, [string]$Step) {
  Set-AppText 'UserBox' 'admin'
  Set-AppText 'PassBox' $Password
  Invoke-AppButton 'LoginButton'
  Assert-Opened $Step
}

# 1. Публикуваната версия, със сверена контролна сума.
$packages = New-Item -ItemType Directory -Force (Join-Path $work 'packages')
foreach ($name in $files.Keys) {
  $target = if ($name -like '*.nupkg') { Join-Path $packages $name } else { Join-Path $work $name }
  Invoke-WebRequest "$published/$name" -OutFile $target -MaximumRetryCount 4 -RetryIntervalSec 5
  if ((Get-FileHash $target -Algorithm SHA256).Hash -ne $files[$name]) { throw "Контролната сума на $name не съвпада." }
}
Stop-App
if (Test-Path $data) { throw "Вече има данни в $data – проверката е само за чиста машина." }
Start-Process (Join-Path $work 'Chitalium-stable-Setup.exe') -ArgumentList '--silent' -Wait
if ((Installed-Version) -ne '2.5.1') { throw "Инсталирана е $(Installed-Version), очаква се 2.5.1" }
Stop-App
if (Test-Path $data) { Remove-Item $data -Recurse -Force }

# 2. Данни: базата на демонстрационния режим, отворена после от 2.5.1 като истинска.
Start-Process $exe -ArgumentList '--demo'
Wait-AppElement 'SearchBox' 120 | Out-Null
Start-Sleep 3
Stop-App
$demo = @(Get-ChildItem $env:TEMP -Directory -Filter 'ChitaliumDemo-*')
if ($demo.Count -ne 1) { throw "Очаква се една демонстрационна папка, намерени са $($demo.Count)." }
Copy-Item $demo[0].FullName $data -Recurse
$attachments = Join-Path $data 'Attachments'
New-Item -ItemType Directory -Force (Join-Path $attachments '2026') | Out-Null
1..3 | ForEach-Object { "Синтетичен файл $_" | Set-Content (Join-Path $attachments "2026\проба-$_.txt") -Encoding UTF8 }
Start-App '2.5.1'
Assert-Opened '2.5.1 отваря данните без парола'
Start-Sleep 20   # автоматичното копие и фоновите задачи
Stop-App
Invoke-Snapshot save $db (Join-Path $work 'before.db')
$filesBefore = @(Get-ChildItem $attachments -Recurse -File -ErrorAction SilentlyContinue | Get-FileHash)
if ($filesBefore.Count -lt 3) { throw "2.5.1 е изтрила прикачени файлове: останали са $($filesBefore.Count)." }

# 3. Обновяване от кода на 2.5.1.
'Проверка на обновяването.' | Set-Content (Join-Path $work 'notes.md') -Encoding UTF8
dotnet vpk pack --packId Chitalium --packVersion $Version --packDir $PublishDir --mainExe Chitalium.exe `
  --packTitle CHITALIUM --packAuthors 'Пламен Христов' --icon src/Chitalium.App/Assets/chitalium.ico --channel stable `
  --releaseNotes (Join-Path $work 'notes.md') -o $packages
if ($LASTEXITCODE -ne 0) { throw 'vpk pack завърши с грешка.' }
Get-ChildItem $packages | Format-Table Name, Length | Out-Host
$log = Join-Path $work 'update.log'
$p = Start-Process $exe -ArgumentList '--self-test-update', "$packages", 'stable', $log -Wait -PassThru
Get-Content $log
if ($p.ExitCode -ne 0) { throw "2.5.1 не можа да се обнови (код $($p.ExitCode))." }
for ($i = 0; $i -lt 120 -and (Installed-Version) -ne $Version; $i++) { Start-Sleep 1 }
if ((Installed-Version) -ne $Version) { throw "Инсталирана е $(Installed-Version), очаква се $Version" }
Write-Host "✔ 2.5.1 се обнови сама до $Version"
Stop-App

# 4. Работещите без парола влизат без парола и само се питат; „По-късно“ не променя нищо.
Start-App 'След обновяването'
Wait-AppElement 'NewBox' 90 | Out-Null
if (Find-AppElement 'LoginButton' 2) { throw 'Съществуваща инсталация без парола иска вход!' }
Invoke-AppButton 'CancelButton'
Assert-Opened 'След обновяването: отваря се без парола; въпросът е отложен'
Start-Sleep 15
Stop-App
Invoke-Snapshot save $db (Join-Path $work 'after.db')
Invoke-Snapshot compare (Join-Path $work 'before.db') (Join-Path $work 'after.db')
foreach ($f in $filesBefore) {
  if (-not (Test-Path $f.Path) -or (Get-FileHash $f.Path).Hash -ne $f.Hash) { throw "Променен или изгубен файл: $($f.Path)" }
}
Write-Host "✔ След обновяването: всички записи и $($filesBefore.Count) прикачени файла са същите"

# 5. Избор на парола при следващия въпрос.
$password = "Ci-$([guid]::NewGuid().ToString('N').Substring(0, 12))-7"   # синтетична, само за това изпълнение
Start-App 'Второ стартиране'
Set-AppText 'NewBox' $password
Set-AppText 'RepeatBox' $password
Invoke-AppButton 'SaveButton'
Invoke-AppButton 'DoneButton'
Assert-Opened 'Паролата е зададена'
Stop-App
Start-App 'Трето стартиране'
Enter-App $password 'Входът с новата парола работи'
Stop-App

# 6. Друго читалище: 2.5.1 с включен вход и собствена парола (210 000 итерации).
Remove-Item "$db*"
Invoke-Snapshot save (Join-Path $work 'before.db') $db
$own = "Ci-$([guid]::NewGuid().ToString('N').Substring(0, 12))-8"
Invoke-Snapshot login $db admin $own
Start-App 'Вход с парола от 2.5.1'
Enter-App $own 'Паролата, записана от 2.5.1, продължава да важи'
if (Find-AppElement 'NewBox' 3) { throw 'Въпросът за парола се показва и при включен вход.' }
Stop-App
$iterations = Invoke-Snapshot hash $db admin
if ($iterations -ne '600000') { throw "Паролата не е обновена: $iterations итерации." }
Write-Host '✔ Записът на паролата е обновен до 600 000 итерации'
