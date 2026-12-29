<#
.SYNOPSIS
    发版前角色指纹库门禁检查脚本（Project Bunny DX12 Mod Manager）。

.DESCRIPTION
    检查 %LocalAppData%\DX12ModManager\profiles-local\（含用户新抓角色/皮肤 JSON 与 learned-dx11.json）
    是否还有未回流到仓库 profiles\ 目录的数据，并校验 profiles\index.json 完整性与输出精确统计。

    只要检测到任何未回流的 SAFE_ADD 或 CONFLICT 条目（且未指定 -Apply），脚本会以退出码 1 阻断发版。

.PARAMETER RepoProfilesDir
    仓库 profiles 目录路径，默认 <repo>/profiles。

.PARAMETER PbmmPath
    pbmm.exe 路径，默认 <repo>/publish/pbmm.exe。

.PARAMETER Prefer
    冲突处理策略：skip（默认）/ local / remote。

.PARAMETER Apply
    自动执行 SAFE_ADD 回流（调用 pbmm profile promote，不覆盖未解决冲突，除非显式指定 -Prefer local）。

.PARAMETER RequireCleanGit
    若 profiles\ 目录下存在未提交改动，也返回退出码 1（适合最终打包/打 Tag 前检查）。
#>
[CmdletBinding()]
param(
    [string]$RepoProfilesDir = "",
    [string]$PbmmPath = "",
    [ValidateSet("skip", "local", "remote")]
    [string]$Prefer = "skip",
    [switch]$Apply,
    [switch]$RequireCleanGit
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($RepoProfilesDir)) {
    $RepoProfilesDir = Join-Path $repoRoot "profiles"
}
if ([string]::IsNullOrWhiteSpace($PbmmPath)) {
    $PbmmPath = Join-Path $repoRoot "publish\pbmm.exe"
}

$RepoProfilesDir = [System.IO.Path]::GetFullPath($RepoProfilesDir)
$PbmmPath = [System.IO.Path]::GetFullPath($PbmmPath)

if (-not (Test-Path -LiteralPath $RepoProfilesDir -PathType Container)) {
    Write-Host "[FAIL] 找不到仓库指纹目录：$RepoProfilesDir" -ForegroundColor Red
    exit 1
}

if (-not (Test-Path -LiteralPath $PbmmPath -PathType Leaf)) {
    Write-Host "[FAIL] 找不到 pbmm.exe：$PbmmPath" -ForegroundColor Red
    Write-Host "       请先发布 ProjectBunny.Cli，或通过 -PbmmPath 传入路径。" -ForegroundColor Yellow
    exit 1
}

function Get-RepoProfileStats {
    param([string]$Dir)

    $charIds = New-Object System.Collections.Generic.List[string]
    $legacyFiles = New-Object System.Collections.Generic.List[string]
    $skins = 0
    $parts = 0

    Get-ChildItem -LiteralPath $Dir -Filter "*.json" -File | Sort-Object Name | ForEach-Object {
        if ($_.Name -in @("index.json", "learned-dx11.json", "shader-catalog.json") -or $_.Name.StartsWith(".")) {
            return
        }
        $raw = Get-Content -LiteralPath $_.FullName -Raw -Encoding UTF8
        $obj = $raw | ConvertFrom-Json
        $hasId = ($obj.PSObject.Properties.Name -contains "id") -and (-not [string]::IsNullOrWhiteSpace([string]$obj.id))
        $hasSkins = ($obj.PSObject.Properties.Name -contains "skins") -and ($null -ne $obj.skins)
        if (-not ($hasId -and $hasSkins)) {
            $legacyFiles.Add($_.Name)
            return
        }
        $charIds.Add($_.Name)
        foreach ($skin in $obj.skins) {
            $skins++
            if ($skin.PSObject.Properties.Name -contains "parts" -and $null -ne $skin.parts) {
                $parts += @($skin.parts).Count
            }
        }
    }

    return [PSCustomObject]@{
        CharacterCount = $charIds.Count
        SkinCount      = $skins
        PartCount      = $parts
        FileNames      = $charIds
        LegacyFiles    = $legacyFiles
    }
}

function Invoke-PbmmPromote {
    param(
        [string]$Exe,
        [string]$RepoDir,
        [string]$Policy,
        [bool]$IsDryRun
    )

    $argsList = @("profile", "promote", "--repo", $RepoDir, "--prefer", $Policy, "--json")
    if ($IsDryRun) {
        $argsList += "--dry-run"
    }
    $output = & $Exe @argsList
    $exitCode = $LASTEXITCODE
    $raw = ($output -join "`n").Trim()
    if ($exitCode -ne 0 -or [string]::IsNullOrWhiteSpace($raw)) {
        throw "pbmm profile promote 执行失败 (exit=$exitCode)：$raw"
    }
    return ($raw | ConvertFrom-Json)
}

