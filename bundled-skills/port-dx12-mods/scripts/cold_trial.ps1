[CmdletBinding()]
param (
    [Parameter(Mandatory)][string]$GameDir,
    [Parameter(Mandatory)][string]$ReportDir,
    [string]$CandidateIni,
    [string]$CandidateDll,
    [string]$PlayerLog
)

$ErrorActionPreference = 'Stop'
$game = (Resolve-Path -LiteralPath $GameDir).Path
if (Test-Path -LiteralPath $ReportDir) { throw "请选择尚未存在的记录目录 $ReportDir" }
$report = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ReportDir)
if ([IO.Path]::GetFullPath($report).StartsWith($game.TrimEnd('\','/') + [IO.Path]::DirectorySeparatorChar,
        [StringComparison]::OrdinalIgnoreCase) -or $report -eq $game) {
    throw '请在游戏目录之外保存试验记录。'
}

$inputs = [ordered]@{
    'installed-d3d12.dll' = Join-Path $game 'd3d12.dll'
    'installed-d3dx.ini' = Join-Path $game 'd3dx.ini'
    'installed-port.ini' = Join-Path $game 'port.ini'
    'installed-port_v2.ini' = Join-Path $game 'port_v2.ini'
    'd3d12_log.txt' = Join-Path $game 'd3d12_log.txt'
}
foreach ($input in @{
    'candidate-ini' = $CandidateIni
    'candidate-d3d12.dll' = $CandidateDll
    'Player.log' = $PlayerLog
}.GetEnumerator()) {
    if ($input.Value) { $inputs[$input.Key] = (Resolve-Path -LiteralPath $input.Value).Path }
}

$nativePaletteGate = $null
$d3dxPath = Join-Path $game 'd3dx.ini'
if (Test-Path -LiteralPath $d3dxPath -PathType Leaf) {
    $d3dxText = Get-Content -LiteralPath $d3dxPath -Raw -Encoding UTF8
    if ($d3dxText -match '(?mi)^\s*descriptor_native_palette_views\s*=\s*(\d+)') {
        $nativePaletteGate = [int]$matches[1]
    }
}

$null = New-Item -ItemType Directory -Path $report
$manifest = foreach ($name in $inputs.Keys) {
    if (Test-Path -LiteralPath $inputs[$name] -PathType Leaf) {
        $saved = Join-Path $report $name
        Copy-Item -LiteralPath $inputs[$name] -Destination $saved
        [pscustomobject]@{File = $name; Sha256 = (Get-FileHash -LiteralPath $saved).Hash}
    }
}
[pscustomobject]@{
    '记录时间' = (Get-Date).ToString('o')
    '游戏目录' = $game
    'descriptor_native_palette_views' = $nativePaletteGate
    '文件及校验' = @($manifest)
} | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $report 'manifest.json') -Encoding utf8
Get-Item -LiteralPath $report
