param(
    [string]$Version = "1.0.0",
    [switch]$FrameworkDependent
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $repoRoot "src\AgyClip\AgyClip.csproj"
$issPath = Join-Path $PSScriptRoot "502Clip.iss"
$stagingDir = Join-Path $PSScriptRoot "staging"
$outputDir = Join-Path $PSScriptRoot "output"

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

$selfContainedArg = if ($FrameworkDependent) { "--no-self-contained" } else { "--self-contained" }
$modeLabel = if ($FrameworkDependent) { "依赖 .NET 10 运行时（轻量版）" } else { "独立自包含（无需预装 .NET 运行时）" }
Write-Host "==> [2/3] 发布 502Clip v$Version ($modeLabel)..." -ForegroundColor Cyan

dotnet publish $csproj `
    -c Release `
    -r win-x64 `
    $selfContainedArg `
    -p:Version=$Version `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $stagingDir `
    --verbosity minimal

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish 失败，退出码: $LASTEXITCODE"
}

Write-Host "==> [3/3] 使用 Inno Setup 编译安装包..." -ForegroundColor Cyan
& $iscc "/DMyAppVersion=$Version" "/DStagingDir=$stagingDir" $issPath
if ($LASTEXITCODE -ne 0) {
    throw "ISCC 编译安装包失败，退出码: $LASTEXITCODE"
}

$installerExe = Join-Path $outputDir "502Clip-Setup-$Version.exe"
$sizeMb = [Math]::Round((Get-Item $installerExe).Length / 1MB, 2)
Write-Host ""
Write-Host "安装包生成成功！" -ForegroundColor Green
Write-Host "路径: $installerExe" -ForegroundColor Green
Write-Host "大小: $sizeMb MB" -ForegroundColor Green