$localProfilesDir = Join-Path $env:LOCALAPPDATA "DX12ModManager\profiles-local"
Write-Host "=== Project Bunny 角色指纹库发版门禁检查 ===" -ForegroundColor Cyan
Write-Host "仓库指纹目录 : $RepoProfilesDir"
Write-Host "本地抓帧目录 : $localProfilesDir"
Write-Host "pbmm CLI     : $PbmmPath"

if (-not (Test-Path -LiteralPath $localProfilesDir -PathType Container)) {
    Write-Host "[WARN] 本地抓帧目录不存在（可能处于干净 CI 环境），仅校验仓库索引完整性。" -ForegroundColor Yellow
}

$res = Invoke-PbmmPromote -Exe $PbmmPath -RepoDir $RepoProfilesDir -Policy $Prefer -IsDryRun:(-not $Apply)
Write-Host "`n$($res.message)"

if ($res.items -and @($res.items).Count -gt 0) {
    foreach ($item in $res.items) {
        $color = if ($item.kind -eq "CONFLICT") { "Yellow" } else { "Green" }
        Write-Host ("  [{0,-15}] {1}/{2}: {3}" -f $item.kind, $item.characterId, $item.skinId, $item.summary) -ForegroundColor $color
    }
}

$stats = Get-RepoProfileStats -Dir $RepoProfilesDir
Write-Host "`n当前仓库标准指纹统计：$($stats.CharacterCount) 角色 / $($stats.SkinCount) 套皮肤 / $($stats.PartCount) 部位"
if ($stats.LegacyFiles.Count -gt 0) {
    Write-Host "（另保留旧格式参考文件：$($stats.LegacyFiles -join ', ')）" -ForegroundColor DarkGray
}

# 校验 index.json 是否覆盖所有标准角色 JSON
$indexPath = Join-Path $RepoProfilesDir "index.json"
$indexMissing = New-Object System.Collections.Generic.List[string]
if (-not (Test-Path -LiteralPath $indexPath -PathType Leaf)) {
    Write-Host "[FAIL] 缺少 $indexPath！" -ForegroundColor Red
    exit 1
} else {
    $indexObj = (Get-Content -LiteralPath $indexPath -Raw -Encoding UTF8) | ConvertFrom-Json
    $indexedFiles = New-Object System.Collections.Generic.HashSet[string]([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in @($indexObj.profiles)) {
        if ($entry -is [string]) {
            [void]$indexedFiles.Add($entry)
        } elseif ($null -ne $entry.file) {
            [void]$indexedFiles.Add([string]$entry.file)
        }
    }
    foreach ($f in $stats.FileNames) {
        if (-not $indexedFiles.Contains($f)) {
            $indexMissing.Add($f)
        }
    }
    Write-Host "index.json 条目数   ：$($indexedFiles.Count)（updatedAt: $($indexObj.updatedAt)）"
}

if ($indexMissing.Count -gt 0) {
    Write-Host "[FAIL] 以下角色 JSON 未收录进 index.json：$($indexMissing -join ', ')" -ForegroundColor Red
    Write-Host "       请运行 pbmm.exe profile promote 或重建 index.json。" -ForegroundColor Yellow
    exit 1
}

# 检查未提交的 profiles/ 改动
$gitStatus = @()
try {
    $gitStatus = @(git -C $repoRoot status --short -- "profiles/" 2>$null)
} catch {
    $gitStatus = @()
}
if ($gitStatus.Count -gt 0) {
    Write-Host "`n[WARN] 仓库 profiles/ 存在未提交改动（发版前请确认一并 commit & push）：" -ForegroundColor Yellow
    $gitStatus | ForEach-Object { Write-Host "  $_" -ForegroundColor Yellow }
    if ($RequireCleanGit) {
        Write-Host "[FAIL] -RequireCleanGit 已启用，检测到 profiles/ 有未提交改动，阻断发版。" -ForegroundColor Red
        exit 1
    }
}

# 判定门禁结果
if (-not $Apply) {
    if ($res.safeAddCount -gt 0 -or $res.conflictCount -gt 0) {
        Write-Host "`n[FAIL] 门禁未通过：检测到 $($res.safeAddCount) 项待回流新增、$($res.conflictCount) 项冲突！" -ForegroundColor Red
        Write-Host "       请先执行以下命令合并后再重新检查：" -ForegroundColor Yellow
        Write-Host "       powershell -ExecutionPolicy Bypass -File `"$PSCommandPath`" -Apply" -ForegroundColor Yellow
        Write-Host "       （如有 CONFLICT，请审阅后加上 -Prefer local 或 -Prefer remote）" -ForegroundColor Yellow
        exit 1
    }
} else {
    if ($res.conflictCount -gt 0 -and $Prefer -eq "skip") {
        Write-Host "`n[FAIL] 已应用安全新增，但仍有 $($res.conflictCount) 项冲突被跳过，需人工确认后重跑（-Prefer local / remote）。" -ForegroundColor Red
        exit 1
    }
}

Write-Host "`n[PASS] 指纹库发版门禁通过！profiles-local 与仓库已同步，index.json 完整。" -ForegroundColor Green
exit 0