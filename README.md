# 更好的房主管理 · Better Host Management

> Mayday Airways 的房主增强模组：房间设置、玩家管理、举报黑名单、物品与航段工具，全部收在一个面板里。

![version](https://img.shields.io/badge/version-1.2.1-1f6feb)
![game](https://img.shields.io/badge/game-Mayday%20Airways-0ea5e9)
![loader](https://img.shields.io/badge/MelonLoader-0.7.x-8b5cf6)
![license](https://img.shields.io/badge/license-MIT-22c55e)

**其他语言 / Other languages:** [English](README-en.md)

---

## 1.2.1 更新内容

- **玩家页按钮**：卡片按钮文字自动缩放并省略，不再折成两行。
- **拉黑按钮**：玩家卡片新增「拉黑」，点击立即写入本地黑名单并弹出举报窗口，所选原因一并记录。
- **黑名单拒连生效**：本地与在线名单命中的玩家加入时会被直接拒绝（原生「被封禁」提示）。
- **举报去重**：同一份举报只上传一次；60 分钟内同一举报人对同一被举报人只允许举报一次（换原因也算）。
- **举报人公共 IP**：举报里的上报 IP 改为通过公共 IP 服务获取，失败时回退内网地址。
- **引擎推力**：游戏性新增 10 档推力（50% / 100% / 150% / 200% / 300% / 400% / 600% / 800% / 1000% / 1500%）；推力超过 200% 时自动关闭客舱撕裂等因超速引起的故障。
- **允许绑架**：游戏性开关；开启后可将倒地玩家用胶带捆住（原生淘汰 + 捆人者手持「（玩家名）」人偶），对被捆者按 `E` 解开并在原地复活；被扔出飞机或离机 100 米以上时，30 秒内在机舱内自动获救；机舱内同样可以捆人；关闭开关会自动释放所有人。
- **白色大字广播**：按 `\` 打开输入框，回车向全员发送白色大字（未安装本模组的玩家也能看到）；输入期间游戏操作全部屏蔽，`Esc` 退出。
- **驾驶舱权限**：默认所有玩家为「乘务」、无法操控飞机；玩家面板的「机长 / 乘务」按钮可切换权限（房主始终为机长）；无权限时驾驶舱座椅、按钮、点火与飞行输入均被拒绝，并弹出白色大字「你未获取驾驶飞机的权限」（同一人 15 秒一次）。
- **语言包**：扩充至 435 个键 × 11 种语言。

---

## 目录

- [1.2.1 更新内容](#121-更新内容)
- [功能特性](#功能特性)
- [安装](#安装)
- [使用](#使用)
- [快捷键](#快捷键)
- [生成的文件](#生成的文件)
- [从源码构建](#从源码构建)
- [项目结构](#项目结构)
- [常见问题](#常见问题)
- [反馈与社区](#反馈与社区)
- [许可](#许可)

---

## 功能特性

### 房间

| 功能         | 说明                                                 |
| ---------- | -------------------------------------------------- |
| 房间名称       | 与 Steam 大厅双向同步，改名即时生效                              |
| 人数上限       | 1–250 可调，同时改写 Steam 大厅槽位、`NetworkManager` 与传输层监听上限 |
| 允许加入 / 可见性 | 公开、仅好友、仅邀请；可随时开关房门                                 |
| Steam 房间搜索 | 面板内直接列出 Steam 当前公开房间，按官方顺序显示，可一键加入                 |
| 隐藏上锁房间     | 房间列表里过滤掉带密码的房间                                     |

### 游戏性

| 选项 | 档位 | 作用 |
| --- | --- | --- |
| 乘客食欲 | 25% / 50% / 100% / 150% | 调整乘客点餐频率（`pax.request` 的导演权重） |
| 上厕所频率 | 25% / 50% / 100% / 150% | 调整乘客内急累积速度（`pax.bladder`） |
| 乘客抽烟人数 | 25% / 50% / 100% / 150% | 调整同时在册抽烟乘客的上限（1 人 / 2 人档位按比例换算） |
| 引擎推力 | 50% / 100% / 150% / 200% / 300% / 400% / 600% / 800% / 1000% / 1500% | 调整飞机引擎推力；超过 200% 时关闭客舱撕裂等超速故障 |
| 允许绑架 | 关 / 开 | 开启后可用胶带捆住倒地玩家，按 `E` 解开原地复活；离机自动机舱救援 |

100% 为游戏原值，改动只对房主（服务端）生效。

### 玩家

- 玩家列表显示真实昵称、头像与 SteamID，**房主置顶**
- 单个玩家：传送、查看资料、加好友、拉黑、举报
- **拉黑**：立即写入本地黑名单并弹出举报窗口
- **机长 / 乘务**：切换该玩家的驾驶舱权限（默认乘务，无法开飞机；房主始终为机长）
- 批量：全部传送到房主、全部踢出
- 举报窗口：选择原因（外挂 / 炸房 / 故意释放噪音 / 捣乱），可只举报，也可举报并拉黑踢出
- 黑名单管理器：查看、添加、删除、来源标签（本地 / 同步 / 本地&同步），支持手动触发同步

### 黑名单与举报

- 本地黑名单保存在游戏目录 `blacklist\blacklist.json`
- 在线名单由服务器下发，保存在 `blacklist\online-blacklist.json`，进游戏后立即拉取，之后每分钟检查一次
- 命中的玩家在加入时被拒绝；被移除的条目会记入抑制名单，不会被服务器再次塞回来
- 举报会先本地留档，再上传到作者服务器；上传失败的会每 30 秒自动补传
- 举报去重：同一份举报只上传一次，60 分钟内同一举报人对同一被举报人只允许一次
- 举报人 IP 通过公共 IP 服务获取（失败回退内网地址）

### 工具

- **物品生成器**：按名称或 ID 搜索、收藏常用物品，可直接给指定玩家或丢到地上，可指定数量与目的地
- **航段存档**：创建 / 恢复 / 删除检查点；地面存档精确还原，空中存档安全返回出发机场
- **总览**：航班阶段、航段、人数、上限一致性（Steam / 管理器 / 网络）、恢复状态一览
- **第三人称 / 灵魂出窍**：第三人称视角、自由飞行摄像机，切换后角色保持原姿态但不接受操作
- **强制自动驾驶**、**隐藏 HUD**、**Ping 瞄准相机** 等主机辅助开关
- **主菜单群组按钮**：QQ 群 / Telegram 群直达
- **更新检查**：读取 GitHub 最新 tag，一键下载并覆盖安装

---

## 安装

### 前置条件

1. 已安装 **Mayday Airways**（Steam 正式版）
2. 已安装 **MelonLoader 0.7.x**（Mono 运行时）
3. 游戏内已启用 **Mayday 包管理器**（`Mods\Mayday.PackageManager.dll`）

### 安装步骤

1. 从 [Releases](https://github.com/ChEnLeo-7/Mayday-Host-Control/releases) 下载最新的 `.maydaymod` 文件
2. 启动游戏，打开模组包管理器
3. 点击 **导入**，选择下载好的 `.maydaymod`（也接受 `.zip`）
4. 启用该包，重启游戏

安装后文件位于：

```text
Mayday Airways/
└─ Mods/
   └─ MaydayPkg.mayday-host-control/
      ├─ manifest.json
      └─ Mods/
         └─ Mayday.HostControl.dll
```

> 只有**房主**（本机开房）才能使用管理功能；作为普通玩家加入时面板会提示不可用。

---

## 使用

按 **F8** 打开面板（快捷键可在「设置 → 输入设置」里改）。面板分五个页签：

| 页签 | 内容 |
| --- | --- |
| 总览 | 航班与房间状态、各类上限是否一致 |
| 玩家 | 玩家列表、传送、拉黑、举报、黑名单管理、机长权限 |
| 房间 | 房间名、人数、可见性、游戏性、资金与里程、Steam 房间搜索 |
| 物品 | 物品生成器 |
| 设置 | 主机权限、复活、语言、快捷键、更新检查 |

---

## 快捷键

| 默认按键 | 功能 | 是否可改 |
| --- | --- | --- |
| `F8` | 打开 / 关闭面板 | 是 |
| `H` | 开关灵魂出窍（自由摄像机） | 是 |
| `J` | 灵魂出窍时切换「操作相机 / 操作角色」 | 是 |
| `G` | 强制自动驾驶 | 是 |
| `K` | 隐藏 HUD | 是 |
| `\` | 输入白色大字广播 | 否 |

灵魂出窍时：角色**不接受任何输入**，但姿态与动作照常同步给其他玩家；摄像机可用 WASD + 鼠标自由飞行，第一人称手臂不显示。

---

## 生成的文件

| 路径 | 内容 |
| --- | --- |
| `blacklist\blacklist.json` | 本地黑名单 |
| `blacklist\online-blacklist.json` | 服务器下发的同步名单 |
| `blacklist\online-dismissed.json` | 已手动删除、不再回填的条目 |
| `blacklist\report\` | 待上传的举报留档，上传成功后自动删除 |
| `Mods\_updates\` | 自动更新下载的安装包 |

---

## 从源码构建

需要 .NET SDK（含 C# 编译器）与已安装的游戏本体（用于引用游戏程序集）。

```powershell
dotnet build .\src\MaydayHostControl.csproj -c Release `
  -p:GameDir="D:\Program Files\steam\steamapps\common\Mayday Airways" `
  -p:LoaderDir="D:\Program Files\steam\steamapps\common\Mayday Airways\MelonLoader\net35" `
  -p:GenerateTargetFrameworkAttribute=false `
  -o .\src\bin\Release
```

打包（会先跑静态校验，再压缩成 `.maydaymod`）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\package.ps1 `
  -Game "D:\Program Files\steam\steamapps\common\Mayday Airways"
```

产物：`dist\Mayday-Host-Control-1.2.1.maydaymod`

> `.ps1` 文件必须保存为 **UTF-8 with BOM**，否则 Windows PowerShell 5.1 会按 GBK 解析导致中文乱码。

---

## 项目结构

```text
src/
├─ Plugin.cs               入口、配置、容量补丁、握手与大厅同步
├─ InGameGui.cs            面板框架、房间页、总览页、设置页、更新检查
├─ PlayerCards.cs          玩家列表与卡片操作
├─ PlayerModeration.cs     踢出 / 拉黑 / 淘汰
├─ PlayerReport.cs         举报窗口
├─ BlacklistWindow.cs      黑名单管理器窗口
├─ ReportMod.cs            黑名单存储、举报上传、在线名单同步（S3 + curl）
├─ ItemBrowser.cs          物品生成器
├─ WorldControl.cs         世界与航段状态操作
├─ ThirdPersonCamera.cs    第三人称与灵魂出窍
├─ ForceAutopilot.cs       强制自动驾驶
├─ HudVisibility.cs        HUD 开关
├─ PingAimCamera.cs        Ping 点瞄准相机
├─ PlayerTeleport.cs       传送
├─ LobbySearch.cs          Steam 房间搜索
├─ LobbyListFilter.cs      上锁房间过滤
├─ GameplayTuning.cs       游戏性档位（食欲 / 厕所 / 抽烟）
├─ EngineTuning.cs         引擎推力档位与超速故障闸门
├─ KidnapMod.cs            绑架：捆绑 / 解开 / 机舱救援
├─ BigTextBroadcast.cs     白色大字广播输入
├─ CockpitAccess.cs        驾驶舱权限（机长 / 乘务）
├─ PauseBanHook.cs         拦截游戏「封禁」，改走模组举报 / 拉黑流程
├─ ReportDedup.cs          举报去重与 60 分钟冷却
├─ Localization.cs         本地化加载
├─ Locales/                11 种语言
└─ ZipExtract.cs           极简 zip 读取（自动更新用）
```

---

## 常见问题

**面板打不开 / 提示「仅可在本机为房主的房间内打开」**
只有本机创建房间（单人房也算）时才能使用管理功能。

**房间在 Steam 列表里显示的人数上限不对**
Steam 大厅槽位、`NetworkManager.maxConnections` 与传输层监听是三个独立上限，模组会同时改写；若某个环节被游戏重新初始化，重新应用一次人数即可。

**举报上传失败**
游戏自带的 Mono 是裁剪版，没有可用的 TLS，模组改用系统 `curl.exe` 上传。若系统 curl 缺失或被杀软拦截会失败，举报会留在 `blacklist\report\` 里，恢复后自动补传。

**在线名单同步不到新条目**
服务器每分钟检查一次；面板里的「同步」按钮可立即触发。确认网络能访问服务器后再试。

**被杀毒软件报毒**
模组会调用 `curl.exe` 联网并读写游戏目录内的 JSON 文件，行为上确实像「下载器」。源码完全公开，可自行审计并构建。

---

## 反馈与社区

- 问题反馈：[Issues](https://github.com/ChEnLeo-7/Mayday-Host-Control/issues)
- QQ 群：<https://qm.qq.com/q/jz2MkYLvl6>
- Telegram：<https://t.me/maydayairways>

---

## 许可

本项目基于 [MIT License](LICENSE) 开源。
与 Mayday Airways 官方及 Lyngo Games 无关，使用本模组造成的任何问题由使用者自行承担。
