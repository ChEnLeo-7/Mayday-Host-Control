using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using MelonLoader;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Configuration;
using HarmonyLib;
using Mirror;
using UnityEngine;

[assembly: MelonInfo(typeof(MaydayHostControl.Plugin), "更好的房主管理", "1.2.1.1", "Mayday Host Control")]

namespace MaydayHostControl
{
    public sealed partial class Plugin : MelonMod
    {
        public const string Guid = "local.mayday.hostcontrol";
        public const string Name = "更好的房主管理";
        public const string Version = "1.2.2";

        internal static ManualLogSource Log;
        internal static bool DebugLoggingEnabled = false;

        // 物品白名单过滤用：静态复用，避免按物品数反复分配数组。
        private static readonly string[] UnsafeItemIdParts =
        {
            "bomb", "hijack", "pax", "player", "luggage", "vest", "valuable", "cigarette",
            "cookable", "battery", "defib", "camera", "seatkit", "sticky", "carry"
        };
        private static string SessionId;
        internal static Mayday.Net.SteamLobbyService LobbyService;
        internal static bool LastJoinableSet;
        internal static bool LastJoinableSetKnown;
        internal static bool ManualJoinAllowed = true;
        // 传输层诊断：ServerStart 之后延迟 2 秒读一次监听状态。
        internal static object PendingTransportProbe;
        internal static float TransportProbeAt = -1f;
        internal static bool TransportProbeDone = true;

        // 官方 1.x 的 PlayerEmotes.SendPing / PlayerEmotes.Local 都是私有：
        // 通过反射在玩家组件上调用官方标点，失败则安静退回（标点属于锦上添花）。
        internal static int ParseBroadcastKey(string configured)
        {
            var name = (configured ?? string.Empty).Trim();
            if (int.TryParse(name, out var stored) && stored >= 1 && stored <= 255) return stored;
            if (name.Length == 1 && char.IsLetter(name[0])) return char.ToUpperInvariant(name[0]);
            if (name.Length >= 2 && (name[0] == 'F' || name[0] == 'f') &&
                int.TryParse(name.Substring(1), out var function) && function >= 1 && function <= 12)
                return 0x70 + function - 1;
            return 0x78;
        }

        internal static bool TrySendOfficialPing(Mayday.PlayerNet net, Mayday.Players.PlayerSync sync)
        {
            if (net == null) return false;
            try
            {
                var emotes = net.GetComponent<Mayday.Players.PlayerEmotes>();
                if (emotes == null) return false;
                var method = AccessTools.Method(typeof(Mayday.Players.PlayerEmotes), "SendPing");
                if (method == null) return false;
                method.Invoke(emotes, new object[] { net, sync, true });
                return true;
            }
            catch (Exception e)
            {
                Log?.LogDebug("[MaydayHostControl] official ping failed: " + e.Message);
                return false;
            }
        }
        internal static void LogEvent(string category, string message)
        {
            var line = DateTime.UtcNow.ToString("O") + " session=" + SessionId + " category=" + category + " " + message;
            Log?.LogInfo("[MaydayHostControl] " + line);
        }

        internal sealed class OnlinePlayer
        {
            public ulong SteamId;
            public string Name;
            // 同一连接在 profile 灌进来之前的占位项；灌入时补上 SteamId 并按连接去重。
            public bool Pending;
        }

        internal static readonly Dictionary<NetworkConnectionToClient, OnlinePlayer> Online = new();

        // 正式版里 SteamId/DisplayName 由客户端 CmdSetProfile 才灌入 PlayerNet，OnServerAddPlayer 时还是 0。
        // 所以 OnServerAddPlayer 只登记连接（不含本机窗口前的 host），身份由 SyncOnlinePlayers 从 PlayerNet.All 补齐。
        internal static void RegisterOnlineConnection(NetworkConnectionToClient conn)
        {
            if (conn == null || conn.connectionId == 0 || conn.identity == null) return;
            if (!Online.ContainsKey(conn)) Online[conn] = new OnlinePlayer { Pending = true };
        }

        // 节流：玩家表不需要每帧重建，每 0.5 秒一次足够（之前每帧 ToArray + 全表扫描，是卡顿主因之一）。
        private static float NextOnlineSyncAt;

        internal static void SyncOnlinePlayers()
        {
            try
            {
                if (!NetworkServer.activeHost) return;
                if (UnityEngine.Time.unscaledTime < NextOnlineSyncAt) return;
                NextOnlineSyncAt = UnityEngine.Time.unscaledTime + 0.5f;

                var all = Mayday.PlayerNet.All;
                if (all == null) return;
                var players = new List<Mayday.PlayerNet>(all.Count);
                foreach (var player in all.ToArray())
                    if (player != null) players.Add(player);
                foreach (var player in players)
                {
                    var conn = player.connectionToClient;
                    if (conn == null || conn.connectionId == 0) continue;
                    var steamId = player.NetworkSteamId;
                    OnlinePlayer existing;
                    var known = Online.TryGetValue(conn, out existing) && existing != null && !existing.Pending;
                    if (known && existing.SteamId == steamId) { existing.Name = player.NetworkDisplayName; continue; }
                    if (steamId == 0) { Online[conn] = new OnlinePlayer { Pending = true, Name = player.NetworkDisplayName }; continue; }
                    // 身份已就绪：同 SteamId 的占位项（重连/重复连接）作废。
                    foreach (var pair in Online.ToArray())
                    {
                        if (!ReferenceEquals(pair.Key, conn) && pair.Value != null && pair.Value.SteamId == steamId)
                            Online.Remove(pair.Key);
                    }
                    Online[conn] = new OnlinePlayer { SteamId = steamId, Name = player.NetworkDisplayName };
                }

                // 清除断开连接留下的条目（OnServerDisconnect 未覆盖到的重连/换场景情况）。
                foreach (var conn in Online.Keys.ToArray())
                    if (conn == null || conn.identity == null || !players.Contains(conn.identity.GetComponent<Mayday.PlayerNet>()))
                        Online.Remove(conn);
            }
            catch (Exception e) { LogEvent("online-sync-error", e.Message); }
        }

