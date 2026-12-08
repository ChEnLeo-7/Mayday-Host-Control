using System;
using HarmonyLib;

namespace MaydayHostControl
{
    /// <summary>
    /// 引擎推力后端（房间页「游戏性」引擎推力行）：50%~1500% 共 10 档，默认 100%。
    ///
    /// 服务端生效链路（主机权威）：
    ///   PlaneFlight.FixedUpdate -> ServerStep（isServer 才跑）
    ///     -> MekPreStep: sim.PowerMul = FlightSkills.PowerMul     // PlaneFlight.cs:12218
    ///     -> sim.Step: num7 = num5 * 0.95f * num6 * PowerMul     // FlightSim.cs:347，无 Clamp01
    ///   Clamp01 只封 c.thrustL/R 的油门输出 0..1（FlightSim.cs:345，每台封顶 1.0），封不到倍率；
    ///   净加速度公式 FlightSim.cs:208 同样线性乘 PowerMul（阻力随 v^2 增长，极速按 TopSpeed 公式抬升）。
    ///   超速阈值同步缩放：sim.Overspeed = 90 * SpeedLimitAt(PowerMul)（FlightSim.cs:336）、
    ///   NeverExceed = 100 * SpeedLimitMul（FlightTuning.cs:111）、VmoProtect = 88 * SpeedLimitMul
    ///   （FlightAssists.cs:226）；Vne/极速 恒为 100/87.5，任何档位俯冲都仍能触发超速。
    ///
    /// 故障闸门：ThrustMul 严格大于 FaultGateMul（>200%）时，会话级关闭下面两条超速/载荷故障链，
    /// 只在主机（服务端）生效，客户端不装 mod 也不影响同步：
    ///   1) 客舱应力撕裂链：ServerStressTick -> StressLoad（HullSystem.cs:11154，唯一调用点 :11119）
    ///      -> 应力 0.8 警报 -> 1.0 撕裂（HullSystem.cs:11344 EndWarning(tear:true) ->
    ///      ServerBlowSection(Stress) -> "[Hull] stress tear"）。StressLoad postfix 置 0 后应力只衰减，
    ///      已开的警报经 warnLoadHeld 衰减走 "held: the load eased off" 干净收尾，不再累积到撕裂。
    ///   2) 超速撞击事件：Envelope 超速块（PlaneFlight.cs:15158-15165，超速持续 1s 后每 1s 一次）
    ///      -> Hazards.Raise(Collision, 0.15f) -> HullSystem.OnHazard 面板凹损（HullSystem.cs:12921-12925）。
    ///      Raise prefix 三重门：Collision + param == 0.15f（全游戏只有该超速块传这个字面量；
    ///      侧滑 PlaneFlight.cs:14766 严格 >0.15f、擦翼 >=0.3f、尾擦 0.3f、低速地面 0.4f、廊车 0.3f）
    ///      + 当前空速 > NeverExceed（PlaneTelemetry.Airspeed 每帧由 Update/WriteTelemetry 刷新）。
    ///
    /// 明确不动：引擎过热/雷击/鸟击/炸弹故障、硬着陆 Crash、擦翼/尾擦/地面碰撞、
    /// 开发者强制撕裂（dev "panels tear" 直调 ServerBlowSection 绕过应力链，保留作测试）、
    /// 超速金属嘎吱声（PlaneFlight.cs:15165 纯反馈音，不走 Hazards.Raise）。
    ///
    /// 与 GameplayTuning 同款模式：纯静态字段、会话级、不持久化，重启回 100%。
    /// </summary>
    internal static class EngineTuning
    {
        // 档位：50%、100%、150%、200%、300%、400%、600%、800%、1000%、1500%
        internal static readonly float[] PercentValues =
        {
            0.5f, 1f, 1.5f, 2f, 3f, 4f, 6f, 8f, 10f, 15f
        };

        internal static readonly string[] PercentLabels =
        {
            "50%", "100%", "150%", "200%", "300%", "400%", "600%", "800%", "1000%", "1500%"
        };

        // 默认 100%（PercentValues[1]）
        internal const int DefaultIndex = 1;

        // 故障闸门阈值：ThrustMul 严格大于它才关闭撕裂/超速撞击（200% 档本身不关）
        internal const float FaultGateMul = 2f;

        // 当前推力倍率，会话级（同 GameplayTuning：不落盘，重启回默认）
        internal static float ThrustMul = 1f;

        // StressLoad postfix 每个服务端物理步维护的闸门状态（只用于沿变化打一次日志）
        internal static bool StressGateOff;

        // 超速撞击拦截的日志状态与会话计数（OverspeedHazardGatePatch 维护）
        internal static bool HazardGateLogged;
        internal static int HazardSuppressed;

        /// <summary>把倍率映射为档位下标；未命中回默认档。</summary>
        internal static int IndexOf(float value)
        {
            for (int i = 0; i < PercentValues.Length; i++)
            {
                if (Math.Abs(PercentValues[i] - value) < 0.001f)
                {
                    return i;
                }
            }

            return DefaultIndex;
        }

