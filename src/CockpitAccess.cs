using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Mayday;
using Mayday.Flight;
using Mayday.Systems;
using Mirror;

namespace MaydayHostControl
{
    /// <summary>
    /// 「驾驶舱权限」（只装在房主机器上，全部拦截都在服务端命令里做，客户端无需安装）。
    ///
    /// 规则：所有玩家默认是乘务（无权限，Captains 空即人人被拦）；房主开房时被播种为默认机长，
    /// 之后与普通玩家一样只看名单——房主点自己卡片上的按钮也会降为乘务（自己同样会被拦），再点一次变回机长。
    /// 名单是会话级的，不落盘，房间启动/停止时清空；下一局开房时重新把房主播种为默认机长。
    ///
    /// 乘务（无权限）玩家会被服务端拦下，直接跳过原命令（return false）：
    ///   1) 无法坐 / 把人从驾驶舱座椅上拽下来（PilotSeat，含正副驾驶位）；
    ///   2) 无法点击驾驶舱按钮：CockpitControl（油门杆/襟翼/起落架/手刹/自动驾驶/安全带灯/屏幕视图）、
    ///      CockpitSwitches（驾驶舱开关：雨刷/灯光/ready1-4）、CockpitHorn（驾驶舱喇叭）、
    ///      IgnitionKey（点火钥匙）；
    ///   3) 无法键盘点火（IgnitionSystem.CmdAct）、无法推杆/摇杆/方向舵/刹车（PlaneFlight.CmdPilotInput）、
    ///      无法拖油门（PlaneFlight.CmdSetThrottles）、无法按起落架/手刹/AP/反推（PlaneFlight.CmdPilotAction）。
    /// 不拦：驾驶舱门（进出通道）、PA 广播、敲窗、锤修——这些都属乘务职责；地勤车辆点火也不管。
    /// 拦截不抛异常、不给客户端发任何失败提示，原逻辑一行都不执行；日志关键字 cockpit-deny。
    /// </summary>
    internal static class CockpitAccess
    {
        /// <summary>被授予机长的玩家（SteamId 集合）。会话级，房间启动/停止时清空。</summary>
        private static readonly HashSet<ulong> Captains = new HashSet<ulong>();

        /// <summary>
        /// 房主播种状态：0 = 还没播种。房主默认机长的实现方式 = 把房主 steamId 放进 Captains：
        /// 服务端启动时播种一次（CockpitAccessLifecyclePatch），没播上（房主身份未就绪）则在第一次
        /// IsCaptain / Toggle 时惰性补播。播种必须先于任何 Toggle——否则第一次点「收回」会被误判成
        /// 「不在名单」而执行授予。这里不依赖「卡片渲染先于点击」这个时序：渲染路径（IsCaptain）
        /// 和点击路径（ToggleBySteamId）开头都会各自调 EnsureHostSeeded，谁先到谁播种，另一方读到已播种状态。
        /// Clear() 会把它清零，从而下一局开房时重新播种（恢复房主默认机长）。
        /// </summary>
        private static ulong SeededHostSteamId;

        /// <summary>拒绝日志限流：同一个玩家同一种来源 3 秒内只记一条，避免按住按键刷屏。</summary>
        private static readonly Dictionary<string, float> LastDenyAt = new Dictionary<string, float>();

        /// <summary>被拦白色大字提示：同一个被拦玩家 15 秒内只弹一次（用户要求）。</summary>
        private static readonly Dictionary<ulong, float> LastNoticeAt = new Dictionary<ulong, float>();

        /// <summary>被拦提示大字的文案 key（装 mod 的客户端 Loc.T 本地化；未装的客户端显示 key 原文）。</summary>
        private const string DeniedNoticeKey = "You don't have permission to fly the plane";

        /// <summary>被拦提示大字停留秒数。</summary>
        private const float DeniedNoticeSeconds = 3f;

        /// <summary>每个被拦玩家的提示大字最小间隔（秒）。</summary>
        private const float DeniedNoticeInterval = 15f;

        /// <summary>PlayerInteractor.player 是 private 字段，取一次缓存起来（KidnapMod.cs 同款做法）。</summary>
        private static readonly FieldInfo InteractorPlayerField =
            AccessTools.Field(typeof(PlayerInteractor), "player");

        /// <summary>房间启动/停止时清空机长名单（会话级，不落盘）。播种状态一并清零，下次开房重新播种。</summary>
        internal static void Clear()
        {
            Captains.Clear();
            SeededHostSteamId = 0UL;
            LastDenyAt.Clear();
            LastNoticeAt.Clear();
        }

