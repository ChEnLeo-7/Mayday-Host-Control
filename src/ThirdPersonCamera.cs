using BepInEx.Configuration;
using Mayday;
using Mayday.Flight;
using Mayday.Airport;
using Mayday.Players;
using Mayday.UI;
using System;
using HarmonyLib;
using UnityEngine;

namespace MaydayHostControl
{
    public sealed partial class Plugin
    {
        private enum ThirdPersonViewMode
        {
            Rear,
            Front
        }

        private enum ThirdPersonTargetKind
        {
            Player,
            Plane,
            GroundVehicle
        }

        internal static ConfigEntry<string> ThirdPersonKey;
        internal static ConfigEntry<string> ThirdPersonFreeLookKey;
        internal static ConfigEntry<string> CameraFlyKey;
        internal static ConfigEntry<float> CameraFlySpeed;
        internal static ConfigEntry<bool> CameraFlyPlayerControls;
        internal static ConfigEntry<string> CameraFlyControlsKey;
        internal static ConfigEntry<float> ThirdPersonFreeLookSensitivity;
        private static int ThirdPersonVirtualKey = 0x56; // V
        private static string ThirdPersonDisplay = "V";
        private static int ThirdPersonFreeLookVirtualKey = 0x43; // C
        private static string ThirdPersonFreeLookDisplay = "C";
        private static int CameraFlyVirtualKey = 0x48; // H
        private static string CameraFlyDisplay = "H";
        private static int CameraFlyControlsVirtualKey = 0x4A; // J
        private static string CameraFlyControlsDisplay = "J";
        private static bool CameraFlyControlsKeyDown;
        internal static bool ThirdPersonFreeLookActive;
        private static float ThirdPersonFreeLookYaw;
        private static float ThirdPersonFreeLookPitch;
        internal static bool CameraFlyActive;
        private static bool CameraFlyKeyDown;
        private static bool CameraFlyWasThirdPerson;
        private static PlayerRig CameraFlyRig;
        private static Mayday.UI.CrosshairWidget CachedCrosshairWidget;
        private static bool CrosshairDebugState;
        private static RectTransform CrosshairRootFallback;
        private static bool CrosshairDebugLogged;
        private static Mayday.UI.HudScreen CrosshairHudScreen;
        private static float NextCrosshairSearchAt;
        private static bool CameraFlyPreviousMotorEnabled = true;
        private static float CameraFlyYaw;
        private static float CameraFlyPitch;
        private static bool ThirdPersonKeyDown;
        private static bool ThirdPersonActive;
        private static ThirdPersonViewMode ThirdPersonMode = ThirdPersonViewMode.Rear;
        private static PlayerRig ThirdPersonRig;
        private static Camera ThirdPersonCamera;
        private static GameObject ThirdPersonCameraObject;
        private static bool ThirdPersonPreviousLocalThirdPerson;
        private static bool ThirdPersonPreviousFirstPerson = true;
        private static bool ThirdPersonPreviousHoldAnchor = true;

        internal static string ThirdPersonShortcutName => ThirdPersonDisplay;

        internal static void InitializeThirdPersonShortcut()
        {
            ThirdPersonVirtualKey = ParseBroadcastKey(ThirdPersonKey != null ? ThirdPersonKey.Value : null);
            ThirdPersonDisplay = GetVirtualKeyDisplayName(ThirdPersonVirtualKey);
            ThirdPersonFreeLookVirtualKey = ParseBroadcastKey(ThirdPersonFreeLookKey != null ? ThirdPersonFreeLookKey.Value : null);
            ThirdPersonFreeLookDisplay = GetVirtualKeyDisplayName(ThirdPersonFreeLookVirtualKey);
            CameraFlyVirtualKey = ParseBroadcastKey(CameraFlyKey != null ? CameraFlyKey.Value : null);
            CameraFlyDisplay = GetVirtualKeyDisplayName(CameraFlyVirtualKey);
            CameraFlyControlsVirtualKey = ParseBroadcastKey(CameraFlyControlsKey != null ? CameraFlyControlsKey.Value : null);
            CameraFlyControlsDisplay = GetVirtualKeyDisplayName(CameraFlyControlsVirtualKey);
        }

        internal static string ThirdPersonFreeLookShortcutName => ThirdPersonFreeLookDisplay;

        internal static void SetThirdPersonFreeLookShortcut(int virtualKey)
        {
            ThirdPersonFreeLookVirtualKey = virtualKey;
            ThirdPersonFreeLookDisplay = GetVirtualKeyDisplayName(virtualKey);
            if (ThirdPersonFreeLookKey != null)
            {
                ThirdPersonFreeLookKey.Value = virtualKey.ToString();
                Settings.Save();
            }
            GuiShortcutCapture = false;
            GuiShortcutCaptureEscapeDown = false;
            GuiShortcutCaptureTarget = 0;
            GuiStatus = Loc.T("Shortcut changed to {0}", ThirdPersonFreeLookDisplay);
            LogEvent("third-person-freelook-shortcut", "key=" + ThirdPersonFreeLookDisplay + " vk=" + virtualKey);
            RebuildContent();
        }

        internal static string CameraFlyShortcutName => CameraFlyDisplay;
        internal static string CameraFlyControlsShortcutName => CameraFlyControlsDisplay;

