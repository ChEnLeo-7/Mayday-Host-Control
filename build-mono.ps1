# 编译 Mayday.HostControl（官方 Mono 运行时 / MelonLoader net472）
# 本机未安装 .NET Framework 目标包，且 nuget 不可达，因此直接用 Roslyn csc + 显式引用游戏自带框架程序集。
[CmdletBinding()]
param(
    [string]$Game = 'D:\Program Files\steam\steamapps\common\Mayday Airways',
    [string]$Loader = 'D:\Program Files\steam\steamapps\common\Mayday Airways\MelonLoader\net35',
    [string]$Configuration = 'Release',
    [switch]$Deploy
)

$ErrorActionPreference = 'Stop'
$src = Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) 'src'
$managed = Join-Path $Game 'MaydayAirways_Data\Managed'

if (-not (Test-Path (Join-Path $managed 'Assembly-CSharp.dll'))) { throw "找不到游戏程序集: $managed\Assembly-CSharp.dll" }
if (Test-Path (Join-Path $Game 'GameAssembly.dll')) { throw '该目录是 IL2CPP 版本（存在 GameAssembly.dll），本工程只支持 Mono 版本' }

$sdkRoot = Join-Path (Split-Path (Get-Command dotnet).Source) 'sdk'
# 取"带 Roslyn 的最新 SDK"：本机可能装了只有空壳目录的高版本 SDK。
$csc = (Get-ChildItem $sdkRoot -Directory | ForEach-Object {
        $p = Join-Path $_.FullName 'Roslyn\bincore\csc.dll'
        if (Test-Path $p) {
            $v = [version]($_.Name -replace '[^0-9.].*$', '')
            [pscustomobject]@{ Path = $p; Version = $v }
        }
    } | Sort-Object Version -Descending | Select-Object -First 1).Path

if (-not (Test-Path $csc)) { throw "找不到 Roslyn 编译器: $csc" }

$frameworkRefs = @('mscorlib', 'System', 'System.Core', 'System.Xml', 'System.Configuration', 'System.Numerics', 'System.Globalization', 'Mono.Security')
$loaderRefs = @('MelonLoader', '0Harmony', 'Newtonsoft.Json')
$gameRefs = @('Assembly-CSharp', 'Assembly-CSharp-firstpass', 'Mirror', 'Mirror.Components', 'Mirror.Transports', 'Mirror.Authenticators',
    'FizzySteamworks', 'com.rlabrecque.steamworks.net', 'DissonanceVoip', 'kcp2k', 'Telepathy', 'SimpleWebTransport')
$unityRefs = @('UnityEngine', 'UnityEngine.CoreModule', 'UnityEngine.UI', 'UnityEngine.UIModule', 'UnityEngine.IMGUIModule',
    'UnityEngine.InputLegacyModule', 'UnityEngine.PhysicsModule', 'UnityEngine.AudioModule', 'UnityEngine.TextRenderingModule',
    'UnityEngine.ImageConversionModule', 'Unity.TextMeshPro', 'Unity.InputSystem')

$refs = @()
foreach ($n in $frameworkRefs) { $refs += "/r:`"$managed\$n.dll`"" }
foreach ($n in $loaderRefs) { $refs += "/r:`"$Loader\$n.dll`"" }
foreach ($n in $gameRefs) { $refs += "/r:`"$managed\$n.dll`"" }
foreach ($n in $unityRefs) {
    $p = Join-Path $managed "$n.dll"
    if (Test-Path $p) { $refs += "/r:`"$p`"" }
}

$out = Join-Path $src "bin\$Configuration"
New-Item -ItemType Directory -Force -Path $out | Out-Null

$sources = Get-ChildItem $src -Filter *.cs -File | ForEach-Object { "`"$($_.FullName)`"" }
$resources = Get-ChildItem (Join-Path $src 'Locales') -Filter *.json -File | ForEach-Object {
    "/resource:`"$($_.FullName)`",MaydayHostControl.Locales.$($_.Name)"
}

$args = @('/nologo', '/nostdlib+', '/target:library', '/langversion:latest', '/optimize+', '/deterministic',
    "/out:`"$out\Mayday.HostControl.dll`"") + $refs + $resources + $sources

& dotnet exec $csc @args
if ($LASTEXITCODE -ne 0) { throw "编译失败（exit $LASTEXITCODE）" }

$dll = Join-Path $out 'Mayday.HostControl.dll'
$hash = (Get-FileHash $dll -Algorithm SHA256).Hash
Write-Host ("OK  {0}  ({1:N0} bytes)  SHA256={2}" -f $dll, (Get-Item $dll).Length, $hash)

if ($Deploy) {
    # 游戏内 MelonLoader 0.7.3 实际加载的是包内 `Mods\` 子目录里的 DLL：
    #   MelonLoader\Latest.log: Melon Assembly loaded: '.\Mods\MaydayPkg.mayday-host-control\Mods\Mayday.HostControl.dll'
    # （该目录结构来自 package.ps1 产出的 .maydaymod：manifest.json + Mods/<dll>，
    #   由 Mayday.PackageManager 导入到 Mods\MaydayPkg.<id>\ 下。）
    # 只放一份：包根若再留一份同名 DLL，会被扫描成两个同名 mod（双份初始化）。
    $pkg = Join-Path $Game 'Mods\MaydayPkg.mayday-host-control'
    $pkgMods = Join-Path $pkg 'Mods'
    New-Item -ItemType Directory -Force -Path $pkgMods | Out-Null
    Copy-Item $dll (Join-Path $pkgMods 'Mayday.HostControl.dll') -Force
    $stray = Join-Path $pkg 'Mayday.HostControl.dll'
    if (Test-Path $stray) { Remove-Item $stray -Force }
    # 同步包元数据：包内 manifest.json 版本陈旧会让 PackageManager 显示错误版本。
    $manifestSrc = Join-Path (Split-Path -Parent $src) 'manifest.json'
    if (Test-Path $manifestSrc) { Copy-Item $manifestSrc (Join-Path $pkg 'manifest.json') -Force }
    Write-Host "deployed -> $pkgMods"
}