        internal static Dictionary<ulong, string> PlayerTags = new();
        internal static string PlayerTagsPath;
        internal static ConfigEntry<string> OpenPanelKey;
        internal static ConfigEntry<string> PanelLanguage;
        internal static ConfigEntry<bool> HideLockedLobbies;
        internal static ConfigEntry<string> ItemFavoritesConfig;
        internal static ConfigEntry<string> RoomName;
        internal static ConfigEntry<bool> DefaultRoomJoinable;
        internal static ConfigEntry<string> DefaultRoomVisibility;
        internal static ConfigEntry<bool> RoomDefaultsConfigured;
        internal static ConfigEntry<int> PlayerLimit;
        internal static ConfigFile Settings;

        // Exposed without a compile-time reference so the optional capacity mod can read the live panel value.
        public static int AuthoritativeCapacity => Math.Max(1, Math.Min(250, PlayerLimit != null ? PlayerLimit.Value : 6));

        // 人数上限补丁统一读这个值（按 PlayerAdmin 的写法：所有 Prefix 共用同一个源）。
        internal static int MaxPlayersWant => Math.Max(1, Math.Min(250, PlayerLimit != null ? PlayerLimit.Value : 8));

        private static string CurrentGameVersion = string.Empty;

        // 游戏语言变化事件 → 若模组处于「跟随游戏语言」模式，下一帧整壳重建，实现实时切换。
        private static void OnGameLanguageChanged()
        {
            try
            {
                if (Loc.IsFollowGame) GuiLanguageRefreshPending = true;
            }
            catch { }
        }

        public override void OnInitializeMelon()
        {
            Log = new ManualLogSource(Name);
            Settings = new ConfigFile("MaydayHostControl");
            try { CurrentGameVersion = Application.version.ToString(); } catch { CurrentGameVersion = string.Empty; }
            PanelLanguage = Settings.Bind("General", "Language", Loc.FollowGameCode, "Host Control interface language ('game' = follow the game language); change in Settings.");
            // 一次性迁移：旧默认值在游戏设置加载前探测，几乎总落成 en；统一改为「跟随游戏语言」。
            var languageFollowMigrated = Settings.Bind("General", "LanguageFollowMigrated", false, "One-time migration to the game-language follow option.");
            if (!languageFollowMigrated.Value)
            {
                PanelLanguage.Value = Loc.FollowGameCode;
                languageFollowMigrated.Value = true;
                try { Settings.Save(); } catch { }
            }
            try { Mayday.Loc.OnLanguageChanged += OnGameLanguageChanged; } catch { }
            HideLockedLobbies = Settings.Bind("General", "HideLockedLobbies", false, "在房间列表里隐藏带密码的房间。");
            LobbyListFilter.HideLocked = HideLockedLobbies.Value;
            OpenPanelKey = Settings.Bind("General", "OpenPanelKey", "F8", "Host Control shortcut; change in Settings.");
            ThirdPersonKey = Settings.Bind("General", "ThirdPersonKey", "V", "Third person view shortcut; change in Settings.");
            ThirdPersonFreeLookKey = Settings.Bind("General", "ThirdPersonFreeLookKey", "C", "Free-look shortcut in third person; change in Settings.");
            ThirdPersonFreeLookSensitivity = Settings.Bind("General", "ThirdPersonFreeLookSensitivity", 1.0f, "Mouse sensitivity for third-person free-look camera.");
            CameraFlyKey = Settings.Bind("General", "CameraFlyKey", "H", "Free camera / ghost camera shortcut; change in Settings.");
            CameraFlySpeed = Settings.Bind("General", "CameraFlySpeed", 8.0f, "Free camera movement speed in metres per second.");
            CameraFlyPlayerControls = Settings.Bind("General", "CameraFlyPlayerControls", false, "Keep player movement/interaction keys active while the free camera is unlocked.");
            CameraFlyControlsKey = Settings.Bind("General", "CameraFlyControlsKey", "J", "Toggle player controls while the free camera is active.");
            ForceAutopilot = Settings.Bind("General", "ForceAutopilot", false, "Keep autopilot engaged while flying.");
            ForceAutopilotKey = Settings.Bind("General", "ForceAutopilotKey", "L", "Force autopilot shortcut; change in Settings.");
            HideHudKey = Settings.Bind("General", "HideHudKey", "F7", "Hide all HUD elements; change in Settings.");
            InitializeThirdPersonShortcut();
            InitializePanelShortcut();
            InitializeForceAutopilotShortcut();
            InitializeHideHudShortcut();
            RoomName = Settings.Bind("Room", "Name", "", "自定义 Steam 房间名称；游戏内面板可实时修改当前大厅，并作为新大厅默认名称。");
            DefaultRoomJoinable = Settings.Bind("Room", "DefaultRoomJoinable", true, "新房间是否允许玩家加入；在创建房间前的配置页面保存。");
            DefaultRoomVisibility = Settings.Bind("Room", "DefaultRoomVisibility", "FriendsOnly", "新房间可见性：Private、FriendsOnly 或 Public；保存创建前配置后生效。");
            RoomDefaultsConfigured = Settings.Bind("Room", "RoomDefaultsConfigured", false, "是否已保存创建前配置；未保存时保留游戏原本的可见性选择。");
            PlayerLimit = Settings.Bind("General", "PlayerLimit", 6, "Host-only Mirror/Steam 大厅人数上限，Mod 接受范围 1-250；Steam 或游戏运行时可能有更低上限。");
            PlayerLimit.Value = Math.Max(1, Math.Min(250, PlayerLimit.Value));
            ItemFavoritesConfig = Settings.Bind("Items", "Favorites", "", "收藏的物品 id，逗号分隔。");
            if (!string.IsNullOrWhiteSpace(ItemFavoritesConfig.Value))
            {
                foreach (var raw in ItemFavoritesConfig.Value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var id = raw.Trim();
                    if (id.Length > 0) ItemFavorites.Add(id);
                }
            }
            AutoDispatchDisabledConfig = Settings.Bind("World", "DisableAutoDispatch", false, "关闭自动接单：航段结束后不再自动选择下一段目的地。");
            AutoDispatchBlocked = AutoDispatchDisabledConfig.Value;
            PlayerTagsPath = Path.Combine(Paths.ConfigPath, "mayday-hostcontrol-player-tags.json");
            SessionId = System.Guid.NewGuid().ToString("N");
            LogEvent("plugin-load", "version=" + Version + " game=" + Application.version + " loader=MelonLoader gui=GameUI");
            LoadPlayerTags();
            // 更新残留清理：删上次改名交换留下的 .old 与 helper 没跑完的 pending。
            CleanupUpdateLeftovers();
            // 在线黑名单：启动时后台拉一次，之后游戏内每 10 分钟刷新。
            ReportMod.SyncOnlineBlacklistAsync();
            // 玩家注册：每会话后台跑一次，GET players.json 比对后按需 upsert（幂等，无本地标记文件）。
            PlayerRegistry.TryRegisterOnSessionStart();
            // 建房后无条件重推一次搜索标签；等大厅真正建好再跑，避免 Lobby 还没 IsValid。
            try
            {
                var lobbySvc = LobbyService;
                if (lobbySvc != null && lobbySvc.InLobby && lobbySvc.Lobby.IsValid())
                    SyncRoomLobbyDataFromPlugin(lobbySvc);
            }
            catch (Exception e) { LogEvent("room-lobby-sync-error", "OnInitialize " + e.Message); }
            Log.LogInfo("[MaydayHostControl] 已加载。快捷键 " + PanelShortcutName + " 仅在房间内打开房主管理页面。");

            // 启动自检：确认传输层准入补丁真的挂上了。
            // 这几个补丁用字符串类型名 + HarmonyPrepare，挂不上时不报错，只能靠这里输出。
            try
            {
                var checks = new (string Type, string Method)[]
                {
                    ("Mirror.FizzySteam.NextServer", "OnConnectionStatusChanged"),
                    ("Mirror.FizzySteam.LegacyServer", "OnNewConnection"),
                    ("Mirror.NetworkServer", "IsConnectionAllowed"),
                    ("Mirror.NetworkManager", "StartHost"),
                    ("Mirror.NetworkServer", "Listen"),
                };
                foreach (var (typeName, methodName) in checks)
                {
                    var type = AccessTools.TypeByName(typeName);
                    if (type == null) { LogEvent("patch-check", "MISSING TYPE " + typeName); continue; }
                    var mi = AccessTools.Method(type, methodName);
                    if (mi == null) { LogEvent("patch-check", "MISSING METHOD " + typeName + "." + methodName); continue; }
                    var info = HarmonyLib.Harmony.GetPatchInfo(mi);
                    var n = info == null ? 0 : (info.Prefixes.Count + info.Postfixes.Count + info.Transpilers.Count + info.Finalizers.Count);
                    LogEvent("patch-check", typeName + "." + methodName + " patches=" + n + (n > 0 ? " OK" : " NOT-PATCHED"));
                }
            }
            catch (Exception e) { LogEvent("patch-check-error", e.GetType().Name + ": " + e.Message); }
        }

