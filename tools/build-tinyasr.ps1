param(
    [string]$CommitSha = "388ffb2eb7d3ba39d9c6b39272f2d6a47b1dc454",
    [string]$OutputPath = ""
)

$ErrorActionPreference = "Stop"

# Reproducible build script for standalone Win64 tinyasr.dll (zero external MinGW runtime dependencies).
# Upstream: https://github.com/dkaraush/tinyasr (Apache-2.0 License)
# Models:   https://huggingface.co/TelegramMessenger/TinyASR (Apache-2.0 License)

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $repoRoot "src\AgyClip\NativeLibs\win-x64\tinyasr.dll"
}

$workDir = Join-Path $env:TEMP ("tinyasr-build-" + $CommitSha.Substring(0, 8))
if (Test-Path $workDir) { Remove-Item -Recurse -Force $workDir }
New-Item -ItemType Directory -Force -Path $workDir | Out-Null

[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
Write-Host "==> Fetching dkaraush/tinyasr ($CommitSha) source files..." -ForegroundColor Cyan
$treeUrl = "https://api.github.com/repos/dkaraush/tinyasr/git/trees/$CommitSha`?recursive=1"
$tree = (Invoke-WebRequest -Uri $treeUrl -UseBasicParsing -TimeoutSec 30).Content | ConvertFrom-Json
$wanted = $tree.tree | Where-Object {
    $_.type -eq 'blob' -and ($_.path -eq 'Cargo.toml' -or $_.path -eq 'LICENSE' -or $_.path -like 'src/*' -or $_.path -like 'include/*')
}
foreach ($item in $wanted) {
    $outFile = Join-Path $workDir ($item.path -replace '/', '\')
    $parent = Split-Path -Parent $outFile
    if (-not (Test-Path $parent)) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }
    $rawUrl = "https://raw.githubusercontent.com/dkaraush/tinyasr/$CommitSha/$($item.path)"
    Invoke-WebRequest -Uri $rawUrl -OutFile $outFile -UseBasicParsing -TimeoutSec 30
}

Write-Host "==> Configuring Cargo.toml for stripped cdylib..." -ForegroundColor Cyan
$cargoToml = Join-Path $workDir "Cargo.toml"
$toml = @'
[package]
name = "tinyasr"
version = "0.1.0"
edition = "2024"
license = "Apache-2.0"
description = "tinyasr lightweight on-device speech recognition library"
repository = "https://github.com/dkaraush/tinyasr"

[lib]
crate-type = ["rlib", "cdylib"]

[features]
default = ["std"]
std = []
c-api = []

[dependencies]

[profile.release]
opt-level = 3
lto = "thin"
codegen-units = 1
panic = "abort"
strip = "symbols"
'@
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($cargoToml, $toml, $utf8NoBom)

$cargoBin = Join-Path $env:USERPROFILE ".cargo\bin"
if (Test-Path $cargoBin) { $env:PATH = "$cargoBin;$env:PATH" }

Write-Host "==> Building x86_64-pc-windows-gnu release cdylib with static CRT..." -ForegroundColor Cyan
$env:RUSTFLAGS = "-C target-feature=+crt-static"
Push-Location $workDir
try {
    cargo build --release --features c-api --target x86_64-pc-windows-gnu
    if ($LASTEXITCODE -ne 0) {
        throw "cargo build failed with exit code $LASTEXITCODE"
    }
} finally {
    Pop-Location
}

$builtDll = Join-Path $workDir "target\x86_64-pc-windows-gnu\release\tinyasr.dll"
$outDir = Split-Path -Parent $OutputPath
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
Copy-Item -Force $builtDll $OutputPath
$sizeMb = [math]::Round((Get-Item $OutputPath).Length / 1MB, 2)
Write-Host "==> Done: $OutputPath ($sizeMb MB)" -ForegroundColor Green