        /// <summary>选择器回调：选中立即生效（下一步服务端物理即用新倍率），无需点保存。</summary>
        internal static void ApplyThrust(int index)
        {
            if (index < 0 || index >= PercentValues.Length)
            {
                return;
            }

            float mul = PercentValues[index];
            ThrustMul = mul;
            // 日志同时带档位与故障闸门状态，测试时直接 grep "engine-thrust"
            Plugin.LogEvent("engine-thrust", "percent=" + (mul * 100f).ToString("0") + "% fault-gate="
                + (mul > FaultGateMul ? "OFF" : "ON"));
        }
    }

    /// <summary>
    /// FlightSkills.PowerMul 是全机推力的唯一乘数源头：
    ///   - MekPreStep 每个服务端物理步写入 sim.PowerMul（FlightSim.Step 里线性相乘出推力加速度）
    ///   - 自动驾驶油门解算（LevelDrag / (1.9f * ThrustFactor * PowerMul)）除以它，同步自洽
    ///   - 超速/Vmo 阈值走 SpeedLimitAt(PowerMul)，随档位抬高
    /// 因此 postfix 只乘一次倍率即可覆盖整条链路，且主机权威、客户端无需装 mod 也不失同步
    /// （客户端不跑 ServerStep，物理状态由主机镜像）。
    /// </summary>
    [HarmonyPatch]
    internal static class EnginePowerPatch
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Mayday.Flight.FlightSkills), "get_PowerMul")]
        private static void PostScalePowerMul(ref float __result)
        {
            try
            {
                float mul = EngineTuning.ThrustMul;
                if (mul > 0f && Math.Abs(mul - 1f) > 0.001f)
                {
                    __result *= mul;
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// >200% 关闭客舱应力撕裂链：StressLoad 是应力增益的唯一来源（HullSystem.cs:11119 唯一调用点），
    /// 置 0 后应力只衰减、警报自然收尾、永不撕裂；引擎过热/雷击/鸟击/炸弹等其它 BlowCause
    /// 不经过这条链，完全不受影响。仅 ServerStressTick（[Server]）调用，天然主机权威。
    /// </summary>
    [HarmonyPatch]
    internal static class CabinStressGatePatch
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Mayday.Systems.HullSystem), "StressLoad")]
        private static void PostZeroStressLoad(ref float __result)
        {
            try
            {
                bool off = EngineTuning.ThrustMul > EngineTuning.FaultGateMul;
                if (off)
                {
                    __result = 0f;
                    if (!EngineTuning.StressGateOff)
                    {
                        EngineTuning.StressGateOff = true;
                        Plugin.LogEvent("engine-thrust", "cabin-stress gate=OFF thrust="
                            + (EngineTuning.ThrustMul * 100f).ToString("0") + "%");
                    }
                }
                else if (EngineTuning.StressGateOff)
                {
                    EngineTuning.StressGateOff = false;
                    Plugin.LogEvent("engine-thrust", "cabin-stress gate=ON thrust="
                        + (EngineTuning.ThrustMul * 100f).ToString("0") + "%");
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// >200% 拦截超速撞击事件：只拦 Envelope 超速块那一条 Raise(Collision, 0.15f)（PlaneFlight.cs:15164），
    /// 其余 Collision（擦翼/尾擦/侧滑/地面）与故障、鸟击照常派发；拦下时 return false 跳过全部
    /// OnHazard 订阅者——面板凹损（HullSystem.cs:12921）与故障保险丝（FailureDirector hazardHold）
    /// 都不再触发，没有损伤也就不需要保险丝。
    /// </summary>
    [HarmonyPatch]
    internal static class OverspeedHazardGatePatch
    {
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Mayday.Hazards), "Raise")]
        private static bool Prefix(Mayday.HazardType t, float param)
        {
            try
            {
                bool overspeedEvent = t == Mayday.HazardType.Collision
                    && param == 0.15f
                    && Mayday.PlaneTelemetry.Airspeed > Mayday.Flight.FlightTuning.NeverExceed;
                if (overspeedEvent && EngineTuning.ThrustMul > EngineTuning.FaultGateMul)
                {
                    if (!EngineTuning.HazardGateLogged)
                    {
                        EngineTuning.HazardGateLogged = true;
                        EngineTuning.HazardSuppressed = 0;
                        Plugin.LogEvent("engine-thrust", "overspeed-hazard gate=OFF thrust="
                            + (EngineTuning.ThrustMul * 100f).ToString("0") + "%");
                    }

                    EngineTuning.HazardSuppressed++;
                    Plugin.LogEvent("engine-thrust", "overspeed-hazard suppressed n="
                        + EngineTuning.HazardSuppressed);
                    return false;
                }

                if (EngineTuning.HazardGateLogged && EngineTuning.ThrustMul <= EngineTuning.FaultGateMul)
                {
                    EngineTuning.HazardGateLogged = false;
                    EngineTuning.HazardSuppressed = 0;
                }

                return true;
            }
            catch
            {
                return true;
            }
        }
    }
}