        internal static void SetCameraFlyShortcut(int virtualKey)
        {
            CameraFlyVirtualKey = virtualKey;
            CameraFlyDisplay = GetVirtualKeyDisplayName(virtualKey);
            if (CameraFlyKey != null)
            {
                CameraFlyKey.Value = virtualKey.ToString();
                Settings.Save();
            }
            GuiShortcutCapture = false;
            GuiShortcutCaptureEscapeDown = false;
            GuiShortcutCaptureTarget = 0;
            GuiStatus = Loc.T("Shortcut changed to {0}", CameraFlyDisplay);
            LogEvent("camera-fly-shortcut", "key=" + CameraFlyDisplay + " vk=" + virtualKey);
            RebuildContent();
        }

        internal static void SetCameraFlyControlsShortcut(int virtualKey)
        {
            CameraFlyControlsVirtualKey = virtualKey;
            CameraFlyControlsDisplay = GetVirtualKeyDisplayName(virtualKey);
            if (CameraFlyControlsKey != null)
            {
                CameraFlyControlsKey.Value = virtualKey.ToString();
                Settings.Save();
            }
            GuiShortcutCapture = false;
            GuiShortcutCaptureEscapeDown = false;
            GuiShortcutCaptureTarget = 0;
            GuiStatus = Loc.T("Shortcut changed to {0}", CameraFlyControlsDisplay);
            LogEvent("camera-fly-controls-shortcut", "key=" + CameraFlyControlsDisplay + " vk=" + virtualKey);
            RebuildContent();
        }

        internal static void SetThirdPersonShortcut(int virtualKey)
        {
            ThirdPersonVirtualKey = virtualKey;
            ThirdPersonDisplay = GetVirtualKeyDisplayName(virtualKey);
            if (ThirdPersonKey != null)
            {
                ThirdPersonKey.Value = virtualKey.ToString();
                Settings.Save();
            }
            GuiShortcutCapture = false;
            GuiShortcutCaptureEscapeDown = false;
            GuiShortcutCaptureTarget = 0;
            GuiStatus = Loc.T("Shortcut changed to {0}", ThirdPersonDisplay);
            LogEvent("third-person-shortcut", "key=" + ThirdPersonDisplay + " vk=" + virtualKey);
            RebuildContent();
        }

        internal static void TickThirdPersonToggle()
        {
            if (!NativeInput.IsGameWindowForeground()) return;
            var down = (NativeInput.GetAsyncKeyState(ThirdPersonVirtualKey) & 0x8000) != 0;
            var pressed = down && !ThirdPersonKeyDown;
            ThirdPersonKeyDown = down;
            if (ThirdPersonActive && !CanUseThirdPerson())
            {
                DisableThirdPersonView();
                return;
            }
            UpdateThirdPersonFreeLookState();
            if (!pressed) return;
            if (GuiShortcutCapture || GuiVisible || GuiClosing) return;
            if (!CanUseThirdPerson()) return;

            if (!ThirdPersonActive)
            {
                ThirdPersonMode = ThirdPersonViewMode.Rear;
                EnableThirdPersonView();
                return;
            }

            if (ThirdPersonMode == ThirdPersonViewMode.Rear)
            {
                ThirdPersonMode = ThirdPersonViewMode.Front;
                LogEvent("third-person", "mode=front");
            }
            else
            {
                DisableThirdPersonView();
            }
        }

        // 游戏原生暂停/控制台/遮罩/失焦时，Mod 相机不应继续吃鼠标。
        internal static bool NativeUiBlocksGameplay()
        {
            var root = UIRoot.Instance;
            if (root == null || root.CurrentMode != UIRoot.Mode.Game) return true;
            if (!Application.isFocused) return true;
            if (root.TopScreen != null) return true;
            if (root.Pause != null && root.Pause.IsOpen) return true;
            if (root.Console != null && root.Console.IsOpen) return true;
            return false;
        }

        private static void UpdateThirdPersonFreeLookState()
        {
            if (!ThirdPersonActive || GuiVisible || NativeUiBlocksGameplay())
            {
                ThirdPersonFreeLookActive = false;
                return;
            }
            var held = (NativeInput.GetAsyncKeyState(ThirdPersonFreeLookVirtualKey) & 0x8000) != 0;
            if (!held)
            {
                ThirdPersonFreeLookActive = false;
                return;
            }
            if (ThirdPersonFreeLookActive) return;
            ThirdPersonFreeLookActive = true;
            var camera = ThirdPersonCamera;
            if (camera == null) return;
            var target = GetThirdPersonFreeLookTarget();
            var offset = camera.transform.position - target;
            ThirdPersonFreeLookYaw = Mathf.Atan2(offset.x, offset.z) * 180f / 3.14159265f;
            ThirdPersonFreeLookPitch = -Mathf.Asin(Mathf.Clamp(offset.y / Mathf.Max(0.01f, offset.magnitude), -1f, 1f)) * 180f / 3.14159265f;
            LogEvent("third-person-freelook", "on");
        }

        private static Vector3 GetThirdPersonFreeLookTarget()
        {
            var rig = ThirdPersonRig;
            var kind = GetThirdPersonTargetKind(rig, out var target);
            if (kind == ThirdPersonTargetKind.Plane && target != null)
                return target.position + target.up * 1.4f;
            if (kind == ThirdPersonTargetKind.GroundVehicle && target != null)
                return target.position + target.up * 1.0f;
            return rig != null && rig.head != null ? rig.head.position : Vector3.zero;
        }

