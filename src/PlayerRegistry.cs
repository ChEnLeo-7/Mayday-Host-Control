using System;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MaydayHostControl
{
    // 玩家注册（每会话一次，幂等 upsert）：每次打开游戏都把本机玩家的 steamid / steam 名称 /
    // 出口 IP / 模组版本 / 游戏语言保存到 S3 players 桶的 players.json。
    //
    // 写入前先 GET 比对（新需求，取代旧的「首次启动 + 本地标记」方案，无标记文件）：
    //   - 没有本机条目        → 追加新条目后 PUT；
    //   - 有但 name/ip/version/language 任一有差别 → 原地更新该条目（绝不新增重复条目）后 PUT；
    //   - 完全一样            → 不发 PUT，只记 players-unchanged。
    // 其他人的条目永远原样保留。整个流程在后台线程跑，fail-open，失败只记日志、下局重试。
    internal static class PlayerRegistry
    {
        // 目标桶与对象键（举报/黑名单用的 blacklist 桶在 ReportMod 里，桶名已参数化，这里传新桶名）。
        private const string Bucket = "players";
        private const string Key = "players.json";

        // 启动后先等几秒再碰 Steam/IP 接口：OnInitializeMelon 阶段 SteamAPI 通常还没就绪。
        private const int WarmupSeconds = 5;
        // steamid 取不到时的轮询上限（每秒一次）；超时放弃本次写入，下局启动自然重试。
        private const int IdentityAttempts = 30;

        // 会话级只跑一次：Interlocked 防重复触发（钩子本身也只在 OnInitializeMelon 调一次）。
        private static int Started;

        // 独立锁：不复用 ReportMod 的 Blacklist/PublicIp 锁，避免和举报/黑名单线程互相拖住；
        // curl 临时文件名带 GUID，共用 TempDir 也不会撞。
        private static readonly object UploadLock = new object();

        // 启动钩子（Plugin.OnInitializeMelon 里调用）：立刻返回，真正工作全在后台线程。
        internal static void TryRegisterOnSessionStart()
        {
            if (Interlocked.Exchange(ref Started, 1) != 0) return;
            try
            {
                var thread = new Thread(RegisterWorker) { IsBackground = true };
                thread.Start();
            }
            catch (Exception e)
            {
                Plugin.LogEvent("players-upload-failed", "spawn " + e.GetType().Name + ": " + e.Message);
            }
        }

        // 后台线程：预热等待 → 取本身份 → 取 IP → 探测桶 → GET→比对→按需 PUT。
        // 全程 try/catch fail-open：任何失败只记 players-* 日志，不影响启动。
        private static void RegisterWorker()
        {
            try
            {
                lock (UploadLock)
                {
                    Thread.Sleep(WarmupSeconds * 1000);

                    ulong steamId;
                    string name;
                    if (!TryResolveIdentity(out steamId, out name))
                    {
                        // steamid 为 0 = 数据无意义，放弃；不产生任何写请求，下局启动重试。
                        Plugin.LogEvent("players-upload-failed", "reason=steamid0");
                        return;
                    }

                    // IP 复用举报那条链：k780 公共 IP（会话缓存）→ 失败回退 UDP 内网 IP，不另实现。
                    var ip = ReportMod.ReporterIpBlocking();
                    if (string.IsNullOrEmpty(ip)) ip = "unknown";

                    // 先探测桶：桶没建时明确记 players-bucket-missing，不写标记（本来也没有），下局自然重试。
                    if (!ReportMod.S3BucketExists(Bucket))
                    {
                        Plugin.LogEvent("players-bucket-missing", "bucket=" + Bucket);
                        return;
                    }

                    // GET players.json：404/空 = 正常路径（还没有人注册 → 新数组）；
                    // 其余状态码（网络失败、403 等）一律放弃，绝不在读失败时 PUT，否则会抹掉别人的条目。
                    int code;
                    var body = ReportMod.S3Get(Bucket, Key, out code);
                    if (body == null && code != 404 && (code < 200 || code >= 300))
                    {
                        Plugin.LogEvent("players-upload-failed", "reason=get-fail http=" + code);
                        return;
                    }

                    // 解析失败会抛到外层 catch（记 players-upload-failed），不覆盖损坏的旧文件。
                    var entries = ParseEntries(body);
                    var id = steamId.ToString();

                    // 按 steamid 找本机条目。
                    var index = -1;
                    for (var i = 0; i < entries.Count; i++)
                    {
                        var item = entries[i] as JObject;
                        if (item != null && item["steamid"] != null && item["steamid"].ToString() == id)
                        {
                            index = i;
                            break;
                        }
                    }

                    var entry = new JObject
                    {
                        ["steamid"] = id,
                        ["name"] = name,
                        ["ip"] = ip,
                        ["version"] = Plugin.Version,
                        ["language"] = Loc.GameLanguageCode,
                        ["time"] = DateTime.UtcNow.ToString("O")
                    };

                    string action;
                    if (index < 0)
                    {
                        // 从没保存过 → 追加。
                        entries.Add(entry);
                        action = "added";
                    }
                    else if (Differs(entries[index] as JObject, entry))
                    {
                        // 保存过但信息有差别 → 原地更新那一条，绝不新增重复条目。
                        entries[index] = entry;
                        action = "updated";
                    }
                    else
                    {
                        // 完全一样 → 不写入，不产生 PUT 请求。
                        Plugin.LogEvent("players-unchanged", "steam=" + id + " version=" + Plugin.Version);
                        return;
                    }

                    var merged = entries.ToString(Formatting.Indented);
                    var ok = ReportMod.S3Put(Bucket, Key, merged, "players");
                    if (!ok)
                    {
                        // PUT 后 HEAD 校验没过：桶确实不在了记 players-bucket-missing，否则记 players-upload-failed。
                        if (!ReportMod.S3BucketExists(Bucket))
                            Plugin.LogEvent("players-bucket-missing", "bucket=" + Bucket + " after-put");
                        else
                            Plugin.LogEvent("players-upload-failed",
                                "reason=put-verify-fail action=" + action + " steam=" + id + " http=" + code);
                        return;
                    }

                    Plugin.LogEvent("players-upload", action + " steam=" + id + " name=" + name
                        + " ip=" + ip + " version=" + Plugin.Version + " language=" + Loc.GameLanguageCode + " total=" + entries.Count);
                }
            }
            catch (Exception e)
            {
                Plugin.LogEvent("players-upload-failed", e.GetType().Name + ": " + e.Message);
            }
        }

        // 取本身份：SteamAPI 可能还没就绪，每秒轮询；超时仍拿不到 steamid → 放弃（调用方记 steamid0）。
        // steam 名称取不到用 "unknown"，不阻断写入。
        private static bool TryResolveIdentity(out ulong steamId, out string name)
        {
            steamId = 0;
            name = string.Empty;
            for (var i = 0; i < IdentityAttempts; i++)
            {
                try
                {
                    // 与 PlayerCards.LocalHostSteamIdSafe / PlayerReport 同款兜底：读不到 → 0。
                    var sid = Steamworks.SteamUser.GetSteamID();
                    if (sid.IsValid()) steamId = sid.m_SteamID;
                    if (steamId != 0)
                    {
                        try { name = Steamworks.SteamFriends.GetPersonaName(); } catch { }
                        if (!string.IsNullOrEmpty(name)) return true;
                    }
                }
                catch { }
                Thread.Sleep(1000);
            }
            if (steamId == 0) return false;
            name = string.Empty;
            return true;
        }

        // 解析 players.json 顶层条目数组；body 为空/404 → 新数组（首次入库的正常路径）。
        private static JArray ParseEntries(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return new JArray();
            return JArray.Parse(body);
        }

        // 比对已保存条目与当前信息：name/ip/version/language 任一不同即视为有差别。
        // time 不参与判定（时间戳每次成功写入都刷新，不能因此反复写）。
        // 旧条目没有 language 字段 → 空串 ≠ 当前语言，会被判有差别并原地补上该字段。
        private static bool Differs(JObject saved, JObject current)
        {
            if (saved == null) return true;
            return Field(saved, "name") != Field(current, "name")
                || Field(saved, "ip") != Field(current, "ip")
                || Field(saved, "version") != Field(current, "version")
                || Field(saved, "language") != Field(current, "language");
        }

        // 取字段的字符串值；缺失/ null 一律按空串比较（避免 null 与 "" 被判成有差别）。
        private static string Field(JObject obj, string key)
        {
            var token = obj[key];
            return token == null || token.Type == JTokenType.Null ? string.Empty : token.ToString();
        }
    }
}
