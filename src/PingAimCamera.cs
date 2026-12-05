using System;
using HarmonyLib;
using Mayday.Players;
using UnityEngine;

namespace MaydayHostControl
{
    public sealed partial class Plugin
    {
        // 只在 Mod 自己的相机（第三人称/自由相机）里生效；第一人称和幽灵不参与，保持原版行为。
        internal static bool UsingModCamera
        {
            get
            {
                var mod = ThirdPersonCameraClone;
                if (mod == null || !mod.isActiveAndEnabled) return false;
                if (!ThirdPersonActive && !CameraFlyActive) return false;
                var rig = PlayerRig.Local;
                var net = rig != null ? rig.Net : null;
                return net == null || (!net.IsDead && !net.IsSpectator);
            }
        }

        // 不碰 PingAim.Resolve 的参数，也不重写发送流程：
        // 在 SendPing 执行期间把本地玩家的 ViewTransform 临时指向 Mod 相机，
        // 原版就会用相机的位置/朝向做射线解算；其余冷却、击晕、音效、标签、贴地全部原样保留。
        [HarmonyPatch(typeof(Mayday.Players.PlayerEmotes), "SendPing")]
        internal static class PingCameraTransformPatch
        {
            [ThreadStatic] private static Transform SavedViewTransform;
            [ThreadStatic] private static bool Swapped;

            private static void Prefix(Mayday.PlayerNet net)
            {
                SavedViewTransform = null;
                Swapped = false;
                if (net == null || !UsingModCamera) return;
                var cam = ThirdPersonCameraClone;
                if (cam == null) return;
                try
                {
                    SavedViewTransform = net.ViewTransform;
                    net.ViewTransform = cam.transform;
                    Swapped = true;
                    LogEvent("ping-camera", "cam=" + cam.name + " swapped=true");
                }
                catch (Exception e)
                {
                    Log?.LogWarning("[MaydayHostControl] ping camera swap failed: " + e.Message);
                    Restore(net);
                }
            }

            // 官方 1.x 把 PingAim 及其嵌套 Kind 收了可见性，这里不再读取返回值（原用途只是日志）。
            private static void Postfix(Mayday.PlayerNet net, bool send)
            {
                LogEvent("ping-send", "send=" + send + " swapped=" + Swapped);
                Restore(net);
            }

            private static void Finalizer(Mayday.PlayerNet net)
            {
                Restore(net);
            }

            private static void Restore(Mayday.PlayerNet net)
            {
                if (!Swapped) return;
                Swapped = false;
                try
                {
                    if (net != null) net.ViewTransform = SavedViewTransform;
                }
                catch { }
                SavedViewTransform = null;
            }
        }

        // --- 临时诊断日志：用来确认 ping 走到哪一步，定位完可删 ---
        [HarmonyPatch(typeof(Mayday.Players.PlayerSync), "OwnerPing")]
        internal static class PingOwnerProbe
        {
            private static void Prefix(Vector3 scenePos, string label)
            {
                LogEvent("ping-owner", "label=" + (label ?? "") + " scene=" + scenePos.x.ToString("0.##") + "," + scenePos.y.ToString("0.##") + "," + scenePos.z.ToString("0.##"));
            }
        }

        [HarmonyPatch(typeof(Mayday.Players.PlayerSync), "RpcPing")]
        internal static class PingRpcProbe
        {
            private static void Prefix(string label)
            {
                LogEvent("ping-rpc", "label=" + (label ?? ""));
            }
        }

        [HarmonyPatch(typeof(Mayday.UI.PingWidget), "Add")]
        internal static class PingWidgetProbe
        {
            private static void Prefix(string label)
            {
                LogEvent("ping-widget", "label=" + (label ?? ""));
            }
        }

        private static bool CameraFlyPingDown;
        private static float NextCameraFlyPingAt;

        // 同一状态下把原版 HandlePing 关掉，避免“原版也发一次 + 手动再发一次”；
        // 只有在输入确实被屏蔽（Blocked=true）时才关，Blocked=false 时仍交给原版。
        [HarmonyPatch(typeof(Mayday.Players.PlayerEmotes), "HandlePing")]
        internal static class CameraFlyHandlePingGate
        {
            private static bool Prefix()
            {
                if (!CameraFlyActive) return true;
                if (CameraFlyPlayerControls != null && CameraFlyPlayerControls.Value) return true;
                return !Mayday.GameInput.Blocked;
            }
        }

        // 灵魂出窍 + 角色控制关闭时，游戏会屏蔽输入，原版 HandlePing 根本不会跑；
        // 这里直接读中键，用自由相机射线解算并发送，走和原版一样的 OwnerPing。
        internal static void TickCameraFlyPing()
        {
            try
            {
                if (!CameraFlyActive)
                {
                    CameraFlyPingDown = false;
                    return;
                }
                if (!NativeInput.IsGameWindowForeground())
                {
                    CameraFlyPingDown = false;
                    return;
                }
                if (CameraFlyPlayerControls != null && CameraFlyPlayerControls.Value)
                {
                    // 角色控制开着时交给原版，避免双发
                    CameraFlyPingDown = false;
                    return;
                }
                if (!Mayday.GameInput.Blocked)
                {
                    // 游戏输入没被屏蔽时也交给原版
                    CameraFlyPingDown = false;
                    return;
                }
                if (GuiVisible || GuiShortcutCapture || GuiClosing || NativeUiBlocksGameplay())
                {
                    CameraFlyPingDown = false;
                    return;
                }

                var down = (NativeInput.GetAsyncKeyState(0x04) & 0x8000) != 0 || Mayday.GameInput.PingDown;
                var pressed = down && !CameraFlyPingDown;
                CameraFlyPingDown = down;
                if (!pressed || Time.time < NextCameraFlyPingAt) return;

                var rig = PlayerRig.Local;
                var net = rig != null ? rig.Net : null;
                var cam = ThirdPersonCameraClone;
                if (rig == null || net == null || cam == null) return;
                if (net.IsDead || net.IsSpectator || net.IsStunned) return;
                var sync = rig.Sync;
                if (sync == null) return;

                // 官方 1.x 收起 PingAim 且删除 PlayerSync.OwnerPing：改由官方 SendPing 发出标点，
                // 期间本文件的 Prefix 会把玩家视点临时指向 Mod 相机，射线仍从相机出发。
                if (!TrySendOfficialPing(net, sync)) return;
                NextCameraFlyPingAt = Time.time + 0.35f;
                LogEvent("ping-camera", "cam=" + cam.name + " manual=true");
            }
            catch (Exception e)
            {
                CameraFlyPingDown = false;
                Log?.LogWarning("[MaydayHostControl] camera fly ping failed: " + e.Message);
            }
        }
    }
}
