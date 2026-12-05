using System;
using HarmonyLib;

namespace MaydayHostControl
{
    // 房间页「游戏性」选项的后端：只改服务端真在用的那几个静态/难度参数，
    // 不动任何 SyncVar，所以不会破坏联机一致性。
    //
    // 三个旋钮对应游戏自己的实现：
    //   乘客食欲     -> DirectorCore.Scale("pax.request")   （除以倍率 = 间隔变短 = 更常要吃的渴的）
    //   去厕所频率   -> DirectorCore.Scale("pax.bladder")   （除以倍率 = bladderMul 变大 = 更快憋不住）
    //   乘客抽烟人数 -> PaxSmokeTuning.CapSmall / CapBig    （按默认上限等比缩放）
    internal static class GameplayTuning
    {
        // 档位：25% / 50% / 100% / 150%，100% = 游戏原始数值
        internal static readonly float[] PercentValues = { 0.25f, 0.5f, 1f, 1.5f };
        internal static readonly string[] PercentLabels = { "25%", "50%", "100%", "150%" };
        internal const int DefaultIndex = 2;

        internal static float AppetiteMul = 1f;
        internal static float ToiletMul = 1f;
        internal static float SmokerMul = 1f;

        internal static int IndexOf(float value)
        {
            for (var i = 0; i < PercentValues.Length; i++)
                if (Math.Abs(PercentValues[i] - value) < 0.001f) return i;
            return DefaultIndex;
        }

        // 游戏默认是「机组<3 人时 2 个上限里的 1 个、>=3 人时 2 个」：
        // CapSmall 基准 1、CapBig 基准 2，按百分比等比缩放后四舍五入（0 = 禁止抽烟）。
        private static int ScaleCap(float baseCap, float mul)
        {
            var value = (int)Math.Round(baseCap * mul, MidpointRounding.AwayFromZero);
            return Math.Max(0, Math.Min(99, value));
        }

        internal static void ApplyAppetite(int index)
        {
            if (index < 0 || index >= PercentValues.Length) return;
            AppetiteMul = PercentValues[index];
            Plugin.LogEvent("gameplay-appetite", "percent=" + (AppetiteMul * 100f).ToString("0") + "%");
        }

        internal static void ApplyToilet(int index)
        {
            if (index < 0 || index >= PercentValues.Length) return;
            ToiletMul = PercentValues[index];
            Plugin.LogEvent("gameplay-toilet", "percent=" + (ToiletMul * 100f).ToString("0") + "%");
        }

        internal static void ApplySmoker(int index)
        {
            if (index < 0 || index >= PercentValues.Length) return;
            SmokerMul = PercentValues[index];
            try
            {
                var small = ScaleCap(1f, SmokerMul);
                var big = ScaleCap(2f, SmokerMul);
                Mayday.Passengers.PaxSmokeTuning.CapSmall = small;
                Mayday.Passengers.PaxSmokeTuning.CapBig = big;
                Plugin.LogEvent("gameplay-smoker",
                    "percent=" + (SmokerMul * 100f).ToString("0") + "% small=" + small + " big=" + big);
            }
            catch (Exception e)
            {
                Plugin.LogEvent("gameplay-smoker-error", e.GetType().Name + ": " + e.Message);
            }
        }
    }

    // DirectorCore.Scale 是全机唯一的需求/膀胱难度入口：
    //   PassengerDirector.BuildEnv: e.crewMul = Scale("pax.request")
    //                               e.bladderMul = reliefMul / Scale("pax.bladder")
    // 在返回处按倍率缩放即可同时影响所有乘客，且不碰别的事件键。
    [HarmonyPatch]
    internal static class GameplayScalePatch
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Mayday.DirectorCore), "Scale")]
        private static void PostScale(string __0, ref float __result)
        {
            try
            {
                if (__0 == null) return;
                if (__0 == "pax.request")
                {
                    var mul = GameplayTuning.AppetiteMul;
                    if (mul > 0.01f && Math.Abs(mul - 1f) > 0.001f) __result /= mul;
                }
                else if (__0 == "pax.bladder")
                {
                    var mul = GameplayTuning.ToiletMul;
                    if (mul > 0.01f && Math.Abs(mul - 1f) > 0.001f) __result /= mul;
                }
            }
            catch { }
        }
    }
}