        private static void ApplyThirdPersonFreeLook()
        {
            var camera = ThirdPersonCamera;
            if (camera == null) return;
            var kind = GetThirdPersonTargetKind(ThirdPersonRig, out _);
            var distance = kind == ThirdPersonTargetKind.Plane ? 32f :
                kind == ThirdPersonTargetKind.GroundVehicle ? 5f : 2.8f;
            var delta = ReadThirdPersonMouseDelta();
            var sensitivity = ThirdPersonFreeLookSensitivity != null ? ThirdPersonFreeLookSensitivity.Value : 1.0f;
            ThirdPersonFreeLookYaw += delta.x * 0.03f * sensitivity;
            ThirdPersonFreeLookPitch += delta.y * 0.03f * sensitivity;
            ThirdPersonFreeLookPitch = Mathf.Clamp(ThirdPersonFreeLookPitch, -80f, 80f);
            var target = GetThirdPersonFreeLookTarget();
            var offset = Quaternion.Euler(ThirdPersonFreeLookPitch, ThirdPersonFreeLookYaw, 0f) * new Vector3(0f, 0f, distance);
            var position = target + offset;
            camera.transform.SetPositionAndRotation(position, Quaternion.LookRotation(target - position, Vector3.up));
        }

        private static bool CanUseThirdPerson()
        {
            var uiRoot = UIRoot.Instance;
            if (uiRoot == null || uiRoot.CurrentMode != UIRoot.Mode.Game) return false;
            var rig = PlayerRig.Local;
            if (rig == null || rig.viewCamera == null || rig.head == null) return false;
            var net = rig.Net;
            if (net != null && (net.IsDead || net.IsSpectator)) return false;
            return true;
        }

        private static void EnableThirdPersonView()
        {
            var rig = PlayerRig.Local;
            if (rig == null || rig.viewCamera == null || rig.head == null) return;
            ThirdPersonRig = rig;
            ThirdPersonPreviousLocalThirdPerson = Item.LocalThirdPerson;
            ThirdPersonPreviousFirstPerson = !ThirdPersonPreviousLocalThirdPerson;
            ThirdPersonPreviousHoldAnchor = rig.holdAnchorFP == null || rig.holdAnchorFP.gameObject.activeSelf;
            try
            {
                if (!EnsureThirdPersonCamera(rig)) throw new InvalidOperationException("camera clone failed");

                Item.LocalThirdPerson = true;
                // 注意：不能关 holdAnchorFP。它是第一人称手臂/持物的锚点，关掉之后
                // 第三人称（以及灵魂出窍）下连手和手里的东西都不显示了。
                // 第三人称真正要关的是 Avatar 的第一人称模式，那由 SetFirstPerson(false) 负责。
                if (rig.Avatar != null) rig.Avatar.SetFirstPerson(false);
                ThirdPersonActive = true;
                GuiStatus = Loc.T("WC.ThirdPersonOn");
                LogEvent("third-person", "enabled mode=" + ThirdPersonMode);
            }
            catch (Exception e)
            {
                ThirdPersonActive = false;
                CleanupThirdPersonCamera(rig);
                try
                {
                    Item.LocalThirdPerson = ThirdPersonPreviousLocalThirdPerson;
                    if (rig.holdAnchorFP != null) rig.holdAnchorFP.gameObject.SetActive(ThirdPersonPreviousHoldAnchor);
                    if (rig.Avatar != null) rig.Avatar.SetFirstPerson(ThirdPersonPreviousFirstPerson);
                }
                catch { }
                Log?.LogWarning("[MaydayHostControl] third person enable failed: " + e.Message);
            }
        }

        private static bool EnsureThirdPersonCamera(PlayerRig rig)
        {
            if (ThirdPersonCamera != null) return true;
            if (rig == null || rig.viewCamera == null) return false;
            var clone = UnityEngine.Object.Instantiate(rig.viewCamera.gameObject);
            ThirdPersonCameraObject = clone;
            if (ThirdPersonCameraObject == null) return false;
            ThirdPersonCameraObject.name = "HostThirdPersonCamera";
            ThirdPersonCameraObject.transform.SetParent(null, true);
            ThirdPersonCamera = ThirdPersonCameraObject.GetComponent<Camera>();
            if (ThirdPersonCamera == null)
            {
                UnityEngine.Object.Destroy(ThirdPersonCameraObject);
                ThirdPersonCameraObject = null;
                return false;
            }
            ThirdPersonCamera.enabled = true;
            var listener = ThirdPersonCameraObject.GetComponent<AudioListener>();
            if (listener != null) listener.enabled = false;
            rig.viewCamera.enabled = false;
            return true;
        }

        private static void CleanupThirdPersonCamera(PlayerRig rig)
        {
            if (ThirdPersonCameraObject != null)
            {
                try { UnityEngine.Object.Destroy(ThirdPersonCameraObject); } catch { }
                ThirdPersonCameraObject = null;
            }
            ThirdPersonCamera = null;
            try
            {
                if (rig != null && rig.viewCamera != null)
                    rig.viewCamera.enabled = true;
            }
            catch { }
        }

