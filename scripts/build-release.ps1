param(
    [string]$Version = "0.1.0",
    [string]$DotnetExe = "",
    [switch]$NoRestore
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $repoRoot

if ([string]::IsNullOrWhiteSpace($DotnetExe)) {
    $userDotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
    if (Test-Path $userDotnet) {
        $DotnetExe = $userDotnet
    } else {
        $DotnetExe = "dotnet"
    }
}

$publishDir = Join-Path $repoRoot "dist\stage\Tajva-v$Version-win-x64"
$zipPath = Join-Path $repoRoot "dist\Tajva-v$Version-win-x64.zip"
$shaPath = "$zipPath.sha256"

if (Test-Path $publishDir) { Remove-Item -Recurse -Force $publishDir }
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
New-Item -ItemType Directory -Force -Path $publishDir | Out-Null

Write-Host "[Release] Publishing self-contained win-x64 build (v$Version)..."
$pubArgs = @(
    "publish", (Join-Path $repoRoot "Tajva.csproj"),
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", "true",
    "-p:Version=$Version",
    "-p:DebugType=None",
    "-p:DebugSymbols=false",
    "-o", $publishDir
)
if ($NoRestore) { $pubArgs += "--no-restore" }
& $DotnetExe @pubArgs

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

# セキュリティチェック: 個人の config.json や history.json が万が一にも混入しないよう除去＆検査
foreach ($forbidden in @("config.json", "history.json")) {
    $p = Join-Path $publishDir $forbidden
    if (Test-Path $p) {
        Remove-Item -Force $p
    }
}

# 不要な macOS/Linux ネイティブバイナリがあれば除去して配布サイズを最適化
$runtimesDir = Join-Path $publishDir "runtimes"
if (Test-Path $runtimesDir) {
    Get-ChildItem -Path $runtimesDir -Directory | ForEach-Object {
        # runtimes/vulkan/win-x64 のようなネスト構造と直下構造の両方を確認
        if ($_.Name -match "^(osx|linux|unix|android|ios)") {
            Remove-Item -Recurse -Force $_.FullName
        } else {
            Get-ChildItem -Path $_.FullName -Directory -ErrorAction SilentlyContinue | Where-Object {
                $_.Name -match "^(osx|linux|unix|android|ios)"
            } | ForEach-Object {
                Remove-Item -Recurse -Force $_.FullName
            }
        }
    }
}

Write-Host "[Release] Creating ZIP archive: $zipPath"
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $publishDir,
    $zipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false
)

$hash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$zipName = Split-Path -Leaf $zipPath
"$hash  $zipName" | Set-Content -Path $shaPath -Encoding ASCII

$sizeMb = [Math]::Round((Get-Item $zipPath).Length / 1MB, 2)
Write-Host "[Release] Done! $zipName ($sizeMb MB)"
Write-Host "[Release] SHA256: $hash"
