using System;
using System.Collections.Generic;
using HarmonyLib;
using Mayday;
using Mayday.Airport;
using Mirror;
using UnityEngine;

namespace MaydayHostControl
{
    /// <summary>
    /// 「允许赌场」（只装房主端，服务端权威）：默认开；关闭后任何玩家（含房主）一旦站进赌场室内区域
    /// 就会被自动传送到赌场门口，离开后可以再次进入（没有黑名单，逐帧判定，开关打开即恢复原生行为）。
    ///
    /// 区域判定复刻游戏自己的 CasinoHall.HallBox + CasinoAmbience.InsideRoom：hall 局部空间的 AABB，
    /// 优先用 CasinoAmbience.insideMin / insideMax（游戏运行时按房间渲染器算出的包围盒），
    /// 无效时退回 CasinoHallPlan.InsideMin / InsideMax 常量；判定永远拿当前 transform 现算
    /// （CasinoHall.LateUpdate 每帧按锚点摆位，不能缓存矩阵）。
    /// 门口坐标用官方 CasinoHall.TrySpot("door")（场景坐标，与游戏自带 hall tp 命令同一条通道），
    /// 加 0.05f 抬脚余量；落点若仍被判进盒内（个别机场 ambience 包围盒更大），沿局部 +z 推到盒外，
    /// 避免落地立刻又被传送。传送走 PlayerNet.ServerTeleport（与玩家页传送同一通道）。
    /// 防抖：每人 0.2 秒传送冷却（房主要求一秒传送 5 次）；大字提示全局 15 秒一次（发送前先用模组语言包翻译）。
    /// 日志关键字 casino-toggle / casino-tp / casino-notice。
    /// </summary>
    internal static class CasinoAccess
    {
        /// <summary>面板开关（默认开，会话级，不落盘；与「允许绑架」一样跨房间保持房主上次的选择）。</summary>
        public static bool AllowCasino = true;

        /// <summary>InGameGui 房间页创建的开关控件，由 BuildRoom 插入行赋值。</summary>
        public static Mayday.UI.UIToggle CasinoToggle;

        /// <summary>
        /// 每人被传出后的冷却（秒）：0.2 秒 = 每秒最多传送 5 次。
        /// 房主要求关门后「进入立马传送到门口，一秒传送 5 次」——玩家在盒内每 0.2 秒被推回门口，
        /// 等于硬锁（走不进去）；比 0.2 更短没有意义（帧间隔本身就是下限）。
        /// </summary>
        private const float TeleportCooldown = 0.2f;

        /// <summary>被传出提示大字的最小间隔（秒，全局一次）。</summary>
        private const float NoticeInterval = 15f;

        /// <summary>被传出提示大字停留秒数。</summary>
        private const float NoticeSeconds = 3f;

        /// <summary>被传出提示大字的文案 key（装 mod 的客户端 Loc.T 本地化；未装的客户端显示 key 原文）。</summary>
        private const string NoticeKey = "The casino is closed";

        /// <summary>netId -> 上次被传出的时刻（UnityEngine.Time.unscaledTime）。</summary>
        private static readonly Dictionary<uint, float> LastTeleportAt = new Dictionary<uint, float>();

        /// <summary>上次大字提示时刻（全局限流；ServerBigMessage 是全员广播，按次限流比按人限流更省）。</summary>
        private static float LastNoticeAt;

        /// <summary>房间启动 / 停止时清空防抖状态（netId 会复用；开关本身保持房主上次的选择，与「允许绑架」一致）。</summary>
        internal static void Clear()
        {
            LastTeleportAt.Clear();
            LastNoticeAt = 0f;
        }

        /// <summary>面板开关回调：改服务端静态值并写日志。</summary>
        internal static void SetAllowCasino(bool value)
        {
            AllowCasino = value;
            Plugin.LogEvent("casino", "casino-toggle value=" + value);
        }

        /// <summary>
        /// 每帧判定（GameDirector.Update 后缀，与 KidnapRescueTickPatch 同一挂点；本 mod 只装房主端，
        /// 天然只在服务端跑）。开关默认开时第一行就返回，平时只有一次布尔判断。
        /// </summary>
        internal static void Tick()
        {
            if (AllowCasino) return;
            if (!NetworkServer.active) return;
            var hall = CasinoHall.Instance;
            if (hall == null) return;
            GameState gs = GameState.Instance;
            if (gs != null && gs.Phase == GamePhase.GameOver) return;

            HallBox(hall, out var lo, out var hi);
            var all = PlayerNet.All;
            if (all == null) return;
            var now = Time.unscaledTime;
            for (var i = 0; i < all.Count; i++)
            {
                var player = all[i];
                // 死者不传：尸体留在原地，复活点在哪就在哪，复活后下一帧再按存活判定送出。
                if (player == null || player.IsDead) continue;
                var local = hall.transform.InverseTransformPoint(player.transform.position);
                if (!InsideBox(local, lo, hi)) continue;
                if (LastTeleportAt.TryGetValue(player.netId, out var last) && now - last < TeleportCooldown) continue;
                Eject(hall, player, lo, hi, now);
            }
        }