        private static void DisableThirdPersonView()
        {
            var rig = ThirdPersonRig;
            ThirdPersonActive = false;
            ThirdPersonFreeLookActive = false;
            ThirdPersonMode = ThirdPersonViewMode.Rear;
            try
            {
                CleanupThirdPersonCamera(rig);
                ThirdPersonRig = null;
                if (rig != null)
                {
                    Item.LocalThirdPerson = ThirdPersonPreviousLocalThirdPerson;
                    if (rig.holdAnchorFP != null) rig.holdAnchorFP.gameObject.SetActive(ThirdPersonPreviousHoldAnchor);
                    if (rig.Avatar != null) rig.Avatar.SetFirstPerson(ThirdPersonPreviousFirstPerson);
                }
            }
            catch (Exception e)
            {
                Log?.LogWarning("[MaydayHostControl] third person disable failed: " + e.Message);
            }
            LogEvent("third-person", "disabled");
        }

        internal static void TickCameraFlyToggle()
        {
            if (!NativeInput.IsGameWindowForeground()) return;
            var down = (NativeInput.GetAsyncKeyState(CameraFlyVirtualKey) & 0x8000) != 0;
            var pressed = down && !CameraFlyKeyDown;
            CameraFlyKeyDown = down;
            if (CameraFlyActive && !CanUseThirdPerson()) { DisableCameraFly(); return; }
            if (!pressed) return;
            if (GuiShortcutCapture || GuiVisible || GuiClosing) return;
            if (!CanUseThirdPerson()) return;
            if (CameraFlyActive) DisableCameraFly(); else EnableCameraFly();
        }

        internal static void TickCameraFlyControlsToggle()
        {
            if (!CameraFlyActive)
            {
                CameraFlyControlsKeyDown = false;
                return;
            }
            var down = (NativeInput.GetAsyncKeyState(CameraFlyControlsVirtualKey) & 0x8000) != 0;
            var pressed = down && !CameraFlyControlsKeyDown;
            CameraFlyControlsKeyDown = down;
            if (!pressed) return;
            var value = !(CameraFlyPlayerControls != null && CameraFlyPlayerControls.Value);
            if (CameraFlyPlayerControls != null)
            {
                CameraFlyPlayerControls.Value = value;
                Settings.Save();
            }
            // 不再需要记录/回写“冻结点位”：灵魂出窍只屏蔽操作输入，角色本身不会被钉住。
            LogEvent("camera-fly-controls", "on=" + value);
            ShowCameraFlyToast(value ? "WC.CameraFlyControlsOn" : "WC.CameraFlyControlsOff", value ? NotifyKind.Good : NotifyKind.Info);
        }

        private static void ShowCameraFlyToast(string key, NotifyKind kind)
        {
            try { Notify.Local(Loc.T(key), kind, new object[0]); } catch { }
        }

        private static void ShowCameraFlyToastText(string text, NotifyKind kind)
        {
            try { Notify.Local(text, kind, new object[0]); } catch { }
        }

        private static void EnableCameraFly()
        {
            var rig = PlayerRig.Local;
            if (rig == null || rig.viewCamera == null || rig.head == null) return;
            CameraFlyWasThirdPerson = ThirdPersonActive;
            CameraFlyRig = rig;
            var startCamera = CameraFlyWasThirdPerson && ThirdPersonCamera != null ? ThirdPersonCamera : rig.viewCamera;
            var startPosition = startCamera != null ? startCamera.transform.position : rig.head.position;
            var startRotation = startCamera != null ? startCamera.transform.rotation : rig.head.rotation;
            if (!CameraFlyWasThirdPerson)
            {
                ThirdPersonRig = rig;
                ThirdPersonPreviousLocalThirdPerson = Item.LocalThirdPerson;
                // 与 EnableThirdPersonView 对称：第一/第三人称标记必须成对记录，
                // 否则退出灵魂出窍时 Avatar 形态会用上一次会话的过期值。
                ThirdPersonPreviousFirstPerson = !ThirdPersonPreviousLocalThirdPerson;
                ThirdPersonPreviousHoldAnchor = rig.holdAnchorFP == null || rig.holdAnchorFP.gameObject.activeSelf;
                if (!EnsureThirdPersonCamera(rig))
                {
                    ThirdPersonRig = null;
                    CameraFlyRig = null;
                    return;
                }
                Item.LocalThirdPerson = true;
                // 同 EnableThirdPersonView：不要关 holdAnchorFP，否则灵魂出窍时手也不显示。
                if (rig.Avatar != null) rig.Avatar.SetFirstPerson(false);
            }
            CameraFlyPreviousMotorEnabled = rig.Motor == null || rig.Motor.enabled;
            // 不禁用 Motor：PlayerMotor 同时负责 Look/姿态/高度结算，禁掉会连带把同步朝向冻住。
            // 灵魂出窍期间角色本身不冻结，只是通过 GameInput.Blocked / Move / Look 屏蔽掉玩家操作。
            if (ThirdPersonCamera != null) ThirdPersonCamera.transform.SetPositionAndRotation(startPosition, startRotation);
            var euler = startRotation.eulerAngles;
            CameraFlyYaw = euler.y;
            CameraFlyPitch = euler.x > 180f ? euler.x - 360f : euler.x;
            CameraFlyActive = true;
            GuiStatus = Loc.T("WC.CameraFlyOn");
            var controlsAtEnable = CameraFlyPlayerControls != null && CameraFlyPlayerControls.Value;
            ShowCameraFlyToastText(Loc.T("WC.CameraFlyOn") + " · " + Loc.T(controlsAtEnable ? "WC.CameraFlyControlsOn" : "WC.CameraFlyControlsOff"), NotifyKind.Info);
            if (controlsAtEnable) ShowCameraFlyToastText(Loc.T("WC.CameraFlyControlsLocked"), NotifyKind.Warning);
            LogEvent("camera-fly", "enabled");
        }