        /// <summary>
        /// 把房主播种为默认机长（幂等）。服务端启动时显式调一次；调不到/没播上时由
        /// IsCaptain、ToggleBySteamId 开头的 EnsureHostSeeded 惰性兜底。
        /// </summary>
        internal static void SeedHost()
        {
            EnsureHostSeeded();
        }

        /// <summary>还没播种且服务端已启动时，把房主 steamId 放进 Captains（= 房主默认机长）。</summary>
        private static void EnsureHostSeeded()
        {
            if (SeededHostSteamId != 0UL) return;
            if (!NetworkServer.active) return; // 没在开房：名单无意义，等开房后再播
            var hostId = ResolveHostSteamId();
            if (hostId == 0UL) return; // 房主身份还没就绪，留到下一次判断时再播种
            SeededHostSteamId = hostId;
            Captains.Add(hostId);
            Plugin.LogEvent("cockpit", "cockpit-host-seeded steam=" + hostId);
        }

        /// <summary>
        /// 取房主的 SteamId：优先房主 PlayerNet（IsHostPlayer 匹配）的 NetworkSteamId，
        /// 取不到退回 Steam 客户端——本 mod 只装在房主机器上，SteamUser.GetSteamID() 就是房主自己
        /// （与 PlayerCards.LocalHostSteamIdSafe 同款兜底，保证两边取到同一个 id）。
        /// </summary>
        private static ulong ResolveHostSteamId()
        {
            try
            {
                var all = PlayerNet.All;
                if (all != null)
                {
                    for (var i = 0; i < all.Count; i++)
                    {
                        var p = all[i];
                        if (p != null && IsHostPlayer(p) && p.NetworkSteamId != 0UL) return p.NetworkSteamId;
                    }
                }
            }
            catch
            {
                // 取不到就走 Steam 客户端兜底。
            }

            try
            {
                var sid = Steamworks.SteamUser.GetSteamID();
                return sid.IsValid() ? sid.m_SteamID : 0UL;
            }
            catch
            {
                return 0UL;
            }
        }

        /// <summary>
        /// 玩家的判定用 SteamId：优先 PlayerNet.NetworkSteamId；房主对象偶尔还是 0（profile 未同步），
        /// 此时用 Steam 客户端兜底（本 mod 只装在房主机器上，取到的就是房主 id）。
        /// 非房主的 0 视为无效（占位连接），直接判无权限。
        /// internal：ShopAccess（购物 / 升级权限）复用同一套解析，保证按钮与扣款拦截判定一致。
        /// </summary>
        internal static ulong EffectiveSteamId(PlayerNet player)
        {
            if (player.NetworkSteamId != 0UL) return player.NetworkSteamId;
            return IsHostPlayer(player) ? ResolveHostSteamId() : 0UL;
        }

        /// <summary>服务端判断：这个玩家能不能操作驾驶舱（房主不再恒真，与普通玩家一样只看名单）。</summary>
        internal static bool IsCaptain(PlayerNet player)
        {
            if (player == null) return false;
            var steamId = EffectiveSteamId(player);
            if (steamId == 0UL) return false;
            EnsureHostSeeded();
            return Captains.Contains(steamId);
        }

        /// <summary>面板卡片用：按 SteamId 判断（房主不再恒真，房主卡片上的按钮可以把房主降为乘务）。</summary>
        internal static bool IsCaptain(ulong steamId)
        {
            if (steamId == 0) return false;
            EnsureHostSeeded();
            return Captains.Contains(steamId);
        }

        /// <summary>
        /// 玩家卡片按钮：机长 ↔ 乘务 切换，返回给 RunPanelAction 的提示文案。
        /// 房主也参与切换：默认机长，点一下降为乘务（房主自己之后同样会被拦、弹 15 秒大字），
        /// 再点一次变回机长。开头先播种，保证第一次点击看到的一定是「默认机长」而不是「不在名单」。
        /// </summary>
        internal static string ToggleBySteamId(ulong steamId)
        {
            if (!NetworkServer.active) return Loc.T("Only available when hosting a room");
            if (steamId == 0) return Loc.T("Player is no longer online");
            EnsureHostSeeded();
            var player = FindPlayer(steamId);
            var name = player != null && !string.IsNullOrWhiteSpace(player.DisplayName)
                ? player.DisplayName
                : steamId.ToString();
            if (Captains.Remove(steamId))
            {
                Plugin.LogEvent("cockpit", "cockpit-revoke steam=" + steamId + " name=" + name);
                return Loc.T("Removed cockpit access: {0}", name);
            }

            Captains.Add(steamId);
            Plugin.LogEvent("cockpit", "cockpit-grant steam=" + steamId + " name=" + name);
            return Loc.T("Granted cockpit access: {0}", name);
        }

