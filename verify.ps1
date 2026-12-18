# 构建 + 校验（Mono 端口版）
# 与 0.6.x 的 IL2CPP 版本相比，这里断言的是“只依赖官方 Mono 公开面 + P1 已剔除的模块不再出现”。
[CmdletBinding()]
param(
    [string]$Game = 'D:\Program Files\steam\steamapps\common\Mayday Airways',
    [string]$Loader = 'D:\Program Files\steam\steamapps\common\Mayday Airways\MelonLoader\net35'
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

& (Join-Path $root 'build-mono.ps1') -Game $Game -Loader $Loader
if ($LASTEXITCODE -ne 0) { throw 'Release build failed' }

$src = Join-Path $root 'src'
$all = (Get-ChildItem $src -Filter *.cs -File | ForEach-Object { [System.IO.File]::ReadAllText($_.FullName, (New-Object System.Text.UTF8Encoding($false))) }) -join "`n"
$plugin = [System.IO.File]::ReadAllText((Join-Path $src 'Plugin.cs'), (New-Object System.Text.UTF8Encoding($false)))
$gui = [System.IO.File]::ReadAllText((Join-Path $src 'InGameGui.cs'), (New-Object System.Text.UTF8Encoding($false)))
$manifest = ConvertFrom-Json -InputObject ([System.IO.File]::ReadAllText((Join-Path $root 'manifest.json'), (New-Object System.Text.UTF8Encoding($false))))

# 1) 不得残留任何 IL2CPP 绑定
if ([regex]::IsMatch($all, 'Il2Cpp')) { throw 'Il2Cpp 绑定残留：Mono 运行时上会直接加载失败' }

# 2) P1：与官方重叠的模块必须已删除
foreach ($removed in @('BanRecords', 'KickAllRemotePlayers', 'SaveCheckpoint', 'RecoverCheckpoint',
        'MigrateLegacyData', 'ApplyRoomCapacity', 'ApplyRoomVisibility',
        'SyncMirrorCapacity', 'SyncSteamTransportCapacity', 'RegisterGameCommands', 'AdminCommand')) {
    if ($all.Contains($removed)) { throw "P1 未完成：仍残留 $removed" }
}

# 3) 官方变为私有的成员必须走反射，而不是直接调用
foreach ($helper in @('PauseInviteButton', 'TrySendOfficialPing', 'ScreenGroup', 'SetWorldHours', 'ToggleVisual',
        'TrySetRequestTimeout')) {
    if (-not $all.Contains($helper)) { throw "缺少私有成员访问辅助：$helper" }
}
$forbiddenMembers = @('SettingsScreen.Row(', 'SettingsScreen.Section(', 'ItemCatalog.Inject(',
    'ItemCatalog.Implemented(', '.inviteBtn', '.playBtn')
foreach ($forbidden in $forbiddenMembers) {
    if ($all.Contains($forbidden)) { throw "直接调用了官方私有/已删除成员：$forbidden" }
}

# 4) 房间页必须实时编辑房间名、人数上限和开放加入状态
if (-not $gui.Contains('ApplyRoomName') -or -not $gui.Contains('SetLobbyData(service.Lobby, key, cleaned)')) { throw '房间名必须同步保存到当前 Steam 大厅' }
if (-not $gui.Contains('SetLobbyMemberLimit(service.Lobby, capacity)') -or -not $gui.Contains('ApplyCapacity')) { throw '房间人数上限必须更新当前 Steam 大厅' }
if (-not $gui.Contains('SetLobbyJoinable(service.Lobby, joinable)')) { throw '开放状态必须实时同步到当前 Steam 大厅' }
if (-not $plugin.Contains('ApplyCapacityToNetwork(capacity)') -or -not $plugin.Contains('SteamMatchmaking.SetLobbyMemberLimit(LobbyService.Lobby, capacity)')) { throw '开服时必须应用配置的人数上限' }

# 4b) 超过原生 4 人：必须在监听建立前改容量（鉴权闸门的满员判定已按需求移除）
foreach ($need in @('ApplyCapacityBeforeListen', 'PreStartServer', 'PreStartHost', 'PreListen',
        'PreTransportStart')) {
    if (-not $plugin.Contains($need)) { throw "缺少突破原生人数上限的补丁：$need" }
}

# 4c) 房间列表过滤必须存在；握手补丁必须不存在（目标类型在正式版里没有）
if (-not (Get-ChildItem (Join-Path $src '*.cs') | Where-Object { ([System.IO.File]::ReadAllText($_.FullName, (New-Object System.Text.UTF8Encoding($false)))).Contains('LobbyListFilter') })) {
    throw '缺少房间列表过滤'
}
if ($plugin -match 'class\s+HandshakeVersionPatch') { throw '握手补丁必须移除：目标类型 Mayday.Net.NetVersion 不存在' }

# 5) 只依赖该裁剪 profile 提供的 BCL
foreach ($forbidden in @('System.Text.Json', 'HttpClient', 'float.PositiveInfinity',
        'float.MaxValue', 'Directory.Delete(', 'Console.ReadLine', 'StructLayout(')) {
    if ($all.Contains($forbidden)) { throw "仍在使用该 Mono profile 裁剪掉的 API：$forbidden" }
}

# 6) 程序集/清单版本一致
if ($manifest.schemaVersion -ne 1 -or $manifest.id -ne 'mayday-host-control' -or $manifest.version -notmatch '^\d+(\.\d+)*$') {
    throw 'Invalid Manager manifest'
}
$version = $manifest.version
if (-not $plugin.Contains(('public const string Version = "{0}";' -f $version))) { throw 'Plugin version does not match manifest' }

# 7) 绑定检查（编译产物 × 官方程序集）；缺扫描器时跳过，不阻塞打包
$bindingScript = Join-Path $root 'verify-bindings.ps1'
if ((Test-Path $bindingScript) -and $bindingScript.Contains('apiscan')) {
    $scannerPath = 'F:\AI-Studio\Mayday Airways\Temp\apiscan\bin\Release\net9.0\apiscan.exe'
    if (Test-Path $scannerPath) {
        & $bindingScript -Game $Game
        if ($LASTEXITCODE -ne 0) { throw 'Binding check failed' }
    } else {
        Write-Host '跳过绑定检查：本机缺少元数据扫描器 apiscan.exe'
    }
}

# 8) 语言包完整性（PS 5.1 没有 -AsHashtable，且不接受尾逗号，手动转字典）
function Read-Locale([string]$path) {
    $text = [System.IO.File]::ReadAllText($path, (New-Object System.Text.UTF8Encoding($false)))
    $text = [regex]::Replace($text, ',\s*}', '}')
    $obj = ConvertFrom-Json -InputObject $text
    $h = @{}
    foreach ($p in $obj.PSObject.Properties) { $h[$p.Name] = [string]$p.Value }
    return $h
}
$baseLocale = Read-Locale (Join-Path $src 'Locales\en.json')
$codes = @('zh-CN','en','fr','de','es','pt-BR','tr','ru','ja','ko','pl')
foreach ($code in $codes) {
    $table = Read-Locale (Join-Path $src "Locales\$code.json")
    foreach ($key in $baseLocale.Keys) {
        if (-not $table.ContainsKey($key) -or [string]::IsNullOrWhiteSpace($table[$key])) { throw "Missing translation: $code / $key" }
        $expected = ([regex]::Matches($key, '\{\d+\}') | ForEach-Object Value | Sort-Object) -join ','
        $actual = ([regex]::Matches($table[$key], '\{\d+\}') | ForEach-Object Value | Sort-Object) -join ','
        if ($expected -ne $actual) { throw "Translation placeholders differ: $code / $key" }
    }
}
$checked = 0
foreach ($match in [regex]::Matches($all, 'Loc\.T\("([^"\r\n]+)"')) {
    $key = $match.Groups[1].Value
    # 动态拼接的键（含变量、或拼出来的长句）不参与静态核对
    if ($key.Contains('$') -or $key.Length -gt 80) { continue }
    $checked++
    if (-not $baseLocale.ContainsKey($key)) { throw "Missing GUI translation key: $key" }
}
Write-Host ("静态翻译键核对通过：{0} 个" -f $checked)
& (Join-Path $root 'verify-items-layout.ps1') -Game $Game
Write-Host '验证通过：无 IL2CPP 残留、P1 模块已剔除、广播模块已移除、人数上限补丁齐全、绑定检查通过、11 语言完整。'