        private static void DisableCameraFly()
        {
            CameraFlyActive = false;
            var rig = CameraFlyRig;
            if (rig != null)
            {
                // PlayerLook.Update was suppressed during free camera, so its internal yaw/pitch
                // may be stale. Seed it from the final camera pose before gameplay input resumes.
                try
                {
                    var look = rig.Look;
                    if (look != null) look.SetYawPitch(CameraFlyYaw, CameraFlyPitch);
                }
                catch (Exception e)
                {
                    Log?.LogWarning("[MaydayHostControl] camera fly look restore failed: " + e.Message);
                }

                if (rig.Motor != null) rig.Motor.enabled = CameraFlyPreviousMotorEnabled;
            }
            if (!CameraFlyWasThirdPerson)
            {
                // 即使 rig 已销毁（死亡/重生/切场景）也要清理克隆相机并还原静态开关，
                // 否则 Item.LocalThirdPerson 会漏成 true，带到下一次进游戏。
                CleanupThirdPersonCamera(rig);
                ThirdPersonRig = null;
                Item.LocalThirdPerson = ThirdPersonPreviousLocalThirdPerson;
                if (rig != null)
                {
                    if (rig.holdAnchorFP != null) rig.holdAnchorFP.gameObject.SetActive(ThirdPersonPreviousHoldAnchor);
                    if (rig.Avatar != null) rig.Avatar.SetFirstPerson(ThirdPersonPreviousFirstPerson);
                }
            }
            CameraFlyRig = null;
            CameraFlyWasThirdPerson = false;
            ShowCameraFlyToast("WC.CameraFlyOff", NotifyKind.Info);
            LogEvent("camera-fly", "disabled");
        }

        private static void ApplyCameraFlyLookOnly()
        {
            var held = (NativeInput.GetAsyncKeyState(ThirdPersonFreeLookVirtualKey) & 0x8000) != 0;
            if (!held) return;
            var camera = ThirdPersonCamera;
            if (camera == null) return;
            var delta = ReadThirdPersonMouseDelta();
            var sensitivity = ThirdPersonFreeLookSensitivity != null ? ThirdPersonFreeLookSensitivity.Value : 1.0f;
            CameraFlyYaw += delta.x * 0.03f * sensitivity;
            CameraFlyPitch += delta.y * 0.03f * sensitivity;
            CameraFlyPitch = Mathf.Clamp(CameraFlyPitch, -89f, 89f);
            camera.transform.rotation = Quaternion.Euler(CameraFlyPitch, CameraFlyYaw, 0f);
        }


        private static void ApplyCameraFly()
        {
            if (GuiVisible)
            {
                try
                {
                    Cursor.lockState = CursorLockMode.None;
                    Cursor.visible = true;
                    Mayday.GameInput.LookCaptured = false;
                }
                catch { }
                return;
            }
            // GuiClosing only pauses camera movement: it must not re-release the cursor that
            // SetGuiVisible(false) just restored, otherwise the free camera keeps a visible cursor
            // after the fade ends.
            if (GuiClosing || NativeUiBlocksGameplay()) return;

            // 重生/换载具后 PlayerRig 会换实例：继续用旧 rig 的克隆相机会出现“镜头没复位”的错位画面。
            if (CameraFlyRig != null && PlayerRig.Local != CameraFlyRig) { DisableCameraFly(); return; }
            var camera = ThirdPersonCamera;
            var rig = CameraFlyRig;
            if (camera == null || rig == null) { DisableCameraFly(); return; }
            try
            {
                if (rig.viewCamera != null) rig.viewCamera.enabled = false;
                camera.enabled = true;
                camera.depth = rig.viewCamera.depth + 10f;
            }
            catch { }

            // Motor（PlayerMotor）保持启用：PlayerLook 的姿态/朝向结算、以及
            // PlayerMotor.PublishState -> OwnerSetState / OwnerSetAct 的同步都挂在它下面。
            var motor = rig.Motor;
            if (motor != null && !motor.enabled) motor.enabled = true;
            var controls = CameraFlyPlayerControls != null && CameraFlyPlayerControls.Value;

            if (controls)
            {
                // 控制角色模式：相机不再跟随角色（保持灵魂出窍的自由视角），
                // 只是允许角色移动/转向。视角仍由原生的 PlayerLook 处理。
                return;
            }

            // 不控制角色时也**不冻结角色**：只靠屏蔽输入（GameInput.Move / Look 返回零）让角色收不到指令。
            // 这样角色仍是正常的站立/待机状态，PlayerLook.Update 照常把 lookYaw/lookPitch 同步出去，
            // PlayerMotor.Update 照常 PublishState，其他玩家看到的是一个站着的正常角色，
            // 而不是被每帧回写位姿钉死的木头人。

            var delta = ReadThirdPersonMouseDelta();
            CameraFlyYaw += delta.x * 0.06f;
            CameraFlyPitch -= delta.y * 0.06f;
            CameraFlyPitch = Mathf.Clamp(CameraFlyPitch, -89f, 89f);

            var forward = (NativeInput.GetAsyncKeyState(0x57) & 0x8000) != 0 ? 1f : 0f;
            forward -= (NativeInput.GetAsyncKeyState(0x53) & 0x8000) != 0 ? 1f : 0f;
            var right = (NativeInput.GetAsyncKeyState(0x44) & 0x8000) != 0 ? 1f : 0f;
            right -= (NativeInput.GetAsyncKeyState(0x41) & 0x8000) != 0 ? 1f : 0f;
            var up = (NativeInput.GetAsyncKeyState(0x20) & 0x8000) != 0 ? 1f : 0f;
            up -= (NativeInput.GetAsyncKeyState(0x11) & 0x8000) != 0 ? 1f : 0f;
            var rotation = Quaternion.Euler(CameraFlyPitch, CameraFlyYaw, 0f);
            var move = rotation * new Vector3(right, 0f, forward) + Vector3.up * up;
            if (move.sqrMagnitude > 0.001f)
            {
                var speed = CameraFlySpeed != null ? Mathf.Clamp(CameraFlySpeed.Value, 1f, 50f) : 8f;
                if ((NativeInput.GetAsyncKeyState(0x10) & 0x8000) != 0) speed *= 3f;
                camera.transform.position += move.normalized * speed * Time.deltaTime;
            }
            camera.transform.rotation = rotation;
        }


