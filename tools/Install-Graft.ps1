<#
.SYNOPSIS
    Graft を導入する（入れ直しにも使う）。入れたファイルの一覧（graft-files.txt）を書くので、次からはアプリの中から更新できる。

.DESCRIPTION
    配布元の Graft-<版>-win-x64.zip を、指定したフォルダへ展開する。同じフォルダに <zip の名前>.sha256 があれば照合する。
    すでに Graft を置いているフォルダを指定してもよい。data フォルダ・datapath.txt・利用者が足したファイルは消さない。

.PARAMETER ZipPath
    配布物の zip。省略すると、このスクリプトと同じフォルダの Graft-*-win-x64.zip のうち版がいちばん新しいもの。

.PARAMETER InstallDir
    導入先。省略すると %LOCALAPPDATA%\Programs\Graft。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Install-Graft.ps1 -InstallDir C:\Tools\Graft
#>
[CmdletBinding()]
param(
    [string]$ZipPath,
    [string]$InstallDir
)

$ErrorActionPreference = 'Stop'

# アプリ（src/Graft/Core/Update/UpdateFiles.cs・InstallManifest.cs）と同じ名前と書式。変えないこと。
$manifestName = 'graft-files.txt'
$markerName = 'graft-updating.txt'
$backupName = 'graft-backup'
$reserved = @('data', 'datapath.txt', 'Graft.update.json', $manifestName, $markerName, $backupName)

if (-not $InstallDir) { $InstallDir = Join-Path $env:LOCALAPPDATA 'Programs\Graft' }
$InstallDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($InstallDir).TrimEnd('\', '/')

if (-not $ZipPath) {
    $found = Get-ChildItem -LiteralPath $PSScriptRoot -Filter 'Graft-*-win-x64.zip' |
        Where-Object { $_.Name -match '^Graft-(\d+(\.\d+){1,3})-win-x64\.zip$' } |
        Sort-Object { [version]($_.Name -replace '^Graft-(.+)-win-x64\.zip$', '$1') } |
        Select-Object -Last 1
    if (-not $found) { throw 'Graft-<版>-win-x64.zip が見つかりません。-ZipPath で指定してください。' }
    $ZipPath = $found.FullName
}
$ZipPath = (Resolve-Path -LiteralPath $ZipPath).ProviderPath

$checksum = $ZipPath + '.sha256'
if (Test-Path -LiteralPath $checksum) {
    $expected = ((Get-Content -LiteralPath $checksum -Raw).Trim() -split '\s+')[0]
    $actual = (Get-FileHash -LiteralPath $ZipPath -Algorithm SHA256).Hash
    if ($actual -ne $expected) { throw '照合値（SHA256）が一致しません。配布物をダウンロードし直してください。' }
    Write-Host '照合値を確認しました。'
} else {
    Write-Warning "照合値ファイルが無いため、照合しません: $checksum"
}

# 導入先の Graft が動いていると置き換えられない。場所を読めないプロセス（管理者など）は数えない。
$prefix = $InstallDir + [System.IO.Path]::DirectorySeparatorChar
$running = @(Get-Process | Where-Object {
        try { $_.Path -and $_.Path.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase) } catch { $false }
    })
if ($running.Count -gt 0) { throw "導入先の Graft が動いています。終了してから実行してください: $InstallDir" }

$work = Join-Path ([System.IO.Path]::GetTempPath()) ('GraftInstall-' + [guid]::NewGuid().ToString('N'))
try {
    Expand-Archive -LiteralPath $ZipPath -DestinationPath $work -Force
    $source = Join-Path $work 'Graft'
    if (-not (Test-Path -LiteralPath (Join-Path $source 'Graft.exe'))) { throw '配布物に Graft\Graft.exe がありません。' }

    $newFiles = @(Get-ChildItem -LiteralPath $source -Recurse -File | ForEach-Object {
            $_.FullName.Substring((Get-Item -LiteralPath $source).FullName.Length + 1).Replace('\', '/')
        })
    foreach ($f in $newFiles) {
        if ($reserved -contains ($f -split '/')[0]) { throw "配布物に、入れられないファイルが含まれています: $f" }
    }

    New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null

    # 前の版で入れて、新しい版には無いファイルを消す（一覧に無いものは触らない）。
    $manifestPath = Join-Path $InstallDir $manifestName
    if (Test-Path -LiteralPath $manifestPath) {
        foreach ($line in Get-Content -LiteralPath $manifestPath -Encoding UTF8) {
            $old = $line.Trim().Replace('\', '/')
            if (-not $old -or $old.StartsWith('#') -or $old.Contains('..') -or $old.Contains(':') -or $old.StartsWith('/')) { continue }
            if (($reserved -contains ($old -split '/')[0]) -or ($newFiles -contains $old)) { continue }
            $path = Join-Path $InstallDir $old
            if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path -Force }
        }
    }

    foreach ($f in $newFiles) {
        $destination = Join-Path $InstallDir $f
        New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $source $f) -Destination $destination -Force
    }

    $lines = @('# Graft が入れたファイルの一覧（更新とアンインストールが使います。編集しないでください）') + ($newFiles | Sort-Object)
    [System.IO.File]::WriteAllText($manifestPath, (($lines -join "`r`n") + "`r`n"), (New-Object System.Text.UTF8Encoding($true)))

    # 途中で止まった更新の目印と退避は、入れ直したので片付ける。
    foreach ($leftover in @($markerName, $backupName)) {
        $path = Join-Path $InstallDir $leftover
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
    }
} finally {
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
}

Write-Host "導入しました: $InstallDir"
Write-Host ('起動するには: ' + (Join-Path $InstallDir 'Graft.exe'))
