# 构建包装：0.6.x 是 net6 + Il2Cpp 互操作；当前官方正式版为 Unity Mono，统一走 build-mono.ps1。
[CmdletBinding()]
param(
    [string]$Game = 'F:\S\Steam\steamapps\common\Mayday Airways',
    [string]$Loader = 'F:\AI-Studio\Mayday Airways\_downloads\manager-1.2.6-stage\MelonLoader\net472',
    [switch]$Deploy
)
$ErrorActionPreference = 'Stop'
$args = @{ Game = $Game; Loader = $Loader }
if ($Deploy) { $args['Deploy'] = $true }
& (Join-Path $PSScriptRoot 'build-mono.ps1') @args
exit $LASTEXITCODE