        /// <summary>把玩家传送到赌场门口（TrySpot("door")），先记冷却再传送，最后发限流大字提示。</summary>
        private static void Eject(CasinoHall hall, PlayerNet player, Vector3 lo, Vector3 hi, float now)
        {
            try
            {
                if (!hall.TrySpot("door", out var doorPos, out var doorYaw))
                {
                    Plugin.LogEvent("casino", "casino-tp-error net=" + player.netId + " door-spot-missing");
                    return;
                }
                doorPos += Vector3.up * 0.05f; // 与游戏自带 hall tp 命令相同的抬脚余量

                // 落点兜底：门口点仍被判进盒内时（个别机场 ambience 包围盒比 plan 常量大），
                // 沿局部 +z（门外方向）推到盒外，避免落地立刻又被判定为「在赌场内」。
                var local = hall.transform.InverseTransformPoint(doorPos);
                if (InsideBox(local, lo, hi))
                {
                    local.z = hi.z + 1f;
                    doorPos = hall.transform.TransformPoint(local);
                }

                LastTeleportAt[player.netId] = now;
                player.ServerTeleport(doorPos, doorYaw);
                Plugin.LogEvent("casino", "casino-tp net=" + player.netId
                    + " name=" + (player.DisplayName ?? string.Empty)
                    + " yaw=" + doorYaw.ToString("F0"));
                SendNotice(now);
            }
            catch (Exception e)
            {
                Plugin.LogEvent("casino", "casino-tp-error net=" + player.netId + " " + e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>
        /// 被传出时发一条白色大字「赌场已关闭」。
        /// 原生 GameState.ServerBigMessage 只有 RpcBig 全员广播这一条通道（无定向变体），
        /// 全局 15 秒一次限流。文案在发送前先用模组语言包（跟随游戏语言）翻译好，客户端查不到 key 就原样显示。
        /// </summary>
        private static void SendNotice(float now)
        {
            try
            {
                if (now - LastNoticeAt < NoticeInterval) return;
                LastNoticeAt = now;
                var state = GameState.Instance;
                if (state == null) return;
                var text = Loc.T(NoticeKey);
                if (Mayday.Loc.Has(text)) state.ServerBigMessage("{0}", NoticeSeconds, new[] { text });
                else state.ServerBigMessage(text, NoticeSeconds, Array.Empty<string>());
                Plugin.LogEvent("casino", "casino-notice");
            }
            catch
            {
                // 提示失败绝不能影响传送本身。
            }
        }

        /// <summary>复刻 CasinoHall.HallBox（原方法是 private）：优先 ambience 运行时包围盒，无效时用 plan 常量。</summary>
        private static void HallBox(CasinoHall hall, out Vector3 lo, out Vector3 hi)
        {
            var amb = hall.ambience != null ? hall.ambience : hall.GetComponent<CasinoAmbience>();
            if (amb != null && amb.insideMax.x > amb.insideMin.x && amb.insideMax.z > amb.insideMin.z)
            {
                lo = amb.insideMin;
                hi = amb.insideMax;
            }
            else
            {
                lo = CasinoHallPlan.InsideMin;
                hi = CasinoHallPlan.InsideMax;
            }
        }

        /// <summary>复刻 CasinoAmbience.InsideRoom 的判定语义（入参是 hall 局部坐标）。</summary>
        private static bool InsideBox(Vector3 p, Vector3 lo, Vector3 hi)
        {
            return p.x >= lo.x && p.x <= hi.x
                && p.z >= lo.z && p.z <= hi.z
                && p.y > lo.y - 0.5f
                && p.y < hi.y;
        }
    }

    /// <summary>
    /// 赌场守卫的每帧 tick：借 GameDirector 的 Update 做检查（与 KidnapRescueTickPatch 同一挂点）。
    /// GameDirector 只在游戏场景存在，天然覆盖地面阶段（赌场所在阶段）。
    /// </summary>
    [HarmonyPatch]
    internal static class CasinoGuardTickPatch
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Mayday.Airport.GameDirector), "Update")]
        private static void Postfix()
        {
            try
            {
                CasinoAccess.Tick();
            }
            catch (Exception e)
            {
                Plugin.LogEvent("casino", "casino-tick-error " + e.GetType().Name + ": " + e.Message);
            }
        }
    }

    /// <summary>防抖状态的生命周期：房间启动 / 停止时清空（netId 会复用；开关值不重置）。</summary>
    [HarmonyPatch]
    internal static class CasinoAccessLifecyclePatch
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Plugin), "OnServerStarted")]
        private static void StartedPostfix()
        {
            CasinoAccess.Clear();
            Plugin.LogEvent("casino", "casino-state cleared on server start");
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Plugin), "OnServerStopped")]
        private static void StoppedPostfix()
        {
            CasinoAccess.Clear();
            Plugin.LogEvent("casino", "casino-state cleared on server stop");
        }
    }
}
