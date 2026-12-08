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
    /// 规则：房主永远是机长；其他玩家默认是乘务（无权限），由房主在玩家卡片上点「机长」按钮授予，
    /// 再点一下（此时显示「乘务」）收回。名单是会话级的，不落盘，房间启动/停止时清空。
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

        /// <summary>房间启动/停止时清空机长名单（会话级，不落盘）。</summary>
        internal static void Clear()
        {
            Captains.Clear();
            LastDenyAt.Clear();
            LastNoticeAt.Clear();
        }

        /// <summary>服务端判断：这个玩家能不能操作驾驶舱（房主永远能）。</summary>
        internal static bool IsCaptain(PlayerNet player)
        {
            if (player == null) return false;
            if (IsHostPlayer(player)) return true;
            var steamId = player.NetworkSteamId;
            return steamId != 0 && Captains.Contains(steamId);
        }

        /// <summary>面板卡片用：按 SteamId 判断（房主卡片本身没有按钮，这里仍兜底判房主）。</summary>
        internal static bool IsCaptain(ulong steamId)
        {
            if (steamId == 0) return false;
            var player = FindPlayer(steamId);
            if (player != null && IsHostPlayer(player)) return true;
            return Captains.Contains(steamId);
        }

        /// <summary>
        /// 玩家卡片按钮：机长 ↔ 乘务 切换，返回给 RunPanelAction 的提示文案。
        /// 房主恒有机限，不参与切换（房主卡片本来也没有这个按钮）。
        /// </summary>
        internal static string ToggleBySteamId(ulong steamId)
        {
            if (!NetworkServer.active) return Loc.T("Only available when hosting a room");
            if (steamId == 0) return Loc.T("Player is no longer online");
            var player = FindPlayer(steamId);
            if (player != null && IsHostPlayer(player)) return Loc.T("Host always has cockpit access");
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
                state.ServerBigMessage(DeniedNoticeKey, DeniedNoticeSeconds, Array.Empty<string>());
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

        /// <summary>按 SteamId 找在线玩家（PlayerNet.All 遍历；GetLivePlayer 是别的类的 private 方法，用不了）。</summary>
        private static PlayerNet FindPlayer(ulong steamId)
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
        /// <summary>返回 true 表示拒绝（跳过原命令）。</summary>
        private static bool Denied(NetworkConnectionToClient sender, string source, string detail)
        {
            try
            {
                var player = CockpitAccess.PlayerOfSender(sender);
                // 解析不到玩家就放行：原命令自己会忽略（SenderPlayer 判空/判死）。
                if (player == null || CockpitAccess.IsCaptain(player)) return false;

                CockpitAccess.Deny(player, source, detail);
                return true;
            }
            catch (Exception ex)
            {
                Plugin.LogEvent("cockpit", source + " gate failed, allowing original: " + ex);
                return false;
            }
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(PlaneFlight), "UserCode_CmdPilotInput__SByte__SByte__SByte__SByte__Byte__NetworkConnectionToClient")]
        private static bool PilotInputPrefix(NetworkConnectionToClient sender, byte flags)
        {
            return Denied(sender, "pilot-input", "flags=" + flags);
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(PlaneFlight), "UserCode_CmdSetThrottles__Byte__NetworkConnectionToClient")]
        private static bool ThrottlesPrefix(NetworkConnectionToClient sender, byte value)
        {
            return Denied(sender, "throttles", "value=" + value);
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(PlaneFlight), "UserCode_CmdPilotAction__Byte__NetworkConnectionToClient")]
        private static bool PilotActionPrefix(NetworkConnectionToClient sender, byte action)
        {
            return Denied(sender, "pilot-action", "action=" + action);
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