        private static Vector2 ReadThirdPersonMouseDelta()
        {
            var delta = Vector2.zero;
            try
            {
                var mouse = UnityEngine.InputSystem.Mouse.current;
                if (mouse != null) delta = mouse.delta.ReadValue();
            }
            catch { }
            if (delta == Vector2.zero)
            {
                try { delta = new Vector2(UnityEngine.Input.GetAxisRaw("Mouse X"), UnityEngine.Input.GetAxisRaw("Mouse Y")) * 3f; } catch { }
            }
            return Vector2.ClampMagnitude(delta, 80f);
        }

        internal static bool HideGameCrosshair
        {
            get
            {
                if (CameraFlyActive)
                {
                    if (CameraFlyPlayerControls == null || !CameraFlyPlayerControls.Value) return false;
                    return !IsThirdPersonFreeLookKeyHeld();
                }
                return ThirdPersonActive || ThirdPersonFreeLookActive;
            }
        }

        private static bool IsThirdPersonFreeLookKeyHeld()
        {
            return ThirdPersonFreeLookVirtualKey > 0 && (NativeInput.GetAsyncKeyState(ThirdPersonFreeLookVirtualKey) & 0x8000) != 0;
        }

        internal static Camera ThirdPersonCameraClone => ThirdPersonCamera;

        internal static Camera ActiveViewCamera
        {
            get
            {
                if (ThirdPersonCamera != null) return ThirdPersonCamera;
                var rig = ThirdPersonRig != null ? ThirdPersonRig : PlayerRig.Local;
                return rig != null ? rig.viewCamera : null;
            }
        }