        // 诊断：Mirror 的 activeHost 状态。已确认正常，默认关闭以省日志与开销。
        private static float NextHostStateProbeAt;

        internal static void TickHostStateProbe()
        {
            if (!DebugLoggingEnabled) return;
            if (Time.unscaledTime < NextHostStateProbeAt) return;
            NextHostStateProbeAt = Time.unscaledTime + 3f;
            try
            {
                if (!NetworkServer.active && !NetworkClient.active) return;
                LogEvent("host-state", "nsActive=" + NetworkServer.active
                    + " activeHost=" + NetworkServer.activeHost
                    + " conns=" + (NetworkServer.connections != null ? NetworkServer.connections.Count : -1)
                    + " mode=" + NetworkManager.singleton.mode);
            }
            catch (Exception e) { LogEvent("host-state-error", e.GetType().Name + ": " + e.Message); }
        }

        private static string SanitizePlayerTag(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            var cleaned = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
            return cleaned.Length <= 32 ? cleaned : cleaned.Substring(0, 32);
        }

        private static void LoadPlayerTags()
        {
            PlayerTags = new Dictionary<ulong, string>();
            try
            {
                if (!File.Exists(PlayerTagsPath)) return;
                var raw = JsonConvert.DeserializeObject<Dictionary<string, string>>(File.ReadAllText(PlayerTagsPath));
                if (raw == null) return;
                foreach (var entry in raw)
                    if (ulong.TryParse(entry.Key, out var id))
                    {
                        var tag = SanitizePlayerTag(entry.Value);
                        if (id != 0 && tag.Length > 0) PlayerTags[id] = tag;
                    }
                Log.LogInfo("[MaydayHostControl] 已加载玩家标签: " + PlayerTags.Count);
            }
            catch (Exception e) { Log.LogWarning("[MaydayHostControl] 玩家标签加载失败: " + e.Message); }
        }

