<#
.SYNOPSIS
    更新の動きを、実機の一時フォルダだけで試す。公開も push もしない。

.DESCRIPTION
    いまのソースから「いまの版」と「次の版」を発行し、%TEMP%\graft-update-test へ
    いまの版を導入して起動する。確認先は、同じ場所に置いた次の版（Graft.update.json で指定）。
    普段使っている Graft とそのデータには触れない（datapath.txt で一時フォルダの data に固定する）。

.PARAMETER SkipBuild
    前回発行したものを使って、導入し直すだけにする。

.PARAMETER NoLaunch
    起動しない（スクリプト自体の確認用）。

.EXAMPLE
    cd C:\Users\YUGO\Graft; powershell -ExecutionPolicy Bypass -File tools\Test-Update.ps1
#>
[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [switch]$NoLaunch
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src/Graft/Graft.csproj'
$match = [regex]::Match((Get-Content -LiteralPath $project -Raw -Encoding UTF8), '<Version>(\d+)\.(\d+)\.(\d+)</Version>')
if (-not $match.Success) { throw 'Graft.csproj の <Version> を読めません。' }
$current = '{0}.{1}.{2}' -f $match.Groups[1].Value, $match.Groups[2].Value, $match.Groups[3].Value
$next = '{0}.{1}.{2}' -f $match.Groups[1].Value, $match.Groups[2].Value, ([int]$match.Groups[3].Value + 1)

$root = Join-Path ([System.IO.Path]::GetTempPath()) 'graft-update-test'
$build = Join-Path $root 'build'
$feed = Join-Path $root 'feed'
$app = Join-Path $root 'app'

# 試験中の Graft が残っていると消せないので、先に断る（こちらからは終了させない）。
$running = @(Get-Process | Where-Object {
        try { $_.Path -and $_.Path.StartsWith($root, [System.StringComparison]::OrdinalIgnoreCase) } catch { $false }
    })
if ($running.Count -gt 0) { throw '前の試験の Graft が動いています。終了してから実行してください。' }

# 配布物と同じく、中身を Graft/ の下に置いた zip を作る。Windows PowerShell 5.1 の Compress-Archive は
# 区切りが \ になることがあるので、項目名を自分で指定する。
function New-DistributionZip([string]$Source, [string]$Destination) {
    $zip = [System.IO.Compression.ZipFile]::Open($Destination, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in Get-ChildItem -LiteralPath $Source -File) {
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, 'Graft/' + $file.Name)
        }
    } finally {
        $zip.Dispose()
    }
}

if (-not $SkipBuild) {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
    New-Item -ItemType Directory -Path $build, $feed -Force | Out-Null
    foreach ($version in @($current, $next)) {
        $output = Join-Path $build $version
        Write-Host "発行しています: $version"
        & dotnet publish $project -c Release -r win-x64 --self-contained true "-p:Version=$version" -p:DebugType=none -o $output | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "発行に失敗しました: $version" }
        New-DistributionZip $output (Join-Path $feed "Graft-$version-win-x64.zip")
    }
    $name = "Graft-$next-win-x64.zip"
    $hash = (Get-FileHash -LiteralPath (Join-Path $feed $name) -Algorithm SHA256).Hash.ToLowerInvariant()
    $latest = @{ version = $next; file = $name; sha256 = $hash; notes = '試験用の新しい版です。' } | ConvertTo-Json
    [System.IO.File]::WriteAllText((Join-Path $feed 'latest.json'), $latest)
}

if (-not (Test-Path -LiteralPath (Join-Path $feed 'latest.json'))) { throw '発行したものがありません。-SkipBuild を外して実行してください。' }
if (Test-Path -LiteralPath $app) { Remove-Item -LiteralPath $app -Recurse -Force }
& (Join-Path $PSScriptRoot 'Install-Graft.ps1') -ZipPath (Join-Path $feed "Graft-$current-win-x64.zip") -InstallDir $app

# datapath.txt が無いと、手元の %APPDATA%\Graft を見つけて「このデータを使いますか」と聞き、
# 「はい」で実データを一時フォルダへ移してしまう。一時フォルダの data に固定する。
[System.IO.File]::WriteAllText((Join-Path $app 'datapath.txt'), (Join-Path $app 'data'))
[System.IO.File]::WriteAllText((Join-Path $app 'Graft.update.json'), (@{ source = $feed } | ConvertTo-Json))
[System.IO.File]::WriteAllText((Join-Path $app 'mine.txt'), '利用者が足したファイル（更新後も残ること）')

Write-Host ''
Write-Host "試験用の Graft: $app"
Write-Host "画面の上の「新しい版 $next があります」→「今すぐ更新」で、再起動して「$current から $next に更新しました」と出れば成功です。"
Write-Host '終わったら、試験用の Graft を閉じてから次のフォルダを削除してください:'
Write-Host $root
if (-not $NoLaunch) { Start-Process -FilePath (Join-Path $app 'Graft.exe') }