        private static void UpdateCrosshairRoot()
        {
            // HUD 屏幕换了就丢弃旧缓存；找不到准星时按 2s 退避重试，避免每帧两次全场景搜索。
            var hudNow = Mayday.UI.HudScreen.Current;
            if (hudNow != CrosshairHudScreen)
            {
                CrosshairHudScreen = hudNow;
                CachedCrosshairWidget = null;
                CrosshairRootFallback = null;
                CrosshairDebugLogged = false;
                NextCrosshairSearchAt = 0f;
            }
            if (CachedCrosshairWidget == null)
            {
                try
                {
                    var screen = Mayday.UI.HudScreen.Current;
                    if (screen != null)
                    {
                        var field = typeof(Mayday.UI.HudScreen).GetField("crosshair", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                        CachedCrosshairWidget = field != null ? field.GetValue(screen) as Mayday.UI.CrosshairWidget : null;
                    }
                }
                catch { }
            }
            if (CrosshairRootFallback == null && CachedCrosshairWidget != null) CrosshairRootFallback = CachedCrosshairWidget.Root;
            if (CrosshairRootFallback == null && Time.unscaledTime >= NextCrosshairSearchAt)
            {
                NextCrosshairSearchAt = Time.unscaledTime + 2f;
                try
                {
                    var named = UnityEngine.GameObject.Find("Crosshair");
                    if (named != null) CrosshairRootFallback = named.GetComponent<RectTransform>();
                    if (CrosshairRootFallback == null)
                    {
                        var namedWidget = UnityEngine.GameObject.Find("CrosshairWidget");
                        if (namedWidget != null) CrosshairRootFallback = namedWidget.GetComponent<RectTransform>();
                    }
                }
                catch { }
            }
            if (CrosshairRootFallback != null)
            {
                var hide = HideGameCrosshair;
                CrosshairRootFallback.gameObject.SetActive(!hide);
                if (CrosshairDebugState != hide)
                {
                    CrosshairDebugState = hide;
                    LogEvent("crosshair-debug", "hide=" + hide + " root=" + CrosshairRootFallback.name);
                }
            }
            else if (!CrosshairDebugLogged)
            {
                CrosshairDebugLogged = true;
                LogEvent("crosshair-debug", "rootMissing");
            }
        }

        internal static void ReleaseFreeCameraInput()
        {
            if (!CameraFlyActive) return;
            try
            {
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
                Mayday.GameInput.LookCaptured = false;
            }
            catch { }
        }

        internal static void TickThirdPersonCameraLate()
        {
            UpdateCrosshairRoot();
            if (CameraFlyActive) { ApplyCameraFly(); return; }
            if (!ThirdPersonActive) return;
            if (NativeUiBlocksGameplay()) return;
            var rig = ThirdPersonRig;
            if (rig == null || ThirdPersonCamera == null || rig.head == null)
            {
                DisableThirdPersonView();
                return;
            }

            try
            {
                if (rig.viewCamera != null) rig.viewCamera.enabled = false;
                if (ThirdPersonCamera != null)
                {
                    ThirdPersonCamera.enabled = true;
                    ThirdPersonCamera.depth = rig.viewCamera.depth + 10f;
                }
            }
            catch { }

            if (ThirdPersonFreeLookActive)
            {
                ApplyThirdPersonFreeLook();
                return;
            }

            var targetKind = GetThirdPersonTargetKind(rig, out var target);
            if (targetKind == ThirdPersonTargetKind.Plane)
            {
                if (ThirdPersonMode == ThirdPersonViewMode.Front)
                {
                    if (ApplyPilotView(true)) return;
                }
                else
                {
                    ApplyPilotRearChase();
                    return;
                }
            }
            else if (targetKind == ThirdPersonTargetKind.GroundVehicle && target != null)
            {
                if (ThirdPersonMode == ThirdPersonViewMode.Front)
                    ApplyVehicleView(target, true);
                else
                    ApplyVehicleView(target, false);
                return;
            }

            if (ThirdPersonMode == ThirdPersonViewMode.Front)
                ApplyFrontView(rig);
            else
                ApplyRearView(rig);
        }

        private static ThirdPersonTargetKind GetThirdPersonTargetKind(PlayerRig rig, out Transform target)
        {
            target = null;
            try
            {
                var seating = rig != null ? rig.Seating : null;
                if (seating == null || !seating.IsSeated) return ThirdPersonTargetKind.Player;
                if (seating.IsPilotSeat)
                {
                    var flight = PlaneFlight.Instance;
                    target = flight != null ? flight.transform : null;
                    return target != null ? ThirdPersonTargetKind.Plane : ThirdPersonTargetKind.Player;
                }

                var seat = seating.Seat;
                var current = seat != null ? seat.SitAnchor : null;
                for (var depth = 0; current != null && depth < 8; depth++, current = current.parent)
                {
                    var vehicle = current.GetComponent<DrivableVehicle>();
                    if (vehicle != null)
                    {
                        target = vehicle.transform;
                        return ThirdPersonTargetKind.GroundVehicle;
                    }
                }
            }
            catch { }
            return ThirdPersonTargetKind.Player;
        }

        private static bool IsSeated(PlayerRig rig)
        {
            try
            {
                var seating = rig.Seating;
                return seating != null && seating.IsSeated;
            }
            catch { return false; }
        }

        private static bool IsPilotSeated(PlayerRig rig)
        {
            try
            {
                var seating = rig.Seating;
                return seating != null && seating.IsSeated && seating.IsPilotSeat;
            }
            catch
            {
                return false;
            }
        }

        private static bool ApplyPilotView(bool front)
        {
            try
            {
                var flight = PlaneFlight.Instance;
                if (flight == null) return false;
                var plane = flight.transform;
                var center = plane.position + plane.up * 1.4f;
                var position = front
                    ? center + plane.forward * 28f + plane.up * 9f
                    : center - plane.forward * 42f + plane.up * 22f;
                var lookPoint = front ? center : center + plane.up * 2f;
                var rotation = Quaternion.LookRotation(lookPoint - position, plane.up);
                ThirdPersonCamera.transform.SetPositionAndRotation(position, rotation);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void ApplyPilotRearChase()
        {
            var flight = PlaneFlight.Instance;
            if (flight == null) return;
            var plane = flight.transform;
            // Pose captured in-game with the free camera: behind 27.58m, above 17.98m,
            // pitched down 16.36 degrees, expressed in the aircraft local frame.
            var localPosition = new Vector3(-0.000134f, 17.980566f, -27.576778f);
            var localRotation = Quaternion.Euler(16.364405f, 0f, 0f);
            ThirdPersonCamera.transform.SetPositionAndRotation(
                plane.TransformPoint(localPosition),
                plane.rotation * localRotation);
        }

        private static void ApplyVehicleView(Transform vehicle, bool front)
        {
            var target = vehicle.position + vehicle.up * 1.0f;
            var forward = vehicle.forward;
            var distance = front ? 4.5f : 5.5f;
            var height = front ? 1.8f : 2.2f;
            var direction = front ? forward : -forward;
            var allowed = distance;
            try
            {
                var hits = Physics.RaycastAll(target, direction, distance, ~0, QueryTriggerInteraction.Ignore);
                for (var i = 0; i < hits.Length; i++)
                {
                    var collider = hits[i].collider;
                    if (collider == null || collider.transform.IsChildOf(vehicle)) continue;
                    if (hits[i].distance < allowed) allowed = hits[i].distance;
                }
            }
            catch { }

            var clipped = allowed < distance ? Math.Max(0.8f, allowed - 0.25f) : distance;
            var position = target + direction * clipped + vehicle.up * height;
            var lookPoint = target + vehicle.up * 0.35f;
            ThirdPersonCamera.transform.SetPositionAndRotation(
                position,
                Quaternion.LookRotation(lookPoint - position, vehicle.up));
        }

        private static void ApplyCockpitRearView(PlayerRig rig)
        {
            var head = rig.head;
            var rotation = rig.viewCamera.transform.rotation;
            var forward = rotation * Vector3.forward;
            var up = rotation * Vector3.up;
            var position = head.position - forward * 2.0f + up * 0.7f;
            var lookPoint = head.position + forward * 4f + up * 0.1f;
            ThirdPersonCamera.transform.SetPositionAndRotation(position, Quaternion.LookRotation(lookPoint - position, Vector3.up));
        }
        private static void ApplyRearView(PlayerRig rig)
        {
            var head = rig.head;
            var rotation = rig.viewCamera.transform.rotation;
            var forward = rotation * Vector3.forward;
            var up = rotation * Vector3.up;
            const float distance = 2.8f;
            const float height = 0.25f;

            var allowed = distance;
            try
            {
                var hits = Physics.RaycastAll(head.position, -forward, distance, ~0, QueryTriggerInteraction.Ignore);
                for (var i = 0; i < hits.Length; i++)
                {
                    var collider = hits[i].collider;
                    if (collider == null) continue;
                    if (collider.transform.IsChildOf(rig.transform)) continue;
                    if (hits[i].distance < allowed) allowed = hits[i].distance;
                }
            }
            catch { }

            var clipped = allowed < distance ? Math.Max(0.45f, allowed - 0.2f) : distance;
            ThirdPersonCamera.transform.SetPositionAndRotation(head.position - forward * clipped + up * height, rotation);
        }

        private static void ApplyFrontView(PlayerRig rig)
        {
            var head = rig.head;
            var rotation = rig.viewCamera.transform.rotation;
            var forward = rotation * Vector3.forward;
            var up = rotation * Vector3.up;
            const float distance = 2.6f;

            var allowed = distance;
            try
            {
                var hits = Physics.RaycastAll(head.position, forward, distance, ~0, QueryTriggerInteraction.Ignore);
                for (var i = 0; i < hits.Length; i++)
                {
                    var collider = hits[i].collider;
                    if (collider == null) continue;
                    if (collider.transform.IsChildOf(rig.transform)) continue;
                    if (hits[i].distance < allowed) allowed = hits[i].distance;
                }
            }
            catch { }

            var clipped = allowed < distance ? Math.Max(0.45f, allowed - 0.2f) : distance;
            var position = head.position + forward * clipped + up * 0.15f;
            var rotationToHead = Quaternion.LookRotation(head.position - position, Vector3.up);
            ThirdPersonCamera.transform.SetPositionAndRotation(position, rotationToHead);
        }

        // 说明：这里曾经为了“灵魂出窍时角色变木头人”去补丁 PlayerSync.Update 并手动调用
        // OwnerSetState。反编译确认那条路是错的——PlayerSync.Update 只处理 BOSS 安抚状态，
        // 与姿态同步无关；姿态/动作同步实际来自 PlayerMotor.Update -> PublishState
        // （内部调用 OwnerSetState / OwnerSetAct），视角同步来自 PlayerLook.Update -> OwnerSetLook。
        // 所以只要不屏蔽 PlayerLook.Update，角色就不会再被冻住，无需任何额外补丁。
    }

    [HarmonyPatch(typeof(Mayday.Players.PlayerLook), "Update")]
    internal static class ThirdPersonFreeLookPatch
    {
        private static bool Prefix()
        {
            try
            {
                // 第三人称自由视角：按住时才屏蔽，保持原行为。
                if (Plugin.ThirdPersonFreeLookActive) return false;

                // 灵魂出窍：**绝对不能**屏蔽 PlayerLook.Update。
                // 它内部会调用 PlayerSync.OwnerSetLook，把 lookYaw/lookPitch 同步给其他玩家；
                // 屏蔽它等于其他人永远收不到视角更新，角色在他们眼里就是冻死的木头人。
                // 自由镜头本身由克隆相机驱动，与这里的原生 look 结算互不干扰：
                //   - 不控制角色时 GameInput.get_Look 被屏蔽，yaw/pitch 不变 -> 姿态冻结但仍在同步；
                //   - 控制角色时 get_Look 放行，角色正常转向、按朝向移动。
                return true;
            }
            catch { return true; }
        }
    }

    [HarmonyPatch(typeof(Mayday.GameInput), "get_Blocked")]
    internal static class CameraFlyInputBlockPatch
    {
        private static bool Prefix(ref bool __result)
        {
            try
            {
                if (!Plugin.CameraFlyActive) return true;
                if (Plugin.CameraFlyPlayerControls != null && Plugin.CameraFlyPlayerControls.Value) return true;
                __result = true;
                return false;
            }
            catch { return true; }
        }
    }
    [HarmonyPatch(typeof(Mayday.GameInput), "get_Look")]
    internal static class CameraFlyLookBlockPatch
    {
        private static bool Prefix(ref Vector2 __result)
        {
            try
            {
                if (!Plugin.CameraFlyActive) return true;
                // 灵魂出窍但"控制角色"开着时，视角输入必须放行，否则角色动不了也转不了。
                if (Plugin.CameraFlyPlayerControls != null && Plugin.CameraFlyPlayerControls.Value) return true;
                __result = Vector2.zero;
                return false;
            }
            catch { return true; }
        }
    }

    [HarmonyPatch(typeof(Mayday.GameInput), "get_Move")]
    internal static class CameraFlyMoveBlockPatch
    {
        private static bool Prefix(ref Vector2 __result)
        {
            try
            {
                if (!Plugin.CameraFlyActive) return true;
                // 同 Look：控制角色开着时必须让移动输入通过，否则 WASD 完全没用。
                if (Plugin.CameraFlyPlayerControls != null && Plugin.CameraFlyPlayerControls.Value) return true;
                __result = Vector2.zero;
                return false;
            }
            catch { return true; }
        }
    }

}
