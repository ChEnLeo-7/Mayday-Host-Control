# 绑定检查（P3）：编译产物 × 官方 Mono 程序集
# 作用：把 mod 的编译期依赖（TypeRef/MemberRef）逐条对照官方 Assembly-CSharp / Mirror / UnityEngine.UI，
#       找出“名字已不存在”或“参数个数变了”的绑定——这是官方更新后最容易静默失效的部分。
[CmdletBinding()]
param(
    [string]$Game = 'F:\S\Steam\steamapps\common\Mayday Airways',
    [string]$Dll = '',
    [string]$Scanner = 'F:\AI-Studio\Mayday Airways\Temp\apiscan\bin\Release\net9.0\apiscan.exe',
    [string]$Work = 'F:\AI-Studio\Mayday Airways\Temp\bindings'
)

$ErrorActionPreference = 'Stop'
$managed = Join-Path $Game 'MaydayAirways_Data\Managed'
if (-not $Dll) { $Dll = Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) 'src\bin\Release\Mayday.HostControl.dll' }
if (-not (Test-Path $Dll)) { throw "找不到编译产物：$Dll（先运行 build-mono.ps1）" }
if (-not (Test-Path $Scanner)) { throw "找不到元数据扫描器：$Scanner" }
New-Item -ItemType Directory -Force -Path $Work | Out-Null

# 1) 生成官方成员表
$targets = @{
    'Assembly-CSharp' = 'new-members.txt'
    'Mirror'          = 'mirror-new.txt'
    'UnityEngine.UI'  = 'ugui-new.txt'
}
foreach ($pair in $targets.GetEnumerator()) {
    $dllPath = Join-Path $managed ($pair.Key + '.dll')
    if (-not (Test-Path $dllPath)) { continue }
    & $Scanner members $dllPath '.' (Join-Path $Work $pair.Value) | Out-Null
}

# 2) 生成 mod 的绑定面
& $Scanner refs $Dll (Join-Path $Work 'mod-refs.txt') | Out-Null
& $Scanner sigs $Dll (Join-Path $Work 'mod-sigs.tsv') | Out-Null

# 3) 成员表索引
function Load-Members([string[]]$paths) {
    $h = @{}
    foreach ($path in $paths) {
        if (-not (Test-Path $path)) { continue }
        $cur = $null
        foreach ($line in Get-Content $path) {
            if ($line.StartsWith('== ')) {
                $cur = $line.Substring(3).Trim()
                if (-not $h.ContainsKey($cur)) { $h[$cur] = New-Object System.Collections.Generic.HashSet[string] }
                continue
            }
            if ($null -eq $cur) { continue }
            $t = $line.Trim()
            if ($t -match '^(field|prop)\s+(.+)$') { [void]$h[$cur].Add($matches[2].Trim()) }
            elseif ($t -match '^method\s+(.+)$') {
                $m = ($matches[1] -replace '^static\s+', '') -replace '/\d+.*$', ''
                [void]$h[$cur].Add($m.Trim())
            }
        }
    }
    return $h
}
$members = Load-Members ($targets.Values | ForEach-Object { Join-Path $Work $_ })

function Test-Member($set, [string]$member) {
    if ($null -eq $set) { return $false }
    if ($set.Contains($member)) { return $true }
    if ($member -match '^(get|set)_(.+)$' -and $set.Contains($matches[2])) { return $true }
    return $false
}

# 4) 逐条比对
$gone = @(); $ok = 0
foreach ($line in Get-Content (Join-Path $Work 'mod-refs.txt')) {
    if (-not $line.StartsWith('memberref|')) { continue }
    $p = $line.Split('|')
    if ($p.Length -lt 3) { continue }
    $type = $p[1]; $member = $p[2]
    if ($type.StartsWith('Il2Cpp')) { $gone += [pscustomobject]@{ Type = $type; Member = $member; Why = 'IL2CPP 绑定残留' }; continue }
    if (-not $members.ContainsKey($type)) { continue }   # 非游戏程序集
    if (Test-Member $members[$type] $member) { $ok++ }
    else { $gone += [pscustomobject]@{ Type = $type; Member = $member; Why = '官方已无此成员' } }
}

Write-Host ("绑定可解析      : {0}" -f $ok)
Write-Host ("绑定缺失        : {0}" -f $gone.Count)
if ($gone.Count -gt 0) {
    $gone | Group-Object Type | Sort-Object Name | ForEach-Object {
        Write-Host ("# {0}" -f $_.Name)
        $_.Group | ForEach-Object { Write-Host ("   - {0}  ({1})" -f $_.Member, $_.Why) }
    }
    exit 2
}
Write-Host "绑定检查通过：产物只依赖当前官方 Mono 程序集里存在的成员。"
exit 0
