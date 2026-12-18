using System;
using System.Collections.Generic;
using HarmonyLib;
using Mayday;
using Mirror;

namespace MaydayHostControl
{
    /// <summary>
    /// 「购物 / 升级权限」（只装在房主机器上，扣款拦截全在服务端 GameState.ServerTrySpend 里做，客户端无需安装）。
    ///
    /// 规则：所有玩家默认可以购物、可以升级飞机（Blocked 空集 = 人人放行）；房主在玩家卡片上点按钮
    /// 把某人加入 / 移出禁止名单（名单是会话级的，不落盘，房间启动 / 停止时清空）。被禁玩家在服务端
    /// 扣款处直接拦下，原逻辑一行都不执行（钱不扣、货不发、技能不升级），覆盖三条花钱路径：
    ///   1) 商店买物资（ledger.shop：售货机货架 SupplyShop、收银台 ShopCheckout、自动售卖区 Sell）；
    ///   2) 技能树升级飞机（ledger.skills，经 MoneyCurrency 单一入口）；
    ///   3) 小费（ledger.shop_tip：与购物同一权限，没购物权限的人也给不了小费）。
    /// 不拦：赌场（ledger.casino）、主机开发控制台的免费购买（devFree 跳过扣款）、
    /// 退款 / 返款（ServerAddMoney 方向）。
    /// 拦截不抛异常；给被禁玩家弹 15 秒一次的白色大字提示（RpcBig 全员可见），日志关键字 shop-deny。
    /// </summary>
    internal static class ShopAccess
    {
        /// <summary>被禁止购物 / 升级的玩家（SteamId 集合）。会话级，房间启动 / 停止时清空；空集 = 人人可买。</summary>
        private static readonly HashSet<ulong> Blocked = new HashSet<ulong>();

        /// <summary>拒绝日志限流：同一个玩家同一种来源 3 秒内只记一条，避免按住按键刷屏。</summary>
        private static readonly Dictionary<string, float> LastDenyAt = new Dictionary<string, float>();

        /// <summary>被拦白色大字提示：同一个被拦玩家 15 秒内只弹一次（与驾驶舱提示同节奏）。</summary>
        private static readonly Dictionary<ulong, float> LastNoticeAt = new Dictionary<ulong, float>();

        /// <summary>被拦提示大字的文案 key（装 mod 的客户端 Loc.T 本地化；未装的客户端显示 key 原文）。</summary>
        private const string DeniedNoticeKey = "You don't have permission to shop or upgrade";

        /// <summary>被拦提示大字停留秒数。</summary>
        private const float DeniedNoticeSeconds = 3f;

        /// <summary>每个被拦玩家的提示大字最小间隔（秒）。</summary>
        private const float DeniedNoticeInterval = 15f;

        /// <summary>房间启动 / 停止时清空禁止名单（会话级，不落盘，跨房间不残留）。</summary>
        internal static void Clear()
        {
            Blocked.Clear();
            LastDenyAt.Clear();
            LastNoticeAt.Clear();
        }

        /// <summary>服务端判断：这个玩家是不是被禁止购物 / 升级。SteamId 解析复用 CockpitAccess 的 internal 助手。</summary>
        internal static bool IsBlocked(PlayerNet player)
        {
            if (player == null) return false;
            var steamId = CockpitAccess.EffectiveSteamId(player);
            return steamId != 0UL && Blocked.Contains(steamId);
        }

        /// <summary>面板卡片用：按 SteamId 判断。</summary>
        internal static bool IsBlocked(ulong steamId)
        {
            return steamId != 0UL && Blocked.Contains(steamId);
        }

        /// <summary>
        /// 玩家卡片按钮：禁止 ↔ 允许 购物 / 升级 切换，返回给 RunPanelAction 的提示文案。
        /// 房主也参与切换（房主卡同一套按钮）。点击结果由 RunPanelAction 弹提示并自动重建卡片。
        /// </summary>
        internal static string ToggleBySteamId(ulong steamId)
        {
            if (!NetworkServer.active) return Loc.T("Only available when hosting a room");
            if (steamId == 0) return Loc.T("Player is no longer online");
            var player = CockpitAccess.FindPlayer(steamId);
            var name = player != null && !string.IsNullOrWhiteSpace(player.DisplayName)
                ? player.DisplayName
                : steamId.ToString();
            if (Blocked.Remove(steamId))
            {
                Plugin.LogEvent("shop", "shop-allow steam=" + steamId + " name=" + name);
                return Loc.T("Allowed purchases: {0}", name);
            }

            Blocked.Add(steamId);
            Plugin.LogEvent("shop", "shop-block steam=" + steamId + " name=" + name);
            return Loc.T("Blocked purchases: {0}", name);
        }

