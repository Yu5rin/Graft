<#
.SYNOPSIS
    Graft を削除する。Install-Graft.ps1 か更新が入れたファイル（graft-files.txt に書いてあるもの）だけを消す。

.DESCRIPTION
    data フォルダ（設定・履歴・バックアップ）と、利用者が足したファイルは残す。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Uninstall-Graft.ps1 -InstallDir C:\Tools\Graft
#>
[CmdletBinding()]
param([string]$InstallDir)

$ErrorActionPreference = 'Stop'

$manifestName = 'graft-files.txt'
$reserved = @('data', 'datapath.txt', 'Graft.update.json')

if (-not $InstallDir) { $InstallDir = Join-Path $env:LOCALAPPDATA 'Programs\Graft' }
$InstallDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($InstallDir).TrimEnd('\', '/')
$manifestPath = Join-Path $InstallDir $manifestName
if (-not (Test-Path -LiteralPath $manifestPath)) { throw "入れたファイルの一覧（$manifestName）がありません。手で削除してください: $InstallDir" }

$prefix = $InstallDir + [System.IO.Path]::DirectorySeparatorChar
$running = @(Get-Process | Where-Object {
        try { $_.Path -and $_.Path.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase) } catch { $false }
    })
if ($running.Count -gt 0) { throw "Graft が動いています。終了してから実行してください（タスクトレイにいる場合は「終了」）。" }

foreach ($line in Get-Content -LiteralPath $manifestPath -Encoding UTF8) {
    $file = $line.Trim().Replace('\', '/')
    if (-not $file -or $file.StartsWith('#') -or $file.Contains('..') -or $file.Contains(':') -or $file.StartsWith('/')) { continue }
    if ($reserved -contains ($file -split '/')[0]) { continue }
    $path = Join-Path $InstallDir $file
    if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path -Force }
}

foreach ($leftover in @($manifestName, 'graft-updating.txt', 'graft-backup')) {
    $path = Join-Path $InstallDir $leftover
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
}

if (-not (Get-ChildItem -LiteralPath $InstallDir -Force)) { Remove-Item -LiteralPath $InstallDir -Force }
else { Write-Host "設定・履歴などは残しています: $InstallDir" }
Write-Host '削除しました。'
