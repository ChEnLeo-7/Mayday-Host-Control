using System;
using HarmonyLib;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace MaydayHostControl
{
    // 黑名单 + 举报：拉黑写入游戏目录 blacklist\blacklist.json，
    // 举报按原因提交到 rains3 S3 桶（SigV4 签名走 System.dll 的 HttpWebRequest）。
    internal static class ReportMod
    {
        // 举报原因（与界面按钮一一对应）
        internal static readonly string[] Reasons =
        {
            "外挂", "炸房", "故意释放噪音", "捣乱"
        };

        private const string S3Endpoint = "https://cn-nb1.rains3.com";
        private const string S3Bucket = "blacklist";
        private const string S3Region = "cn-nb1";
        private const string S3BasePath = "Report/reportform";
        // 客户端加密存储（XOR + 翻转 + Base64），提高直接抓包的难度；
        // 注意：客户端密钥理论上仍可被逆向提取，不要当成真正的机密保护。
        private const string AkCipher = "BgwWegAABxx8CGsGBHtzexxid3k=";
        private const string SkCipher = "enwLazM4XVcCXkZXLCkWaDcbXHdmZFh9fHE1HQQiXH94AVp8J3giGg==";
        private static readonly byte[] CipherSalt = { 0x4D, 0x48, 0x43, 0x2D, 0x52, 0x53, 0x33, 0x2D, 0x32, 0x30, 0x32, 0x36 };

        private static string BlacklistPath => Path.Combine(BepInEx.Paths.GameRootPath, "blacklist", "blacklist.json");
        // 在线名单单独落盘，不写进 blacklist.json —— 本地和在线物理分开，判定时取并集。
        private static string OnlineListPath => Path.Combine(BepInEx.Paths.GameRootPath, "blacklist", "online-blacklist.json");
        private static string ReportDir => Path.Combine(BepInEx.Paths.GameRootPath, "blacklist", "report");

        internal sealed class BlacklistEntry
        {
            public string SteamId;
            public string Name;
            public string Reason;
            public string Time;
            // 该条目是否同时存在于在线名单（S3 上的 OnlineBlacklist.json）。
            // 自己举报并成功上传的条目也置 true —— 它已经进了服务器，属于"本地&在线"。
            public bool InOnline;
            // 仅用于界面快照：true 表示这条只存在于在线名单（本地 blacklist.json 里没有）。
            public bool InOnlineOnly;
        }

        private static List<BlacklistEntry> Blacklist = new List<BlacklistEntry>();
        // 在线名单：从 S3 拉下来的条目只落在这个列表 / online-blacklist.json，绝不写进 blacklist.json。
        private static List<BlacklistEntry> OnlineList = new List<BlacklistEntry>();
        private static bool OnlineListLoaded;
        private static bool BlacklistLoaded;
        private static int NextReportIndex = -1;


        // 在线黑名单：黑名单桶里的 OnlineBlacklist/OnlineBlacklist.json，启动时拉一次并合并进本地。
        // 在线黑名单对象键。历史上出现过多种写法，按顺序探测，取第一个能读到的。
        private static readonly string[] OnlineBlacklistKeys =
        {
            "Report/Onlineblacklist/OnlineBlacklist.json",
            "Report/OnlineBlacklist/OnlineBlacklist.json",
            "OnlineBlacklist/OnlineBlacklist.json"
        };
        private static string OnlineBlacklistActiveKey = OnlineBlacklistKeys[0];
        // 合并标记：记录上次已经合并过的文件内容指纹，避免每次启动重复写盘。
        private static string OnlineBlacklistCachePath =>
            Path.Combine(BepInEx.Paths.GameRootPath, "blacklist", "online-blacklist.cache");
        // 下一次允许同步的时刻（Time.unscaledTime 秒）。之前用 int 存绝对秒数并与
        // realtimeSinceStartup 比较，跨场景/精度截断会让节流失效，改成 float 单调时间。
        private static float NextOnlineSyncTime = -1f;
        internal static int OnlineMergeCount;
        // 黑名单版本号：只要内容变了就 +1，界面据此决定要不要重建列表。
        internal static int BlacklistRevision;
        // 同步状态（界面用）：最后一次拉取结果、是否正在拉。
        internal static string OnlineSyncStatus = "尚未同步";
        internal static bool OnlineSyncBusy;
        internal static int OnlineSyncIntervalSeconds = 60;

        // ---------- 在线黑名单 ----------

        // 后台线程拉取，避免卡住主线程。
        internal static void SyncOnlineBlacklistAsync()
        {
            if (OnlineSyncBusy) return;
            OnlineSyncBusy = true;
            OnlineSyncStatus = "同步中…";
            var thread = new Thread(() =>
            {
                try { SyncOnlineBlacklist(); }
                catch (Exception e)
                {
                    OnlineSyncBusy = false;
                    OnlineSyncStatus = "同步失败";
                    Plugin.LogEvent("online-blacklist-error", e.GetType().Name + ": " + e.Message);
                }
                finally { OnlineSyncBusy = false; }
            });
            thread.IsBackground = true;
            thread.Start();
        }

        // 进游戏立刻拉一次，之后每 60 秒拉一次；上游有新增会马上合并并提示。
        internal static void TickOnlineBlacklist()
        {
            var now = Time.unscaledTime;
            DrainPendingOnlineBody();
            if (NextOnlineSyncTime >= 0f && now < NextOnlineSyncTime) return;
            NextOnlineSyncTime = now + Mathf.Max(10f, OnlineSyncIntervalSeconds);
            Plugin.LogEvent("online-tick", "at=" + now.ToString("F1") + " next=" + NextOnlineSyncTime.ToString("F1"));
            SyncOnlineBlacklistAsync();
        }

        // 界面上的「立即同步」按钮。
        internal static void ForceOnlineSync()
        {
            NextOnlineSyncTime = Time.unscaledTime + Mathf.Max(10f, OnlineSyncIntervalSeconds);
            SyncOnlineBlacklistAsync();
        }

        internal static void SyncOnlineBlacklist()
        {
            // 只在后台线程做网络；合并/写文件/通知一律交回主线程，避免和界面抢数据。
            try
            {
                string body = null;
                var httpCode = 0;
                foreach (var key in OnlineBlacklistKeys)
                {
                    body = S3Get(key, out httpCode);
                    if (!string.IsNullOrEmpty(body))
                    {
                        OnlineBlacklistActiveKey = key;
                        Plugin.LogEvent("online-blacklist-source", "key=" + key);
                        break;
                    }
                }
                PendingOnlineHttp = httpCode;
                PendingOnlineBody = body;
            }
            catch (Exception e)
            {
                PendingOnlineHttp = -1;
                PendingOnlineBody = null;
                Plugin.LogEvent("online-blacklist-error", e.GetType().Name + ": " + e.Message);
            }
            finally { PendingOnlineReady = true; }
        }

        private static void DrainPendingOnlineBody()
        {
            if (!PendingOnlineReady) return;
            PendingOnlineReady = false;
            var body = PendingOnlineBody;
            PendingOnlineBody = null;
            var httpCode = PendingOnlineHttp;

            try
            {
                if (string.IsNullOrEmpty(body))
                {
                    OnlineSyncStatus = httpCode == 404 ? "上游文件不存在(404)" : (httpCode > 0 ? ("同步失败 HTTP " + httpCode) : "同步失败(无响应)");
                    Plugin.LogEvent("online-blacklist", "empty http=" + httpCode);
                    return;
                }
                var fingerprint = Sha256Hex(Encoding.UTF8.GetBytes(body));
                var cache = string.Empty;
                try { if (File.Exists(OnlineBlacklistCachePath)) cache = File.ReadAllText(OnlineBlacklistCachePath, Encoding.UTF8).Trim(); } catch { }

                var added = MergeOnlineBlacklist(body);
                added += ApplyPendingOnlineMarks();
                if (added > 0 || cache != fingerprint)
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(OnlineBlacklistCachePath));
                        File.WriteAllText(OnlineBlacklistCachePath, fingerprint, new UTF8Encoding(false));
                    }
                    catch { }
                }
                OnlineMergeCount += added;
                OnlineSyncStatus = added > 0 ? ("新增 " + added + " 条") : "无新增";
                Plugin.LogEvent("online-blacklist", "merged=" + added + " total=" + BlacklistCount + " changed=" + (cache != fingerprint));
                if (added > 0)
                {
                    try
                    {
                        Mayday.Notify.Local("在线黑名单已同步：新增 " + added + " 条",
                            Mayday.NotifyKind.Info, new object[0]);
                    }
                    catch { }
                }
            }
            catch (Exception e)
            {
                OnlineSyncStatus = "同步失败";
                Plugin.LogEvent("online-blacklist-error", e.GetType().Name + ": " + e.Message);
            }
        }

        private static volatile string PendingOnlineBody;
        private static volatile bool PendingOnlineReady;
        private static int PendingOnlineHttp;

        // 在线格式：{"1":{"steamid":"765...","被举报原因":"外挂、炸房"}, ...}
        // ---------- 「自己举报」条目的在线标记 ----------
        // 举报是后台线程上传的，不能直接改主线程的 Blacklist；先入队，同步/每帧在主线程落地。
        private static readonly List<string> PendingOnlineMarks = new List<string>();
        private static readonly object PendingOnlineMarksLock = new object();

        internal static void MarkOnline(ulong steamId)
        {
            if (steamId == 0) return;
            lock (PendingOnlineMarksLock) PendingOnlineMarks.Add(steamId.ToString());
        }

        private static int ApplyPendingOnlineMarks()
        {
            List<string> ids;
            lock (PendingOnlineMarksLock)
            {
                if (PendingOnlineMarks.Count == 0) return 0;
                ids = new List<string>(PendingOnlineMarks);
                PendingOnlineMarks.Clear();
            }
            LoadBlacklist();
            var changed = 0;
            foreach (var id in ids)
            {
                if (IsDismissed(id)) continue;
                var entry = Blacklist.FirstOrDefault(x => x.SteamId == id);
                if (entry == null || entry.InOnline) continue;
                entry.InOnline = true;
                changed++;
            }
            if (changed > 0) SaveBlacklist();
            if (changed > 0) Plugin.LogEvent("blacklist-mark-online", "marked=" + changed);
            return changed;
        }

        private static int MergeOnlineBlacklist(string body)
        {
            JObject root;
            try { root = JObject.Parse(body); }
            catch (Exception e)
            {
                Plugin.LogEvent("online-blacklist-parse-error", e.Message);
                return 0;
            }
            LoadBlacklist();
            LoadOnlineList();
            var previous = new HashSet<string>(OnlineList.Select(x => x.SteamId));
            var next = new List<BlacklistEntry>();
            foreach (var pair in root.Properties())
            {
                var item = pair.Value as JObject;
                if (item == null) continue;
                var steamText = (string)item["steamid"] ?? (string)item["SteamId"] ?? (string)item["steamId"];
                if (string.IsNullOrWhiteSpace(steamText)) continue;
                ulong steamId;
                if (!ulong.TryParse(steamText.Trim(), out steamId) || steamId == 0) continue;
                var id = steamId.ToString();
                if (IsDismissed(id)) continue;
                if (next.Any(x => x.SteamId == id)) continue;
                var reason = (string)item["被举报原因"] ?? (string)item["reason"] ?? string.Empty;
                var name = (string)item["昵称"] ?? (string)item["name"] ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name)) name = ResolvePlayerName(steamId, id);
                next.Add(new BlacklistEntry
                {
                    SteamId = id,
                    Name = name ?? string.Empty,
                    Reason = reason,
                    Time = DateTime.UtcNow.ToString("O"),
                    InOnline = true
                });
            }
            OnlineList = next;
            SaveOnlineList();
            // 把旧版本合并进 blacklist.json 的在线条目挪出去。
            MigrateOnlineEntriesOutOfLocal();
            var added = 0;
            foreach (var e in OnlineList)
                if (!previous.Contains(e.SteamId)) added++;
            return added;
        }

        // 上游 json 常常只给 steamid 和原因，没有昵称。依次尝试：
        // 本地黑名单里同 ID 的记录 → 房间内在线玩家 → Steam 好友/公开资料名。
        private static string ResolvePlayerName(ulong steamId, string id)
        {
            var local = Blacklist.FirstOrDefault(x => x.SteamId == id);
            if (local != null && !string.IsNullOrWhiteSpace(local.Name)) return local.Name;
            try
            {
                var all = Mayday.PlayerNet.All;
                if (all != null)
                {
                    for (var i = 0; i < all.Count; i++)
                    {
                        var net = all[i];
                        if (net == null || net.NetworkSteamId != steamId) continue;
                        if (!string.IsNullOrWhiteSpace(net.DisplayName)) return net.DisplayName;
                    }
                }
            }
            catch { }
            try
            {
                var persona = Steamworks.SteamFriends.GetFriendPersonaName(new Steamworks.CSteamID(steamId));
                if (!string.IsNullOrWhiteSpace(persona)) return persona;
            }
            catch { }
            return string.Empty;
        }

        // ---------- 加解密 ----------

        private static string DecodeSecret(string cipher)
        {
            if (string.IsNullOrEmpty(cipher)) return string.Empty;
            var raw = Convert.FromBase64String(cipher);
            var bytes = new byte[raw.Length];
            for (var i = 0; i < raw.Length; i++)
                bytes[i] = (byte)(raw[i] ^ CipherSalt[i % CipherSalt.Length]);
            Array.Reverse(bytes);
            return Encoding.UTF8.GetString(bytes);
        }

        // 生成密文用：把明文转成 AkCipher/SkCipher 常量（只在开发期手动调用）
        internal static string EncodeSecret(string plain)
        {
            var bytes = Encoding.UTF8.GetBytes(plain ?? string.Empty);
            Array.Reverse(bytes);
            for (var i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)(bytes[i] ^ CipherSalt[i % CipherSalt.Length]);
            return Convert.ToBase64String(bytes);
        }

        // ---------- 黑名单 ----------

        internal static void LoadBlacklist()
        {
            if (BlacklistLoaded) return;
            BlacklistLoaded = true;
            try
            {
                var path = BlacklistPath;
                if (!File.Exists(path)) return;
                var list = JsonConvert.DeserializeObject<List<BlacklistEntry>>(File.ReadAllText(path, Encoding.UTF8));
                if (list != null) Blacklist = list.Where(x => x != null && !string.IsNullOrEmpty(x.SteamId)).ToList();
                BlacklistRevision++;
                Plugin.LogEvent("blacklist", "loaded=" + Blacklist.Count);
            }
            catch (Exception e) { Plugin.LogEvent("blacklist-load-error", e.Message); }
        }

        private static void SaveBlacklist()
        {
            try
            {
                var dir = Path.GetDirectoryName(BlacklistPath);
                Directory.CreateDirectory(dir);
                var json = JsonConvert.SerializeObject(Blacklist, Formatting.Indented);
                File.WriteAllText(BlacklistPath, json, new UTF8Encoding(false));
                BlacklistRevision++;
            }
            catch (Exception e) { Plugin.LogEvent("blacklist-save-error", e.Message); }
        }

        internal static void LoadOnlineList()
        {
            if (OnlineListLoaded) return;
            OnlineListLoaded = true;
            try
            {
                if (!File.Exists(OnlineListPath)) return;
                var list = JsonConvert.DeserializeObject<List<BlacklistEntry>>(File.ReadAllText(OnlineListPath, Encoding.UTF8));
                if (list != null) OnlineList = list.Where(x => x != null && !string.IsNullOrEmpty(x.SteamId)).ToList();
                foreach (var e in OnlineList) e.InOnline = true;
                BlacklistRevision++;
                Plugin.LogEvent("online-blacklist-local", "loaded=" + OnlineList.Count);
                MigrateOnlineEntriesOutOfLocal();
            }
            catch (Exception e) { Plugin.LogEvent("online-blacklist-local-error", e.Message); }
        }

        // 旧版本把在线条目合并进了 blacklist.json。这里把它们挪出去：
        // 只要本地某条同时出现在在线名单里，就从本地文件删除（在线文件里已经有一份）。
        private static void MigrateOnlineEntriesOutOfLocal()
        {
            LoadBlacklist();
            if (OnlineList.Count == 0 || Blacklist.Count == 0) return;
            var ids = new HashSet<string>(OnlineList.Select(x => x.SteamId));
            var removed = Blacklist.RemoveAll(x => x != null && x.InOnline && ids.Contains(x.SteamId));
            if (removed <= 0) return;
            SaveBlacklist();
            Plugin.LogEvent("online-blacklist-migrate", "moved=" + removed);
        }

        private static void SaveOnlineList()
        {
            try
            {
                var dir = Path.GetDirectoryName(OnlineListPath);
                Directory.CreateDirectory(dir);
                File.WriteAllText(OnlineListPath, JsonConvert.SerializeObject(OnlineList, Formatting.Indented),
                    new UTF8Encoding(false));
                BlacklistRevision++;
            }
            catch (Exception e) { Plugin.LogEvent("online-blacklist-local-save-error", e.Message); }
        }

        internal static bool IsBlacklisted(ulong steamId)
        {
            LoadBlacklist();
            LoadOnlineList();
            var id = steamId.ToString();
            return Blacklist.Any(x => x.SteamId == id) || OnlineList.Any(x => x.SteamId == id);
        }

        internal static void AddBlacklist(ulong steamId, string name, string reason)
        {
            LoadBlacklist();
            var id = steamId.ToString();
            Undismiss(id);
            Blacklist.RemoveAll(x => x.SteamId == id);
            Blacklist.Add(new BlacklistEntry
            {
                SteamId = id,
                Name = name ?? string.Empty,
                Reason = reason ?? string.Empty,
                Time = DateTime.UtcNow.ToString("O")
            });
            SaveBlacklist();
            Plugin.LogEvent("blacklist-add", "steam=" + id + " reason=" + reason);
        }

        internal static int BlacklistCount
        {
            get { LoadBlacklist(); LoadOnlineList(); return Blacklist.Count + OnlineList.Count; }
        }

        // 界面用：拿一份快照，避免界面遍历时被后台线程改动。
        // 本地条目在前、在线条目在后（同一 SteamID 只出现一次，标「本地&在线」）。
        internal static List<BlacklistEntry> SnapshotBlacklist()
        {
            LoadBlacklist();
            LoadOnlineList();
            var list = new List<BlacklistEntry>(Blacklist.Count + OnlineList.Count);
            var seen = new HashSet<string>();
            for (var i = 0; i < Blacklist.Count; i++)
            {
                var e = Blacklist[i];
                if (e == null || string.IsNullOrEmpty(e.SteamId)) continue;
                var online = OnlineList.Any(x => x != null && x.SteamId == e.SteamId);
                var name = e.Name;
                if (string.IsNullOrEmpty(name) && online)
                {
                    var o = OnlineList.FirstOrDefault(x => x != null && x.SteamId == e.SteamId);
                    if (o != null) name = o.Name;
                }
                seen.Add(e.SteamId);
                list.Add(new BlacklistEntry
                {
                    SteamId = e.SteamId, Name = name ?? string.Empty, Reason = e.Reason,
                    Time = e.Time, InOnline = e.InOnline || online, InOnlineOnly = false
                });
            }
            for (var i = 0; i < OnlineList.Count; i++)
            {
                var e = OnlineList[i];
                if (e == null || string.IsNullOrEmpty(e.SteamId)) continue;
                if (!seen.Add(e.SteamId)) continue;
                list.Add(new BlacklistEntry
                {
                    SteamId = e.SteamId, Name = e.Name ?? string.Empty, Reason = e.Reason,
                    Time = e.Time, InOnline = true, InOnlineOnly = true
                });
            }
            list.Sort((a, b) => string.CompareOrdinal(b.Time ?? string.Empty, a.Time ?? string.Empty));
            return list;
        }

        internal static bool RemoveBlacklist(string steamId)
        {
            LoadBlacklist();
            LoadOnlineList();
            if (string.IsNullOrEmpty(steamId)) return false;
            // 本地和在线都清掉：用户在界面上点「移除」就是要这个 ID 彻底消失。
            Dismiss(steamId);
            var removed = Blacklist.RemoveAll(x => x != null && x.SteamId == steamId);
            var removedOnline = OnlineList.RemoveAll(x => x != null && x.SteamId == steamId);
            if (removed > 0) SaveBlacklist();
            if (removedOnline > 0) SaveOnlineList();
            if (removed <= 0 && removedOnline <= 0) return false;
            Plugin.LogEvent("blacklist-remove", "steam=" + steamId + " local=" + removed + " online=" + removedOnline);
            return true;
        }

        // ---------- 手动解除的抑制名单 ----------
        // 用户手动「解除」过的 SteamID：在线同步/游戏屏蔽同步都不会再把它加回来。
        // 在线名单是服务器下发的，但房主有权在自己的机器上把它拿掉。
        private static readonly HashSet<string> DismissedIds = new HashSet<string>();
        private static bool DismissedLoaded;
        private static string DismissedPath => Path.Combine(BepInEx.Paths.GameRootPath, "blacklist", "online-dismissed.json");

        private static void LoadDismissed()
        {
            if (DismissedLoaded) return;
            DismissedLoaded = true;
            try
            {
                if (!File.Exists(DismissedPath)) return;
                var list = JsonConvert.DeserializeObject<List<string>>(File.ReadAllText(DismissedPath, Encoding.UTF8));
                if (list == null) return;
                foreach (var id in list)
                    if (!string.IsNullOrEmpty(id)) DismissedIds.Add(id);
            }
            catch (Exception e) { Plugin.LogEvent("blacklist-dismissed-error", e.Message); }
        }

        private static void SaveDismissed()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(DismissedPath));
                File.WriteAllText(DismissedPath, JsonConvert.SerializeObject(DismissedIds.ToList(), Formatting.Indented),
                    new UTF8Encoding(false));
            }
            catch (Exception e) { Plugin.LogEvent("blacklist-dismissed-save-error", e.Message); }
        }

        private static void Dismiss(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return;
            LoadDismissed();
            if (!DismissedIds.Add(steamId)) return;
            SaveDismissed();
            Plugin.LogEvent("blacklist-dismiss", "steam=" + steamId);
        }

        private static bool IsDismissed(string steamId)
        {
            LoadDismissed();
            return !string.IsNullOrEmpty(steamId) && DismissedIds.Contains(steamId);
        }

        private static void Undismiss(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return;
            LoadDismissed();
            if (!DismissedIds.Remove(steamId)) return;
            SaveDismissed();
        }

        // 手工添加：SteamId 必须是 17 位数字。
        internal static bool AddBlacklistByText(string steamIdText, string name, string reason, out string error)
        {
            error = null;
            ulong steamId;
            if (!ulong.TryParse((steamIdText ?? string.Empty).Trim(), out steamId) || steamId == 0)
            {
                error = "SteamID 无效";
                return false;
            }
            AddBlacklist(steamId, string.IsNullOrWhiteSpace(name) ? "手工添加" : name.Trim(),
                string.IsNullOrWhiteSpace(reason) ? "手工添加" : reason.Trim());
            return true;
        }

        // ---------- 同步游戏原生屏蔽名单 ----------

        // 游戏自带的"屏蔽"名单（CrewModeration）与模组黑名单是两套数据。
        // 这里把原生名单里、模组还没有的条目补进来，保证两边一致。
        // 用 CrewModeration.Version 做变化检测，避免每帧遍历。
        private static int SyncedModerationVersion = -2147483648;

        internal static void SyncNativeBlacklist()
        {
            try
            {
                LoadBlacklist();
                var version = Mayday.CrewModeration.Version;
                if (version == SyncedModerationVersion) return;
                SyncedModerationVersion = version;

                var count = Mayday.CrewModeration.BannedCount;
                if (count <= 0) return;

                var added = 0;
                for (var i = 0; i < count; i++)
                {
                    ulong steamId;
                    string name;
                    if (!Mayday.CrewModeration.BannedAt(i, out steamId, out name)) continue;
                    if (steamId == 0) continue;
                    var id = steamId.ToString();
                    if (IsDismissed(id)) continue;
                    if (Blacklist.Any(x => x.SteamId == id)) continue;
                    Blacklist.Add(new BlacklistEntry
                    {
                        SteamId = id,
                        Name = name ?? string.Empty,
                        Reason = "游戏屏蔽",
                        Time = DateTime.UtcNow.ToString("O")
                    });
                    added++;
                }
                if (added > 0)
                {
                    SaveBlacklist();
                    Plugin.LogEvent("blacklist-native-sync", "added=" + added + " native=" + count + " total=" + Blacklist.Count);
                }
            }
            catch (Exception e) { Plugin.LogEvent("blacklist-native-sync-error", e.GetType().Name + ": " + e.Message); }
        }

        // ---------- IP（举报人出口 IP：优先公共 IP，失败回退 UDP 内网 IP） ----------

        // k780 公共 IP 查询接口（会话内只查一次，取到 result.ip）。
        private const string PublicIpUrl =
            "https://sapi.k780.com/?app=ip.local&appkey=10003&sign=b59bc3ef6191eb9f747dd4e83c99f2a4&format=json";

        // 会话缓存：一个会话最多发起一次请求（成功失败都算用过），取到就不再请求。
        private static volatile string PublicIp;
        private static volatile bool PublicIpDone;
        private static bool PublicIpStarted;
        private static readonly object PublicIpLock = new object();
        // UDP 回退值（内网 IP），公共 IP 拿不到时用。
        private static string LocalIp = string.Empty;

        // 预热：打开举报窗口时后台起一次公共 IP 查询（不阻塞 UI，用户选原因前通常已取到）。
        internal static void BeginPublicIpFetch()
        {
            lock (PublicIpLock)
            {
                if (PublicIpStarted) return;
                PublicIpStarted = true;
            }
            try
            {
                var thread = new Thread(FetchPublicIp) { IsBackground = true };
                thread.Start();
            }
            catch (Exception e)
            {
                PublicIpDone = true;
                Plugin.LogEvent("report-ip-error", e.GetType().Name + ": " + e.Message);
            }
        }

        // 后台线程：请求公共 IP 并缓存；失败只记日志，ReporterIpBlocking 会回退 UDP。
        private static void FetchPublicIp()
        {
            try
            {
                string body;
                int code;
                // 5 秒超时。裁剪版 Mono 的 HttpWebRequest 走不了 HTTPS（见下方 curl 说明），沿用系统 curl。
                if (HttpGetText(PublicIpUrl, out body, out code, 5, 5) && !string.IsNullOrEmpty(body))
                {
                    var ip = (JObject.Parse(body)["result"] as JObject)?["ip"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(ip))
                    {
                        PublicIp = ip.Trim();
                        Plugin.LogEvent("report-ip", "public=" + PublicIp);
                        return;
                    }
                    Plugin.LogEvent("report-ip-fallback", "http=" + code + " cause=empty");
                }
                else Plugin.LogEvent("report-ip-fallback", "http=" + code + " cause=request");
            }
            catch (Exception e)
            {
                Plugin.LogEvent("report-ip-error", e.GetType().Name + ": " + e.Message);
            }
            finally { PublicIpDone = true; }
        }

        // 上传线程用（不要在 UI 线程调）：等公共 IP 最多约 6 秒，拿不到就回退 UDP 内网 IP。
        // internal：PlayerRegistry 首次注册也复用这条取 IP 的链路，不另实现一遍。
        internal static string ReporterIpBlocking()
        {
            BeginPublicIpFetch();
            // 轮询等待而不是 WaitHandle：裁剪版 Mono 下少依赖一个成员就少一个坑。
            for (var i = 0; i < 60 && !PublicIpDone; i++) Thread.Sleep(100);
            if (!string.IsNullOrEmpty(PublicIp)) return PublicIp;
            Plugin.LogEvent("report-ip-fallback", "source=udp");
            return LocalUdpIp();
        }

        // 取本机出口 IP：连一个 UDP 目标，不真正发包（得到的是内网 IP，仅作回退）。
        private static string LocalUdpIp()
        {
            if (!string.IsNullOrEmpty(LocalIp)) return LocalIp;
            try
            {
                using (var socket = new System.Net.Sockets.Socket(
                    System.Net.Sockets.AddressFamily.InterNetwork,
                    System.Net.Sockets.SocketType.Dgram,
                    System.Net.Sockets.ProtocolType.Udp))
                {
                    socket.Connect(IPAddress.Parse("8.8.8.8"), 65530);
                    var ep = socket.LocalEndPoint as IPEndPoint;
                    if (ep != null) LocalIp = ep.Address.ToString();
                }
            }
            catch { }
            if (string.IsNullOrEmpty(LocalIp)) LocalIp = "unknown";
            return LocalIp;
        }

        // ---------- 举报 ----------

        // 提交一份举报：先做去重/冷却判定，通过后才组装 JSON 并启动后台上传。
        // 返回 null = 已接受；否则返回拒绝提示的 locale key（英文原文，交由界面翻译显示），
        // 此时不写本地留档、不启动上传线程 —— 一份举报最多上传一次。
        internal static string SubmitReport(ulong targetSteamId, string targetName, string reason,
            string reporterName, ulong reporterSteamId)
        {
            // 1) 去重 + 60 分钟冷却：见 ReportDedup（blacklist\report-submitted.json）。
            var reject = ReportDedup.TryRecord(reporterSteamId, targetSteamId, reason);
            if (reject != null)
            {
                Plugin.LogEvent("report-rejected", "key=" + reject + " target=" + targetSteamId
                    + " reporter=" + reporterSteamId + " reason=" + reason);
                return reject;
            }

            // 2) 组装 JSON 要等公共 IP（后台最长约 6 秒），全部放后台线程，绝不卡 UI。
            var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            var thread = new Thread(() => BuildAndUploadReport(targetSteamId, targetName, reason,
                reporterName, reporterSteamId, stamp)) { IsBackground = true };
            thread.Start();
            return null;
        }

        // 后台线程：解析举报人 IP → 组装 JSON → 本地留档 → 上传 S3。
        private static void BuildAndUploadReport(ulong targetSteamId, string targetName, string reason,
            string reporterName, ulong reporterSteamId, string stamp)
        {
            try
            {
                var report = new JObject
                {
                    ["举报原因"] = reason,
                    ["被举报人"] = new JObject
                    {
                        ["昵称"] = targetName ?? string.Empty,
                        ["steamid"] = targetSteamId.ToString(),
                        ["ip"] = ""
                    },
                    ["举报人"] = new JObject
                    {
                        ["昵称"] = reporterName ?? string.Empty,
                        ["steamid"] = reporterSteamId.ToString(),
                        ["ip"] = ReporterIpBlocking()
                    },
                    ["模组版本"] = Plugin.Version,
                    ["时间"] = DateTime.UtcNow.ToString("O")
                };
                var body = report.ToString(Formatting.Indented);
                var target = targetSteamId.ToString();

                // 本地留档，便于排查/补传。
                try
                {
                    Directory.CreateDirectory(ReportDir);
                    var local = Path.Combine(ReportDir, target + "-" + stamp + ".json");
                    File.WriteAllText(local, body, new UTF8Encoding(false));
                }
                catch (Exception e) { Plugin.LogEvent("report-local-error", e.Message); }

                UploadReport(target, body, stamp);
            }
            catch (Exception e)
            {
                Plugin.LogEvent("report-submit-error", e.GetType().Name + ": " + e.Message);
            }
        }

        private static void UploadReport(string targetSteamId, string body, string stamp)
        {
            try
            {
                var key = NextReportKey(targetSteamId);
                var ok = S3Put(key, body);
                Plugin.LogEvent("report-upload", "key=" + key + " ok=" + ok + " target=" + targetSteamId);
                if (ok)
                {
                    ulong reportedId;
                    if (ulong.TryParse(targetSteamId, out reportedId) && reportedId != 0)
                        MarkOnline(reportedId);
                    // 上传成功：删掉本地留档。
                    try
                    {
                        var local = Path.Combine(ReportDir, targetSteamId + "-" + stamp + ".json");
                        if (File.Exists(local)) File.Delete(local);
                    }
                    catch { }
                }
                try
                {
                    Mayday.Notify.Local(ok ? "举报已提交" : "举报已保存到本地（稍后自动补传）",
                        ok ? Mayday.NotifyKind.Good : Mayday.NotifyKind.Warning, new object[0]);
                }
                catch { }
            }
            catch (Exception e)
            {
                Plugin.LogEvent("report-upload-error", e.GetType().Name + ": " + e.Message);
            }
        }

        // 补传：扫描 blacklist\report 下所有未上传的举报文件，逐个尝试上传。
        // 每次上传后用 HEAD 校验对象是否真的存在：
        //   存在 -> 删除本地文件；不存在 -> 保留，下一轮继续重试。
        private static float NextRetryAt;
        private static bool Retrying;

        internal static void TickPendingReports()
        {
            if (Retrying) return;
            if (UnityEngine.Time.unscaledTime < NextRetryAt) return;
            NextRetryAt = UnityEngine.Time.unscaledTime + 30f;   // 每 30 秒重试一轮
            string[] files;
            try
            {
                if (!Directory.Exists(ReportDir)) return;
                files = Directory.GetFiles(ReportDir, "*.json");
            }
            catch { return; }
            if (files == null || files.Length == 0) return;

            Retrying = true;
            var thread = new Thread(() => RetryPendingReports(files)) { IsBackground = true };
            thread.Start();
        }

        private static void RetryPendingReports(string[] files)
        {
            try
            {
                var sent = 0;
                foreach (var file in files)
                {
                    try
                    {
                        var body = File.ReadAllText(file, new UTF8Encoding(false));
                        var name = Path.GetFileNameWithoutExtension(file);
                        var dash = name.IndexOf('-');
                        var target = dash > 0 ? name.Substring(0, dash) : "unknown";
                        var key = NextReportKey(target);
                        if (!S3Put(key, body)) continue;
                        ulong retryId;
                        if (ulong.TryParse(target, out retryId) && retryId != 0) MarkOnline(retryId);
                        try { File.Delete(file); } catch { }
                        sent++;
                        Plugin.LogEvent("report-retry", "key=" + key + " file=" + Path.GetFileName(file));
                    }
                    catch (Exception e) { Plugin.LogEvent("report-retry-error", Path.GetFileName(file) + " " + e.Message); }
                }
                if (sent > 0) Plugin.LogEvent("report-retry-summary", "sent=" + sent + " remaining=" + (files.Length - sent));
            }
            catch (Exception e) { Plugin.LogEvent("report-retry-error", e.GetType().Name + ": " + e.Message); }
            finally { Retrying = false; }
        }

        // 文件名按 1、2、3 递增；先探已存在的最大序号。
        private static string NextReportKey(string targetSteamId)
        {
            lock (Blacklist)
            {
                if (NextReportIndex < 0)
                {
                    var max = 0;
                    for (var i = 1; i <= 2000; i++)
                    {
                        if (S3Exists(S3BasePath + "/" + i + ".json")) max = i;
                        else if (i > max + 20) break;
                    }
                    NextReportIndex = max + 1;
                }
                var key = S3BasePath + "/" + NextReportIndex + ".json";
                NextReportIndex++;
                return key;
            }
        }

        // ---------- S3 SigV4 ----------

        private static string AmzDate(DateTime utc) => utc.ToString("yyyyMMddTHHmmssZ");
        private static string DateStamp(DateTime utc) => utc.ToString("yyyyMMdd");

        private static byte[] HmacSha256(byte[] key, string data)
        {
            using (var h = new HMACSHA256(key)) return h.ComputeHash(Encoding.UTF8.GetBytes(data));
        }

        private static string Sha256Hex(byte[] data)
        {
            using (var h = SHA256.Create())
            {
                var hash = h.ComputeHash(data);
                var sb = new StringBuilder(hash.Length * 2);
                foreach (var b in hash) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        // ---------- S3 传输：直接调用系统 curl.exe ----------
        // 游戏自带的 Mono 是裁剪版（缺 MonoSslStream），HttpWebRequest 走不了 HTTPS；
        // 而手写 SigV4 在雨云 S3 上反复 SignatureDoesNotMatch。
        // Windows 10/11 自带 curl.exe，且它的 --aws-sigv4 是 AWS 官方算法实现，实测稳定可用。
        private static string CurlPath
        {
            get
            {
                var sys = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "curl.exe");
                return File.Exists(sys) ? sys : "curl.exe";
            }
        }

        private static string TempDir
        {
            get
            {
                var dir = Path.Combine(BepInEx.Paths.GameRootPath, "blacklist", ".tmp");
                try { Directory.CreateDirectory(dir); } catch { }
                return dir;
            }
        }

        // 执行一次 curl（不读 stdout，裁剪版 Mono 没有 Process.StandardOutput）。
        // 状态码通过 -w 写到独立文件，正文通过 -o 写到另一个文件。
        private static int CurlS3Code(string method, string key, string bodyFile, out string responseBody)
        {
            int httpCode;
            return CurlS3Code(method, key, bodyFile, out responseBody, out httpCode);
        }

        // 同上，额外返回 HTTP 状态码（从 --dump-header 写出的响应头里解析）。
        // 裁剪版 Mono 读不到 stdout，但 -D 能把响应头落盘，这是唯一能在游戏内拿到状态码的路子。
        private static int CurlS3Code(string method, string key, string bodyFile, out string responseBody, out int httpCode)
            => CurlS3Code(S3Bucket, method, key, bodyFile, out responseBody, out httpCode);

        // 桶参数化版本：举报/在线名单继续用 blacklist 桶，玩家注册（PlayerRegistry）走 players 桶。
        // 桶名只参与 URL 拼接；curl --aws-sigv4 的签名串不含桶，签名不受影响。
        private static int CurlS3Code(string bucket, string method, string key, string bodyFile,
            out string responseBody, out int httpCode)
        {
            responseBody = string.Empty;
            httpCode = 0;
            var ak = DecodeSecret(AkCipher);
            var sk = DecodeSecret(SkCipher);
            var url = S3Endpoint + "/" + bucket + "/" + key;
            var stamp = Guid.NewGuid().ToString("N");
            var bodyOut = Path.Combine(TempDir, stamp + ".body");
            var headOut = Path.Combine(TempDir, stamp + ".hdr");
            var errOut = Path.Combine(TempDir, stamp + ".err");

            var args = new StringBuilder();
            args.Append("-sS --max-time 30 ");
            args.Append("-o \"").Append(bodyOut).Append("\" ");
            args.Append("-D \"").Append(headOut).Append("\" ");
            args.Append("--stderr \"").Append(errOut).Append("\" ");
            args.Append("--aws-sigv4 \"aws:amz:").Append(S3Region).Append(":s3\" ");
            args.Append("--user \"").Append(ak).Append(':').Append(sk).Append("\" ");
            args.Append("-X ").Append(method).Append(' ');
            if (!string.IsNullOrEmpty(bodyFile))
            {
                args.Append("--data-binary \"@").Append(bodyFile).Append("\" ");
                args.Append("-H \"Content-Type: application/json\" ");
            }
            args.Append('"').Append(url).Append('"');

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = CurlPath,
                Arguments = args.ToString(),
                UseShellExecute = false,
                CreateNoWindow = true
            };

            try
            {
                var p = System.Diagnostics.Process.Start(psi);
                if (p == null) return -1;
                p.WaitForExit();
                try { if (File.Exists(bodyOut)) responseBody = File.ReadAllText(bodyOut, new UTF8Encoding(false)); } catch { }
                httpCode = ParseStatusCode(headOut);
                if (httpCode == 0)
                {
                    var err = string.Empty;
                    try { if (File.Exists(errOut)) err = File.ReadAllText(errOut, new UTF8Encoding(false)).Trim(); } catch { }
                    Plugin.LogEvent("s3-curl-nocode", method + " " + key + " exit=" + p.ExitCode + " err=" + err);
                }
                try { File.Delete(bodyOut); } catch { }
                try { File.Delete(headOut); } catch { }
                try { File.Delete(errOut); } catch { }
                return httpCode;
            }
            catch (Exception e)
            {
                Plugin.LogEvent("s3-curl-error", method + " " + key + " " + e.GetType().Name + ": " + e.Message);
                return -1;
            }
        }

        // 从 curl --dump-header 输出里取最后一条状态行（中间可能有 100 Continue）。
        private static int ParseStatusCode(string headerFile)
        {
            try
            {
                if (!File.Exists(headerFile)) return 0;
                var code = 0;
                var raw = File.ReadAllText(headerFile, new UTF8Encoding(false));
                foreach (var raw2 in raw.Split('\n'))
                {
                    var line = raw2.Trim();
                    if (!line.StartsWith("HTTP/", StringComparison.Ordinal)) continue;
                    var space = line.IndexOf(' ');
                    if (space < 0) continue;
                    var rest = line.Substring(space + 1).Trim();
                    var end = rest.IndexOf(' ');
                    var digits = end >= 0 ? rest.Substring(0, end) : rest;
                    int parsed;
                    if (int.TryParse(digits, out parsed)) code = parsed;
                }
                return code;
            }
            catch { return 0; }
        }

        // 上传一份举报，并**用 HEAD 校验对象是否真的存在**来判断成功。
        // 不依赖 curl 返回状态码（裁剪版 Mono 读不到 stdout），这是最可靠的做法。
        // ---------- 通用 HTTPS 抓取（GitHub 更新检查用） ----------
        // 同样走 system curl：游戏内 HttpWebRequest 的 TLS 不可用。
        internal static bool HttpGetText(string url, out string body, out int httpCode)
        {
            return HttpGetText(url, out body, out httpCode, 20, 8);
        }

        // 同上，可指定超时（秒）：公共 IP 查询要求约 5 秒内返回，不能让后台线程干等。
        internal static bool HttpGetText(string url, out string body, out int httpCode,
            int maxTimeSeconds, int connectTimeoutSeconds)
        {
            body = string.Empty;
            httpCode = 0;
            var tag = Guid.NewGuid().ToString("N");
            var bodyOut = Path.Combine(TempDir, "gh-" + tag + ".txt");
            var headOut = Path.Combine(TempDir, "gh-" + tag + ".hdr");
            var errOut = Path.Combine(TempDir, "gh-" + tag + ".err");
            try
            {
                var args = "--silent --show-error --location --max-time " + maxTimeSeconds +
                           " --connect-timeout " + connectTimeoutSeconds + " " +
                           "-H \"User-Agent: MaydayHostControl/" + Plugin.Version + "\" " +
                           "-H \"Accept: application/vnd.github+json\" " +
                           "-D \"" + headOut + "\" --stderr \"" + errOut + "\" " +
                           "-o \"" + bodyOut + "\" \"" + url + "\"";
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = CurlPath,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                var p = System.Diagnostics.Process.Start(psi);
                if (p == null) return false;
                p.WaitForExit();
                httpCode = ParseStatusCode(headOut);
                try { if (File.Exists(bodyOut)) body = File.ReadAllText(bodyOut, new UTF8Encoding(false)); } catch { }
                if (httpCode == 0)
                {
                    var err = string.Empty;
                    try { if (File.Exists(errOut)) err = File.ReadAllText(errOut, new UTF8Encoding(false)).Trim(); } catch { }
                    Plugin.LogEvent("http-nocode", "url=" + url + " exit=" + p.ExitCode + " err=" + err);
                }
                return httpCode >= 200 && httpCode < 300;
            }
            catch (Exception e)
            {
                Plugin.LogEvent("http-error", "url=" + url + " " + e.GetType().Name + ": " + e.Message);
                return false;
            }
            finally
            {
                try { File.Delete(bodyOut); } catch { }
                try { File.Delete(headOut); } catch { }
                try { File.Delete(errOut); } catch { }
            }
        }

        // 下载一个文件到指定路径（GitHub release 资产会 302 到 objects.githubusercontent.com，--location 必须开）。
        internal static bool HttpDownload(string url, string destPath, out int httpCode, out long bytes)
        {
            httpCode = 0;
            bytes = 0;
            var tag = Guid.NewGuid().ToString("N");
            var headOut = Path.Combine(TempDir, "dl-" + tag + ".hdr");
            var errOut = Path.Combine(TempDir, "dl-" + tag + ".err");
            try
            {
                var dir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var args = "--silent --show-error --location --max-time 180 --connect-timeout 10 " +
                           "-H \"User-Agent: MaydayHostControl/" + Plugin.Version + "\" " +
                           "-D \"" + headOut + "\" --stderr \"" + errOut + "\" " +
                           "-o \"" + destPath + "\" \"" + url + "\"";
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = CurlPath,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                var p = System.Diagnostics.Process.Start(psi);
                if (p == null) return false;
                p.WaitForExit();
                httpCode = ParseStatusCode(headOut);
                if (File.Exists(destPath)) bytes = new FileInfo(destPath).Length;
                if (httpCode == 0 || bytes <= 0)
                {
                    var err = string.Empty;
                    try { if (File.Exists(errOut)) err = File.ReadAllText(errOut, new UTF8Encoding(false)).Trim(); } catch { }
                    Plugin.LogEvent("http-download-error", "url=" + url + " code=" + httpCode + " bytes=" + bytes + " err=" + err);
                }
                return httpCode >= 200 && httpCode < 300 && bytes > 0;
            }
            catch (Exception e)
            {
                Plugin.LogEvent("http-download-error", "url=" + url + " " + e.GetType().Name + ": " + e.Message);
                return false;
            }
            finally
            {
                try { File.Delete(headOut); } catch { }
                try { File.Delete(errOut); } catch { }
            }
        }

        // 从自有 S3 桶按对象 key 下载二进制文件（更新源 mods/Mayday-Host-Control/）。
        // 同样只能走 curl --aws-sigv4（手写 SigV4 在雨云网关反复 SignatureDoesNotMatch）。
        internal static bool S3Download(string bucket, string key, string destPath, out int httpCode, out long bytes)
        {
            httpCode = 0;
            bytes = 0;
            var ak = DecodeSecret(AkCipher);
            var sk = DecodeSecret(SkCipher);
            var url = S3Endpoint + "/" + bucket + "/" + key;
            var stamp = Guid.NewGuid().ToString("N");
            var headOut = Path.Combine(TempDir, stamp + ".hdr");
            var errOut = Path.Combine(TempDir, stamp + ".err");
            try
            {
                var dir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var args = new StringBuilder();
                args.Append("-sS --max-time 300 --connect-timeout 10 ");
                args.Append("-o \"").Append(destPath).Append("\" ");
                args.Append("-D \"").Append(headOut).Append("\" ");
                args.Append("--stderr \"").Append(errOut).Append("\" ");
                args.Append("--aws-sigv4 \"aws:amz:").Append(S3Region).Append(":s3\" ");
                args.Append("--user \"").Append(ak).Append(':').Append(sk).Append("\" ");
                args.Append('"').Append(url).Append('"');
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = CurlPath,
                    Arguments = args.ToString(),
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                var p = System.Diagnostics.Process.Start(psi);
                if (p == null) return false;
                p.WaitForExit();
                httpCode = ParseStatusCode(headOut);
                if (File.Exists(destPath)) bytes = new FileInfo(destPath).Length;
                if (httpCode == 0 || bytes <= 0)
                {
                    var err = string.Empty;
                    try { if (File.Exists(errOut)) err = File.ReadAllText(errOut, new UTF8Encoding(false)).Trim(); } catch { }
                    Plugin.LogEvent("s3-download-error", "key=" + bucket + "/" + key + " code=" + httpCode + " bytes=" + bytes + " err=" + err);
                }
                return httpCode >= 200 && httpCode < 300 && bytes > 0;
            }
            catch (Exception e)
            {
                Plugin.LogEvent("s3-download-error", "key=" + bucket + "/" + key + " " + e.GetType().Name + ": " + e.Message);
                return false;
            }
            finally
            {
                try { File.Delete(headOut); } catch { }
                try { File.Delete(errOut); } catch { }
            }
        }

        private static bool S3Put(string key, string body) => S3Put(S3Bucket, key, body, "report");

        // 桶参数化 + 日志前缀：players 注册传 ("players", …, "players") → 记 players-s3-ok / players-s3-error。
        // 成功判据不变：PUT 后 HEAD 校验对象真的存在才算成功。（internal 供 PlayerRegistry 跨类调用）
        internal static bool S3Put(string bucket, string key, string body, string logTag)
        {
            string file = null;
            try
            {
                file = Path.Combine(TempDir, Guid.NewGuid().ToString("N") + ".json");
                File.WriteAllText(file, body ?? string.Empty, new UTF8Encoding(false));

                // 第 1 步：PUT 上传（不看返回值）
                CurlS3Code(bucket, "PUT", key, file, out _, out _);

                // 第 2 步：HEAD 校验对象是否存在 —— 这才是真正的成功判据
                var exists = S3CheckExists(bucket, key);
                if (exists) Plugin.LogEvent(logTag + "-s3-ok", "PUT+HEAD " + key + " exists=True");
                else Plugin.LogEvent(logTag + "-s3-error", "PUT+HEAD " + key + " exists=False (上传失败)");
                return exists;
            }
            catch (Exception e)
            {
                Plugin.LogEvent(logTag + "-s3-error", "PUT " + key + " " + e.GetType().Name + ": " + e.Message);
                return false;
            }
            finally
            {
                try { if (file != null && File.Exists(file)) File.Delete(file); } catch { }
            }
        }

        // 用 curl -I（HEAD）检查对象是否存在：200 = 存在。
        // 状态码读不到时，改看响应正文是否为空/是否含错误码（HEAD 成功时正文为空）。
        private static bool S3CheckExists(string key) => S3CheckExists(S3Bucket, key);

        // 桶参数化版本（PlayerRegistry 校验 players/players.json 用）。
        private static bool S3CheckExists(string bucket, string key)
        {
            try
            {
                var ak = DecodeSecret(AkCipher);
                var sk = DecodeSecret(SkCipher);
                var url = S3Endpoint + "/" + bucket + "/" + key;
                var bodyOut = Path.Combine(TempDir, Guid.NewGuid().ToString("N") + ".head");
                var args = "-s -I --max-time 20 -o \"" + bodyOut + "\" --aws-sigv4 \"aws:amz:" + S3Region + ":s3\" --user \""
                    + ak + ":" + sk + "\" \"" + url + "\"";
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = CurlPath,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                var p = System.Diagnostics.Process.Start(psi);
                if (p == null) return false;
                p.WaitForExit();

                string head = string.Empty;
                try { if (File.Exists(bodyOut)) head = File.ReadAllText(bodyOut, new UTF8Encoding(false)); } catch { }
                try { File.Delete(bodyOut); } catch { }

                if (string.IsNullOrWhiteSpace(head)) return false;
                // curl -I 输出响应头；200 才有 Content-Length: <数字>
                var is200 = head.IndexOf("HTTP/1.1 200", StringComparison.Ordinal) >= 0
                         || head.IndexOf("HTTP/1.0 200", StringComparison.Ordinal) >= 0
                         || head.IndexOf("HTTP/2 200", StringComparison.Ordinal) >= 0;
                return is200;
            }
            catch (Exception e)
            {
                Plugin.LogEvent("s3-head-error", key + " " + e.GetType().Name + ": " + e.Message);
                return false;
            }
        }

        private static bool S3Exists(string key) => S3CheckExists(key);

        // 探测桶本身是否存在（HEAD <endpoint>/<bucket>，不带对象键）：
        //   200 = 存在且有列目录权限；403 = 桶存在但没 ListBucket 权限（也算存在，PUT 仍可能成功）；
        //   404 = 桶还没建。PlayerRegistry 先探测再写，缺桶时记 players-bucket-missing 并等下局重试。
        internal static bool S3BucketExists(string bucket)
        {
            try
            {
                var ak = DecodeSecret(AkCipher);
                var sk = DecodeSecret(SkCipher);
                var url = S3Endpoint + "/" + bucket;
                var bodyOut = Path.Combine(TempDir, Guid.NewGuid().ToString("N") + ".head");
                var args = "-s -I --max-time 20 -o \"" + bodyOut + "\" --aws-sigv4 \"aws:amz:" + S3Region + ":s3\" --user \""
                    + ak + ":" + sk + "\" \"" + url + "\"";
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = CurlPath,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                var p = System.Diagnostics.Process.Start(psi);
                if (p == null) return false;
                p.WaitForExit();

                string head = string.Empty;
                try { if (File.Exists(bodyOut)) head = File.ReadAllText(bodyOut, new UTF8Encoding(false)); } catch { }
                try { File.Delete(bodyOut); } catch { }

                var code = HeadStatusCode(head);
                Plugin.LogEvent("s3-bucket-probe", "bucket=" + bucket + " http=" + code);
                return code == 200 || code == 403;
            }
            catch (Exception e)
            {
                Plugin.LogEvent("s3-bucket-probe-error", bucket + " " + e.GetType().Name + ": " + e.Message);
                return false;
            }
        }

        // 从 curl -I 的响应头文本里取最后一条状态码（跳过 100 Continue；读不到返回 0）。
        private static int HeadStatusCode(string head)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(head)) return 0;
                var code = 0;
                foreach (var raw in head.Split('\n'))
                {
                    var line = raw.Trim();
                    if (!line.StartsWith("HTTP/", StringComparison.Ordinal)) continue;
                    var space = line.IndexOf(' ');
                    if (space < 0) continue;
                    var rest = line.Substring(space + 1).Trim();
                    var end = rest.IndexOf(' ');
                    var digits = end >= 0 ? rest.Substring(0, end) : rest;
                    int parsed;
                    if (int.TryParse(digits, out parsed)) code = parsed;
                }
                return code;
            }
            catch { return 0; }
        }

        // 读桶里的对象；不存在或其他错误返回 null。
        private static string S3Get(string key)
        {
            int code;
            return S3Get(key, out code);
        }

        // 读桶里的对象；不存在或其他错误返回 null，httpCode 带回真实状态码用于诊断。
        private static string S3Get(string key, out int httpCode) => S3Get(S3Bucket, key, out httpCode);

        // 桶参数化版本（PlayerRegistry 读 players/players.json 用；internal 供跨类调用）。
        // 注意：404（对象不存在）也返回 null，调用方按 httpCode 区分「正常不存在」与「网络/权限错误」。
        internal static string S3Get(string bucket, string key, out int httpCode)
        {
            httpCode = 0;
            try
            {
                string body;
                CurlS3Code(bucket, "GET", key, null, out body, out httpCode);
                Plugin.LogEvent("s3-get", key + " http=" + httpCode + " bytes=" + (body == null ? 0 : body.Length));
                if (!string.IsNullOrWhiteSpace(body)
                    && !body.TrimStart().StartsWith("<Error")
                    && body.IndexOf("<Code>NoSuchKey</Code>", StringComparison.Ordinal) < 0)
                    return body;
                return null;
            }
            catch (Exception e)
            {
                Plugin.LogEvent("s3-get-error", key + " " + e.GetType().Name + ": " + e.Message);
                return null;
            }
        }

        // ---------- 连接鉴权拒绝 ----------
        // 本地黑名单 + 在线黑名单命中时，让游戏自己的鉴权走原生「已屏蔽」拒绝路径：
        // MaydayAuthenticator.OnAuthRequest → CrewModeration.IsBanned(result) → Reject("kickban.err.banned")。
        // （游戏不读我们的 blacklist.json，在线名单更是只有模组自己知道，所以必须在这里并入。）
        [HarmonyPatch(typeof(Mayday.CrewModeration), "IsBanned")]
        internal static class BlacklistAuthPatch
        {
            private static void Postfix(ulong steamId, ref bool __result)
            {
                if (__result) return;
                try
                {
                    if (IsBlacklisted(steamId))
                    {
                        __result = true;
                        Plugin.LogEvent("blacklist-reject", "steam=" + steamId);
                        return;
                    }
                    // 踢出后的 5 分钟临时拒连：与黑名单共用这一个鉴权挂点（同为 SteamId 判定），
                    // 名单只在内存里，过期由 IsTempKickBlocked 清理并自动放行。
                    if (!Plugin.IsTempKickBlocked(steamId)) return;
                    __result = true;
                    Plugin.LogEvent("kick-reject", "steam=" + steamId);
                }
                catch (Exception e) { Plugin.LogEvent("blacklist-reject-error", e.Message); }
            }
        }
    }
}
