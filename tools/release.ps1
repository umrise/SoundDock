# Выпуск релиза SoundDock: bump версии -> publish -> zip -> update.json -> git push -> GitHub release.
# Использование: .\release.ps1 -Version 1.2.4 [-Token ghp_...]
# Токен: параметр, иначе $env:SOUNDDOCK_GITHUB_TOKEN, иначе tools\github_token.txt.
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Token = $env:SOUNDDOCK_GITHUB_TOKEN,
    [string]$Repo = "umrise/SoundDock"
)
$ErrorActionPreference = "Stop"

if (-not $Token) {
    $tokenFile = Join-Path $PSScriptRoot "github_token.txt"
    if (Test-Path $tokenFile) { $Token = (Get-Content $tokenFile -Raw).Trim() }
}
if (-not $Token) { throw "Нет токена: -Token, переменная SOUNDDOCK_GITHUB_TOKEN или tools\github_token.txt" }
if ($Version -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') { throw "Формат -Version: X.Y.Z или X.Y.Z.W" }

$appDir = Split-Path $PSScriptRoot -Parent      # каталог приложения
$repoRoot = Split-Path $appDir -Parent          # корень git-репозитория
$project = Join-Path $appDir "SoundDock.csproj"
$outDir = Join-Path $repoRoot "SoundDock\obj\release"

# 1. Проверка и bump версии в csproj.
[xml]$csproj = Get-Content $project
$current = $csproj.Project.PropertyGroup.Version
if ([version]$Version -lt [version]$current) { throw "Версия $Version не больше текущей $current" }
$projectRaw = Get-Content $project -Raw
if ([regex]::Matches($projectRaw, "<Version>").Count -ne 1) { throw "В csproj не один тег <Version>" }
$projectRaw.Replace("<Version>$current</Version>", "<Version>$Version</Version>") |
    Set-Content $project -NoNewline -Encoding UTF8

# 2. Publish (self-contained win-x64, portable).
if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }
$publishDir = Join-Path $outDir "publish"
dotnet publish $project -c Release -r win-x64 --self-contained -o $publishDir --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish завершился с ошибкой" }

# 3. Архив, контрольная сумма, манифест.
$zipName = "SoundDock-$Version-win-x64.zip"
$zipPath = Join-Path $outDir $zipName
Compress-Archive -Path (Join-Path $publishDir "*") -DestinationPath $zipPath
$sha256 = (Get-FileHash $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$size = (Get-Item $zipPath).Length
$manifest = [ordered]@{
    version = $Version
    url     = "https://github.com/$Repo/releases/download/v$Version/$zipName"
    sha256  = $sha256
    size    = $size
}
$manifestPath = Join-Path $outDir "update.json"
[System.IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json),
    (New-Object System.Text.UTF8Encoding($false)))
# Копия манифеста в корне SoundDock — она попадёт в корень публичного репо и отдаваться через GitHub Pages.
Copy-Item $manifestPath (Join-Path $appDir "update.json") -Force

# 3b. Инсталлятор (Inno Setup): SoundDock-<V>-Setup.exe.
$isccCandidates = @(
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe",
    (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe")
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
$setupPath = Join-Path $outDir "SoundDock-$Version-Setup.exe"
if (-not $iscc) { throw "Inno Setup не найден (ISCC.exe): установите winget install JRSoftware.InnoSetup" }
& $iscc "/DMyAppVersion=$Version" "/DSourceDir=$publishDir" "/DOutputDir=$outDir" `
    (Join-Path $appDir "installer\SoundDock.iss") | Out-Null
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $setupPath)) { throw "ISCC не собрал инсталлятор" }

# 4. Git: коммит состояния SoundDock, subtree split, push в публичный репо.
if (git -C $repoRoot status --porcelain -- SoundDock) {
    git -C $repoRoot add SoundDock
    git -C $repoRoot commit -m "SoundDock ${Version}: релиз"
    if ($LASTEXITCODE -ne 0) { throw "git commit завершился с ошибкой" }
}
$split = (git -C $repoRoot subtree split --prefix=SoundDock).Trim()
if (-not $split) { throw "git subtree split не вернул коммит" }

# 5. GitHub API: сначала репозиторий (создать при отсутствии), иначе push не пройдёт.
$headers = @{ Authorization = "Bearer $Token"; Accept = "application/vnd.github+json" }
try {
    Invoke-RestMethod -Headers $headers -Uri "https://api.github.com/repos/$Repo" | Out-Null
} catch {
    Invoke-RestMethod -Method Post -Headers $headers -Uri "https://api.github.com/user/repos" -Body (
        [ordered]@{ name = $Repo.Split('/')[1]; private = $false; description = "SoundDock — виджет звука для Windows" } |
        ConvertTo-Json) | Out-Null
}

$pushUrl = "https://x-access-token:$Token@github.com/$Repo.git"
git -C $repoRoot push --force $pushUrl "${split}:refs/heads/main"
if ($LASTEXITCODE -ne 0) { throw "git push завершился с ошибкой" }
$release = Invoke-RestMethod -Method Post -Headers $headers -Uri "https://api.github.com/repos/$Repo/releases" -Body (
    [ordered]@{ tag_name = "v$Version"; name = "SoundDock $Version"; target_commitish = $split } | ConvertTo-Json)
foreach ($asset in @(
    @{ path = $setupPath;  name = "SoundDock-$Version-Setup.exe"; type = "application/octet-stream" },
    @{ path = $zipPath;    name = $zipName;    type = "application/zip" },
    @{ path = $manifestPath; name = "update.json"; type = "application/json" }
)) {
    # Загрузка через curl.exe на uploads.github.com: Invoke-RestMethod с бинарным телом даёт 404.
    $out = & curl.exe -s -X POST -H "Authorization: Bearer $Token" -H "Content-Type: $($asset.type)" `
        --data-binary "@$($asset.path)" `
        "https://uploads.github.com/repos/$Repo/releases/$($release.id)/assets?name=$($asset.name)" `
        -w "%{http_code}" -o (Join-Path $outDir "upload-$($asset.name).json")
    if ($out -notmatch "201$") { throw "Не загружен ассет $($asset.name) (HTTP $out)" }
}

# 7. Копия готового релиза в локальный каталог releases.
$releaseDir = "A:\SoundDockRelease"
New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null
Copy-Item $zipPath $releaseDir -Force
Copy-Item $manifestPath $releaseDir -Force
Copy-Item $setupPath $releaseDir -Force

Write-Host "Готово: https://github.com/$Repo/releases/tag/v$Version"
Write-Host "Манифест: https://github.com/$Repo/releases/latest/download/update.json"
Write-Host "Манифест (Pages): https://umrise.github.io/SoundDock/update.json"