        private static void SavePlayerTags()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PlayerTagsPath));
                var data = new Dictionary<string, string>();
                foreach (var entry in PlayerTags.OrderBy(x => x.Key)) data[entry.Key.ToString()] = entry.Value;
                File.WriteAllText(PlayerTagsPath, JsonConvert.SerializeObject(data, Formatting.Indented), Encoding.UTF8);
            }
            catch (Exception e) { Log.LogError("[MaydayHostControl] 玩家标签保存失败: " + e.Message); }
        }


        internal static void OnServerStarted()
        {
            Online.Clear();
            ManualJoinAllowed = DefaultRoomJoinable.Value;
            LobbyService = ResolveSteamLobbyService();
            var capacity = PlayerLimit != null ? PlayerLimit.Value : 6;
            ApplyCapacityToNetwork(capacity);
            try
            {
                if (LobbyService != null && LobbyService.InLobby && LobbyService.Lobby.IsValid())
                    Steamworks.SteamMatchmaking.SetLobbyMemberLimit(LobbyService.Lobby, capacity);
            }
            catch (Exception e) { Log?.LogWarning("[MaydayHostControl] failed to apply Steam lobby capacity: " + e.Message); }
        }

        internal static Mayday.Net.SteamLobbyService ResolveSteamLobbyService()
        {
            try
            {
                var manager = Mayday.Net.MaydayNetworkManager.Instance;
                var sessionProperty = AccessTools.Property(typeof(Mayday.Net.MaydayNetworkManager), "Session");
                var session = sessionProperty?.GetValue(manager, null) as Mayday.Net.NetSession;
                var lobbyProperty = AccessTools.Property(typeof(Mayday.Net.NetSession), "SteamLobby");
                return session != null && lobbyProperty != null
                    ? lobbyProperty.GetValue(session, null) as Mayday.Net.SteamLobbyService
                    : null;
            }
            catch (Exception e)
            {
                Log?.LogDebug("[MaydayHostControl] lobby service lookup failed: " + e.Message);
                return null;
            }
        }

        internal static bool ApplyCapacityToNetwork(int capacity)
        {
            capacity = Math.Max(1, Math.Min(250, capacity));
            var manager = NetworkManager.singleton;
            if (manager == null) return false;
            manager.maxConnections = capacity;
            NetworkServer.maxConnections = capacity;
            return true;
        }

        // 容量必须在监听建立之前写进去：Mirror 的 SetupServer 会拿 NetworkManager.maxConnections 调
        // NetworkServer.Listen(maxConns)，再交给 Transport.active.ServerStart(maxConns)，事后再改只剩连接数判断。
        internal static void ApplyCapacityBeforeListen(object instance)
        {
            var capacity = AuthoritativeCapacity;
            if (instance is NetworkManager manager) manager.maxConnections = capacity;
            NetworkServer.maxConnections = capacity;
            LogEvent("capacity-listen", "capacity=" + capacity + " autoCreatePlayer=" + (NetworkManager.singleton != null ? NetworkManager.singleton.autoCreatePlayer.ToString() : "?"));
        }

        internal static void ResetCapacityPatches()
        {
            // 容量补丁不再维护状态位，保留方法供 OnStopServer 调用。
        }

        // Mirror 只在 SetupServer 时读一次 maxConnections 去 Listen，之后改不了监听上限。
        // Steam/Fizzy 和 KCP 的断线重连都由 Steam 会话自己管，重启监听期间已有连接不受影响；
        // 这里失败一律退化成"下次建房生效"，不会把房间弄坏。
        internal static string RestartTransportListening(int capacity)
        {
            try
            {
                if (!NetworkServer.activeHost) return "transport=notHost";
                capacity = Math.Max(1, Math.Min(250, capacity));
                ApplyCapacityToNetwork(capacity);
                var transport = Mirror.Transport.active;
                if (transport == null) return "transport=null";

                // 各传输的 ServerStart 签名不一样（Fizzy 可能是无参/别的类型），
                // 这里放宽：只要能塞进参数就塞，参数是 int/ushort 时传容量，否则按参数默认值走。
                var serverStart = AccessTools.Method(transport.GetType(), "ServerStart");
                if (serverStart == null) return "transport=noServerStart:" + transport.GetType().Name;
                var param = serverStart.GetParameters();
                if (param.Length > 1) return "transport=tooManyParams:" + transport.GetType().Name;

                var connsBefore = NetworkServer.connections != null ? NetworkServer.connections.Count : -1;
                LogEvent("capacity-listen", "ServerStop begin connections=" + connsBefore + " nsActive=" + NetworkServer.active);
                transport.ServerStop();
                var connsAfter = NetworkServer.connections != null ? NetworkServer.connections.Count : -1;
                LogEvent("capacity-listen", "ServerStop done connections=" + connsAfter + " serverStoppedLost=" + (connsBefore - connsAfter));
                object arg = null;
                if (param.Length == 1)
                {
                    var t = param[0].ParameterType;
                    if (t == typeof(int)) arg = capacity;
                    else if (t == typeof(ushort)) arg = (ushort)Math.Min(capacity, 65535);
                    else if (t == typeof(short)) arg = (short)Math.Min(capacity, 32767);
                    else if (t == typeof(long)) arg = (long)capacity;
                    else return "transport=unsupportedParam:" + transport.GetType().Name + "/" + t.Name;
                }
                serverStart.Invoke(transport, param.Length == 0 ? null : new[] { arg });
                LogEvent("capacity-listen", "transport restarted capacity=" + capacity + " transport=" + transport.GetType().Name
                    + " param=" + (param.Length == 0 ? "none" : param[0].ParameterType.Name)
                    + " connectionsNow=" + (NetworkServer.connections != null ? NetworkServer.connections.Count : -1));
                return "transport=restarted(" + capacity + ")";
            }
            catch (Exception e)
            {
                LogEvent("capacity-listen-error", e.GetType().Name + ": " + e.Message);
                return "transport=error(" + e.GetType().Name + ")";
            }
        }

        // 面板保存的“下次开房”默认值：大厅一建立就应用（Steam 允许房主改 lobby type、大厅数据与加入状态）。
        internal static void ApplyRoomDefaults(Mayday.Net.SteamLobbyService service)
        {
            try
            {
                if (service == null || !service.InLobby || !service.Lobby.IsValid()) return;
                if (RoomDefaultsConfigured == null || !RoomDefaultsConfigured.Value) return;
                var lobby = service.Lobby;

                var visibility = DefaultRoomVisibility != null ? DefaultRoomVisibility.Value : null;
                if (!string.IsNullOrEmpty(visibility) && Enum.TryParse<Mayday.LobbyVisibility>(visibility, true, out var parsed))
                {
                    var steamType = parsed == Mayday.LobbyVisibility.Private ? Steamworks.ELobbyType.k_ELobbyTypePrivate
                        : parsed == Mayday.LobbyVisibility.Public ? Steamworks.ELobbyType.k_ELobbyTypePublic
                        : Steamworks.ELobbyType.k_ELobbyTypeFriendsOnly;
                    // 诊断：SetLobbyType 会重建大厅状态，两个客户端在大厅里时调用会导致已连接的
                    // 成员被踢（表现为进大厅后 0.2 秒就掉）。这里记录调用时机、前后类型和返回值。
                    var beforeType = Steamworks.SteamMatchmaking.GetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyVisibility);
                    var beforeMembers = Steamworks.SteamMatchmaking.GetNumLobbyMembers(lobby);
                    var typeOk = Steamworks.SteamMatchmaking.SetLobbyType(lobby, steamType);
                    LogEvent("lobby-set-type", "where=ApplyRoomDefaults requested=" + steamType
                        + " ok=" + typeOk + " membersBefore=" + beforeMembers
                        + " membersAfter=" + Steamworks.SteamMatchmaking.GetNumLobbyMembers(lobby)
                        + " visBefore=" + beforeType + " gameState=" + (NetworkServer.active ? "inGame" : "menu"));
                    Steamworks.SteamMatchmaking.SetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyVisibility,
                        parsed == Mayday.LobbyVisibility.Public ? "public"
                        : parsed == Mayday.LobbyVisibility.Private ? "private" : "friends");
                    AccessTools.Field(typeof(Mayday.Net.SteamLobbyService), "<Visibility>k__BackingField")?.SetValue(service, parsed);
                }

                var name = RoomName != null ? RoomName.Value : null;
                if (!string.IsNullOrWhiteSpace(name) && Steamworks.SteamMatchmaking.SetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyName, name))
                    AccessTools.Field(typeof(Mayday.Net.SteamLobbyService), "<LobbyName>k__BackingField")?.SetValue(service, name);
                else
                {
                    // 模组配置里没名字时，用官方自动生成的名字（"{玩家名} 的航班"）回填，保持模组输入框和大厅一致。
                    try
                    {
                        var generated = service.LobbyName;
                        if (!string.IsNullOrWhiteSpace(generated) && RoomName != null)
                        {
                            RoomName.Value = generated;
                            Settings.Save();
                        }
                    }
                    catch { }
                }

                ManualJoinAllowed = DefaultRoomJoinable == null || DefaultRoomJoinable.Value;
                Steamworks.SteamMatchmaking.SetLobbyJoinable(lobby, ManualJoinAllowed);
                var capacity = AuthoritativeCapacity;
                Steamworks.SteamMatchmaking.SetLobbyMemberLimit(lobby, capacity);
                ApplyCapacityToNetwork(capacity);
                LogEvent("room-defaults-applied", "visibility=" + visibility
                    + " name=" + (string.IsNullOrWhiteSpace(name) ? "<default>" : "set")
                    + " joinable=" + ManualJoinAllowed + " capacity=" + capacity);

                // 建房完成后立刻把搜索匹配标签（game / ver / phase / vis）重写一遍。
                // 官方 OnLobbyCreated 写的 ver 未必和当前 Application.version 一致，
                // 不一致时整个大厅不会出现在别人的搜索列表里。
                SyncRoomLobbyDataFromPlugin(service);
            }
            catch (Exception e) { LogEvent("room-defaults-error", e.Message); }
        }

        // 建房后无条件重推搜索标签：即使没有自定义房间名、也没保存过"下次开房"默认值，也要跑一次。
        internal static void SyncRoomLobbyDataFromPlugin(Mayday.Net.SteamLobbyService service)
        {
            try
            {
                if (service == null || !service.InLobby || !service.Lobby.IsValid()) return;
                var lobby = service.Lobby;

                Steamworks.SteamMatchmaking.SetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyGame, Mayday.Net.SteamLobbyService.GameTag);
                Steamworks.SteamMatchmaking.SetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyVersion, Application.version);
                // host 必须写房主账号 SteamID（原版 OnLobbyCreated 用的是 SteamUser.GetSteamID()），
                // 之前误写成 lobby.m_SteamID（大厅 ID），客户端拿这个值找不到房主，P2P 连接建立不起来。
                Steamworks.SteamMatchmaking.SetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyHost, service.HostId.ToString());

                var phase = Steamworks.SteamMatchmaking.GetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyPhase);
                if (string.IsNullOrEmpty(phase))
                    Steamworks.SteamMatchmaking.SetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyPhase, "pre|");

                var vis = service.Visibility.ToString().ToLowerInvariant();
                vis = vis == "public" ? "public" : vis == "private" ? "private" : "friends";
                Steamworks.SteamMatchmaking.SetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyVisibility, vis);

                var customName = RoomName != null ? SanitizeRoomName(RoomName.Value) : string.Empty;
                if (customName.Length > 0) Steamworks.SteamMatchmaking.SetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyName, customName);

                Steamworks.SteamMatchmaking.SetLobbyJoinable(lobby, ManualJoinAllowed);

                LogEvent("room-lobby-sync", "name=" + (customName.Length > 0 ? "set" : "<default>")
                    + " joinable=" + ManualJoinAllowed
                    + " activeHost=" + NetworkServer.activeHost
                    + " nsActive=" + NetworkServer.active
                    + " game=" + Steamworks.SteamMatchmaking.GetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyGame)
                    + " ver=" + Steamworks.SteamMatchmaking.GetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyVersion)
                    + " host=" + Steamworks.SteamMatchmaking.GetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyHost)
                    + " advertise=" + service.Advertise
                    + " members=" + Steamworks.SteamMatchmaking.GetNumLobbyMembers(lobby)
                    + " limit=" + Steamworks.SteamMatchmaking.GetLobbyMemberLimit(lobby)
                    + " visibility=" + service.Visibility);
            }
            catch (Exception e) { LogEvent("room-lobby-sync-error", e.Message); }
        }

        internal static void OnServerStopped()
        {
            Online.Clear();
            ResetCapacityPatches();
            ManualJoinAllowed = DefaultRoomJoinable.Value;
        }

        private static bool IsUnsafePersistentItemId(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return true;
            var key = id.ToLowerInvariant();
            return UnsafeItemIdParts.Any(x => key.Contains(x));
        }

        private static bool IsSupportedInventoryItemId(string id)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length > 128) return false;
            if (string.Equals(id, "cigarette_pack", StringComparison.OrdinalIgnoreCase)) return true;
            if (IsUnsafePersistentItemId(id)) return false;
            return id.All(c => !char.IsControl(c) && (char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' || c == '/'));
        }

        private static bool IsGrantableItemId(string id)
        {
            if (!IsSupportedInventoryItemId(id)) return false;

            var info = Mayday.ItemCatalog.Get(id);
            if (info == null) return false;
            var category = info.category.ToString();
            return category == "Cabin" || category == "Galley" || category == "Cleaning" || category == "Maintenance" || category == "Misc";
        }

        private static string SanitizeRoomName(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            var cleaned = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
            return cleaned.Length <= 48 ? cleaned : cleaned.Substring(0, 48);
        }

        private static bool IsLocalHostConnection(NetworkConnectionToClient connection)
        {
            var local = Mirror.NetworkServer.localConnection;
            return connection != null && local != null && connection.connectionId == local.connectionId;
        }

        internal static bool IsLocalHostSteamId(ulong steamId)
        {
            return Online.Any(x => x.Value.SteamId == steamId && IsLocalHostConnection(x.Key));
        }

        internal static bool IsManualJoinAllowed => ManualJoinAllowed;
    }

    [HarmonyPatch]
    internal static class PlayerAddedRecoveryPatch
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Mayday.Net.MaydayNetworkManager), "OnServerAddPlayer")]
        private static void Postfix(NetworkConnectionToClient conn)
        {
            try
            {
                var player = conn?.identity != null ? conn.identity.GetComponent<Mayday.PlayerNet>() : null;
                Plugin.LogEvent("player-added", "conn=" + (conn?.connectionId ?? -1) + " steam=" + (player?.SteamId.ToString() ?? "unknown") + " inventoryReady=" + (player?.Inventory != null));
                Plugin.RegisterOnlineConnection(conn);
            }
            catch (Exception e) { Plugin.LogEvent("player-added-error", e.ToString()); }
        }
    }

    [HarmonyPatch]
    internal static class ServerConnectPatch
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Mayday.Net.MaydayNetworkManager), "OnServerConnect")]
        private static void Postfix(NetworkConnectionToClient conn)
        {
            // 必须兜住所有异常：Postfix 抛异常会中断原方法，直接导致连接被丢弃。
            try { Plugin.RegisterOnlineConnection(conn); }
            catch (Exception e) { Plugin.LogEvent("server-connect-error", e.GetType().Name + ": " + e.Message); }
        }
    }

    [HarmonyPatch]
    internal static class DisconnectPatch
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Mayday.Net.MaydayNetworkManager), "OnServerError")]
        private static void OnServerError(Mirror.NetworkConnectionToClient conn, Mirror.TransportError error, string reason)
        {
            Plugin.LogEvent("server-transport-error", "conn=" + (conn != null ? conn.connectionId : -1) + " address=" + (conn != null ? conn.address : "") + " error=" + error + " reason=" + (reason ?? "") + " current=" + (Mirror.NetworkServer.connections?.Count ?? 0) + " limit=" + Mirror.NetworkServer.maxConnections);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Mayday.Net.MaydayNetworkManager), "OnServerDisconnect")]
        private static void Postfix(NetworkConnectionToClient conn)
        {
            Plugin.Online.TryGetValue(conn, out var player);
            Plugin.LogEvent("mirror-disconnect", "conn=" + conn.connectionId + " steam=" + (player?.SteamId.ToString() ?? "unknown") + " name=" + (player?.Name ?? "unknown") + " remaining=" + Mirror.NetworkServer.connections.Count + " mirrorLimit=" + Mirror.NetworkServer.maxConnections);
            Plugin.Online.Remove(conn);
        }
    }

    [HarmonyPatch]
    internal static class ServerStartCapacityPatch
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Mayday.Net.MaydayNetworkManager), "OnStartServer")]
        private static void Postfix() => Plugin.OnServerStarted();
    }

    // 正式版的人数是编译期常量（MaydayNetworkManager.MaxPlayers = 4），只能从运行时入口把容量塞回去：
    // StartHost/StartServer 早于 SetupServer，Listen 决定传输层监听本身，Fizzy 的 ServerStart 是 Steam 传输的兜底。


    // ============================================================
    // 人数上限补丁（按 PlayerAdmin 的写法重写）
    // 数值统一来自 Plugin.MaxPlayersWant（与 AuthoritativeCapacity 同源）。
    // ============================================================

    [HarmonyPatch(typeof(NetworkManager), "StartServer")]
    internal static class PA_StartServerPatch
    {
        [HarmonyPrefix]
        private static void PreStartServer(NetworkManager __instance)
        {
            var want = Plugin.MaxPlayersWant;
            if (__instance != null) __instance.maxConnections = want;
            Plugin.LogEvent("pa-capacity", "StartServer maxConnections=" + (__instance != null ? __instance.maxConnections : -1));
        }
    }

    [HarmonyPatch(typeof(NetworkManager), "StartHost")]
    internal static class PA_StartHostPatch
    {
        [HarmonyPrefix]
        private static void PreStartHost(NetworkManager __instance)
        {
            var want = Plugin.MaxPlayersWant;
            if (__instance != null) __instance.maxConnections = want;
            NetworkServer.maxConnections = want;
            Plugin.LogEvent("pa-capacity", "StartHost maxConnections=" + (__instance != null ? __instance.maxConnections : -1) + " want=" + want);
        }
    }

    [HarmonyPatch(typeof(NetworkServer), "Listen")]
    internal static class PA_ListenPatch
    {
        [HarmonyPrefix]
        private static void PreListen(ref int maxConns) => maxConns = Plugin.MaxPlayersWant;
    }

    // ============================================================
    // 传输层准入补丁（1.1.0 有、重写时遗漏，是「别人进不来」的根因）
    // NextServer / LegacyServer 各自维护独立的 maxConnections 计数器，
    // 改 NetworkManager.maxConnections 不会同步到这里；新连接到达时必须再压一次，
    // 否则传输层会按自己的旧值（原版 4 或 0）直接拒绝并断开。
    // ============================================================

    [HarmonyPatch]
    internal static class SteamNextAdmissionCapacityPatch
    {
        // 不用 HarmonyPrepare：类型找不到时 Harmony 自己会跳过并留下警告，
        // 用 Prepare 反而可能因为时机问题把整个类静默跳过（之前就踩过）。
        // 注意：这个 Prefix 每帧会被调用很多次，**不要**每次都打日志，只在值变化时打。
        [HarmonyPrefix]
        [HarmonyPatch("Mirror.FizzySteam.NextServer", "OnConnectionStatusChanged")]
        private static void Prefix(object __instance)
        {
            try
            {
                if (!NetworkServer.activeHost || __instance == null) return;
                var want = Plugin.MaxPlayersWant;
                var f = AccessTools.Field(__instance.GetType(), "maxConnections");
                if (f == null) return;
                var before = f.GetValue(__instance);
                if (Equals(before, want)) return;
                f.SetValue(__instance, want);
                Plugin.LogEvent("transport-admit", "NextServer maxConnections " + before + " -> " + want
                    + " ns=" + NetworkServer.maxConnections);
            }
            catch (Exception e) { Plugin.LogEvent("transport-admit-error", "Next " + e.GetType().Name + ": " + e.Message); }
        }

        // 真正的连接事件：拿到 Steam 回调就说明对端已经连过来了。
        // OnConnectionStatusChanged 的参数是 SteamNetConnectionStatusChangedCallback_t，
        // 每次状态变化都会走这里，把关键字段全打出来。
        [HarmonyPrefix]
        [HarmonyPatch("Mirror.FizzySteam.NextServer", "OnConnectionStatusChanged")]
        private static void TraceConnection(object __instance, object param)
        {
            try
            {
                if (!NetworkServer.activeHost) return;
                var t = param != null ? param.GetType() : null;
                if (t == null) return;
                object Get(string n)
                {
                    var f = AccessTools.Field(t, n);
                    return f != null ? f.GetValue(param) : null;
                }
                var conn = Get("m_hConn");
                var info = Get("m_info");
                var oldState = Get("m_eOldState");
                var newState = Get("m_eNewState");
                var stateName = "-";
                try
                {
                    if (info != null)
                    {
                        var st = AccessTools.Field(info.GetType(), "m_eState");
                        if (st != null)
                        {
                            var s = st.GetValue(info);
                            try { stateName = Enum.GetName(st.FieldType, s) ?? s.ToString(); } catch { stateName = s.ToString(); }
                        }
                    }
                }
                catch { }
                Plugin.LogEvent("steam-conn", "old=" + oldState + " new=" + newState + " state=" + stateName
                    + " conn=" + (conn != null ? conn.ToString() : "<null>"));
            }
            catch (Exception e) { Plugin.LogEvent("steam-conn-error", e.GetType().Name + ": " + e.Message); }
        }
    }

    [HarmonyPatch]
    internal static class SteamLegacyAdmissionCapacityPatch
    {
        [HarmonyPrefix]
        [HarmonyPatch("Mirror.FizzySteam.LegacyServer", "OnNewConnection")]
        private static void Prefix(object __instance)
        {
            try
            {
                if (!NetworkServer.activeHost || __instance == null) return;
                var f = AccessTools.Field(__instance.GetType(), "maxConnections");
                if (f == null) return;
                var before = f.GetValue(__instance);
                f.SetValue(__instance, Plugin.MaxPlayersWant);
                Plugin.LogEvent("transport-admit", "LegacyServer maxConnections " + before + " -> " + Plugin.MaxPlayersWant);
            }
            catch (Exception e) { Plugin.LogEvent("transport-admit-error", "Legacy " + e.GetType().Name + ": " + e.Message); }
        }
    }

    [HarmonyPatch]
    internal static class IsConnectionAllowedCapacityPatch
    {
        [HarmonyPrefix]
        [HarmonyPatch(typeof(NetworkServer), "IsConnectionAllowed")]
        private static bool Prefix(ref bool __result)
        {
            try
            {
                if (!NetworkServer.activeHost) return true;
                var current = NetworkServer.connections != null ? NetworkServer.connections.Count : 0;
                var limit = Plugin.MaxPlayersWant;
                Plugin.LogEvent("transport-admit", "IsConnectionAllowed current=" + current + " limit=" + limit);
                if (current < limit) return true;
                __result = false;
                return false;
            }
            catch { return true; }
        }
    }

    // FizzySteamworks.ServerStart：按类型名字符串挂，找不到时 Harmony 会记录警告并跳过。
    [HarmonyPatch]
    internal static class PA_FizzyServerStartPatch
    {
        [HarmonyPrefix]
        [HarmonyPatch("Mirror.FizzySteam.FizzySteamworks", "ServerStart")]
        private static void PreTransportStart()
        {
            // 只读不写：容量已经在 StartHost / StartServer / Listen 三个 Prefix 里设好了，
            // 这里再改 NetworkServer.maxConnections 反而可能在传输层初始化前干扰 Mirror。
            var nm = NetworkManager.singleton;
            Plugin.LogEvent("pa-capacity", "FizzyServerStart want=" + Plugin.MaxPlayersWant
                + " nm.max=" + (nm != null ? nm.maxConnections : -1)
                + " ns.max=" + NetworkServer.maxConnections);
        }

        // 诊断：确认 ServerStart 的原版方法体是否真的执行完。
        // 只有前一条没有后一条 = 方法没跑或抛异常；两条都有 = 传输层启动成功，问题在别处。
        [HarmonyPostfix]
        [HarmonyPatch("Mirror.FizzySteam.FizzySteamworks", "ServerStart")]
        private static void PostTransportStart(object __instance)
        {
            try
            {
                var serverField = AccessTools.Field(__instance.GetType(), "server");
                var server = serverField != null ? serverField.GetValue(__instance) : null;
                Plugin.LogEvent("transport-diag", "ServerStart returned server=" + (server != null)
                    + " type=" + (server != null ? server.GetType().Name : "-")
                    + " nsActive=" + NetworkServer.active);
                Plugin.PendingTransportProbe = server;
                Plugin.TransportProbeAt = Time.realtimeSinceStartup + 2f;
                Plugin.TransportProbeDone = false;
            }
            catch (Exception e) { Plugin.LogEvent("transport-diag-error", e.GetType().Name + ": " + e.Message); }
        }
    }

    // 大厅成员上限：和 PlayerAdmin 一样在 OnLobbyCreated 之后写入。
    [HarmonyPatch(typeof(Mayday.Net.SteamLobbyService), "OnLobbyCreated")]
    internal static class PA_LobbyCreatedLimitPatch
    {
        [HarmonyPostfix]
        private static void PostLobbyCreatedLimit(Mayday.Net.SteamLobbyService __instance)
        {
            try
            {
                var want = Plugin.MaxPlayersWant;
                var lobby = __instance != null ? __instance.Lobby : default(Steamworks.CSteamID);
                if (!lobby.IsValid()) return;
                var before = Steamworks.SteamMatchmaking.GetLobbyMemberLimit(lobby);
                Steamworks.SteamMatchmaking.SetLobbyMemberLimit(lobby, want);
                Plugin.LogEvent("pa-capacity", "lobby limit " + before + " -> " + want);
            }
            catch (Exception e) { Plugin.LogEvent("pa-capacity-error", e.GetType().Name + ": " + e.Message); }
        }
    }

    // ============================================================
    // 以下为旧实现，已注释保留（功能由上面的 PA_* 提供）
    // ============================================================
    /*
    [HarmonyPatch]
    internal static class HostStartCapacityPatch
    {
        [HarmonyPrefix]
        [HarmonyPatch(typeof(NetworkManager), nameof(NetworkManager.StartServer))]
        private static void PreStartServer(NetworkManager __instance) => Plugin.ApplyCapacityBeforeListen(__instance);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(NetworkManager), nameof(NetworkManager.StartHost))]
        private static void PreStartHost(NetworkManager __instance) => Plugin.ApplyCapacityBeforeListen(__instance);
    }

    [HarmonyPatch]
    internal static class ListenCapacityPatch
    {
        [HarmonyPrefix]
        [HarmonyPatch(typeof(NetworkServer), nameof(NetworkServer.Listen))]
        private static void PreListen(ref int maxConns) => maxConns = Plugin.AuthoritativeCapacity;
    }

    [HarmonyPatch]
    internal static class SteamTransportCapacityPatch
    {
        [HarmonyPrefix]
        [HarmonyPatch("Mirror.FizzySteam.FizzySteamworks", "ServerStart")]
        private static void PreTransportStart() => Plugin.ApplyCapacityBeforeListen(NetworkManager.singleton);
    }
    */

    [HarmonyPatch]
    internal static class ServerStopRecoveryPatch
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Mayday.Net.MaydayNetworkManager), "OnStopServer")]
        private static void Postfix() => Plugin.OnServerStopped();
    }

    // 注意：已移除 HandshakeVersionPatch。
    // 它原本挂在 "Mayday.Net.NetVersion" 上，但这个类型在当前正式版里不存在，
    // 每次启动都会让 Harmony 抛 "Undefined target method" 并中断 PatchAll，纯属噪音。
    // 而且原版握手串本来就不该被模组改动，删掉最安全。

    [HarmonyPatch]
    internal static class LobbyCreatedDefaultsPatch
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Mayday.Net.SteamLobbyService), "OnLobbyCreated")]
        private static void Postfix(Mayday.Net.SteamLobbyService __instance) => Plugin.ApplyRoomDefaults(__instance);
    }

    [HarmonyPatch]
    internal static class LobbyMemberUpdatePatch
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Mayday.Net.SteamLobbyService), "OnChatUpdate")]
        private static void Postfix(Mayday.Net.SteamLobbyService __instance, object[] __args)
        {
            Plugin.LobbyService = __instance;
            try
            {
                var update = (Steamworks.LobbyChatUpdate_t)__args[0];
                var lobby = __instance.Lobby;
                if (!lobby.IsValid() || lobby.m_SteamID != update.m_ulSteamIDLobby) return;
                Plugin.LogEvent("lobby-member-change", "lobby=" + update.m_ulSteamIDLobby + " changed=" + update.m_ulSteamIDUserChanged + " actor=" + update.m_ulSteamIDMakingChange + " flags=0x" + update.m_rgfChatMemberStateChange.ToString("X") + " members=" + Steamworks.SteamMatchmaking.GetNumLobbyMembers(lobby) + " limit=" + Steamworks.SteamMatchmaking.GetLobbyMemberLimit(lobby) + " visibility=" + __instance.Visibility + " advertise=" + __instance.Advertise);
            }
            catch (Exception e) { Plugin.LogEvent("lobby-member-change-error", e.ToString()); }
        }
    }
}
