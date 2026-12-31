param(
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $repoRoot "src\AgyClip\AgyClip.csproj"
$cliCsproj = Join-Path $repoRoot "src\AgyClip.Cli\AgyClip.Cli.csproj"
$skillSrc = Join-Path $repoRoot "docs\agent-skill\502clip-remote\SKILL.md"
$issPath = Join-Path $PSScriptRoot "502Clip.iss"
$stagingDir = Join-Path $PSScriptRoot "staging"
$outputDir = Join-Path $PSScriptRoot "output"

# Single Source of Truth: read <Version> from AgyClip.csproj when -Version is omitted
if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$projXml = Get-Content -Path $csproj -Raw -Encoding UTF8
    $Version = ($projXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
    if ([string]::IsNullOrWhiteSpace($Version)) {
        throw "未能在 $csproj 中读取 <Version> 字段。"
    }
}

# Ensure Inno Setup script has UTF-8 BOM so Chinese messages render accurately
$issRaw = Get-Content -Path $issPath -Raw -Encoding UTF8
[System.IO.File]::WriteAllText($issPath, $issRaw, [System.Text.UTF8Encoding]::new($true))

# Locate ISCC.exe
$isccCandidates = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    $cmd = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
    if ($cmd) { $iscc = $cmd.Source }
}
if (-not $iscc) {
    throw "未找到 Inno Setup 6 (ISCC.exe)。请先运行: winget install JRSoftware.InnoSetup"
}

Write-Host "==> [1/3] 清理并准备发布目录..." -ForegroundColor Cyan
if (Test-Path $stagingDir) { Remove-Item $stagingDir -Recurse -Force }
New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null
New-Item -ItemType Directory -Path $outputDir -Force | Out-Null

Write-Host "==> [2/3] 发布 502Clip v$Version (.NET Framework 4.8 — Win10/11 开箱即用，免装运行库)..." -ForegroundColor Cyan

dotnet publish $csproj `
    -c Release `
    -p:Version=$Version `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -p:SatelliteResourceLanguages=en `
    -o $stagingDir `
    --verbosity minimal

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish 失败，退出码: $LASTEXITCODE"
}

dotnet publish $cliCsproj `
    -c Release `
    -p:Version=$Version `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -p:SatelliteResourceLanguages=en `
    -o $stagingDir `
    --verbosity minimal

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish (CLI) 失败，退出码: $LASTEXITCODE"
}

if (Test-Path $skillSrc) {
    $skillDestDir = Join-Path $stagingDir "skills\502clip-remote"
    New-Item -ItemType Directory -Path $skillDestDir -Force | Out-Null
    Copy-Item -Path $skillSrc -Destination (Join-Path $skillDestDir "SKILL.md") -Force
}

$outputName = "502Clip-Setup-$Version"
Write-Host "==> [3/3] 使用 Inno Setup 编译安装包..." -ForegroundColor Cyan
& $iscc "/DMyAppVersion=$Version" "/DStagingDir=$stagingDir" "/DOutputName=$outputName" $issPath
if ($LASTEXITCODE -ne 0) {
    throw "ISCC 编译安装包失败，退出码: $LASTEXITCODE"
}

$setupFile = Join-Path $outputDir "$outputName.exe"
$zipFile = Join-Path $outputDir "502Clip-Portable-$Version-win-x64.zip"
if (Test-Path $zipFile) { Remove-Item $zipFile -Force }
Compress-Archive -Path (Join-Path $stagingDir "*") -DestinationPath $zipFile -CompressionLevel Optimal

$sizeMb = [math]::Round((Get-Item $setupFile).Length / 1MB, 2)
$zipMb = [math]::Round((Get-Item $zipFile).Length / 1MB, 2)
Write-Host ""
Write-Host "发布产物生成成功（v$Version）！" -ForegroundColor Green
Write-Host "安装包: $setupFile ($sizeMb MB)" -ForegroundColor Green
Write-Host "便携包: $zipFile ($zipMb MB)" -ForegroundColor Green
