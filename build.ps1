<#
.SYNOPSIS
    AuraDock 源码一键编译与单文件安装器打包脚本
.DESCRIPTION
    1. 发布 AuraDock 主程序（win-x64 Framework-dependent Release）
    2. 压缩为 AuraDockInstaller\AuraDockPayload.zip
    3. 编译 .NET Framework 4.7.2 单文件引导安装器 dist\AuraDockSetup.exe
#>
param(
    [string]$DotnetPath = "dotnet",
    [string]$OutputExe = ".\dist\AuraDockSetup.exe"
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$pub = Join-Path $root "publish_fw"
$dist = Join-Path $root "dist"
$zip = Join-Path $root "AuraDockInstaller\AuraDockPayload.zip"

Write-Host "[1/3] Publishing AuraDock (Release, win-x64)..." -ForegroundColor Cyan
if (Test-Path $pub) { Remove-Item $pub -Recurse -Force }
& $DotnetPath publish (Join-Path $root "AuraDock\AuraDock.csproj") -c Release -r win-x64 --self-contained false -o $pub
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "[2/3] Packing AuraDockPayload.zip..." -ForegroundColor Cyan
if (Test-Path $zip) { Remove-Item $zip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($pub, $zip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

Write-Host "[3/3] Building AuraDockInstaller..." -ForegroundColor Cyan
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
& $DotnetPath build (Join-Path $root "AuraDockInstaller\AuraDockInstaller.csproj") -c Release -o $dist
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$builtExe = Join-Path $dist "AuraDockSetup.exe"
if ($OutputExe -ne ".\dist\AuraDockSetup.exe") {
    $resolvedOut = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputExe)
    Copy-Item $builtExe $resolvedOut -Force
    Write-Host "Done! Installer -> $resolvedOut ($((Get-Item $resolvedOut).Length) bytes)" -ForegroundColor Green
} else {
    Write-Host "Done! Installer -> $builtExe ($((Get-Item $builtExe).Length) bytes)" -ForegroundColor Green
}