        /// <summary>这条交互是不是「驾驶舱操作」（座椅 + 按钮）。维修/PA/舱门等不在其中。</summary>
        internal static bool IsCockpitOperable(object interactable)
        {
            return interactable is PilotSeat          // 正/副驾驶座椅（坐人 + 把人拽出来）
                || interactable is CockpitControl     // 油门杆/襟翼/起落架/手刹/自动驾驶/安全带/屏幕视图
                || interactable is CockpitSwitches    // 驾驶舱开关（雨刷/灯光/ready1-4）
                || interactable is CockpitHorn        // 驾驶舱喇叭
                || interactable is IgnitionKey;       // 点火钥匙
        }

        /// <summary>从 CmdInteract 的发起者取玩家（private 字段，反射一次已缓存）。</summary>
        internal static PlayerNet PlayerOf(PlayerInteractor interactor)
        {
            try
            {
                return InteractorPlayerField != null
                    ? InteractorPlayerField.GetValue(interactor) as PlayerNet
                    : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>从带 sender 的命令参数取玩家（等价于 PlaneFlight.SenderPlayer，但不判死亡）。</summary>
        internal static PlayerNet PlayerOfSender(NetworkConnectionToClient sender)
        {
            try
            {
                if (sender == null || sender.identity == null) return null;
                return sender.identity.GetComponent<PlayerNet>();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>拒绝日志：cockpit-deny + 限流（同玩家同来源 3 秒一条）。</summary>
        internal static void Deny(PlayerNet player, string source, string detail)
        {
            try
            {
                var steamId = player != null ? player.NetworkSteamId : 0UL;
                var key = steamId + "|" + source;
                var now = UnityEngine.Time.unscaledTime;
                SendDeniedNotice(steamId, now);
                if (LastDenyAt.TryGetValue(key, out var last) && now - last < 3f) return;
                LastDenyAt[key] = now;
                Plugin.LogEvent("cockpit", "cockpit-deny source=" + source + " steam=" + steamId
                    + (player != null ? " name=" + player.DisplayName : "")
                    + (string.IsNullOrEmpty(detail) ? "" : " " + detail));
            }
            catch
            {
                // 日志失败绝不能影响拦截本身。
            }
        }

        /// <summary>
        /// 被拦时发一条白色大字提示「你未获取驾驶飞机的权限」。
        /// 原生 GameState.ServerBigMessage 只有 RpcBig 全员广播这一条通道（无定向变体），
        /// 好处是未装 mod 的客户端也能看到；按被拦玩家 SteamId 做 15 秒一人一次的限流，
        /// 放在日志 3 秒限流之前，保证提示节奏独立。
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
                // 原生大字在【客户端】用游戏自己的语言包解析 key，模组 key 不在其中会原样显示英文原文；
                // 改为发送前先用模组语言包（跟随游戏语言）翻译好，客户端查不到就原样显示译文。
                var text = Loc.T(DeniedNoticeKey);
                if (Mayday.Loc.Has(text)) state.ServerBigMessage("{0}", DeniedNoticeSeconds, new[] { text });
                else state.ServerBigMessage(text, DeniedNoticeSeconds, Array.Empty<string>());
                Plugin.LogEvent("cockpit", "cockpit-notice steam=" + steamId);
            }
            catch
            {
                // 提示失败绝不能影响拦截本身。
            }
        }

        /// <summary>是不是本机窗口前的房主（isLocalPlayer 只有房主自己的对象为 true，再用 localConnection 兜一层）。</summary>
        private static bool IsHostPlayer(PlayerNet player)
        {
            if (player == null) return false;
            try
            {
                if (player.isLocalPlayer) return true;
                var local = NetworkServer.localConnection;
                return local != null && player.connectionToClient != null
                    && ReferenceEquals(player.connectionToClient, local);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>按 SteamId 找在线玩家（PlayerNet.All 遍历；GetLivePlayer 是别的类的 private 方法，用不了）。internal：ShopAccess 复用。</summary>
        internal static PlayerNet FindPlayer(ulong steamId)
        {
            try
            {
                var all = PlayerNet.All;
                if (all == null) return null;
                for (var i = 0; i < all.Count; i++)
                {
                    var p = all[i];
                    if (p != null && p.NetworkSteamId == steamId) return p;
                }
            }
            catch
            {
                // 找不到就当离线，按钮会按现状继续工作。
            }

            return null;
        }
    }

    /// <summary>
    /// 门禁一：驾驶舱座椅 / 按钮的 CmdInteract。
    /// 非机长玩家对 PilotSeat/CockpitControl/CockpitSwitches/CockpitHorn/IgnitionKey 的交互直接跳过；
    /// 其余交互（舱门、PA、敲窗、锤修……）一律放行。
    /// </summary>
    [HarmonyPatch]
    internal static class CockpitInteractGatePatch
    {
        [HarmonyPrefix]
        [HarmonyPatch(typeof(PlayerInteractor), "UserCode_CmdInteract__InteractRef__Byte")]
        private static bool Prefix(PlayerInteractor __instance, InteractRef target, byte action)
        {
            try
            {
                var interactable = target.Resolve();
                if (!CockpitAccess.IsCockpitOperable(interactable)) return true;

                var player = CockpitAccess.PlayerOf(__instance);
                // 取不到玩家就放行（原逻辑自己会判），避免反射失败时把所有驾驶舱交互打坏。
                if (player == null || CockpitAccess.IsCaptain(player)) return true;

                CockpitAccess.Deny(player, "interact", "action=" + action + " target=" + target
                    + " type=" + (interactable == null ? "null" : interactable.GetType().Name));
                return false;
            }
            catch (Exception ex)
            {
                Plugin.LogEvent("cockpit", "interact gate failed, allowing original: " + ex);
                return true;
            }
        }
    }

    /// <summary>
    /// 门禁二：点火钥匙的键盘键（GameInput.IgnitionDown → IgnitionSystem.CmdAct）。
    /// </summary>
    [HarmonyPatch(typeof(IgnitionSystem), "UserCode_CmdAct__Byte__NetworkConnectionToClient")]
    internal static class CockpitIgnitionGatePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(NetworkConnectionToClient sender, byte action)
        {
            try
            {
                var player = CockpitAccess.PlayerOfSender(sender);
                if (player == null || CockpitAccess.IsCaptain(player)) return true;

                CockpitAccess.Deny(player, "ignition", "action=" + action);
                return false;
            }
            catch (Exception ex)
            {
                Plugin.LogEvent("cockpit", "ignition gate failed, allowing original: " + ex);
                return true;
            }
        }
    }

    /// <summary>
    /// 门禁三：飞行输入三条命令（摇杆/油门轴/方向舵/刹车、油门拖动、起落架/手刹/AP/反推键）。
    /// 平时非机长根本坐不上驾驶位，这条拦的是「先当上机长坐下、后来被撤销权限」的残留状态。
    /// </summary>
    [HarmonyPatch]
    internal static class CockpitFlightGatePatch
    {
        /// <summary>Harmony 前缀契约：返回 true = 放行执行原命令，false = 拦截跳过原命令。</summary>
        private static bool Allowed(NetworkConnectionToClient sender, string source, string detail)
        {
            try
            {
                var player = CockpitAccess.PlayerOfSender(sender);
                // 解析不到玩家就放行：原命令自己会忽略（SenderPlayer 判空/判死）。
                if (player == null || CockpitAccess.IsCaptain(player)) return true;

                CockpitAccess.Deny(player, source, detail);
                return false;
            }
            catch (Exception ex)
            {
                Plugin.LogEvent("cockpit", source + " gate failed, allowing original: " + ex);
                return true;
            }
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(PlaneFlight), "UserCode_CmdPilotInput__SByte__SByte__SByte__SByte__Byte__NetworkConnectionToClient")]
        private static bool PilotInputPrefix(NetworkConnectionToClient sender, byte flags)
        {
            return Allowed(sender, "pilot-input", "flags=" + flags);
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(PlaneFlight), "UserCode_CmdSetThrottles__Byte__NetworkConnectionToClient")]
        private static bool ThrottlesPrefix(NetworkConnectionToClient sender, byte value)
        {
            return Allowed(sender, "throttles", "value=" + value);
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(PlaneFlight), "UserCode_CmdPilotAction__Byte__NetworkConnectionToClient")]
        private static bool PilotActionPrefix(NetworkConnectionToClient sender, byte action)
        {
            return Allowed(sender, "pilot-action", "action=" + action);
        }
    }

    /// <summary>
    /// 会话级名单的生命周期：房间启动 / 停止时清空（不落盘，跨房间不残留）。
    /// </summary>
    [HarmonyPatch]
    internal static class CockpitAccessLifecyclePatch
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Plugin), "OnServerStarted")]
        private static void StartedPostfix()
        {
            CockpitAccess.Clear();
            // 开房即把房主播种为默认机长；此刻房主 PlayerNet 未必已生成，SeedHost 播不上时
            // 由第一次 IsCaptain / Toggle 的惰性 EnsureHostSeeded 补播（见 SeededHostSteamId 注释）。
            CockpitAccess.SeedHost();
            Plugin.LogEvent("cockpit", "cockpit-roster cleared on server start");
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Plugin), "OnServerStopped")]
        private static void StoppedPostfix()
        {
            CockpitAccess.Clear();
            Plugin.LogEvent("cockpit", "cockpit-roster cleared on server stop");
        }
    }
}
