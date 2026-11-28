#requires -Version 7.0
<#
.SYNOPSIS
    编译 Rust 选择内核，并把产物（dll + 头文件）放到约定位置。
.DESCRIPTION
    1) cargo build --release（在 Core/file-selector-core）
    2) 复制 file_selector_core.dll 与 file_selector_core.h 到 Windows/FileSelector.Core/native/（本地构建缓存，已 gitignore）
    3) 若工作目录存在 Application/Core/（本工作区布局），同时复制过去作为交付真源
    平台工程（FileSelector.Core.csproj）构建时只从 native/ 取 dll。
#>
param(
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$windowsDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$coreDir = Join-Path $windowsDir '..\Core\file-selector-core'
$nativeDir = Join-Path $windowsDir 'FileSelector.Core\native'
$applicationCore = Join-Path $windowsDir '..\..\Application\Core'

Push-Location $coreDir
try {
    if (-not $SkipTests) {
        Write-Host '[build-core] cargo test --release'
        cargo test --release --quiet
        if ($LASTEXITCODE -ne 0) { throw 'cargo test 失败' }
    }
    Write-Host '[build-core] cargo build --release'
    cargo build --release --quiet
    if ($LASTEXITCODE -ne 0) { throw 'cargo build 失败' }
}
finally {
    Pop-Location
}

New-Item -ItemType Directory -Force -Path $nativeDir | Out-Null
$dll = Join-Path $coreDir 'target\release\file_selector_core.dll'
$header = Join-Path $coreDir 'include\file_selector_core.h'
Copy-Item $dll, $header -Destination $nativeDir -Force
Write-Host "[build-core] 已复制到 $nativeDir"

if (Test-Path $applicationCore) {
    Copy-Item $dll, $header -Destination $applicationCore -Force
    Write-Host "[build-core] 已复制到 $applicationCore"
}