        /// <summary>拒绝日志：shop-deny + 限流（同玩家同来源 3 秒一条）；先发 15 秒一次的大字提示。</summary>
        internal static void Deny(PlayerNet player, string source, string detail)
        {
            try
            {
                var steamId = player != null ? CockpitAccess.EffectiveSteamId(player) : 0UL;
                var key = steamId + "|" + source;
                var now = UnityEngine.Time.unscaledTime;
                SendDeniedNotice(steamId, now);
                if (LastDenyAt.TryGetValue(key, out var last) && now - last < 3f) return;
                LastDenyAt[key] = now;
                Plugin.LogEvent("shop", "shop-deny source=" + source + " steam=" + steamId
                    + (player != null ? " name=" + player.DisplayName : "")
                    + (string.IsNullOrEmpty(detail) ? "" : " " + detail));
            }
            catch
            {
                // 日志失败绝不能影响拦截本身。
            }
        }

        /// <summary>
        /// 被拦时发一条白色大字提示「你没有购物或升级的权限」。
        /// 原生 GameState.ServerBigMessage 只有 RpcBig 全员广播这一条通道（无定向变体），
        /// 好处是未装 mod 的客户端也能看到；按被拦玩家 SteamId 做 15 秒一人一次的限流。
        /// 文案在发送前先用模组语言包（跟随游戏语言）翻译好，客户端查不到 key 就原样显示译文。
        /// </summary>
        private static void SendDeniedNotice(ulong steamId, float now)
        {
            try
            {
                if (steamId == 0) return;
                if (LastNoticeAt.TryGetValue(steamId, out var last) && now - last < DeniedNoticeInterval) return;
                LastNoticeAt[steamId] = now;
                var state = Mayday.GameState.Instance;
                if (state == null) return;
                var text = Loc.T(DeniedNoticeKey);
                if (Mayday.Loc.Has(text)) state.ServerBigMessage("{0}", DeniedNoticeSeconds, new[] { text });
                else state.ServerBigMessage(text, DeniedNoticeSeconds, Array.Empty<string>());
                Plugin.LogEvent("shop", "shop-notice steam=" + steamId);
            }
            catch
            {
                // 提示失败绝不能影响拦截本身。
            }
        }
    }

    /// <summary>
    /// 购物 / 升级扣款门禁：GameState.ServerTrySpend 前缀。
    /// 只拦 ledger.shop（货架 / 收银台 / 自动售卖）、ledger.skills（技能树升级飞机）与 ledger.shop_tip（小费）
    /// 且玩家在禁止名单时的扣款；
    /// 直接返回 false（原逻辑一行都不执行，钱不扣、货不发），调用方按「钱不够」原样拒绝
    /// （SupplyShop → RpcRefused 拒绝动画、ShopCheckout → 结账台短缺状态、SkillNet → 技能树 money 错误行），
    /// 再配合 15 秒一次的大字提示说明真实原因。
    /// 金额 ≤ 0、账目不符、取不到买家、非服务端上下文一律放行。
    /// </summary>
    [HarmonyPatch]
    internal static class ShopSpendGatePatch
    {
        /// <summary>Harmony 前缀契约：返回 true = 放行执行原方法，false = 拦截跳过原方法（__result 由前缀给出）。</summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Mayday.GameState), "ServerTrySpend")]
        private static bool Prefix(int amount, string ledgerKey, PlayerNet buyer, ref bool __result)
        {
            try
            {
                if (!NetworkServer.active) return true; // 非服务端上下文交给原方法（[Server] 自己会拒）
                if (amount <= 0) return true; // 原方法对 0 / 负数直接放行，没有可拦的扣款
                if (ledgerKey != "ledger.shop" && ledgerKey != "ledger.skills" && ledgerKey != "ledger.shop_tip") return true;
                if (buyer == null || !ShopAccess.IsBlocked(buyer)) return true;

                ShopAccess.Deny(buyer, ledgerKey == "ledger.skills" ? "skills" : "shop",
                    "ledger=" + ledgerKey + " amount=" + amount);
                __result = false;
                return false;
            }
            catch (Exception ex)
            {
                Plugin.LogEvent("shop", "spend gate failed, allowing original: " + ex);
                return true;
            }
        }
    }

    /// <summary>购物禁止名单的生命周期：房间启动 / 停止时清空（不落盘，跨房间不残留）。</summary>
    [HarmonyPatch]
    internal static class ShopAccessLifecyclePatch
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Plugin), "OnServerStarted")]
        private static void StartedPostfix()
        {
            ShopAccess.Clear();
            Plugin.LogEvent("shop", "shop-blocklist cleared on server start");
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Plugin), "OnServerStopped")]
        private static void StoppedPostfix()
        {
            ShopAccess.Clear();
            Plugin.LogEvent("shop", "shop-blocklist cleared on server stop");
        }
    }
}
