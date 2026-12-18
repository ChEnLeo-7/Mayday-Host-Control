using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using Newtonsoft.Json.Linq;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using Mayday.UI;
using Mirror;
using TMPro;
using Steamworks;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;

namespace MaydayHostControl
{
    public sealed partial class Plugin
    {
        private static bool GuiVisible;
        private static int GuiTab;
        private static string GuiStatus = string.Empty;
        private static string GuiConfirmRecoveryId;
        private static string GuiConfirmDeleteId;
        private static string GuiRoomNameInput = string.Empty;
        private static int GuiSavePage;
        private static bool GuiShortcutDown;
        private static bool GuiEscapeDown;
        private static bool GuiShortcutCapture;
        private static bool GuiShortcutCaptureEscapeDown;
        private static int GuiShortcutCaptureTarget;
        private static UIToggle CameraFlyControlsToggle;
        private static int CameraFlyControlsRefreshFrame = -1;
        private static UIToggle ForceAutopilotToggle;
        private static int ForceAutopilotRefreshFrame = -1;
        private static int PanelShortcutVirtualKey = 0x77;
        private static string PanelShortcutDisplay = "F8";
        private static int SuppressBackThroughFrame = -1;
        private static bool CursorReconcilePending;
        private static RectTransform GuiRoot;
        private static RectTransform GuiCardRoot;
        private static RectTransform GuiFooterRoot;
        private static TMP_Text GuiSubtitleLabel;
        private static CanvasGroup GuiCanvasGroup;
        private static bool GuiClosing;
        private static int GuiClosingFrame = -1;
        private static bool GuiLanguageRefreshPending;

        // ---- Update check (自有对象桶 mods/Mayday-Host-Control/) --------------
        // 更新源已从 GitHub 换成自有 S3 桶：mods 桶 Mayday-Host-Control/ 文件夹，
        // version.json 描述最新包、包与它同目录；S3 只能走 curl --aws-sigv4（见 ReportMod.cs）。
        private const string UpdateBucket = "mods";
        private const string UpdatePrefix = "Mayday-Host-Control/";
        private const string UpdateVersionKey = UpdatePrefix + "version.json";

        private enum UpdateCheckStatus { NotChecked, Checking, UpToDate, Available, NoRelease, Failed, Downloading, Installed }

        private static readonly object UpdateGate = new();
        private static UpdateCheckStatus UpdateStatus = UpdateCheckStatus.NotChecked;
        private static string UpdateLatestVersion = string.Empty;
        private static string UpdateReleaseUrl = string.Empty;
        private static string UpdateAssetUrl = string.Empty;
        private static string UpdateAssetName = string.Empty;
        private static string UpdateError = string.Empty;
        private static DateTime UpdateCheckedUtc;
        private static bool UpdateAutoCheckDone;
        // 装完自动关游戏：install worker 置时间戳，主线程 OnUpdate 到点 Application.Quit()
        //（与游戏主菜单退出同一路径，保存挂 Unity 退出事件）。
        private static volatile bool UpdateQuitPending;
        private static int UpdateQuitAtTick;
        private static volatile bool UpdateRefreshPending;
        private static bool LastHostImmediateReviveAvailable;
        private static RectTransform GuiContent;
        private static RectTransform GuiPageContent;
        private static RectTransform GuiItemsContent;
        private static ScrollRect GuiMainScroll;
        private static CanvasGroup GuiContentVisibility;
        private static RectTransform GuiScreenLayer;
        private static UIButton[] GuiNavButtons;
        private static UIButton PauseMenuButton;
        private static UIButton MainMenuHostButton;
        private static UIScreen SourceMainMenuScreen;
        private static bool MainMenuHidden;
        private static bool PanelOpenedForDefaults;

        private static bool CanConfigureNextRoom => UIRoot.Instance != null &&
            UIRoot.Instance.CurrentMode == UIRoot.Mode.Menu && !NetworkServer.active && !NetworkClient.active;
        private static bool IsSoloGame => UIRoot.Instance != null && UIRoot.Instance.CurrentMode == UIRoot.Mode.Game &&
            !NetworkServer.active && !NetworkClient.active;
        private static bool CanUseHostPages => NetworkServer.activeHost || CanConfigureNextRoom || IsSoloGame;
        private static bool IsMemberSession => !CanUseHostPages;
        private static bool CanOpenPanel => CanUseHostPages ||
            (NetworkClient.active && UIRoot.Instance != null && UIRoot.Instance.CurrentMode == UIRoot.Mode.Game);
        private static bool IsTabAvailable(int tab)
        {
            // 帮助页是纯信息页（捐赠/说明），不含任何房主数据，三种会话都放行。
            if (CanConfigureNextRoom) return tab == 2 || tab == SettingsTabIndex || tab == HelpTabIndex;
            if (CanUseHostPages) return true;
            return tab == 0 || tab == SettingsTabIndex || tab == HelpTabIndex;
        }
        private static bool CurrentJoinAllowed => PanelOpenedForDefaults ? (DefaultRoomJoinable?.Value ?? true) : ManualJoinAllowed;

        private static void RefreshLobbyServiceReference()
        {
            var service = Plugin.ResolveSteamLobbyService();
            if (service != null) LobbyService = service;
        }
        private static Mayday.UI.PauseScreen SourcePauseScreen;
        private static UIScreen UnderlyingTopScreen;
        private static bool PauseScreenHidden;
        private static float PauseGroupAlphaStored = 1f;
        private static bool PauseGroupInteractableStored = true;
        private static bool PauseGroupRaycastsStored = true;
        private static bool OpenedFromPauseMenu;
        private static bool RestoreGameplayCursorWhenUncovered;
        private static string PendingCapacityText;
        private static string RoomVisibilityPending;
        private static bool RoomJoinablePending;
        private static UISelector RoomVisibilitySelector;
        private static UIToggle RoomPaintToggle;
        private static TMP_InputField RoomNameInputField;
        private static TMP_InputField CapacityInputField;
        private static TMP_InputField RoomPasswordField;
        private static TMP_InputField MoneyInputField;
        private static string PendingMoneyText;
        private static bool MoneyWasFocused;
        private static TMP_InputField MilesInputField;
        private static string PendingMilesText;
        private static UIButton RoomPasswordEyeButton;
        private static bool RoomPasswordShown;
        private static string RoomPasswordDraft = string.Empty;
        private static UIButton SaveRoomChangesButton;
        private static bool RoomPendingActive;
        private static bool RoomPaintPending;
        private static string RoomBaselineName = string.Empty;
        private static string RoomBaselineCapacity = string.Empty;
        private static string RoomBaselineVisibility = string.Empty;
        private static string RoomBaselinePassword = string.Empty;
        private static string RoomBaselineMoney = string.Empty;
        private static string RoomBaselineMiles = string.Empty;
        private static bool RoomBaselineJoinable;
        private static bool RoomBaselinePaint;
        private static string SelectedGrantSteamId = string.Empty;
        private sealed class GrantTarget
        {
            public string Key;
            public string Name;
            public Mayday.PlayerNet Player;
        }
        private static UIToggle RoomJoinableToggle;
        private static int RoomJoinableVisualRefreshFrame = -1;
        private static bool RoomNameWasFocused;
        private static bool CapacityWasFocused;
        private static bool RoomPasswordWasFocused;
        private static bool RoomInputBlurRefreshPending;
        private static UIButton EliminateAllFooterButton;
        private static UIButton KickAllFooterButton;
        private static UIButton RespawnAllFooterButton;
        private static UIButton CloseFooterButton;
        private static bool GuiMouseDown;
        private static float NextOverviewRefreshTime;
        private static TMP_Text OverviewOnlineValue;
        private static TMP_Text OverviewCapacityValue;
        private static TMP_Text OverviewCapacityDetail;
        private static TMP_Text OverviewJoinableValue;
        private static TMP_Text OverviewFlightPhaseValue;
        private static TMP_Text OverviewFlightLegValue;
        private static TMP_Text OverviewMoneyValue;

        // 页签索引：0 总览 / 1 玩家 / 2 房间 / 3 物品 / 4 设置 / 5 帮助（最后一栏新增）。
        private static readonly string[] GuiTabs = { "Overview", "Players", "Room", "Items", "Settings", "Help" };
        private const int HelpTabIndex = 5;

        private static class NativeInput
        {
            internal struct Point
            {
                public int X;
                public int Y;
            }

            private struct Rect
            {
                public int Left;
                public int Top;
                public int Right;
                public int Bottom;
            }

            [DllImport("user32.dll")]
            internal static extern short GetAsyncKeyState(int virtualKey);

            [DllImport("user32.dll")]
            private static extern IntPtr GetForegroundWindow();

            [DllImport("user32.dll")]
            private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

            [DllImport("imm32.dll")]
            private static extern IntPtr ImmGetContext(IntPtr window);

            [DllImport("imm32.dll", CharSet = CharSet.Unicode)]
            private static extern int ImmGetCompositionStringW(IntPtr context, uint index, IntPtr buffer, uint length);

            [DllImport("imm32.dll")]
            private static extern bool ImmReleaseContext(IntPtr window, IntPtr context);

            internal static bool HasImeComposition()
            {
                var window = GetForegroundWindow();
                if (window == IntPtr.Zero) return false;
                var context = ImmGetContext(window);
                if (context == IntPtr.Zero) return false;
                try { return ImmGetCompositionStringW(context, 0x0008, IntPtr.Zero, 0) > 0; }
                finally { ImmReleaseContext(window, context); }
            }

            internal static bool IsGameWindowForeground()
            {
                try
                {
                    var handle = NativeWindow.GameWindowHandle();
                    var foreground = GetForegroundWindow();
                    if (foreground == IntPtr.Zero) return false;
                    if (handle != IntPtr.Zero && foreground == handle) return true;
                    GetWindowThreadProcessId(foreground, out var processId);
                    return processId == NativeWindow.CurrentProcessId();
                }
                catch { return false; }
            }

            [DllImport("user32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool GetCursorPos(out Point point);

            [DllImport("user32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool ScreenToClient(IntPtr window, ref Point point);

            [DllImport("user32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool GetClientRect(IntPtr window, out Rect rect);

            internal static bool TryGetCursorPosition(out Vector2 position)
            {
                position = default;
                var window = NativeWindow.GameWindowHandle();
                if (window == IntPtr.Zero || !GetCursorPos(out var point) ||
                    !ScreenToClient(window, ref point) || !GetClientRect(window, out var rect)) return false;

                var clientWidth = rect.Right - rect.Left;
                var clientHeight = rect.Bottom - rect.Top;
                var screenWidth = Screen.width;
                var screenHeight = Screen.height;
                if (clientWidth <= 0 || clientHeight <= 0 || screenWidth <= 0 || screenHeight <= 0) return false;

                position = new Vector2(
                    point.X * ((float)screenWidth / clientWidth),
                    (clientHeight - point.Y) * ((float)screenHeight / clientHeight));
                return true;
            }
        }

        internal static string PanelShortcutName => PanelShortcutDisplay;

        internal static void InitializePanelShortcut()
        {
            var configured = OpenPanelKey?.Value?.Trim() ?? "F8";
            if (int.TryParse(configured, out var virtualKey) && virtualKey >= 1 && virtualKey <= 255)
                PanelShortcutVirtualKey = virtualKey;
            else if (configured.Length >= 2 && (configured[0] == 'F' || configured[0] == 'f') &&
                     int.TryParse(configured.Substring(1), out var function) && function >= 1 && function <= 12)
                PanelShortcutVirtualKey = 0x70 + function - 1;
            else
                PanelShortcutVirtualKey = 0x77;
            PanelShortcutDisplay = GetVirtualKeyDisplayName(PanelShortcutVirtualKey);
        }

        private static int GetPanelVirtualKey()
        {
            var name = OpenPanelKey?.Value?.Trim() ?? "F8";
            if (int.TryParse(name, out var storedVirtualKey) && storedVirtualKey >= 1 && storedVirtualKey <= 255)
                return storedVirtualKey;
            if (name.Length >= 2 && (name[0] == 'F' || name[0] == 'f') && int.TryParse(name.Substring(1), out var function) && function >= 1 && function <= 12)
                return 0x70 + function - 1;
            return 0x77;
        }

        internal static string GetVirtualKeyDisplayName(int virtualKey)
        {
            if (virtualKey == 0xC0) return "`";
            if (virtualKey == 0x10) return "Shift";
            if (virtualKey == 0x11) return "Ctrl";
            if (virtualKey == 0x12) return "Alt";
            if (virtualKey == 0xA0) return "LShift";
            if (virtualKey == 0xA1) return "RShift";
            if (virtualKey == 0xA2) return "LCtrl";
            if (virtualKey == 0xA3) return "RCtrl";
            if (virtualKey == 0xA4) return "LAlt";
            if (virtualKey == 0xA5) return "RAlt";
            if (virtualKey >= 0x30 && virtualKey <= 0x39 || virtualKey >= 0x41 && virtualKey <= 0x5A)
                return ((char)virtualKey).ToString();
            if (virtualKey >= 0x70 && virtualKey <= 0x7B) return "F" + (virtualKey - 0x6F);
            switch (virtualKey)
            {
                case 0x08: return "Backspace";
                case 0x09: return "Tab";
                case 0x0D: return "Enter";
                case 0x1B: return "Esc";
                case 0x20: return "Space";
                case 0x21: return "PageUp";
                case 0x22: return "PageDown";
                case 0x23: return "End";
                case 0x24: return "Home";
                case 0x25: return "Left";
                case 0x26: return "Up";
                case 0x27: return "Right";
                case 0x28: return "Down";
                case 0x2D: return "Insert";
                case 0x2E: return "Delete";
                case 0xBA: return ";";
                case 0xBB: return "+";
                case 0xBC: return ",";
                case 0xBD: return "-";
                case 0xBE: return ".";
                case 0xBF: return "/";
                case 0xDB: return "[";
                case 0xDC: return "\\";
                case 0xDD: return "]";
                case 0xDE: return "'";
                default: return "VK_" + virtualKey.ToString("X2");
            }
        }

        private static bool IsModifierKey(int virtualKey)
        {
            return virtualKey == 0x10 || virtualKey == 0x11 || virtualKey == 0x12 ||
                   virtualKey == 0xA0 || virtualKey == 0xA1 || virtualKey == 0xA2 ||
                   virtualKey == 0xA3 || virtualKey == 0xA4 || virtualKey == 0xA5;
        }

        private static bool IsBindableVirtualKey(int virtualKey)
        {
            return (virtualKey >= 0x30 && virtualKey <= 0x39) ||
                   (virtualKey >= 0x41 && virtualKey <= 0x5A) ||
                   (virtualKey >= 0x60 && virtualKey <= 0x69) ||
                   (virtualKey >= 0x70 && virtualKey <= 0x87) ||
                   (virtualKey >= 0xBA && virtualKey <= 0xC0) ||
                   (virtualKey >= 0xDB && virtualKey <= 0xDF) ||
                   virtualKey == 0x08 || virtualKey == 0x09 || virtualKey == 0x0D ||
                   virtualKey == 0x13 || virtualKey == 0x14 || virtualKey == 0x1B ||
                   virtualKey == 0x20 || (virtualKey >= 0x21 && virtualKey <= 0x28) ||
                   virtualKey == 0x2D || virtualKey == 0x2E || IsModifierKey(virtualKey);
        }

        private static void BeginShortcutCapture(int target = 0)
        {
            GuiShortcutCaptureTarget = target;
            GuiShortcutCapture = true;
            GuiShortcutCaptureEscapeDown = false;
            GuiStatus = Loc.T("Press a key to bind; Esc cancels");
            RebuildContent();
        }

        private static void ClearShortcutCaptureState()
        {
            GuiShortcutCaptureTarget = 0;
            GuiShortcutCapture = false;
            GuiShortcutCaptureEscapeDown = false;
        }

        private static void CancelShortcutCapture()
        {
            ClearShortcutCaptureState();
            GuiStatus = Loc.T("Shortcut change cancelled");
            RebuildContent();
        }

        private static void SetPanelShortcut(int virtualKey)
        {
            PanelShortcutVirtualKey = virtualKey;
            PanelShortcutDisplay = GetVirtualKeyDisplayName(virtualKey);
            OpenPanelKey.Value = virtualKey.ToString();
            Settings.Save();
            GuiShortcutCaptureTarget = 0;
            GuiShortcutCapture = false;
            GuiShortcutCaptureEscapeDown = false;
            GuiShortcutDown = true;
            GuiStatus = Loc.T("Shortcut changed to {0}", PanelShortcutDisplay);
            LogEvent("panel-shortcut", "key=" + PanelShortcutDisplay + " vk=" + virtualKey);
            RebuildContent();
        }

        private static bool IsMouseAxis(string axisName)
        {
            return axisName == "Mouse X" || axisName == "Mouse Y" || axisName == "Mouse ScrollWheel";
        }

        internal static bool ShouldSuppressGameplayMouseAxis(string axisName)
        {
            return (GuiVisible || GuiShortcutCapture) && IsMouseAxis(axisName);
        }

        internal static bool ShouldBlockGameInput => GuiVisible || GuiShortcutCapture;

        // 单一鼠标状态入口：关闭面板/聊天、焦点恢复、暂停/界面收起时都按“当前状态”重算，
        // 不再回放打开前的快照。
        internal static void ReconcileCursorState()
        {
            if (!Application.isFocused)
            {
                CursorReconcilePending = true;
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
                return;
            }
            CursorReconcilePending = false;

            var root = UIRoot.Instance;
            var gameMode = root != null && root.CurrentMode == UIRoot.Mode.Game;
            var uiOpen = !gameMode || root.TopScreen != null ||
                         (root.Pause != null && root.Pause.IsOpen) ||
                         (root.Console != null && root.Console.IsOpen) ||
                         GuiVisible || GuiShortcutCapture;
            if (uiOpen)
            {
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
                RestoreGameplayCursorWhenUncovered = gameMode;
                return;
            }

            Cursor.lockState = CursorLockMode.Locked;
            Cursor.visible = false;
            Mayday.GameInput.LookCaptured = false;
            RestoreGameplayCursorWhenUncovered = false;
            LogEvent("gui-cursor-restored", "destination=game locked=true visible=false lookCaptured=" + Mayday.GameInput.LookCaptured + " inputBlocked=" + Mayday.GameInput.Blocked);
        }

        internal static void RestoreCursorAfterReturningToGame()
        {
            if (!RestoreGameplayCursorWhenUncovered || GuiVisible || GuiClosing || GuiShortcutCapture) return;
            var root = UIRoot.Instance;
            if (root == null || root.CurrentMode != UIRoot.Mode.Game)
            {
                RestoreGameplayCursorWhenUncovered = false;
                ReconcileCursorState();
                return;
            }
            // Let native menus/dialogs finish closing before recapturing gameplay input.
            if (!Application.isFocused || root.TopScreen != null || (root.Pause != null && root.Pause.IsOpen) ||
                (root.Console != null && root.Console.IsOpen)) return;
            // In this game LookCaptured means another system owns look input:
            // GameInput.Look returns zero while it is true. Release that claim when resuming gameplay.
            ReconcileCursorState();
        }

        private static void KeepCursorAvailableForPanel()
        {
            if (!GuiVisible) return;
            if (Cursor.lockState != CursorLockMode.None) Cursor.lockState = CursorLockMode.None;
            if (!Cursor.visible) Cursor.visible = true;
        }

        public override void OnUpdate()
        {
            RefreshLobbyServiceReference();
            SyncOnlinePlayers();
            ReportMod.LoadBlacklist();
            ReportMod.SyncNativeBlacklist();
            ReportMod.TickOnlineBlacklist();
            TickBlacklistWindow();
            ReportMod.TickPendingReports();
            TickHostStateProbe();
            PullRoomNameFromLobby();
            if (GuiClosing && GuiClosingFrame >= 0 && Time.frameCount > GuiClosingFrame + 30)
            {
                // Tween callbacks can be lost when the screen layer is destroyed; never let this gate stick.
                GuiClosing = false;
                GuiClosingFrame = -1;
                try { if (GuiRoot != null) GuiRoot.gameObject.SetActive(false); } catch { }
            }
            if (GuiLanguageRefreshPending) RefreshLocalizedShell();
            TickWorldTimeFlow();
            TickWorldTimeDisplay();
            TickHostImmediateReviveState();
            var hostReviveAvailable = HostImmediateReviveAvailable;
            if (hostReviveAvailable != LastHostImmediateReviveAvailable)
            {
                LastHostImmediateReviveAvailable = hostReviveAvailable;
                if (GuiVisible && GuiTab == 0) RebuildContent();
            }
            TickThirdPersonToggle();
            TickCameraFlyToggle();
            TickCameraFlyControlsToggle();
            TickCameraFlyPing();
            TickForceAutopilot();
            TickForceAutopilotKey();
            TickHideHud();
            RefreshEventButtons();
            // Apply the result of the background update check on the main thread.
            if (UpdateRefreshPending)
            {
                UpdateRefreshPending = false;
                if (GuiVisible && GuiTab == SettingsTabIndex) RebuildContent();
            }
            // 自动安装完成后延时关游戏（与主菜单退出同一 Application.Quit 路径）。
            if (UpdateQuitPending && unchecked(Environment.TickCount - UpdateQuitAtTick) >= 0)
            {
                UpdateQuitPending = false;
                LogEvent("update-quit", "closing the game");
                Application.Quit();
            }
            TryInstallPauseMenuButton();
            TryInstallMainMenuHostButton();
            GraffitiImport.Tick();
            if (GuiVisible)
            {
                KeepCursorAvailableForPanel();
                RefreshAdaptiveLayout();
                RefreshWorldDispatchToggleVisual();
                UpdatePlayerCardUi();
                if (GuiTab == 0 && Time.unscaledTime >= NextOverviewRefreshTime) RefreshOverviewMetrics();
                RefreshFocusedRoomInputs();
                RefreshItemUi();
                HandleBlankPanelClick();
                var uiRoot = UIRoot.Instance;
                if (!CanOpenPanel || PanelOpenedForDefaults != CanConfigureNextRoom || uiRoot == null || uiRoot.ScreenLayer == null || GuiRoot == null || GuiScreenLayer != uiRoot.ScreenLayer)
                {
                    LogEvent("gui-context-changed", "closing=true activeHost=" + NetworkServer.activeHost);
                    SetGuiVisible(false);
                }
            }

            if (GuiShortcutCapture && !GuiVisible) ClearShortcutCaptureState();
            if (GuiShortcutCapture)
            {
                if (!NativeInput.IsGameWindowForeground())
                {
                    // Do not bind or cancel from keys pressed in another window.
                    GuiShortcutCaptureEscapeDown = true;
                    GuiShortcutDown = true;
                    GuiEscapeDown = true;
                    return;
                }
                var escapeDown = (NativeInput.GetAsyncKeyState(0x1B) & 0x8000) != 0;
                if (escapeDown && !GuiShortcutCaptureEscapeDown) CancelShortcutCapture();
                GuiShortcutCaptureEscapeDown = escapeDown;
                if (GuiShortcutCapture)
                {
                    for (var key = 1; key < 256; key++)
                    {
                        if (!IsBindableVirtualKey(key) || key == 0x1B) continue;
                        if ((NativeInput.GetAsyncKeyState(key) & 0x8000) == 0) continue;
                        if (GuiShortcutCaptureTarget == 2) SetThirdPersonShortcut(key); else if (GuiShortcutCaptureTarget == 3) SetThirdPersonFreeLookShortcut(key); else if (GuiShortcutCaptureTarget == 4) SetCameraFlyShortcut(key); else if (GuiShortcutCaptureTarget == 5) SetCameraFlyControlsShortcut(key); else if (GuiShortcutCaptureTarget == 6) SetForceAutopilotShortcut(key); else if (GuiShortcutCaptureTarget == 7) SetHideHudShortcut(key); else SetPanelShortcut(key);
                        break;
                    }
                }
                GuiShortcutDown = true;
                GuiEscapeDown = escapeDown;
                return;
            }

            if (!NativeInput.IsGameWindowForeground())
            {
                GuiShortcutDown = true;
                GuiEscapeDown = true;
                return;
            }

            var shortcutDown = (NativeInput.GetAsyncKeyState(GetPanelVirtualKey()) & 0x8000) != 0;
            var shortcutPressed = shortcutDown && !GuiShortcutDown;
            GuiShortcutDown = shortcutDown; // Consume the edge before opening can run page constructors.
            if (shortcutPressed)
            {
                if (GuiVisible) SetGuiVisible(false);
                else if (CanOpenPanel) SetGuiVisible(true);
                else LogEvent("gui-open-skipped", "reason=not-active-host key=" + PanelShortcutDisplay);
            }
            GuiShortcutDown = shortcutDown;

            var panelEscapeDown = (NativeInput.GetAsyncKeyState(0x1B) & 0x8000) != 0;
            if (GuiVisible && panelEscapeDown && !GuiEscapeDown) HandleNativeBack();
            GuiEscapeDown = panelEscapeDown;
        }

        internal static bool IsListPointerHeld => (NativeInput.GetAsyncKeyState(0x01) & 0x8000) != 0;

        public override void OnLateUpdate()
        {
            SmoothListScroll.Prune();
            RefreshItemPointerVisuals();
            TickThirdPersonCameraLate();
            if (GuiVisible) ReleaseFreeCameraInput();
            RestoreCursorAfterReturningToGame();
            if (CursorReconcilePending && Application.isFocused) ReconcileCursorState();
        }

        public override void OnDeinitializeMelon()
        {
            ClearShortcutCaptureState();
            SetGuiVisible(false);
            if (GuiRoot != null) UnityEngine.Object.Destroy(GuiRoot.gameObject);
            GuiRoot = null;
            Log?.LogInfo("[MaydayHostControl] 已卸载");
        }

        internal static void InstallPauseMenuButton(Mayday.UI.PauseScreen screen)
        {
            if (!CanOpenPanel || UIRoot.Instance == null || UIRoot.Instance.CurrentMode != UIRoot.Mode.Game ||
                screen == null || PauseMenuButton != null) return;
            try
            {
                // 官方 1.x 把 inviteBtn 收成私有字段：用反射取官方邀请按钮作为锚点，
                // 取不到（官方再次调整布局）时退回屏幕根节点，仍贴着官方机长菜单。
                var invite = PauseInviteButton(screen);
                // 锚点缺失时退回官方左侧竖排容器 leftCol（仍是官方布局），最后才退到屏幕根节点。
                var parent = invite != null
                    ? invite.transform.parent
                    : (PauseLeftColumn(screen) != null ? PauseLeftColumn(screen).transform : screen.transform);
                PauseMenuButton = UIF.Button(parent, "HostControlButton", Loc.T("Better Host Management"),
                    NativeAction(() => OpenFromPauseMenu(screen)), ButtonStyle.Secondary, 0f, UITheme.ButtonHeight,
                    new GlyphId?(GlyphId.Key), -1f, -1f);
                if (PauseMenuButton.Label != null) PauseMenuButton.Label.Align = TextAlignmentOptions.Left;
                if (invite != null) PauseMenuButton.transform.SetSiblingIndex(invite.transform.GetSiblingIndex() + 1);
                LogEvent("native-menu-entry", "installed=true");
            }
            catch (Exception e)
            {
                Log?.LogWarning("[MaydayHostControl] 添加机长菜单入口失败: " + e.Message);
            }
        }

        // 暂停菜单的两个私有字段在每帧校验里都要读，FieldInfo 只解析一次。
        private static readonly FieldInfo PauseInviteField = AccessTools.Field(typeof(Mayday.UI.PauseScreen), "inviteBtn");
        private static readonly FieldInfo PauseLeftColumnField = AccessTools.Field(typeof(Mayday.UI.PauseScreen), "leftCol");

        // 官方暂停菜单的左侧竖排容器（VerticalLayoutGroup 所在节点），作为入口的兜底父节点。
        private static RectTransform PauseLeftColumn(Mayday.UI.PauseScreen screen)
        {
            try { return PauseLeftColumnField?.GetValue(screen) as RectTransform; }
            catch { return null; }
        }

        // 反射读取官方暂停菜单的“邀请好友”按钮（字段在 1.x 变为 private）。
        private static UIButton PauseInviteButton(Mayday.UI.PauseScreen screen)
        {
            try { return PauseInviteField?.GetValue(screen) as UIButton; }
            catch { return null; }
        }

        // 每帧校验入口是否仍在：实例被暂停屏重建销毁、被换到别的父节点、或整屏 alpha 被留成 0 时都能自愈。
        private static void TryInstallPauseMenuButton()
        {
            if (!CanOpenPanel) return;
            var root = UIRoot.Instance;
            var screen = root != null ? root.Pause : null;
            if (screen == null) return;
            var invite = PauseInviteButton(screen);
            var leftCol = PauseLeftColumn(screen);
            var parent = invite != null
                ? invite.transform.parent
                : (leftCol != null ? leftCol.transform : screen.transform);
            if (parent == null) return;

            if (PauseMenuButton != null)
            {
                var button = PauseMenuButton;
                var alive = button.gameObject != null && button.transform.parent == parent;
                if (alive)
                {
                    if (invite != null && button.transform.GetSiblingIndex() != invite.transform.GetSiblingIndex() + 1)
                        button.transform.SetSiblingIndex(invite.transform.GetSiblingIndex() + 1);
                    if (button.Label != null)
                    {
                        var label = Loc.T("Better Host Management");
                        if (!string.Equals(button.Label.Text, label, StringComparison.Ordinal)) button.Label.Text = label;
                    }
                    if (!button.gameObject.activeSelf) button.gameObject.SetActive(true);
                    return;
                }
                UnityEngine.Object.Destroy(button.gameObject);
                PauseMenuButton = null;
            }
            InstallPauseMenuButton(screen);
        }

        private static void TryInstallMainMenuHostButton()
        {
            var root = UIRoot.Instance;
            if (MainMenuHostButton != null || root == null || root.Menu == null) return;
            InstallMainMenuHostButton(root.Menu);
            InstallGroupButtons(root.Menu);
        }

        // 主菜单"退出"下方：模组 QQ 群 / TG 群，一行两个，总宽和大按钮一致。
        private static readonly string QqGroupUrl = "https://qm.qq.com/q/jz2MkYLvl6";
        private static readonly string TgGroupUrl = "https://t.me/maydayairways";
        private static readonly Color QqGroupColor = new Color(0.72f, 0.72f, 0.74f, 1f);  // 灰白色
        private static readonly Color TgGroupColor = new Color(0.16f, 0.58f, 0.90f, 1f);  // 蓝色
        private static RectTransform GroupButtonsRow;
        private const string GroupRowName = "HostControlGroupRow";

        internal static void InstallGroupButtons(MainMenuScreen screen)
        {
            if (screen == null || GroupButtonsRow != null) return;
            try
            {
                var quitField = AccessTools.Field(typeof(MainMenuScreen), "quitBtn");
                var quitBtn = quitField != null ? quitField.GetValue(screen) as UIButton : null;
                if (quitBtn == null) return;
                var quitRect = quitBtn.GetComponent<RectTransform>();
                if (quitRect == null) return;

                var parent = quitRect.parent as RectTransform;
                var row = UIF.Rect(GroupRowName, parent);
                GroupButtonsRow = row;
                // 紧跟退出按钮下方，宽度与高度对齐退出按钮。
                row.anchorMin = quitRect.anchorMin;
                row.anchorMax = quitRect.anchorMax;
                row.pivot = quitRect.pivot;
                row.sizeDelta = quitRect.sizeDelta;
                row.anchoredPosition = quitRect.anchoredPosition + new Vector2(0f, -(quitRect.sizeDelta.y + 10f));
                row.localScale = Vector3.one;
                UIF.HLayout(row.gameObject, 8f, UIF.Pad(0), TextAnchor.MiddleCenter, true, true, false, false);

                var qq = UIF.Button(row, "HostControlQqGroup", Loc.T("Mod QQ group"),
                    NativeAction(() => OpenExternalUrl(QqGroupUrl)), ButtonStyle.Secondary, 120f, UITheme.ButtonHeight);
                var tg = UIF.Button(row, "HostControlTgGroup", Loc.T("Mod TG group"),
                    NativeAction(() => OpenExternalUrl(TgGroupUrl)), ButtonStyle.Secondary, 120f, UITheme.ButtonHeight);
                TryRecolor(qq, QqGroupColor);
                TryRecolor(tg, TgGroupColor);
                UIF.LE(qq.gameObject, 0f, UITheme.ButtonHeight, 1f, 0f, 0f, UITheme.ButtonHeight);
                UIF.LE(tg.gameObject, 0f, UITheme.ButtonHeight, 1f, 0f, 0f, UITheme.ButtonHeight);
                LogEvent("main-menu-groups", "installed");
            }
            catch (Exception e) { LogEvent("main-menu-groups-error", e.GetType().Name + ": " + e.Message); }
        }

        private static void TryRecolor(UIButton button, Color color)
        {
            if (button == null) return;
            try
            {
                var dark = Color.Lerp(color, UITheme.Ink, 0.12f);
                button.SetColors(color, dark, dark, UITheme.Paper, UITheme.Paper);
                button.bgSelected = color;
                button.fgSelected = UITheme.Paper;
            }
            catch { }
        }

        private static void OpenExternalUrl(string url)
        {
            try
            {
                LogEvent("open-url", url);
                Application.OpenURL(url);
            }
            catch (Exception e) { LogEvent("open-url-error", e.GetType().Name + ": " + e.Message); }
        }

        internal static void InstallMainMenuHostButton(MainMenuScreen screen)
        {
            if (screen == null || MainMenuHostButton != null) return;
            var label = Loc.T("Better Host Management");
            MainMenuHostButton = UIF.Button((UnityEngine.RectTransform)screen.transform, "HostControlDefaultsButton", label,
                NativeAction(() => OpenFromMainMenu(screen)), ButtonStyle.Secondary, 260f, UITheme.ButtonHeight,
                new GlyphId?(GlyphId.Key), -1f, -1f);
            if (MainMenuHostButton.Label != null) MainMenuHostButton.Label.Align = TextAlignmentOptions.Left;
            var width = GetMainMenuHostButtonWidth(MainMenuHostButton, label);
            // Keep the game's animated button column unchanged; place the entry at the top right.
            UIF.At(MainMenuHostButton.GetComponent<RectTransform>(), new Vector2(1f, 1f), new Vector2(-32f, -32f), new Vector2(width, UITheme.ButtonHeight));
        }

        private static float GetMainMenuHostButtonWidth(UIButton button, string label)
        {
            var text = button != null ? button.GetComponentInChildren<TMP_Text>() : null;
            if (text == null) return 260f;
            text.enableAutoSizing = false;
            text.enableWordWrapping = false;
            text.overflowMode = TextOverflowModes.Overflow;
            text.text = label ?? string.Empty;
            var preferred = text.GetPreferredValues(text.text, 3.4028235E+38f, UITheme.ButtonHeight).x;
            var iconWidth = UITheme.ButtonHeight;
            return Mathf.Ceil(preferred + iconWidth + 48f);
        }

        // 官方 1.x 把 UIScreen.Group / Rt 收成了 protected；Mono 下直接取组件即可。
        private static CanvasGroup ScreenGroup(Mayday.UI.UIScreen screen)
        {
            return screen != null ? screen.GetComponent<CanvasGroup>() : null;
        }
        private static void OpenFromMainMenu(MainMenuScreen screen)
        {
            if (!CanConfigureNextRoom) return;
            SourceMainMenuScreen = screen;
            if (!SetGuiVisible(true)) { SourceMainMenuScreen = null; return; }
        }

        private static void OpenFromPauseMenu(Mayday.UI.PauseScreen screen)
        {
            SourcePauseScreen = screen;
            if (!SetGuiVisible(true))
            {
                SourcePauseScreen = null;
                return;
            }
            if (screen != null && ScreenGroup(screen) != null)
            {
                var group = ScreenGroup(screen);
                PauseGroupAlphaStored = group.alpha;
                PauseGroupInteractableStored = group.interactable;
                PauseGroupRaycastsStored = group.blocksRaycasts;
                group.alpha = 0f;
                group.interactable = false;
                group.blocksRaycasts = false;
                PauseScreenHidden = true;
            }
        }

        private static bool SetGuiVisible(bool visible)
        {
            if (GuiVisible == visible && !GuiClosing) return true;
            if (!visible && GuiClosing) return true;
            if (visible && !CanOpenPanel)
            {
                GuiStatus = Loc.T("Only available when hosting a room");
                LogEvent("gui-open-skipped", "reason=not-active-host");
                return false;
            }
            if (visible)
            {
                PanelOpenedForDefaults = CanConfigureNextRoom;
                RoomPendingActive = false;
                if (PanelOpenedForDefaults)
                {
                    GuiTab = 2;
                    GuiStatus = string.Empty;
                }
                if (!IsTabAvailable(GuiTab)) GuiTab = 0;
                PendingCapacityText = PlayerLimit?.Value.ToString() ?? "6";
                RoomVisibilityPending = CurrentVisibility;
                RoomJoinablePending = CurrentJoinAllowed;

                EnsureNativeScreenCreated();
                RefreshPanelSubtitle();
                if (GuiRoot == null)
                {
                    GuiStatus = Loc.T("Game UI is not initialized");
                    LogEvent("gui-open-skipped", "reason=ui-root-unavailable");
                    return false;
                }
                LayoutLocalizedTabs(GuiRoot);
                OpenedFromPauseMenu = SourcePauseScreen != null;
                UnderlyingTopScreen = UIRoot.Instance != null ? UIRoot.Instance.TopScreen : null;
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
                GuiRoomNameInput = RoomName?.Value ?? string.Empty;
                GuiStatus = string.Empty;
                GuiVisible = true;
                GuiClosing = false;
                GuiClosingFrame = -1;
                LogEvent("gui-visibility", "visible=true nativeGameUi=true");
                GuiRoot.gameObject.SetActive(true);
                GuiRoot.SetAsLastSibling();
                if (GuiCanvasGroup != null)
                {
                    Mayday.UI.UITween.Kill(GuiCanvasGroup);
                    GuiCanvasGroup.alpha = 0f;
                    GuiCanvasGroup.interactable = true;
                    GuiCanvasGroup.blocksRaycasts = true;
                }
                RebuildContent();
                FocusCurrentTab();
                PrepareAdaptiveLayoutBeforeShow();
                if (PanelOpenedForDefaults)
                {
                    SourceMainMenuScreen = UnderlyingTopScreen;
                    if (SourceMainMenuScreen != null && ScreenGroup(SourceMainMenuScreen) != null)
                    {
                        ScreenGroup(SourceMainMenuScreen).alpha = 0f;
                        ScreenGroup(SourceMainMenuScreen).interactable = false;
                        ScreenGroup(SourceMainMenuScreen).blocksRaycasts = false;
                        MainMenuHidden = true;
                    }
                }
                if (GuiCanvasGroup != null) Mayday.UI.UITween.Fade(GuiCanvasGroup, 1f, 0.22f, Mayday.UI.Ease.OutQuad);
                return true;
            }

            ClearShortcutCaptureState();
            if (GuiContent != null) SmoothListScroll.Cancel(GuiContent.GetComponentInParent<ScrollRect>());

            GuiVisible = false;
            if (GuiCanvasGroup != null)
            {
                GuiClosing = true;
                GuiClosingFrame = Time.frameCount;
                GuiCanvasGroup.interactable = false;
                GuiCanvasGroup.blocksRaycasts = false;
                Mayday.UI.UITween.Kill(GuiCanvasGroup);
                Mayday.UI.UITween.Fade(GuiCanvasGroup, 0f, 0.18f, Mayday.UI.Ease.OutQuad, 0f,
                    NativeAction(() =>
                    {
                        if (GuiCanvasGroup != null && GuiRoot != null) GuiRoot.gameObject.SetActive(false);
                        GuiClosing = false;
                        GuiClosingFrame = -1;
                    }));
            }
            else if (GuiRoot != null) GuiRoot.gameObject.SetActive(false);
            LogEvent("gui-visibility", "visible=false nativeGameUi=true");
            if (PauseScreenHidden && SourcePauseScreen != null && ScreenGroup(SourcePauseScreen) != null)
            {
                // 原样恢复关闭面板前记录的可见性，避免异常关闭把整屏 alpha 留成 0。
                var group = ScreenGroup(SourcePauseScreen);
                group.alpha = PauseGroupAlphaStored;
                group.interactable = PauseGroupInteractableStored;
                group.blocksRaycasts = PauseGroupRaycastsStored;
                if (PauseMenuButton != null) UIScreen.Select(PauseMenuButton.gameObject);
            }
            if (MainMenuHidden && SourceMainMenuScreen != null && ScreenGroup(SourceMainMenuScreen) != null)
            {
                ScreenGroup(SourceMainMenuScreen).alpha = 1f;
                ScreenGroup(SourceMainMenuScreen).interactable = true;
                ScreenGroup(SourceMainMenuScreen).blocksRaycasts = true;
                SourceMainMenuScreen.FocusDefault();
            }
            MainMenuHidden = false;
            SourceMainMenuScreen = null;
            PauseScreenHidden = false;
            SourcePauseScreen = null;
            UnderlyingTopScreen = null;
            OpenedFromPauseMenu = false;
            GuiConfirmRecoveryId = null;
            GuiConfirmDeleteId = null;
            PendingCapacityText = null;
            RoomVisibilityPending = null;
            RoomJoinablePending = ManualJoinAllowed;
            GuiRoomNameInput = RoomName?.Value ?? string.Empty;
            ReconcileCursorState();
            return true;
        }

        private static void ClearNativeScreenReferences()
        {
            ResetItemUi();
            GuiCardRoot = null;
            GuiFooterRoot = null;
            GuiSubtitleLabel = null;
            ItemFavoritesHeaderButton = null;
            ItemPopupRoot = null;
            MainPanelInteraction = null;
            EliminateAllFooterButton = null;
            KickAllFooterButton = null;
            RespawnAllFooterButton = null;
            CloseFooterButton = null;
            PlayerAvatars.Clear();
            ResetOverviewReferences();
            RoomVisibilitySelector = null;
            RoomPaintToggle = null;
            RoomPasswordField = null;
            MoneyInputField = null;
            SaveRoomChangesButton = null;
            RoomPasswordEyeButton = null;
            GuiNavButtons = null;
            GuiContent = null;
            GuiPageContent = null;
            GuiItemsContent = null;
            GuiMainScroll = null;
            GuiContentVisibility = null;
            GuiCanvasGroup = null;
            GuiRoot = null;
            GuiScreenLayer = null;
        }

        private static void RefreshLocalizedShell()
        {
            GuiLanguageRefreshPending = false;
            // Preserve pending room values and the original pause/cursor restoration state.
            // This runs after the selector callback returns, before updating any GUI references.
            if (EventSystem.current != null) EventSystem.current.SetSelectedGameObject(null);
            if (GuiCanvasGroup != null) Mayday.UI.UITween.Kill(GuiCanvasGroup);
            if (GuiRoot != null)
            {
                GuiRoot.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(GuiRoot.gameObject);
            }
            ClearNativeScreenReferences();
            GuiClosing = false;
            GuiClosingFrame = -1;
            if (PauseMenuButton != null)
            {
                PauseMenuButton.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(PauseMenuButton.gameObject);
            }
            PauseMenuButton = null;
            if (MainMenuHostButton != null)
            {
                MainMenuHostButton.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(MainMenuHostButton.gameObject);
            }
            MainMenuHostButton = null;
            if (GroupButtonsRow != null)
            {
                GroupButtonsRow.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(GroupButtonsRow.gameObject);
            }
            GroupButtonsRow = null;
            TryInstallPauseMenuButton();
            TryInstallMainMenuHostButton();
            if (!GuiVisible) return;
            EnsureNativeScreenCreated();
            if (GuiRoot == null)
            {
                SetGuiVisible(false);
                return;
            }
            GuiRoot.gameObject.SetActive(true);
            GuiRoot.SetAsLastSibling();
            RebuildContent();
            FocusCurrentTab();
            KeepCursorAvailableForPanel();
        }

        private static void RefreshPanelSubtitle()
        {
            if (GuiSubtitleLabel == null) return;
            GuiSubtitleLabel.text = IsMemberSession ? string.Empty : Loc.T("Better Host Management · Host-only");
        }

        private static void EnsureNativeScreenCreated()
        {
            var uiRoot = UIRoot.Instance;
            if (uiRoot == null || uiRoot.ScreenLayer == null) return;
            if (GuiRoot != null && GuiScreenLayer == uiRoot.ScreenLayer) return;
            if (GuiCanvasGroup != null) Mayday.UI.UITween.Kill(GuiCanvasGroup);
            if (GuiRoot != null)
            {
                GuiRoot.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(GuiRoot.gameObject);
            }
            ClearNativeScreenReferences();

            GuiScreenLayer = uiRoot.ScreenLayer;
            GuiRoot = UIF.Rect("MaydayHostControlScreen", GuiScreenLayer);
            GuiCanvasGroup = GuiRoot.gameObject.AddComponent<CanvasGroup>();
            GuiCanvasGroup.alpha = 1f;
            GuiCanvasGroup.interactable = true;
            GuiCanvasGroup.blocksRaycasts = true;
            UIF.Stretch(GuiRoot);
            UIF.Dimmer(GuiRoot, 0.55f);

            var card = UIF.Panel(GuiRoot, "Card", UITheme.Paper, UITheme.RadiusLarge, true, true);
            GuiCardRoot = card.Root;
            MainPanelInteraction = card.Root.gameObject.AddComponent<CanvasGroup>();
            // Official SettingsScreen design size; UIFitScaler is the same scaler used by UIScreen.FitHost.
            var fit = UIF.Rect("Fit", GuiRoot);
            UIF.Stretch(fit);
            fit.gameObject.AddComponent<UIFitScaler>().designSize = new Vector2(1180f, 860f);
            card.Root.SetParent(fit, false);
            UIF.At(card.Root, UIF.Center, Vector2.zero, new Vector2(1180f, 860f));

            var header = UIF.Row(card.Root, "Header", 60f, 12f);
            UIF.At(header, UIF.TopLeft, new Vector2(40f, -30f), new Vector2(1100f, 60f));
            var titleText = UIF.Text(header, "Title", Loc.T("Better Host Management"), 42f,
                UITheme.Ink, TextAlignmentOptions.MidlineLeft, true);
            UIF.LE(titleText.gameObject, -1f, 60f, 1f);
            // 官方 SettingsScreen 头部：右上 52pt 关闭图标按钮。
            var headerClose = UIF.IconButton(header, "ClosePanel", Mayday.UI.GlyphId.Cross,
                NativeAction(() => { SetGuiVisible(false); }), ButtonStyle.Ghost, 52f);
            UIF.LE(headerClose.gameObject, 52f, 52f);
            GuiSubtitleLabel = null;
            GuiNavButtons = new UIButton[GuiTabs.Length];
            var tabs = UIF.Rect("Tabs", card.Root);
            UIF.At(tabs, UIF.TopLeft, new Vector2(40f, -100f), new Vector2(1100f, 56f));
            UIF.HLayout(tabs.gameObject, 10f, null, TextAnchor.MiddleLeft, true, true, true, true);
            for (var i = 0; i < GuiTabs.Length; i++)
            {
                var tabIndex = i;
                GuiNavButtons[i] = UIF.Button(tabs, "Tab" + i, Loc.T(GuiTabs[i]), NativeAction(() =>
                {
                    if (!IsTabAvailable(tabIndex)) return;
                    if (tabIndex == ItemsTabIndex) ItemFavoritesPage = false;
                    GuiTab = tabIndex;
                    GuiConfirmRecoveryId = null;
                    GuiConfirmDeleteId = null;
                    RebuildContent();
                    FocusCurrentTab();
                }), ButtonStyle.Tab, 0f, 54f, null, 26f);
            }
            LayoutLocalizedTabs(card.Root);
            // 页签下方不再画官方 TabLine：只保留各分区小标题下的分割线。

            var contentScroll = UIF.Scroll(card.Root, "MainContentScroll", out GuiPageContent, pad: UIF.Pad(6, 6, 26, 12));
            // 官方 SettingsScreen：Pages = Stretch(40, 176, 34, 112) → 1106×572。
            UIF.At(contentScroll.GetComponent<RectTransform>(), UIF.TopLeft, new Vector2(40f, -176f), new Vector2(1106f, 572f));
            contentScroll.horizontal = false;
            contentScroll.vertical = true;
            SmoothListScroll.Register(contentScroll);
            SmoothListScroll.SetEnabled(contentScroll, false);
            GuiMainScroll = contentScroll;
            GuiItemsContent = UIF.Rect("ItemsPageContent", card.Root);
            UIF.At(GuiItemsContent, UIF.TopLeft, new Vector2(40f, -180f), new Vector2(NativeContentWidth, 510f));
            UIF.VLayout(GuiItemsContent.gameObject, 0f, UIF.Pad(6, 6, 0, 0), TextAnchor.UpperLeft, true, true, false, false);
            GuiItemsContent.gameObject.SetActive(false);
            GuiContent = GuiPageContent;
            GuiContentVisibility = GuiContent.gameObject.GetComponent<CanvasGroup>();
            if (GuiContentVisibility == null) GuiContentVisibility = GuiContent.gameObject.AddComponent<CanvasGroup>();
            GuiContentVisibility.alpha = 1f;
            GuiContentVisibility.interactable = true;
            GuiContentVisibility.blocksRaycasts = true;
            var footer = UIF.Row(card.Root, "Footer", UITheme.ButtonHeight, 12f);
            GuiFooterRoot = footer;
            var footerLayout = footer.GetComponent<HorizontalLayoutGroup>();
            footerLayout.childAlignment = TextAnchor.MiddleRight;
            footerLayout.childForceExpandWidth = false;
            UIF.At(footer, UIF.TopLeft, new Vector2(40f, -790f), new Vector2(1100f, UITheme.ButtonHeight));
            var eliminateAllLabel = Loc.T("Eliminate all");
            EliminateAllFooterButton = UIF.Button(card.Root, "EliminateAll", eliminateAllLabel,
                NativeAction(() => RunPanelAction(EliminateAllRemotePlayers)), ButtonStyle.Secondary,
                0f, UITheme.ButtonHeight, new GlyphId?(), -1f, -1f);
            var eliminateAllWidth = GetFooterActionButtonWidth(EliminateAllFooterButton, eliminateAllLabel);
            UIF.At(EliminateAllFooterButton.GetComponent<RectTransform>(), UIF.TopLeft,
                new Vector2(40f, -790f), new Vector2(eliminateAllWidth, 54f));
            SetPlayerActionColors(EliminateAllFooterButton, EliminateYellow, UITheme.Ink);
            RespawnAllFooterButton = NativeFooterButton(footer, "RespawnAll", Loc.T("Revive all"), ButtonStyle.Secondary, 456f, 200f,
                () => RunPanelLocalizedAction(RespawnAllPlayers));
            SetPlayerActionColors(RespawnAllFooterButton, UITheme.TealDk, Color.white);
            // 面板只保留标题栏右上角的关闭按钮（官方 SettingsScreen 样式）与 Esc，页脚不再放关闭面板。
            // 房间页：存在未保存改动时，左下角出现「保存并应用」。
            SaveRoomChangesButton = UIF.Button(card.Root, "SaveRoomChanges", Loc.T("Save and apply"),
                NativeAction(() => RunPanelLocalizedAction(SaveRoomChanges)), ButtonStyle.Primary, 220f, 54f);
            // 右下角（卡片 1180 宽，右侧留 40 与左侧对称）。
            UIF.At(SaveRoomChangesButton.GetComponent<RectTransform>(), UIF.TopLeft, new Vector2(920f, -790f), new Vector2(220f, 54f));
            UIF.LE(SaveRoomChangesButton.gameObject, 220f, 54f, 0f, 0f, 220f, 54f);
            SaveRoomChangesButton.gameObject.SetActive(false);
            LayoutFooterButtons();
            GuiRoot.gameObject.SetActive(false);
        }

        private static void RebuildContent()
        {
            if (GuiContent == null) return;
            try
            {
                RebuildContentCore();
            }
            catch (Exception e)
            {
                Log?.LogError("[MaydayHostControl] page build failed tab=" + GuiTab + ": " + e);
                // Do not leave the current or subsequent pages permanently transparent.
                try
                {
                    ResetItemUi();
                    ResetOverviewReferences();
                    ClearPageChildren(GuiContent);
                    NativeDisplayRow(GuiContent, Loc.T("Status"), Loc.T("Action failed: {0}", e.Message), true);
                }
                catch (Exception fallbackError)
                {
                    Log?.LogError("[MaydayHostControl] page error fallback failed: " + fallbackError);
                }
            }
            finally
            {
                FinishAdaptiveLayoutAfterRebuild();
            }
        }

        private static void RebuildContentCore()
        {
            if (GuiContent == null) return;
            CloseItemPopup();
            if (ItemFavoritesHeaderButton != null)
                ItemFavoritesHeaderButton.gameObject.SetActive(GuiTab == ItemsTabIndex);
            DestroyItemDock();
            var previousContent = GuiContent;
            var itemsTab = GuiTab == ItemsTabIndex;
            // Settings viewport ends at y=762, leaving 28 design units before the footer at y=790.
            // Restore the original height on other pages; Items retains its independent Dock budget.
            var pageScrollRect = GuiMainScroll.GetComponent<RectTransform>();
            pageScrollRect.sizeDelta = new Vector2(1106f, 572f);
            GuiMainScroll.gameObject.SetActive(!itemsTab);
            GuiItemsContent.gameObject.SetActive(itemsTab);
            GuiContent = itemsTab ? GuiItemsContent : GuiPageContent;
            GuiContentVisibility = GuiContent.GetComponent<CanvasGroup>();
            if (GuiContentVisibility == null) GuiContentVisibility = GuiContent.gameObject.AddComponent<CanvasGroup>();
            // 帮助页正文较长，超出视口时走同一条平滑滚轮（未启用时回落为原生滚动）。
            SmoothListScroll.SetEnabled(GuiMainScroll, (NetworkServer.activeHost && GuiTab == 1) || GuiTab == HelpTabIndex);
            ItemGridScroll = null;
            ItemGridRoot = null;
            if (GuiContentVisibility != null)
            {
                GuiContentVisibility.alpha = 0f;
                GuiContentVisibility.interactable = false;
                GuiContentVisibility.blocksRaycasts = false;
            }
            PlayerAvatars.Clear();
            if (EliminateAllFooterButton != null) EliminateAllFooterButton.gameObject.SetActive(NetworkServer.activeHost && GuiTab == 1);
            if (KickAllFooterButton != null) KickAllFooterButton.gameObject.SetActive(NetworkServer.activeHost && GuiTab == 1);
            if (RespawnAllFooterButton != null) RespawnAllFooterButton.gameObject.SetActive(NetworkServer.activeHost && GuiTab == 1 && HasEliminatedPlayers());
            LayoutFooterButtons();
            ResetOverviewReferences();
            ClearPageChildren(previousContent);
            if (GuiContent != previousContent) ClearPageChildren(GuiContent);
            for (var i = 0; i < GuiNavButtons.Length; i++)
            {
                if (GuiNavButtons[i] == null) continue;
                GuiNavButtons[i].SetInteractable(IsTabAvailable(i));
                GuiNavButtons[i].SetSelected(i == GuiTab);
            }

            if (IsMemberSession)
            {
                if (GuiTab != 0 && GuiTab != SettingsTabIndex && GuiTab != HelpTabIndex)
                {
                    NativeSettingsSection(GuiContent, Loc.T("Host permissions"));
                    NativeDisplayRow(GuiContent, Loc.T("Status"), Loc.T("Only available when hosting a room"), true);
                    return;
                }
            }
            else if (CanConfigureNextRoom && GuiTab != 2 && GuiTab != SettingsTabIndex && GuiTab != HelpTabIndex)
            {
                NativeSettingsSection(GuiContent, Loc.T("Host permissions"));
                NativeDisplayRow(GuiContent, Loc.T("Status"), Loc.T("Create a single-player or Steam room on this computer first."), true);
                return;
            }

            switch (GuiTab)
            {
                case 0: BuildOverview(); break;
                case 1: BuildPlayers(); break;
                case 2: BuildRoom(); break;
                case 3: BuildItems(); break;
                case 4: BuildSettings(); break;
                case HelpTabIndex: BuildHelp(); break;
            }
            RefreshRoomSaveButton();
            AdaptiveLayoutDirty = true;
        }

        private static void ClearPageChildren(RectTransform content)
        {
            for (var i = content.childCount - 1; i >= 0; i--)
            {
                var child = content.GetChild(i).gameObject;
                child.SetActive(false);
                UnityEngine.Object.Destroy(child);
            }
        }

        private static void StabilizeContentLayout()
        {
            Canvas.ForceUpdateCanvases();
            LayoutRebuilder.ForceRebuildLayoutImmediate(GuiContent);
            RefreshAdaptiveLayout(force: true);
            Canvas.ForceUpdateCanvases();
            LayoutRebuilder.ForceRebuildLayoutImmediate(GuiContent);

            // The first pass assigns final widths. Re-measure wrapped text against those widths before showing.
            RefreshAdaptiveLayout(force: true);
            if (GuiTab == 1) FitPersonCards(GuiContent);
            Canvas.ForceUpdateCanvases();
            LayoutRebuilder.ForceRebuildLayoutImmediate(GuiContent);
            if (GuiTab == ItemsTabIndex) FitItemGrid();
        }

        private static void FinishAdaptiveLayoutAfterRebuild()
        {
            try { StabilizeContentLayout(); }
            catch (Exception e) { Log?.LogError("[MaydayHostControl] page layout failed tab=" + GuiTab + ": " + e); }
            finally
            {
                if (GuiContentVisibility != null)
                {
                    GuiContentVisibility.alpha = 1f;
                    GuiContentVisibility.interactable = true;
                    GuiContentVisibility.blocksRaycasts = true;
                }
            }
        }

        private static void PrepareAdaptiveLayoutBeforeShow()
        {
            FinishAdaptiveLayoutAfterRebuild();
        }

        private static void BuildOverview()
        {
            ResetOverviewReferences();
            if (IsMemberSession)
            {
                NativeSettingsSection(GuiContent, Loc.T("Flight status"));
                BuildOverviewFlightMetrics();
                RefreshOverviewMetrics();
                return;
            }
            if (NetworkServer.activeHost && HostImmediateReviveAvailable)
            {
                NativeSettingsSection(GuiContent, Loc.T("Host revival"));
                NativeDisplayRow(GuiContent, Loc.T("Host is eliminated"), Loc.T("Revive at a safe location without waiting for landing."), true);
                NativeButton(GuiContent, "HostImmediateRevive", Loc.T("Revive host now"), ButtonStyle.Primary, 320f, 44f,
                    () => RunPanelLocalizedAction(ReviveHostImmediately));
            }

            NativeSettingsSection(GuiContent, Loc.T("Room status"));
            var serverMetrics = UIF.Rect("Overview.ServerMetrics", GuiContent);
            UIF.LE(serverMetrics.gameObject, -1f, -1f, 1f, 0f, -1f, 1f);
            UIF.VLayout(serverMetrics.gameObject, 8f, UIF.Pad(0), TextAnchor.UpperLeft, true, true, true, false);

            var roomGrid = UIF.Rect("Overview.RoomGrid", serverMetrics);
            UIF.LE(roomGrid.gameObject, -1f, 0f, 1f, 0f, -1f, 0f);
            UIF.HLayout(roomGrid.gameObject, 10f, UIF.Pad(0), TextAnchor.UpperLeft, true, false, false, false);
            OverviewOnlineValue = AddOverviewMetricCard(roomGrid, Loc.T("Online remote players"), UITheme.SizeHeader, 1f);
            OverviewCapacityValue = AddOverviewMetricCard(roomGrid, Loc.T("Room capacity"), UITheme.SizeHeader, 1f, out OverviewCapacityDetail);
            OverviewJoinableValue = AddOverviewMetricCard(roomGrid, Loc.T("Allow joining"), UITheme.SizeBody, 1f);
            UIF.LE(OverviewOnlineValue.transform.parent.gameObject, -1f, 0f, 1f, 0f, 260f, 0f);
            UIF.LE(OverviewCapacityValue.transform.parent.gameObject, -1f, 0f, 1f, 0f, 260f, 0f);
            UIF.LE(OverviewJoinableValue.transform.parent.gameObject, -1f, 0f, 1f, 0f, 260f, 0f);
            var roomCardHeight = 0;
            foreach (var value in new[] { OverviewOnlineValue, OverviewCapacityValue, OverviewJoinableValue })
            {
                var card = value.transform.parent.GetComponent<RectTransform>();
                if (card == null) continue;
                var verticalLayout = card.GetComponent<VerticalLayoutGroup>();
                if (verticalLayout != null)
                {
                    var contentHeight = verticalLayout.padding.top + verticalLayout.padding.bottom;
                    for (var i = 0; i < card.childCount; i++)
                        contentHeight += Mathf.CeilToInt(LayoutUtility.GetPreferredHeight(card.GetChild(i) as RectTransform));
                    contentHeight += Mathf.Max(0, card.childCount - 1) * Mathf.CeilToInt(verticalLayout.spacing);
                    roomCardHeight = Math.Max(roomCardHeight, contentHeight);
                }
            }
            foreach (var value in new[] { OverviewOnlineValue, OverviewCapacityValue, OverviewJoinableValue })
            {
                var layout = value.transform.parent.GetComponent<LayoutElement>();
                if (layout != null)
                {
                    layout.minHeight = roomCardHeight;
                    layout.preferredHeight = roomCardHeight;
                    layout.flexibleHeight = 0f;
                }
            }
            var roomGridLayout = roomGrid.GetComponent<LayoutElement>();
            if (roomGridLayout != null) { roomGridLayout.minHeight = roomCardHeight; roomGridLayout.preferredHeight = roomCardHeight; }
            LayoutRebuilder.MarkLayoutForRebuild(roomGrid);

            NativeSettingsSection(GuiContent, Loc.T("Flight status"));
            BuildOverviewFlightMetrics();
            RefreshOverviewMetrics();
        }

        private static void BuildOverviewFlightMetrics()
        {
            var flightMetrics = UIF.Rect("Overview.FlightMetrics", GuiContent);
            UIF.LE(flightMetrics.gameObject, -1f, -1f, 1f, 0f, -1f, 1f);
            UIF.VLayout(flightMetrics.gameObject, 8f, UIF.Pad(0), TextAnchor.UpperLeft, true, true, true, false);

            var flightRow = AddOverviewMetricRow(flightMetrics,
                (Loc.T("Phase"), Mayday.GameState.Instance != null ? Loc.T(Mayday.GameState.Instance.Phase.ToString()) : Loc.T("Not initialized")),
                (Loc.T("Leg"), (Mayday.GameState.Instance != null ? Mayday.GameState.Instance.Leg : -1).ToString()),
                (Loc.T("Money"), "$" + (Mayday.GameState.Instance != null ? Mayday.GameState.Instance.Money : 0)));
            OverviewFlightPhaseValue = flightRow.First;
            OverviewFlightLegValue = flightRow.Second;
            OverviewMoneyValue = flightRow.Third;
        }

        private static void ResetOverviewReferences()
        {
            OverviewOnlineValue = null;
            OverviewCapacityValue = null;
            OverviewCapacityDetail = null;
            OverviewJoinableValue = null;
            OverviewFlightPhaseValue = null;
            OverviewFlightLegValue = null;
            OverviewMoneyValue = null;
            NextOverviewRefreshTime = 0f;
            GraffitiImport.StatusText = null;
        }

        private static TMP_Text AddOverviewMetricCard(Transform parent, string label, float valueSize, float flexibleWidth)
        {
            return AddOverviewMetricCard(parent, label, valueSize, flexibleWidth, false, out _);
        }

        private static TMP_Text AddOverviewMetricCard(Transform parent, string label, float valueSize, float flexibleWidth, out TMP_Text detailText)
        {
            return AddOverviewMetricCard(parent, label, valueSize, flexibleWidth, true, out detailText);
        }

        private static TMP_Text AddOverviewMetricCard(Transform parent, string label, float valueSize, float flexibleWidth, bool includeDetail, out TMP_Text detailText)
        {
            var panel = UIF.Panel(parent, "Overview.Metric." + label, UITheme.PaperDk, UITheme.RadiusSmall, false, false);
            UIF.LE(panel.Root.gameObject, 0f, -1f, flexibleWidth, 0f, 0f, -1f);
            UIF.VLayout(panel.Root.gameObject, 2f, UIF.Pad(14, 10, 10, 8), TextAnchor.UpperLeft, true, true, true, false);
            var labelText = NativeFlowText(panel.Root, "Label", label, UITheme.SizeSmall, UITheme.InkSoft, TextAlignmentOptions.Left, false);
            UIF.LE(labelText.gameObject, -1f, 22f, 1f, 0f, 1f, 22f);
            var valueText = NativeFlowText(panel.Root, "Value", string.Empty, valueSize, UITheme.Navy, TextAlignmentOptions.Left, true).GetComponent<TMP_Text>();
            UIF.LE(valueText.gameObject, -1f, valueSize >= UITheme.SizeHeader ? 38f : 32f, 1f, 0f, 1f, valueSize >= UITheme.SizeHeader ? 38f : 32f);
            detailText = null;
            if (includeDetail)
            {
                detailText = NativeFlowText(panel.Root, "Detail", string.Empty, UITheme.SizeSmall, UITheme.InkSoft, TextAlignmentOptions.Left, true).GetComponent<TMP_Text>();
                UIF.LE(detailText.gameObject, -1f, 20f, 1f, 0f, 1f, 20f);
            }
            return valueText;
        }

        private static (TMP_Text First, TMP_Text Second, TMP_Text Third) AddOverviewMetricRow(Transform parent,
            (string label, string value) first, (string label, string value) second, (string label, string value) third)
        {
            var row = UIF.Rect("Overview.MetricRow", parent);
            UIF.LE(row.gameObject, -1f, 78f, 1f, 0f, -1f, 78f);
            UIF.HLayout(row.gameObject, 10f, UIF.Pad(0), TextAnchor.MiddleCenter, true, true, true, false);
            var firstValue = AddOverviewMetricCard(row, first.label, UITheme.SizeBody, 1f);
            var secondValue = AddOverviewMetricCard(row, second.label, UITheme.SizeBody, 1f);
            var thirdValue = AddOverviewMetricCard(row, third.label, UITheme.SizeBody, 1f);
            firstValue.text = first.value ?? string.Empty;
            secondValue.text = second.value ?? string.Empty;
            thirdValue.text = third.value ?? string.Empty;
            return (firstValue, secondValue, thirdValue);
        }

        private static void RefreshOverviewMetrics()
        {
            NextOverviewRefreshTime = Time.unscaledTime + 0.5f;
            var state = Mayday.GameState.Instance;
            var configuredLimit = PlayerLimit?.Value ?? 0;
            var lobbyLimit = -1;
            var lobbyAvailable = false;
            var lobbyReadFailed = false;
            try
            {
                lobbyAvailable = LobbyService != null && LobbyService.InLobby && LobbyService.Lobby.IsValid();
                if (lobbyAvailable) lobbyLimit = Steamworks.SteamMatchmaking.GetLobbyMemberLimit(LobbyService.Lobby);
            }
            catch (Exception e)
            {
                lobbyReadFailed = true;
                Log?.LogDebug("[MaydayHostControl] 读取 Steam 大厅上限失败: " + e.Message);
            }
            var manager = NetworkManager.singleton;
            var managerLimit = manager != null ? manager.maxConnections : -1;
            var networkLimit = NetworkServer.maxConnections;

            if (OverviewOnlineValue != null) OverviewOnlineValue.text = Online.Count(x => x.Value != null && x.Value.SteamId != 0).ToString();
            if (OverviewCapacityValue != null) OverviewCapacityValue.text = configuredLimit.ToString();
            if (OverviewCapacityDetail != null)
            {
                var limitsMatch = lobbyAvailable && lobbyLimit == configuredLimit && managerLimit == configuredLimit && networkLimit == configuredLimit;
                OverviewCapacityDetail.text = lobbyReadFailed
                    ? Loc.T("Steam limit is temporarily unavailable")
                    : (!lobbyAvailable
                        ? Loc.T("No lobby; using current configuration")
                        : (limitsMatch
                            ? Loc.T("Steam / Manager / Network limits match")
                            : Loc.T("Limits differ · Steam {0} / Manager {1} / Network {2}", lobbyLimit >= 0 ? lobbyLimit.ToString() : Loc.T("Unavailable"), managerLimit, networkLimit)));
                OverviewCapacityDetail.color = lobbyReadFailed || (!lobbyAvailable || limitsMatch) ? UITheme.InkSoft : UITheme.Red;
            }
            if (OverviewJoinableValue != null)
            {
                OverviewJoinableValue.text = ManualJoinAllowed ? Loc.T("Open") : Loc.T("Closed");
                OverviewJoinableValue.color = ManualJoinAllowed ? UITheme.TealDk : UITheme.Red;
            }
            if (OverviewFlightPhaseValue != null) OverviewFlightPhaseValue.text = state != null ? Loc.T(state.Phase.ToString()) : Loc.T("Not initialized");
            if (OverviewFlightLegValue != null) OverviewFlightLegValue.text = state != null ? state.Leg.ToString() : "-1";
            if (OverviewMoneyValue != null) OverviewMoneyValue.text = "$" + (state != null ? state.Money : 0);

        }

        private static string OpenSteamProfile(ulong steamId)
        {
            if (steamId == 0) return Loc.T("Invalid SteamID");
            var id = new CSteamID(steamId);
            try
            {
                SteamFriends.ActivateGameOverlayToUser("steamid", id);
                return Loc.T("Requested Steam profile; if the overlay does not open, visit {0}", "https://steamcommunity.com/profiles/" + steamId);
            }
            catch (Exception e)
            {
                var url = "https://steamcommunity.com/profiles/" + steamId;
                Log?.LogWarning("[MaydayHostControl] 打开 Steam 资料失败: " + e.Message);
                return Loc.T("Steam overlay failed to open; profile link: {0}", url);
            }
        }

        private static string AddSteamFriend(ulong steamId)
        {
            if (steamId == 0) return Loc.T("Invalid SteamID");
            try
            {
                var id = new CSteamID(steamId);
                var relationship = SteamFriends.GetFriendRelationship(id);
                if (relationship == EFriendRelationship.k_EFriendRelationshipFriend) return Loc.T("This player is already a Steam friend");
                SteamFriends.ActivateGameOverlayToUser("friendadd", id);
                return Loc.T("Requested the Steam add-friend panel; confirm in Steam");
            }
            catch (Exception e)
            {
                Log?.LogWarning("[MaydayHostControl] 打开 Steam 好友面板失败: " + e.Message);
                return Loc.T("Cannot open the Steam friends panel; check Steam client and overlay settings");
            }
        }

        private static void BuildPlayers()
        {
            BuildPlayerCards();
        }

        private static string CurrentVisibility => PanelOpenedForDefaults
            ? (DefaultRoomVisibility?.Value ?? "FriendsOnly")
            : (LobbyService != null ? LobbyService.Visibility.ToString() : "FriendsOnly");

        // 房间页不再“失焦即存”：输入过程中只同步 pending，是否生效由左下角「保存并应用」决定。
        private static void RefreshFocusedRoomInputs()
        {
            if (!GuiVisible || GuiTab != 2) return;
            if (RoomNameInputField != null && RoomNameInputField.isFocused)
                GuiRoomNameInput = RoomNameInputField.text ?? string.Empty;
            if (CapacityInputField != null && CapacityInputField.isFocused)
                PendingCapacityText = Digits3(CapacityInputField.text);
            if (RoomPasswordField != null && RoomPasswordField.isFocused)
                RoomPasswordDraft = RoomPasswordField.text ?? string.Empty;
            if (MoneyInputField != null && MoneyInputField.isFocused)
                PendingMoneyText = Digits(MoneyInputField.text, 10);
            if (MilesInputField != null && MilesInputField.isFocused)
                PendingMilesText = Digits(MilesInputField.text, 9);
        }

        private static bool HasPendingRoomEdits()
        {
            if (!RoomPendingActive) return false;
            if (SanitizeRoomName(GuiRoomNameInput) != RoomBaselineName) return true;
            if (Digits3(PendingCapacityText) != Digits3(RoomBaselineCapacity)) return true;
            if (!string.Equals(RoomVisibilityPending, RoomBaselineVisibility, StringComparison.Ordinal)) return true;
            if (RoomJoinablePending != RoomBaselineJoinable) return true;
            if (RoomPaintPending != RoomBaselinePaint) return true;
            if (!string.Equals(RoomPasswordDraft ?? string.Empty, RoomBaselinePassword ?? string.Empty, StringComparison.Ordinal)) return true;
            if (!string.IsNullOrEmpty(RoomBaselineMoney) &&
                !string.Equals(Digits(PendingMoneyText, 10), RoomBaselineMoney, StringComparison.Ordinal)) return true;
            if (!string.IsNullOrEmpty(RoomBaselineMiles) &&
                !string.Equals(Digits(PendingMilesText, 9), RoomBaselineMiles, StringComparison.Ordinal)) return true;
            return false;
        }

        private static void RefreshRoomSaveButton()
        {
            if (SaveRoomChangesButton == null) return;
            var visible = GuiVisible && GuiTab == 2 && HasPendingRoomEdits();
            if (SaveRoomChangesButton.gameObject.activeSelf != visible)
                SaveRoomChangesButton.gameObject.SetActive(visible);
        }

        // 把 pending 的每一项按需提交；返回第一条非空结果给通知条。
        private static string SaveRoomChanges()
        {
            var result = string.Empty;
            if (SanitizeRoomName(GuiRoomNameInput) != RoomBaselineName) result = ApplyRoomName();
            if (Digits3(PendingCapacityText) != Digits3(RoomBaselineCapacity))
            {
                var capacityResult = ApplyCapacity();
                if (!string.IsNullOrEmpty(capacityResult)) result = capacityResult;
            }
            if (!string.Equals(RoomVisibilityPending, RoomBaselineVisibility, StringComparison.Ordinal))
            {
                var index = Array.IndexOf(RoomVisibilityValues, RoomVisibilityPending);
                if (index >= 0)
                {
                    var visibilityResult = ApplyVisibility(index);
                    if (!string.IsNullOrEmpty(visibilityResult)) result = visibilityResult;
                }
            }
            if (RoomJoinablePending != RoomBaselineJoinable)
            {
                var joinResult = ApplyJoinable(RoomJoinablePending);
                if (!string.IsNullOrEmpty(joinResult)) result = joinResult;
            }
            if (RoomPaintPending != RoomBaselinePaint)
            {
                var paintResult = ApplyPaintAll(RoomPaintPending);
                if (!string.IsNullOrEmpty(paintResult)) result = paintResult;
            }
            if (!string.Equals(RoomPasswordDraft ?? string.Empty, RoomBaselinePassword ?? string.Empty, StringComparison.Ordinal))
            {
                var passwordResult = ApplyRoomPassword(RoomPasswordDraft);
                if (!string.IsNullOrEmpty(passwordResult)) result = passwordResult;
            }
            if (!string.IsNullOrEmpty(RoomBaselineMoney) &&
                !string.Equals(Digits(PendingMoneyText, 10), RoomBaselineMoney, StringComparison.Ordinal))
            {
                var moneyResult = ApplyMoneyText();
                if (!string.IsNullOrEmpty(moneyResult)) result = moneyResult;
            }
            if (!string.IsNullOrEmpty(RoomBaselineMiles) &&
                !string.Equals(Digits(PendingMilesText, 9), RoomBaselineMiles, StringComparison.Ordinal))
            {
                var milesResult = ApplyMilesText();
                if (!string.IsNullOrEmpty(milesResult)) result = milesResult;
            }

            RoomPendingActive = false;
            LogEvent("room-save", "pendingCleared=true result=" + (string.IsNullOrEmpty(result) ? "<none>" : "set"));
            return string.IsNullOrEmpty(result) ? Loc.T("Room settings saved and applied") : result;
        }

        private static void HandleBlankPanelClick()
        {
            var down = (NativeInput.GetAsyncKeyState(0x01) & 0x8000) != 0;
            var pressed = down && !GuiMouseDown;
            GuiMouseDown = down;
            if (!pressed || !GuiVisible || GuiTab != 2) return;

            var eventSystem = EventSystem.current;
            if (eventSystem == null) return;
            var selected = eventSystem.currentSelectedGameObject;
            var nameInput = RoomNameInputField != null && RoomNameInputField.isFocused;
            var capacityInput = CapacityInputField != null && CapacityInputField.isFocused;
            if (!nameInput && !capacityInput && selected == null) return;

            if (!NativeInput.TryGetCursorPosition(out var cursorPosition)) return;
            var pointer = new PointerEventData(eventSystem) { position = cursorPosition };
            var hits = new System.Collections.Generic.List<RaycastResult>();
            eventSystem.RaycastAll(pointer, hits);
            var hitSelectable = false;
            if (hits != null)
            {
                for (var i = 0; i < hits.Count; i++)
                {
                    var hit = hits[i].gameObject;
                    if (hit != null && hit.GetComponentInParent<Selectable>() != null)
                    {
                        hitSelectable = true;
                        break;
                    }
                }
            }
            if (hitSelectable) return;

            if (nameInput) RoomNameInputField.DeactivateInputField();
            if (capacityInput) CapacityInputField.DeactivateInputField();
            if (eventSystem != null) eventSystem.SetSelectedGameObject(null);
        }

        private const float NativeContentWidth = 1116f;

        private static System.Reflection.MethodInfo _officialRowBase;
        private static bool OfficialRowBaseProbed;
        private static bool OfficialRowBaseLogged;

        // Row is instance-bound to SettingsScreen's tip state; RowBase is the native stateless factory.
        private static Transform TryOfficialRow(Transform parent, string label, string description, float height)
        {
            if (!OfficialRowBaseProbed)
            {
                OfficialRowBaseProbed = true;
                _officialRowBase = AccessTools.Method(typeof(SettingsScreen), "RowBase", new[] {
                    typeof(Transform), typeof(string), typeof(float), typeof(string),
                    typeof(RectTransform).MakeByRefType(), typeof(RectTransform).MakeByRefType(), typeof(GlyphId?) });
            }
            if (_officialRowBase == null) return null;
            var childrenBefore = parent.childCount;
            try
            {
                var args = new object[] { parent, label, height, null, null, null, null };
                var control = _officialRowBase.Invoke(null, args) as RectTransform;
                if (control == null) throw new InvalidOperationException("RowBase returned no control");
                var texts = args[5] as RectTransform;
                var text = texts != null ? texts.Find("Label")?.GetComponent<UIText>() : null;
                if (text != null) text.Text = label;
                if (!OfficialRowBaseLogged)
                {
                    OfficialRowBaseLogged = true;
                    LogEvent("native-ui", "settingsRows=official-RowBase");
                }
                return control;
            }
            catch (Exception e)
            {
                _officialRowBase = null; // Failed private-API probes are not retried for every row/frame.
                for (var i = parent.childCount - 1; i >= childrenBefore; i--)
                {
                    var partial = parent.GetChild(i);
                    partial.gameObject.SetActive(false);
                    UnityEngine.Object.Destroy(partial.gameObject);
                }
                Log?.LogWarning("[MaydayHostControl] official RowBase unavailable; using public UIF: " + e.Message);
                return null;
            }
        }

        // 官方设置行的控件一律贴右缘：行内容建好后统一把控件容器里的子元素右对齐。

        private static Transform NewNativeSettingRow(Transform parent, string name, string label, string description, float height)
        {
            // SettingsScreen.Row's actual default is 64; preserve the native label/control structure.
            var control = TryOfficialRow(parent, label, null, 64f);
            if (control == null)
            {
                var row = UIF.Row(parent, "Row", 64f, 18f, UIF.Pad(10, 6, 0, 0));
                var texts = UIF.Rect("Texts", row);
                UIF.LE(texts.gameObject, 0f, 64f, 1f);
                UIF.HLayout(texts.gameObject, 10f, null, TextAnchor.MiddleLeft, true, true, false, false);
                var title = UIF.Text(texts, "Label", label, 26f, UITheme.Ink);
                title.Ellipsis();
                UIF.LE(title.gameObject, -1f, 34f);
                var fill = UIF.Rect("Fill", texts);
                UIF.LE(fill.gameObject, 0f, 1f, 1f);
                var slot = UIF.Rect("Control", row);
                UIF.HLayout(slot.gameObject, 10f, null, TextAnchor.MiddleRight, true, true, false, false);
                UIF.LE(slot.gameObject, 440f, 56f);
                control = slot;
            }
            control.parent.name = "OfficialSettingRow." + name;
            control.name = "OfficialControl";
            // Keep Mod descriptions without attaching them to the game's private tipList/buildPage state.
            if (!string.IsNullOrEmpty(description))
            {
                var note = UIF.Text(parent, "NativeDescription." + name, description, UITheme.SizeSmall,
                    UITheme.InkSoft, TextAlignmentOptions.TopLeft, false, true);
                UIF.LE(note.gameObject, -1f, -1f, 1f);
            }
            return control;
        }

        private static void FitSelectorWidth(UISelector selector, string[] options, float minWidth, float maxWidth, float padding = 96f)
        {
            // UIF.Selector owns its label/arrow sizing; keep the factory's native width and typography.
        }

        // 官方 SettingsScreen.KeyButton 的等价构造：Secondary 按钮 240×50、标签 AutoSize(17)、
        // 内部用官方 UIF.KeyCap 画键帽（未处于捕获状态时显示当前按键）。
        private static UIButton KeybindButton(Transform slot, string name, string keyName, bool capturing, Action onClick)
        {
            var button = UIF.Button(slot, name, capturing ? Loc.T("Waiting for key…") : string.Empty,
                NativeAction(onClick), ButtonStyle.Secondary, 240f, 50f, new GlyphId?(), 25f, -1f);
            UIF.LE(button.gameObject, 240f, 50f, 0f, 0f, 240f, 50f);
            if (button.Label != null) button.Label.AutoSize(17f);
            if (capturing || string.IsNullOrEmpty(keyName)) return button;
            UIF.KeyCap(button.transform, "Cap", keyName, 18f, out var capRoot, false);
            if (capRoot != null) UIF.At(capRoot, UIF.Center, Vector2.zero, new Vector2(56f, 30f));
            return button;
        }
        private static void StyleOfficialKeybindButton(UIButton button)
        {
            if (button == null) return;
            UIF.Recolor(button, ButtonStyle.Secondary);
        }
        private static void RefreshSettingsToggleVisuals()
        {
            if (CameraFlyControlsToggle != null && CameraFlyControlsRefreshFrame >= 0 && Time.frameCount >= CameraFlyControlsRefreshFrame && GuiVisible)
            {
                CameraFlyControlsRefreshFrame = -1;
                try
                {
                    CameraFlyControlsToggle.SetValue(CameraFlyPlayerControls != null && CameraFlyPlayerControls.Value, true);
                    ToggleVisual(CameraFlyControlsToggle);
                }
                catch { }
            }
            if (ForceAutopilotToggle != null && ForceAutopilotRefreshFrame >= 0 && Time.frameCount >= ForceAutopilotRefreshFrame && GuiVisible)
            {
                ForceAutopilotRefreshFrame = -1;
                try
                {
                    ForceAutopilotToggle.SetValue(ForceAutopilot != null && ForceAutopilot.Value, true);
                    ToggleVisual(ForceAutopilotToggle);
                }
                catch { }
            }
        }

        private static void NativeSettingsSection(Transform parent, string title)
        {
            // 与官方 SettingsScreen.Section 的无提示分支逐条一致（按当前游戏 IL 复刻）：
            // Spacer(10) + UIF.KText 21pt 标题（TealDk、BottomLeft、Upper、字距 6）+ 34 高；官方没有分隔线。
            var first = parent.childCount;
            UIF.Spacer(parent, 10f);
            var text = UIF.KText(parent, "Section", title, UITheme.SizeSmall, UITheme.TealDk,
                TextAlignmentOptions.BottomLeft, true, false);
            text.Upper = true;
            text.Tmp.characterSpacing = 6f;
            UIF.LE(text.gameObject, -1f, 34f);
            // 小标题下方的分割线：把每个分区隔开（官方设置页没有，这里按你的要求还原）。
            UIF.Divider(parent, new Color(0.14f, 0.2f, 0.33f, 0.1f), 2f);
            for (var i = first; i < parent.childCount; i++) parent.GetChild(i).name = "NativeSection." + i;
        }

        private static Mayday.ItemInfo[] GetGrantableItemInfos()
        {
            try
            {

                var result = new List<Mayday.ItemInfo>();
                var all = Mayday.ItemCatalog.All;
                if (all == null) return Array.Empty<Mayday.ItemInfo>();
                for (var i = 0; i < all.Count; i++)
                {
                    var item = all[i];
                    if (item != null && !string.IsNullOrWhiteSpace(item.id) && IsGrantableItemId(item.id)) result.Add(item);
                }
                return result.OrderBy(x => x.category.ToString()).ThenBy(x => x.DisplayName).ToArray();
            }
            catch (Exception e)
            {
                Log?.LogWarning("[MaydayHostControl] failed to build grant item list: " + e.Message);
                return Array.Empty<Mayday.ItemInfo>();
            }
        }

        private static string GetGrantItemDisplayName(Mayday.ItemInfo item)
        {
            return item == null || string.IsNullOrWhiteSpace(item.DisplayName) ? (item?.id ?? string.Empty) : item.DisplayName;
        }

        private static string GetGrantItemDisplayName(Mayday.ItemInfo[] items, string id)
        {
            var item = items?.FirstOrDefault(x => x != null && x.id == id);
            return GetGrantItemDisplayName(item);
        }

        private static bool MatchesGrantItemSearch(Mayday.ItemInfo item, string search)
        {
            if (item == null) return false;
            if (string.IsNullOrWhiteSpace(search)) return true;
            var value = search.Trim();
            return (item.DisplayName ?? string.Empty).IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0 ||
                   (item.id ?? string.Empty).IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0 ||
                   item.category.ToString().IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // 房间页：行、输入框、选择器、开关全部走官方工厂（SettingsScreen.RowBase + UIF.*），
        // 房间名/容量/可见性/允许加入/涂装/密码统一走 Steam 大厅与官方 LobbySetup 接口。
        private static readonly string[] RoomVisibilityValues = { "Private", "FriendsOnly", "Public" };

        private static bool InLiveLobby => LobbyService != null && LobbyService.InLobby && LobbyService.Lobby.IsValid();

        private static bool CurrentPaintAllowed => InLiveLobby ? Mayday.LobbySetup.PaintAll : Mayday.LobbySetup.DraftPaintAll;

        // 建房页 / 房间页共用的名字源：
        // - 建房前（配置页）：取官方 LobbySetup 的待用草稿名，改了就回写，保证"模组里输入 = 建房时用的"；
        // - 房内：取大厅当前名，改了就写到 Steam 大厅（ApplyRoomName）。
        private static string SyncDraftRoomName(string current)
        {
            var cleaned = SanitizeRoomName(current);
            if (cleaned.Length == 0) return string.Empty;
            try
            {
                // 官方建房用 LobbySetup.ArmedLobbyName()，没配置时回落到 DefaultName()。
                // 这里把模组输入的名字写进草稿，建房时就会用它。
                var draft = Mayday.LobbySetup.DraftName;
                if (!string.Equals(draft, cleaned, StringComparison.Ordinal))
                    Mayday.LobbySetup.SetDraftName(cleaned);
            }
            catch (Exception e) { LogEvent("room-name-draft-error", e.Message); }
            return cleaned;
        }

        // 反方向：建房流程里游戏自己改了名字（或用了 DefaultName），把它同步回模组输入框。
        // 节流：每秒检查一次足够，每帧调 Steam API 会明显拖慢。
        private static float NextRoomNamePullAt;

        private static void PullRoomNameFromLobby()
        {
            if (Time.unscaledTime < NextRoomNamePullAt) return;
            NextRoomNamePullAt = Time.unscaledTime + 1f;
            try
            {
                var live = InLiveLobby ? LobbyService.LobbyName : null;
                if (!string.IsNullOrWhiteSpace(live) && RoomName != null && !string.Equals(RoomName.Value, live, StringComparison.Ordinal))
                {
                    RoomName.Value = live;
                    Settings.Save();
                    LogEvent("room-name-pulled", "length=" + live.Length);
                }
            }
            catch (Exception e) { LogEvent("room-name-pull-error", e.Message); }
        }

        private static string CurrentRoomNameHint()
        {
            try
            {
                if (InLiveLobby && !string.IsNullOrWhiteSpace(LobbyService.LobbyName)) return LobbyService.LobbyName;
            }
            catch { }
            try
            {
                var fallback = Mayday.LobbySetup.DefaultName();
                if (!string.IsNullOrWhiteSpace(fallback)) return fallback;
            }
            catch { }
            return string.Empty;
        }

        private static string Digits3(string value) => new string((value ?? string.Empty).Where(char.IsDigit).Take(3).ToArray());

        private static string VisibilityTokenOf(string value)
        {
            if (string.Equals(value, "Public", StringComparison.OrdinalIgnoreCase)) return "public";
            if (string.Equals(value, "Private", StringComparison.OrdinalIgnoreCase)) return "private";
            return "friends";
        }

        private static void BuildRoom()
        {
            NativeSettingsSection(GuiContent, Loc.T(PanelOpenedForDefaults ? "Next room defaults" : "Room settings"));

            // 进入页面时记录一份“已生效”快照；之后所有改动只落在 pending 变量里，
            // 由左下角的「保存并应用」统一提交（不再失焦即存）。
            if (!RoomPendingActive)
            {
                RoomBaselineName = RoomName?.Value ?? string.Empty;
                RoomBaselineCapacity = (PlayerLimit?.Value ?? 6).ToString();
                RoomBaselineVisibility = CurrentVisibility;
                RoomBaselineJoinable = CurrentJoinAllowed;
                RoomBaselinePaint = CurrentPaintAllowed;
                RoomBaselinePassword = Mayday.LobbySetup.DraftPassword ?? string.Empty;
                var moneyState = Mayday.GameState.Instance;
                RoomBaselineMoney = moneyState != null ? moneyState.Money.ToString() : string.Empty;
                RoomBaselineMiles = NetworkServer.activeHost && !PanelOpenedForDefaults ? SafeMiles().ToString() : string.Empty;
                GuiRoomNameInput = RoomBaselineName;
                PendingCapacityText = RoomBaselineCapacity;
                RoomVisibilityPending = RoomBaselineVisibility;
                RoomJoinablePending = RoomBaselineJoinable;
                RoomPaintPending = RoomBaselinePaint;
                RoomPasswordDraft = RoomBaselinePassword;
                PendingMoneyText = RoomBaselineMoney;
                PendingMilesText = RoomBaselineMiles;
                RoomPendingActive = true;
            }

            // 房间名称：官方 UIF.Input（带官方焦点环与输入动效）；留空时灰色占位显示当前房间名。
            var nameRow = NewNativeSettingRow(GuiContent, "RoomName", Loc.T("Room name"), null, 64f);
            RoomNameInputField = UIF.Input(nameRow, "RoomNameInput", GuiRoomNameInput ?? string.Empty,
                CurrentRoomNameHint(), 32, // 与官方 LobbySetup.CleanName 的名称上限一致
                NativeStringAction(value => { GuiRoomNameInput = value ?? string.Empty; RefreshRoomSaveButton(); }), 420f, 52f);
            RoomNameInputField.onEndEdit.AddListener(value => { GuiRoomNameInput = value ?? string.Empty; RefreshRoomSaveButton(); });

            var capacityRow = NewNativeSettingRow(GuiContent, "RoomCapacity", Loc.T("Capacity"), null, 64f);
            CapacityInputField = UIF.Input(capacityRow, "RoomCapacityInput", PendingCapacityText ?? PlayerLimit.Value.ToString(),
                "1-250", 3, NativeStringAction(value => { PendingCapacityText = Digits3(value); RefreshRoomSaveButton(); }), 120f, 52f);
            CapacityInputField.contentType = TMP_InputField.ContentType.IntegerNumber;
            CapacityInputField.onEndEdit.AddListener(value => { PendingCapacityText = Digits3(value); RefreshRoomSaveButton(); });

            // 房间可见性：官方 UISelector，与官方设置页的三选一控件完全一致。
            var visibilityRow = NewNativeSettingRow(GuiContent, "RoomVisibility", Loc.T("Room visibility"), null, 64f);
            var visibilityIndex = Array.IndexOf(RoomVisibilityValues, CurrentVisibility);
            RoomVisibilitySelector = UIF.Selector(visibilityRow, "RoomVisibilitySelector",
                new[] { Loc.T("Invite only"), Loc.T("Friends only"), Loc.T("Public") },
                visibilityIndex < 0 ? 1 : visibilityIndex,
                NativeIntAction(index =>
                {
                    if (index >= 0 && index < RoomVisibilityValues.Length) RoomVisibilityPending = RoomVisibilityValues[index];
                    RefreshRoomSaveButton();
                }), 420f);

            var joinControl = NewNativeSettingRow(GuiContent, "RoomJoinable", Loc.T("Allow joining"), null, 64f);
            RoomJoinableToggle = UIF.Toggle(joinControl, "RoomJoinableToggle", RoomJoinablePending,
                NativeBoolAction(value => { RoomJoinablePending = value; RefreshRoomSaveButton(); }));
            RoomJoinableToggle.SetValue(RoomJoinablePending, true);

            var paintControl = NewNativeSettingRow(GuiContent, "RoomPaintAll", Loc.T("Everyone can paint the plane"), null, 64f);
            RoomPaintToggle = UIF.Toggle(paintControl, "RoomPaintToggle", RoomPaintPending,
                NativeBoolAction(value => { RoomPaintPending = value; RefreshRoomSaveButton(); }));
            RoomPaintToggle.SetValue(RoomPaintPending, true);
            ToggleVisual(RoomPaintToggle);

            // 房间密码：官方密码框写法（contentType/inputType = Password）+ 官方眼睛图标按钮切换明文。
            var passwordControl = NewNativeSettingRow(GuiContent, "RoomPassword", Loc.T("Room password"), null, 64f);
            var passwordGroup = UIF.Rect("PasswordGroup", passwordControl);
            UIF.HLayout(passwordGroup.gameObject, 8f, null, TextAnchor.MiddleRight, true, true, false, false);
            UIF.LE(passwordGroup.gameObject, 440f, 56f);
            RoomPasswordDraft = Mayday.LobbySetup.DraftPassword ?? string.Empty;
            RoomPasswordField = UIF.Input(passwordGroup, "RoomPasswordInput", RoomPasswordDraft, "lobby.pass_ph",
                24, // 与官方 LobbySetup.ClampPass 的密码上限一致
                NativeStringAction(value => { RoomPasswordDraft = value ?? string.Empty; RefreshRoomSaveButton(); }), 356f, 52f);
            RoomPasswordField.contentType = TMP_InputField.ContentType.Password;
            RoomPasswordField.inputType = TMP_InputField.InputType.Password;
            RoomPasswordField.onEndEdit.AddListener(value => { RoomPasswordDraft = value ?? string.Empty; RefreshRoomSaveButton(); });
            RoomPasswordEyeButton = UIF.IconButton(passwordGroup, "RoomPasswordEye", Mayday.UI.GlyphId.Eye,
                NativeAction(ToggleRoomPasswordShown), ButtonStyle.Secondary, 52f);
            ApplyRoomPasswordMask(false);

            // 经济：房主在房间内可直接改金钱（走官方 ServerAddMoney + 账本 key，SyncVar 自动同步给客户端）。
            if (NetworkServer.activeHost && !PanelOpenedForDefaults)
            {
                // 游戏性分区：先放一个空标题占位，具体选项以后再往里加。
                NativeSettingsSection(GuiContent, Loc.T("Gameplay"));

                NativeSettingsSection(GuiContent, Loc.T("Money"));
                if (!RoomPendingActive && Mayday.GameState.Instance != null)
                    PendingMoneyText = Mayday.GameState.Instance.Money.ToString();
                var moneyRow = NewNativeSettingRow(GuiContent, "RoomMoney", Loc.T("Set game money"), null, 64f);
                MoneyInputField = UIF.Input(moneyRow, "RoomMoneyInput", PendingMoneyText, "0", 10,
                    NativeStringAction(value => { PendingMoneyText = Digits(value, 10); RefreshRoomSaveButton(); }), 180f, 52f);
                MoneyInputField.contentType = TMP_InputField.ContentType.IntegerNumber;
                MoneyInputField.onEndEdit.AddListener(value => { PendingMoneyText = Digits(value, 10); RefreshRoomSaveButton(); });

                // 里程（服装里程 Miles）是本地数据，不像金钱那样走 SyncVar：写完立刻存盘并刷新界面。
                if (!RoomPendingActive)
                    PendingMilesText = SafeMiles().ToString();
                var milesRow = NewNativeSettingRow(GuiContent, "RoomMiles", Loc.T("Set miles"), null, 64f);
                MilesInputField = UIF.Input(milesRow, "RoomMilesInput", PendingMilesText, "0", 9,
                    NativeStringAction(value => { PendingMilesText = Digits(value, 9); RefreshRoomSaveButton(); }), 180f, 52f);
                MilesInputField.contentType = TMP_InputField.ContentType.IntegerNumber;
                MilesInputField.onEndEdit.AddListener(value => { PendingMilesText = Digits(value, 9); RefreshRoomSaveButton(); });

                // 游戏性：都直接改服务端自己读的静态/难度值，选中立即生效，不需要点保存。
                var appetiteRow = NewNativeSettingRow(GuiContent, "RoomAppetite", Loc.T("Passenger appetite"), null, 64f);
                UIF.Selector(appetiteRow, "RoomAppetiteSelector",
                    GameplayTuning.PercentLabels,
                    GameplayTuning.IndexOf(GameplayTuning.AppetiteMul),
                    NativeIntAction(GameplayTuning.ApplyAppetite), 420f);

                var toiletRow = NewNativeSettingRow(GuiContent, "RoomToilet", Loc.T("Toilet frequency"), null, 64f);
                UIF.Selector(toiletRow, "RoomToiletSelector",
                    GameplayTuning.PercentLabels,
                    GameplayTuning.IndexOf(GameplayTuning.ToiletMul),
                    NativeIntAction(GameplayTuning.ApplyToilet), 420f);

                var smokerRow = NewNativeSettingRow(GuiContent, "RoomSmoker", Loc.T("Smoker count"), null, 64f);
                UIF.Selector(smokerRow, "RoomSmokerSelector",
                    GameplayTuning.PercentLabels,
                    GameplayTuning.IndexOf(GameplayTuning.SmokerMul),
                    NativeIntAction(GameplayTuning.ApplySmoker), 420f);

                // 引擎推力：直接改服务端 MekPreStep 每步写入的 PowerMul，选中立即生效，会话级。
                var engineRow = NewNativeSettingRow(GuiContent, "RoomEngineThrust", Loc.T("Engine thrust"), null, 64f);
                UIF.Selector(engineRow, "RoomEngineThrustSelector",
                    EngineTuning.PercentLabels,
                    EngineTuning.IndexOf(EngineTuning.ThrustMul),
                    NativeIntAction(EngineTuning.ApplyThrust), 420f);

                // 允许绑架（会话级，服务端静态值）：打倒 + 胶带捆 = 淘汰并上人偶，任何人对尸体按/长按 E 原地复活。
                var kidnapControl = NewNativeSettingRow(GuiContent, "RoomKidnap", Loc.T("Allow kidnapping"), null, 64f);
                KidnapMod.KidnapToggle = UIF.Toggle(kidnapControl, "RoomKidnapToggle", KidnapMod.AllowKidnap,
                    NativeBoolAction(KidnapMod.SetAllowKidnap));
                KidnapMod.KidnapToggle.SetValue(KidnapMod.AllowKidnap, true);
                ToggleVisual(KidnapMod.KidnapToggle);

                // 允许赌场（会话级，服务端静态值，默认开）：关掉后任何人（含房主）站进赌场室内区域都会被自动传送到赌场门口。
                var casinoControl = NewNativeSettingRow(GuiContent, "RoomCasino", Loc.T("Allow casino"), null, 64f);
                CasinoAccess.CasinoToggle = UIF.Toggle(casinoControl, "RoomCasinoToggle", CasinoAccess.AllowCasino,
                    NativeBoolAction(CasinoAccess.SetAllowCasino));
                CasinoAccess.CasinoToggle.SetValue(CasinoAccess.AllowCasino, true);
                ToggleVisual(CasinoAccess.CasinoToggle);
            }

            // 搜索：调用游戏自己的 Steam 大厅列表接口，看当前有多少房间在列、自己的房间在不在里面。
            if (!PanelOpenedForDefaults)
            {
                NativeSettingsSection(GuiContent, Loc.T("Steam rooms"));
                var searchRow = NewNativeSettingRow(GuiContent, "LobbySearch", Loc.T("Search Steam rooms"),
                    Loc.T("Query the same lobby list the game uses, and check whether your room is listed."), 64f);
                NativeButton(searchRow, "LobbySearchOpen", Loc.T("Open"), ButtonStyle.Secondary, 160f, 48f,
                    OpenLobbySearchWindow);
            }
        }

        // 里程数据可能还没初始化，统一走这里取，异常时回 0。
        private static int SafeMiles()
        {
            try { return Mayday.WardrobeStore.Miles; }
            catch { return 0; }
        }

        private static string ApplyMilesText()
        {
            if (!int.TryParse(PendingMilesText, out var target) || target < 0)
                return Loc.T("Miles must be zero or greater");
            if (target > 999999999) return Loc.T("Miles change is out of range");
            var before = SafeMiles();
            if (target == before) return Loc.T("Miles are already {0}", before);
            try
            {
                // 官方入口 WardrobeStore.Add(int,bool) 在正式版是 internal：反射调用。
                // 内部会改 Data.miles → RaiseChanged → Save（本地存档），所以里程商店会立刻刷新。
                var add = AccessTools.Method(typeof(Mayday.WardrobeStore), "Add");
                if (add != null) add.Invoke(null, new object[] { target - before, false });
                else
                {
                    // 兜底：直接写 Data.miles 再重启静态数据，尽量接近官方路径。
                    var dataField = AccessTools.Field(typeof(Mayday.WardrobeStore), "d");
                    var data = dataField != null ? dataField.GetValue(null) : null;
                    var milesField = data != null ? AccessTools.Field(data.GetType(), "miles") : null;
                    if (milesField == null) return Loc.T("Miles could not be applied");
                    milesField.SetValue(data, target);
                    AccessTools.Method(typeof(Mayday.WardrobeStore), "RaiseChanged")?.Invoke(null, null);
                    AccessTools.Method(typeof(Mayday.WardrobeStore), "Save")?.Invoke(null, null);
                }
            }
            catch (Exception e)
            {
                LogEvent("miles-error", e.GetType().Name + ": " + e.Message);
                return Loc.T("Action failed: {0}", e.Message);
            }
            var after = SafeMiles();
            PendingMilesText = after.ToString();
            if (MilesInputField != null) MilesInputField.SetTextWithoutNotify(PendingMilesText);
            LogEvent("miles-adjusted", "before=" + before + " target=" + target + " after=" + after);
            return after == target
                ? Loc.T("Miles updated to {0}", after)
                : Loc.T("Miles update requested; current value is {0}", after);
        }

        private static string Digits(string value, int max)
        {
            return new string((value ?? string.Empty).Where(char.IsDigit).Take(Mathf.Max(1, max)).ToArray());
        }

        private static string ApplyMoneyText()
        {
            if (!NetworkServer.activeHost) return Loc.T("Only the host can change money");
            var state = Mayday.GameState.Instance;
            if (state == null) return Loc.T("Only available when hosting a room");
            if (!int.TryParse(PendingMoneyText, out var target) || target < 0)
                return Loc.T("Money must be zero or greater");
            var before = state.Money;
            var delta = (long)target - before;
            if (delta == 0) return Loc.T("Money is already {0}", before);
            if (delta < -2147483648L || delta > 2147483647L) return Loc.T("Money change is out of range");
            // 直接写同步变量：GeneratedSyncVarSetter 会更新 Money 并触发 MoneyChanged、同步给客户端。
            // 不走 ServerAddMoney，避免 EconomyRules.ScaleLedger 把管理端设定的金额缩放掉（这就是之前“改了没生效”的原因）。
            state.NetworkMoney = target;
            var after = state.Money;
            LogEvent("money-adjusted", "before=" + before + " target=" + target + " after=" + after + " delta=" + delta);
            return after == target
                ? Loc.T("Money updated to {0}", after)
                : Loc.T("Money update requested; current value is {0}", after);
        }

        private static void ToggleRoomPasswordShown()
        {
            RoomPasswordShown = !RoomPasswordShown;
            ApplyRoomPasswordMask(true);
        }

        // 与官方 LobbySetupCard.ApplyMask 相同：切换 contentType/inputType 后强制刷新显示，眼睛按钮带官方 Punch 动效。
        private static void ApplyRoomPasswordMask(bool flipped)
        {
            if (RoomPasswordField == null) return;
            var contentType = RoomPasswordShown ? TMP_InputField.ContentType.Standard : TMP_InputField.ContentType.Password;
            if (RoomPasswordField.contentType != contentType)
            {
                RoomPasswordField.contentType = contentType;
                RoomPasswordField.inputType = RoomPasswordShown ? TMP_InputField.InputType.Standard : TMP_InputField.InputType.Password;
                RoomPasswordField.ForceLabelUpdate();
            }
            if (RoomPasswordEyeButton == null) return;
            RoomPasswordEyeButton.SetSelected(RoomPasswordShown);
            if (!flipped || RoomPasswordEyeButton.Icon == null) return;
            try { Mayday.UI.UITween.Punch(RoomPasswordEyeButton.Icon.transform, 0.2f, 0.26f); } catch { }
        }

        private static string ApplyVisibility(int index)
        {
            if (index < 0 || index >= RoomVisibilityValues.Length) return string.Empty;
            var value = RoomVisibilityValues[index];
            RoomVisibilityPending = value;
            if (DefaultRoomVisibility != null) DefaultRoomVisibility.Value = value;
            if (RoomDefaultsConfigured != null) RoomDefaultsConfigured.Value = true;
            Settings.Save();
            if (!InLiveLobby) return Loc.T("Room defaults saved; they will apply when you next host a room.");
            try
            {
                var type = index == 0 ? ELobbyType.k_ELobbyTypePrivate
                    : index == 1 ? ELobbyType.k_ELobbyTypeFriendsOnly
                    : ELobbyType.k_ELobbyTypePublic;
                if (!Steamworks.SteamMatchmaking.SetLobbyType(LobbyService.Lobby, type))
                    return Loc.T("Room visibility could not be applied");
                // 与官方 OnLobbyCreated 一样同步 "vis" 大厅数据，并镜像到游戏自身的 Visibility 状态。
                Steamworks.SteamMatchmaking.SetLobbyData(LobbyService.Lobby, Mayday.Net.SteamLobbyService.KeyVisibility, VisibilityTokenOf(value));
                var parsed = (Mayday.LobbyVisibility)Enum.Parse(typeof(Mayday.LobbyVisibility), value, true);
                AccessTools.Field(typeof(Mayday.Net.SteamLobbyService), "<Visibility>k__BackingField")?.SetValue(LobbyService, parsed);
                SyncRoomLobbyData(LobbyService);
                LogEvent("room-visibility", "value=" + value + " lobby=" + LobbyService.Lobby.m_SteamID);
                return Loc.T("Room settings saved and applied");
            }
            catch (Exception e)
            {
                LogEvent("room-visibility-error", e.Message);
                return Loc.T("Action failed: {0}", e.Message);
            }
        }

        private static string ApplyPaintAll(bool on)
        {
            Mayday.LobbySetup.SetDraftPaint(on);
            if (RoomDefaultsConfigured != null) RoomDefaultsConfigured.Value = true;
            Settings.Save();
            var applied = !InLiveLobby || Mayday.LobbySetup.HostSetPaint(on);
            if (RoomPaintToggle != null)
            {
                RoomPaintToggle.SetValue(on, true);
                ToggleVisual(RoomPaintToggle);
            }
            LogEvent("room-paint-all", "on=" + on + " live=" + InLiveLobby + " applied=" + applied);
            if (!applied) return Loc.T("Paint permission could not be changed");
            return InLiveLobby
                ? Loc.T("Room settings saved and applied")
                : Loc.T("Room defaults saved; they will apply when you next host a room.");
        }

        private static string ApplyRoomPassword(string raw)
        {
            // 官方 ClampPass 负责去控制字符、代理对安全与 24 字上限，同时写入官方“下次开房”草稿。
            var clamped = Mayday.LobbySetup.SetDraftPassword(raw ?? string.Empty);
            RoomPasswordDraft = clamped;
            if (RoomPasswordField != null && RoomPasswordField.text != clamped) RoomPasswordField.SetTextWithoutNotify(clamped);
            if (!InLiveLobby) return Loc.T("Room defaults saved; they will apply when you next host a room.");
            try
            {
                // 房间密码=房主持有 key 的证明：换成新的 hostSalt/hostKey 后重新发布大厅锁标记。
                var saltField = AccessTools.Field(typeof(Mayday.LobbySetup), "hostSalt");
                var keyField = AccessTools.Field(typeof(Mayday.LobbySetup), "hostKey");
                if (saltField == null || keyField == null) return Loc.T("Room password could not be applied");
                var salt = clamped.Length == 0 ? null : Mayday.LobbySetup.NewSalt();
                var key = clamped.Length == 0 ? null : Mayday.LobbySetup.DeriveKey(clamped, salt);
                saltField.SetValue(null, salt);
                keyField.SetValue(null, key);
                LobbyService.PublishPass();
                LogEvent("room-password", "set=" + (clamped.Length > 0) + " lobby=" + LobbyService.Lobby.m_SteamID);
                return Loc.T("Room settings saved and applied");
            }
            catch (Exception e)
            {
                LogEvent("room-password-error", e.Message);
                return Loc.T("Action failed: {0}", e.Message);
            }
        }

        // 当前大厅上"上一次成功推送出去"的房间名。用来判断是否真的需要重推。
        private static string RoomNameApplied;

        // 改名/改可见性/改开放后统一重推大厅数据：Steam 的搜索列表走异步缓存，
        // 只改本地字段不重推会出现"改名不实时 / 别人搜不到"。
        // 关键：搜索端用的过滤器是 game + ver + SlotsAvailable + Distance，
        // 所以 game/ver 必须和"搜索者看到的"完全一致，否则整个大厅不会出现在列表里。
        private static void SyncRoomLobbyData(Mayday.Net.SteamLobbyService service)
        {
            if (service == null) return;
            try
            {
                var lobby = service.Lobby;
                if (!lobby.IsValid()) return;

                // ① game：搜索端用 AddRequestLobbyListStringFilter("game","maydayairways")
                Steamworks.SteamMatchmaking.SetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyGame, Mayday.Net.SteamLobbyService.GameTag);
                // ② ver：搜索端用当前游戏版本过滤，必须写当前版本，否则被刷掉
                Steamworks.SteamMatchmaking.SetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyVersion, Application.version);
                // ③ host：官方用 SteamUser.GetSteamID() 写房主账号 ID，必须一致，
                // 写成 lobby.m_SteamID（大厅 ID）会让客户端找不到房主、连不上。
                Steamworks.SteamMatchmaking.SetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyHost, service.HostId.ToString());
                // ④ phase：官方用 "pre|<token>" 形式，这里沿用当前值（读不到就写 pre|）
                string phase = null;
                try
                {
                    phase = Steamworks.SteamMatchmaking.GetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyPhase);
                }
                catch { }
                Steamworks.SteamMatchmaking.SetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyPhase,
                    string.IsNullOrEmpty(phase) ? "pre|" : phase);
                // ⑤ vis：可见性 token 必须与 SetLobbyType 一致
                Steamworks.SteamMatchmaking.SetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyVisibility,
                    VisibilityTokenOf(service.Visibility.ToString()));
                // ⑥ 名字：有自定义名才写（没名字时保留官方生成的名字）
                var customName = RoomName != null ? SanitizeRoomName(RoomName.Value) : string.Empty;
                if (customName.Length > 0)
                    Steamworks.SteamMatchmaking.SetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyName, customName);

                Steamworks.SteamMatchmaking.SetLobbyJoinable(lobby, ManualJoinAllowed);

                var verNow = Steamworks.SteamMatchmaking.GetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyVersion);
                var gameNow = Steamworks.SteamMatchmaking.GetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyGame);
                LogEvent("room-lobby-sync", "name=" + (customName.Length > 0 ? "set" : "<default>")
                    + " game=" + gameNow + " ver=" + verNow
                    + " joinable=" + ManualJoinAllowed + " advertise=" + service.Advertise
                    + " members=" + Steamworks.SteamMatchmaking.GetNumLobbyMembers(lobby)
                    + " limit=" + Steamworks.SteamMatchmaking.GetLobbyMemberLimit(lobby)
                    + " visibility=" + service.Visibility);
            }
            catch (Exception e) { LogEvent("room-lobby-sync-error", e.Message); }
        }

        private static string ApplyRoomName()
        {
            var cleaned = SanitizeRoomName(GuiRoomNameInput);
            if (cleaned.Length == 0)
            {
                // 留空表示沿用当前房间名（占位文字只是提示），不能把大厅名称清空。
                GuiRoomNameInput = RoomName?.Value ?? string.Empty;
                if (RoomNameInputField != null && RoomNameInputField.text != GuiRoomNameInput)
                    RoomNameInputField.SetTextWithoutNotify(GuiRoomNameInput);
                return Loc.T("Room settings saved and applied");
            }
            GuiRoomNameInput = cleaned;
            if (string.Equals(cleaned, RoomName?.Value ?? string.Empty, StringComparison.Ordinal) &&
                string.Equals(cleaned, RoomNameApplied, StringComparison.Ordinal))
                return Loc.T("Room settings saved and applied");
            if (RoomNameInputField != null && RoomNameInputField.text != cleaned)
                RoomNameInputField.SetTextWithoutNotify(cleaned);
            // 无论有没有开房，都先把名字写进官方建房草稿：这样"下次建房"用的就是这里输入的名字。
            SyncDraftRoomName(cleaned);
            var service = LobbyService;
            if (service == null || !service.InLobby || !service.Lobby.IsValid())
            {
                if (RoomName != null) RoomName.Value = cleaned;
                if (RoomDefaultsConfigured != null) RoomDefaultsConfigured.Value = true;
                Settings.Save();
                return Loc.T("Room defaults saved; they will apply when you next host a room.");
            }
            try
            {
                var setter = AccessTools.PropertySetter(typeof(Mayday.Net.SteamLobbyService), "LobbyName");
                if (setter == null) return Loc.T("Room name could not be applied");
                setter.Invoke(service, new object[] { cleaned });
                var keyField = AccessTools.Field(typeof(Mayday.Net.SteamLobbyService), "KeyName");
                var key = keyField != null ? keyField.GetValue(service) as string : null;
                if (string.IsNullOrEmpty(key) || !Steamworks.SteamMatchmaking.SetLobbyData(service.Lobby, key, cleaned))
                    return Loc.T("Room name could not be applied");
                if (RoomName != null) RoomName.Value = cleaned;
                if (RoomDefaultsConfigured != null) RoomDefaultsConfigured.Value = true;
                Settings.Save();
                SyncRoomLobbyData(service);
                LogEvent("room-name", "length=" + cleaned.Length + " lobby=" + service.Lobby.m_SteamID);
                return Loc.T("Room settings saved and applied");
            }
            catch (Exception e)
            {
                LogEvent("room-name-error", e.Message);
                return Loc.T("Action failed: {0}", e.Message);
            }
        }

        private static string ApplyCapacity()
        {
            if (!int.TryParse(PendingCapacityText, out var capacity) || capacity < 1 || capacity > 250)
                return Loc.T("Capacity must be between 1 and 250");
            var service = LobbyService;
            if (capacity == (PlayerLimit?.Value ?? 6) &&
                (service == null || !service.InLobby || !service.Lobby.IsValid() || Steamworks.SteamMatchmaking.GetLobbyMemberLimit(service.Lobby) == capacity))
                return Loc.T("Room settings saved and applied");
            if (service != null && service.InLobby && service.Lobby.IsValid())
            {
                var currentMembers = Steamworks.SteamMatchmaking.GetNumLobbyMembers(service.Lobby);
                if (capacity < currentMembers) return Loc.T("Capacity cannot be below current player count ({0})", currentMembers);
                if (!Steamworks.SteamMatchmaking.SetLobbyMemberLimit(service.Lobby, capacity))
                    return Loc.T("Room capacity could not be applied");
            }
            PlayerLimit.Value = capacity;
            if (RoomDefaultsConfigured != null) RoomDefaultsConfigured.Value = true;
            Settings.Save();
            Plugin.ApplyCapacityToNetwork(capacity);
            PendingCapacityText = capacity.ToString();
            if (CapacityInputField != null) CapacityInputField.SetTextWithoutNotify(PendingCapacityText);
            LogEvent("room-capacity", "capacity=" + capacity + " activeLobby=" + (service != null && service.InLobby) + " " + Plugin.RestartTransportListening(capacity));
            return service != null && service.InLobby
                ? Loc.T("Room settings saved and applied")
                : Loc.T("Room defaults saved; they will apply when you next host a room.");
        }

        private static string ApplyJoinable(bool joinable)
        {
            var service = LobbyService;
            if (service == null || !service.InLobby || !service.Lobby.IsValid())
            {
                if (DefaultRoomJoinable != null) DefaultRoomJoinable.Value = joinable;
                if (RoomDefaultsConfigured != null) RoomDefaultsConfigured.Value = true;
                RoomJoinablePending = joinable;
                Settings.Save();
                if (RoomJoinableToggle != null) RoomJoinableToggle.SetValue(joinable, true);
                return Loc.T("Room defaults saved; they will apply when you next host a room.");
            }
            try
            {
                var ok = Steamworks.SteamMatchmaking.SetLobbyJoinable(service.Lobby, joinable);
                if (!ok) return Loc.T("Room join status could not be applied");
                ManualJoinAllowed = joinable;
                RoomJoinablePending = joinable;
                if (DefaultRoomJoinable != null) DefaultRoomJoinable.Value = joinable;
                if (RoomJoinableToggle != null) RoomJoinableToggle.SetValue(joinable, true);
                LastJoinableSetKnown = true;
                LastJoinableSet = joinable;
                Settings.Save();
                SyncRoomLobbyData(service);
                LogEvent("room-joinable", "requested=" + joinable + " ok=true lobby=" + service.Lobby.m_SteamID);
                return Loc.T("Room settings saved and applied");
            }
            catch (Exception e)
            {
                RoomJoinablePending = ManualJoinAllowed;
                if (RoomJoinableToggle != null) RoomJoinableToggle.SetValue(ManualJoinAllowed, true);
                LogEvent("room-joinable-error", e.Message);
                return Loc.T("Action failed: {0}", e.Message);
            }
        }
        // ---- 帮助页（F8 面板最后一栏，第 6 个页签）--------------------------
        // 捐赠正文：按需求原文一字不改，作为常量整段呈现（含段间空行与结尾署名）。
        private const string HelpBodyText =
@"大家好，

我们是 Mayday Airways 的房主管理模组背后的一个小团队。无论你是在运营一个装了大量模组的房间，还是只想让朋友们稳定地连在同一个服务器里，我们的目标一直很简单：好用、稳定、免费。

眼下我们最大的难题不在代码，而在账单。服务器租金持续上涨，靠我们自己掏腰包已经越来越吃力。每个月我们都要为托管付费，正是这些托管支撑着加载器的服务、更新分发和房间管理功能正常运行。

所以，这里需要你的帮助。如果我们的工具为你省下过时间、让联机更顺畅，或者只是让游戏更好玩了一点，欢迎考虑一次性或定期捐赠，金额不限。所有款项都直接用于服务器租金和基础设施，别无他用。我们不设付费墙、不锁功能——捐赠完全自愿，所有功能对所有人永久免费。

即使你无法捐赠，把项目分享给朋友和社区，对我们的帮助也远超你的想象。

感谢你成为这件事的一部分。没有你们，我们走不到今天。

—— mutterdeyu & ChEnLeo-7";

        private const string HelpDonateUrl = "https://afdian.com/a/mutterdeyu?utm_source=copylink&utm_medium=link";

        private static void BuildHelp()
        {
            NativeSettingsSection(GuiContent, Loc.T("Help"));
            // 长正文沿用设置页说明文字的写法：wrap=true + UIF.LE，由 RefreshAdaptiveLayout 按最终宽度量高。
            var body = NativeFlowText(GuiContent, "HelpBody", HelpBodyText, UITheme.SizeBody, UITheme.Ink,
                TextAlignmentOptions.TopLeft, true);
            UIF.LE(body.gameObject, -1f, -1f, 1f);
            NativeButton(GuiContent, "SupportButton", Loc.T("Click to support us"), ButtonStyle.Primary,
                360f, UITheme.ButtonHeight, () =>
                {
                    LogEvent("help", "open-donate");
                    OpenExternalUrl(HelpDonateUrl);
                });
        }

        private static void BuildSettings()
        {
            NativeSettingsSection(GuiContent, Loc.T("Lobby browser"));
            var hideLockedControl = NewNativeSettingRow(GuiContent, "HideLockedLobbies",
                Loc.T("Hide locked rooms"), Loc.T("Filter password-protected rooms out of the lobby list"), 64f);
            var hideLockedToggle = UIF.Toggle(hideLockedControl, "HideLockedLobbiesToggle", LobbyListFilter.HideLocked,
                NativeBoolAction(value =>
                {
                    LobbyListFilter.HideLocked = value;
                    if (HideLockedLobbies != null) { HideLockedLobbies.Value = value; Settings.Save(); }
                }));
            hideLockedToggle.SetValue(LobbyListFilter.HideLocked, true);

            NativeSettingsSection(GuiContent, Loc.T("Language"));
            var languageControl = NewNativeSettingRow(GuiContent, "PanelLanguage", Loc.T("Panel language"), null, 64f);
            // 第 0 项 =「(游戏语言)」实时跟随游戏设置；其后 11 项为具体语言。
            var languageOptions = new string[Loc.LanguageNames.Length + 1];
            languageOptions[0] = "(" + Loc.T("Game language") + ")";
            Array.Copy(Loc.LanguageNames, 0, languageOptions, 1, Loc.LanguageNames.Length);
            UIF.Selector(languageControl, "PanelLanguageSelector", languageOptions, Loc.IsFollowGame ? 0 : Loc.CurrentIndex + 1,
                NativeIntAction(index =>
                {
                    var selected = index <= 0
                        ? Loc.FollowGameCode
                        : (index - 1 < Loc.LanguageCodes.Length ? Loc.LanguageCodes[index - 1] : Loc.FollowGameCode);
                    if (selected == PanelLanguage.Value) return;
                    PanelLanguage.Value = selected;
                    Settings.Save();
                    // Recreate on the next update, after this selector's callback has returned.
                    GuiLanguageRefreshPending = true;
                }), 360f);

            NativeSettingsSection(GuiContent, Loc.T("Input settings"));
            var shortcutControl = NewNativeSettingRow(GuiContent, "Shortcut", Loc.T("Panel shortcut"),
                GuiShortcutCapture ? Loc.T("Press any key to bind; Esc cancels") : Loc.T("Click the button, then press a key to bind"), 64f);
            KeybindButton(shortcutControl, "ShortcutCapture", PanelShortcutDisplay, GuiShortcutCapture,
                () => { if (!GuiShortcutCapture) BeginShortcutCapture(); });

            var thirdPersonControl = NewNativeSettingRow(GuiContent, "ThirdPersonShortcut", Loc.T("WC.ThirdPersonShortcut"),
                GuiShortcutCapture && GuiShortcutCaptureTarget == 2 ? Loc.T("Press any key to bind; Esc cancels") : Loc.T("Click the button, then press a key to bind"), 64f);
            KeybindButton(thirdPersonControl, "ThirdPersonShortcutButton", ThirdPersonShortcutName,
                GuiShortcutCapture && GuiShortcutCaptureTarget == 2,
                () => { if (!GuiShortcutCapture) BeginShortcutCapture(2); });

            var freeLookControl = NewNativeSettingRow(GuiContent, "ThirdPersonFreeLookShortcut", Loc.T("WC.FreeLookShortcut"),
                GuiShortcutCapture && GuiShortcutCaptureTarget == 3 ? Loc.T("Press any key to bind; Esc cancels") : Loc.T("Click the button, then press a key to bind"), 64f);
            KeybindButton(freeLookControl, "ThirdPersonFreeLookShortcutButton", ThirdPersonFreeLookShortcutName,
                GuiShortcutCapture && GuiShortcutCaptureTarget == 3,
                () => { if (!GuiShortcutCapture) BeginShortcutCapture(3); });

            var currentSensitivity = ThirdPersonFreeLookSensitivity != null ? ThirdPersonFreeLookSensitivity.Value : 2.2f;
            var sensitivityControl = NewNativeSettingRow(GuiContent, "ThirdPersonFreeLookSensitivity", Loc.T("WC.FreeLookSensitivity"), null, 64f);
            var sensitivityFormat = DelegateSupport.ConvertDelegate<System.Func<float, string>>(new Func<float, string>(value => "x" + value.ToString("0.00")));
            var sensitivityChanged = DelegateSupport.ConvertDelegate<System.Action<float>>(new Action<float>(value =>
            {
                if (ThirdPersonFreeLookSensitivity != null)
                {
                    ThirdPersonFreeLookSensitivity.Value = value;
                    Settings.Save();
                }
            }));
            UIF.Slider(sensitivityControl, "ThirdPersonFreeLookSensitivitySlider", 0.2f, 5.0f, currentSensitivity, false, sensitivityFormat, sensitivityChanged, 368f);

            var cameraControlsControl = NewNativeSettingRow(GuiContent, "CameraFlyPlayerControls", Loc.T("WC.CameraFlyPlayerControls"), null, 64f);
            var cameraControlsToggle = UIF.Toggle(cameraControlsControl, "CameraFlyPlayerControlsToggle", CameraFlyPlayerControls != null && CameraFlyPlayerControls.Value,
                NativeBoolAction(value =>
                {
                    if (CameraFlyPlayerControls != null)
                    {
                        CameraFlyPlayerControls.Value = value;
                        Settings.Save();
                    }
                    if (CameraFlyActive && CameraFlyRig != null && CameraFlyRig.Motor != null)
                        CameraFlyRig.Motor.enabled = true;
                }));
            cameraControlsToggle.SetValue(CameraFlyPlayerControls != null && CameraFlyPlayerControls.Value, true);
            ToggleVisual(cameraControlsToggle);
            CameraFlyControlsToggle = cameraControlsToggle;
            CameraFlyControlsRefreshFrame = Time.frameCount + 1;

            var cameraControlsKeyControl = NewNativeSettingRow(GuiContent, "CameraFlyControlsKey", Loc.T("WC.CameraFlyControlsKey"),
                GuiShortcutCapture && GuiShortcutCaptureTarget == 5 ? Loc.T("Press any key to bind; Esc cancels") : Loc.T("Click the button, then press a key to bind"), 64f);
            KeybindButton(cameraControlsKeyControl, "CameraFlyControlsKeyButton", CameraFlyControlsShortcutName,
                GuiShortcutCapture && GuiShortcutCaptureTarget == 5,
                () => { if (!GuiShortcutCapture) BeginShortcutCapture(5); });

            if (!IsMemberSession)
            {
                var forceApKeyControl = NewNativeSettingRow(GuiContent, "ForceAutopilotKey", Loc.T("WC.ForceAutopilotKey"),
                    GuiShortcutCapture && GuiShortcutCaptureTarget == 6 ? Loc.T("Press any key to bind; Esc cancels") : Loc.T("Click the button, then press a key to bind"), 64f);
                KeybindButton(forceApKeyControl, "ForceAutopilotKeyButton", ForceAutopilotShortcutName,
                    GuiShortcutCapture && GuiShortcutCaptureTarget == 6,
                    () => { if (!GuiShortcutCapture) BeginShortcutCapture(6); });
            }

            var hideHudKeyControl = NewNativeSettingRow(GuiContent, "HideHudKey", Loc.T("WC.HideHudKey"),
                GuiShortcutCapture && GuiShortcutCaptureTarget == 7 ? Loc.T("Press any key to bind; Esc cancels") : Loc.T("Click the button, then press a key to bind"), 64f);
            KeybindButton(hideHudKeyControl, "HideHudKeyButton", HideHudShortcutName,
                GuiShortcutCapture && GuiShortcutCaptureTarget == 7,
                () => { if (!GuiShortcutCapture) BeginShortcutCapture(7); });

            var cameraFlyControl = NewNativeSettingRow(GuiContent, "CameraFlyShortcut", Loc.T("WC.CameraFlyShortcut"),
                GuiShortcutCapture && GuiShortcutCaptureTarget == 4 ? Loc.T("Press any key to bind; Esc cancels") : Loc.T("Click the button, then press a key to bind"), 64f);
            KeybindButton(cameraFlyControl, "CameraFlyShortcutButton", CameraFlyShortcutName,
                GuiShortcutCapture && GuiShortcutCaptureTarget == 4,
                () => { if (!GuiShortcutCapture) BeginShortcutCapture(4); });

            var flySpeed = CameraFlySpeed != null ? CameraFlySpeed.Value : 8f;
            var flySpeedControl = NewNativeSettingRow(GuiContent, "CameraFlySpeed", Loc.T("WC.CameraFlySpeed"), null, 64f);
            var flySpeedFormat = DelegateSupport.ConvertDelegate<System.Func<float, string>>(new Func<float, string>(value => value.ToString("0.0") + " m/s"));
            var flySpeedChanged = DelegateSupport.ConvertDelegate<System.Action<float>>(new Action<float>(value =>
            {
                if (CameraFlySpeed != null)
                {
                    CameraFlySpeed.Value = value;
                    Settings.Save();
                }
            }));
            UIF.Slider(flySpeedControl, "CameraFlySpeedSlider", 1.0f, 30.0f, flySpeed, false, flySpeedFormat, flySpeedChanged, 368f);

            BuildUpdateSection();
        }

        private static void BuildUpdateSection()
        {
            NativeSettingsSection(GuiContent, Loc.T("Updates"));
            // Auto-check once per session, only when a host opens the Settings tab inside a room.
            if (!UpdateAutoCheckDone && NetworkServer.activeHost && !PanelOpenedForDefaults)
            {
                UpdateAutoCheckDone = true;
                StartUpdateCheck();
            }
            var control = NewNativeSettingRow(GuiContent, "UpdateCheck", Loc.T("Check for updates"), UpdateDescriptionText(), 64f);
            var button = NativeButton(control, "UpdateCheckButton", UpdateButtonText(), ButtonStyle.Secondary, 240f, 42f, OnUpdateCheckClicked);
            ApplyUpdateButtonStyle(button);
        }

        private static string UpdateDescriptionText()
        {
            var current = Loc.T("Current version: {0}", Version);
            lock (UpdateGate)
            {
                switch (UpdateStatus)
                {
                    case UpdateCheckStatus.Checking: return current + " · " + Loc.T("Checking…");
                    case UpdateCheckStatus.UpToDate: return current + " · " + Loc.T("Up to date");
                    case UpdateCheckStatus.Available: return current + " · " + Loc.T("Latest version: {0}", UpdateLatestVersion);
                    case UpdateCheckStatus.Downloading: return current + " · " + Loc.T("Downloading…");
                    case UpdateCheckStatus.Installed: return Loc.T("Updated to {0} · Restart the game", UpdateLatestVersion);
                    case UpdateCheckStatus.NoRelease: return current + " · " + Loc.T("No release published yet");
                    case UpdateCheckStatus.Failed:
                        return UpdateError.Length > 0 ? current + " · " + Loc.T("Update failed: {0}", UpdateError) : current + " · " + Loc.T("Check failed · Retry");
                    default: return current;
                }
            }
        }

        private static string UpdateButtonText()
        {
            lock (UpdateGate)
            {
                switch (UpdateStatus)
                {
                    case UpdateCheckStatus.Checking: return Loc.T("Checking…");
                    case UpdateCheckStatus.UpToDate: return Loc.T("Up to date");
                    case UpdateCheckStatus.Available: return Loc.T("Update now");
                    case UpdateCheckStatus.Downloading: return Loc.T("Downloading…");
                    case UpdateCheckStatus.Installed: return Loc.T("Restart to apply");
                    case UpdateCheckStatus.NoRelease: return Loc.T("No release published yet");
                    case UpdateCheckStatus.Failed: return Loc.T("Check failed · Retry");
                    default: return Loc.T("Check for updates");
                }
            }
        }

        private static void ApplyUpdateButtonStyle(UIButton button)
        {
            if (button == null) return;
            lock (UpdateGate)
            {
                switch (UpdateStatus)
                {
                    case UpdateCheckStatus.Available:
                        button.SetInteractable(true);
                        SetPlayerActionColors(button, KickRed, Color.white);
                        break;
                    case UpdateCheckStatus.Checking:
                    case UpdateCheckStatus.Downloading:
                        button.SetInteractable(false);
                        SetPlayerActionColors(button, UITheme.PaperDk, UITheme.Ink);
                        break;
                    case UpdateCheckStatus.Installed:
                        button.SetInteractable(false);
                        SetPlayerActionColors(button, UITheme.PaperDk, UITheme.InkSoft);
                        break;
                    case UpdateCheckStatus.UpToDate:
                    case UpdateCheckStatus.NoRelease:
                        button.SetInteractable(true);
                        SetPlayerActionColors(button, new Color(0f, 0f, 0f, 0f), UITheme.InkSoft);
                        break;
                    default:
                        button.SetInteractable(true);
                        SetPlayerActionColors(button, UITheme.PaperDk, UITheme.Ink);
                        break;
                }
            }
        }

        private static void OnUpdateCheckClicked()
        {
            bool available;
            lock (UpdateGate)
            {
                if (UpdateStatus == UpdateCheckStatus.Checking || UpdateStatus == UpdateCheckStatus.Downloading) return;
                available = UpdateStatus == UpdateCheckStatus.Available;
            }
            if (available)
            {
                StartUpdateInstall();
                UpdateRefreshPending = true;
                return;
            }
            StartUpdateCheck();
            UpdateRefreshPending = true;
        }

        // 下载最新版本的发布包，解出程序集覆盖已安装的 DLL；下次启动生效。
        private static void StartUpdateInstall()
        {
            lock (UpdateGate) UpdateStatus = UpdateCheckStatus.Downloading;
            try
            {
                var thread = new System.Threading.Thread(UpdateInstallWorker) { IsBackground = true, Name = "MaydayHostControlUpdateInstall" };
                thread.Start();
            }
            catch (Exception e)
            {
                lock (UpdateGate)
                {
                    UpdateStatus = UpdateCheckStatus.Failed;
                    UpdateError = e.Message;
                }
                UpdateRefreshPending = true;
            }
        }

        private static void UpdateInstallWorker()
        {
            var ok = false;
            var detail = string.Empty;
            string assetUrl, assetName, latest;
            lock (UpdateGate)
            {
                assetUrl = UpdateAssetUrl;
                assetName = UpdateAssetName;
                latest = UpdateLatestVersion;
            }
            try
            {
                if (assetUrl.Length == 0)
                {
                    // version.json 缺失或里面没有包：没有可安装的资产（更新源=自有对象桶）。
                    detail = Loc.T("No release published yet");
                }
                else
                {
                    var updatesDir = Path.Combine(BepInEx.Paths.GameRootPath, "Mods", "_updates");
                    Directory.CreateDirectory(updatesDir);
                    var safeName = assetName.Length > 0 ? assetName : ("update-" + latest + ".maydaymod");
                    var archive = Path.Combine(updatesDir, safeName);
                    if (File.Exists(archive)) { try { File.Delete(archive); } catch { } }
                    int code; long bytes;
                    // assetUrl 现在装的是对象 key（Mayday-Host-Control/xxx.maydaymod）
                    LogEvent("update-download", "key=" + assetUrl + " file=" + safeName);
                    if (!ReportMod.S3Download(UpdateBucket, assetUrl, archive, out code, out bytes))
                    {
                        detail = "HTTP " + code;
                    }
                    else
                    {
                        LogEvent("update-downloaded", "file=" + safeName + " bytes=" + bytes);
                        ok = InstallFromArchive(archive, latest, out detail);
                    }
                }
            }
            catch (Exception e)
            {
                detail = e.GetType().Name + ": " + e.Message;
                Log?.LogWarning("[MaydayHostControl] update install failed: " + e);
            }
            lock (UpdateGate)
            {
                UpdateStatus = ok ? UpdateCheckStatus.Installed : UpdateCheckStatus.Failed;
                UpdateError = ok ? string.Empty : detail;
            }
            UpdateRefreshPending = true;
            if (ok)
            {
                // 装成功：2.5 秒后主线程自动关游戏（换名交换即时生效，helper 路径也已拉起）。
                UpdateQuitAtTick = Environment.TickCount + 2500;
                UpdateQuitPending = true;
            }
            LogEvent("update-install", "ok=" + ok + " latest=" + latest + " detail=" + (detail.Length > 0 ? detail : "-"));
        }

        // 从下载到的 zip 里取出 Mods/Mayday.HostControl.dll 覆盖当前安装位置。
        private static bool InstallFromArchive(string archive, string expectedVersion, out string detail)
        {
            detail = string.Empty;
            var target = ResolveInstalledAssemblyPath();
            if (target == null)
            {
                detail = "installed dll not found";
                return false;
            }
            var updatesDir = System.IO.Path.Combine(BepInEx.Paths.GameRootPath, "Mods", "_updates");
            var temp = System.IO.Path.Combine(updatesDir, "extract-" + System.Guid.NewGuid().ToString("N") + ".dll");
            try
            {
                if (!ZipExtract.Contains(archive, "/Mayday.HostControl.dll"))
                {
                    detail = "dll not in package";
                    return false;
                }
                System.IO.Directory.CreateDirectory(updatesDir);
                if (!ZipExtract.Extract(archive, "/Mayday.HostControl.dll", temp))
                {
                    detail = "extract failed";
                    return false;
                }

                // 版本核对：包比当前还旧就不装，避免把用户降级。
                // 裁剪版 Mono 没有 AssemblyName.GetAssemblyName，改读包内 manifest.json。
                var packed = ReadPackagedVersion(archive, updatesDir);
                LogEvent("update-extract", "dll=" + temp + " packed=" + (packed.Length > 0 ? packed : "-") + " expect=" + expectedVersion);
                if (packed.Length > 0 && expectedVersion.Length > 0 && CompareVersions(packed, expectedVersion) < 0)
                {
                    detail = "packed version " + packed + " < " + expectedVersion;
                    return false;
                }

                var backup = target + ".bak";
                // 备份尽力而为：备份失败不该挡安装。
                try { if (System.IO.File.Exists(target)) System.IO.File.Copy(target, backup, true); }
                catch (Exception be) { LogEvent("update-backup", "failed " + be.GetType().Name); }

                // 运行中的 DLL 被内存映射，直接覆盖会抛 IOException（"用户映射区域"）。
                // 先试改名交换（Windows 允许重命名已映射的文件）；改名也失败就留 pending
                // 文件交给 helper 等游戏退出后替换，随后本进程会自动关闭游戏。
                var old = target + ".old";
                try
                {
                    if (System.IO.File.Exists(old)) { try { System.IO.File.Delete(old); } catch { } }
                    System.IO.File.Move(target, old);
                    System.IO.File.Move(temp, target);
                    LogEvent("update-swap", "mode=rename");
                }
                catch (Exception swapError)
                {
                    var pending = System.IO.Path.Combine(updatesDir, "pending-Mayday.HostControl.dll");
                    try
                    {
                        if (System.IO.File.Exists(pending)) { try { System.IO.File.Delete(pending); } catch { } }
                        System.IO.File.Move(temp, pending);
                        SpawnUpdateHelper(pending, target);
                        LogEvent("update-swap", "mode=helper detail=" + swapError.GetType().Name);
                    }
                    catch (Exception helperError)
                    {
                        detail = "swap failed: " + swapError.GetType().Name + ", helper failed: " + helperError.GetType().Name;
                        return false;
                    }
                }
                return true;
            }
            catch (Exception e)
            {
                detail = e.GetType().Name + ": " + e.Message;
                return false;
            }
            finally
            {
                try { if (System.IO.File.Exists(temp)) System.IO.File.Delete(temp); } catch { }
            }
        }

        // 游戏运行中替换不了 DLL 时（文件被内存映射），写一个 helper 脚本：
        // 等本游戏进程退出后完成 pending→target 的替换，随后本进程会自动关闭游戏。
        private static void SpawnUpdateHelper(string pending, string target)
        {
            var helper = System.IO.Path.Combine(BepInEx.Paths.GameRootPath, "Mods", "_updates", "update-helper.ps1");
            var script =
                "param([string]$ProcName, [string]$Src, [string]$Dst)\r\n" +
                "$deadline = (Get-Date).AddMinutes(10)\r\n" +
                "while ((Get-Date) -lt $deadline) {\r\n" +
                "    if (-not (Get-Process -Name $ProcName -ErrorAction SilentlyContinue)) { break }\r\n" +
                "    Start-Sleep -Milliseconds 500\r\n" +
                "}\r\n" +
                "Start-Sleep -Milliseconds 800\r\n" +
                "try {\r\n" +
                "    if (Test-Path -LiteralPath $Src) {\r\n" +
                "        $old = $Dst + '.old'\r\n" +
                "        if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old -Force -ErrorAction SilentlyContinue }\r\n" +
                "        if (Test-Path -LiteralPath $Dst) { Move-Item -LiteralPath $Dst -Destination $old -Force }\r\n" +
                "        Move-Item -LiteralPath $Src -Destination $Dst -Force\r\n" +
                "    }\r\n" +
                "} catch { }\r\n";
            System.IO.File.WriteAllText(helper, script, new System.Text.UTF8Encoding(false));
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File \"" + helper
                    + "\" -ProcName MaydayAirways -Src \"" + pending + "\" -Dst \"" + target + "\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            System.Diagnostics.Process.Start(psi);
        }

        private static string ReadPackagedVersion(string archive, string workDir)
        {
            var manifest = System.IO.Path.Combine(workDir, "manifest-" + System.Guid.NewGuid().ToString("N") + ".json");
            try
            {
                if (!ZipExtract.Extract(archive, "/manifest.json", manifest) && !ZipExtract.Extract(archive, "manifest.json", manifest)) return string.Empty;
                var body = System.IO.File.ReadAllText(manifest, System.Text.Encoding.UTF8);
                var root = JObject.Parse(body);
                return ExtractVersion((string)root["version"]);
            }
            catch { return string.Empty; }
            finally
            {
                try { if (System.IO.File.Exists(manifest)) System.IO.File.Delete(manifest); } catch { }
            }
        }

        // 启动时清理上次更新的残留：改名交换留下的 .old，以及 helper 没跑成的 pending。
        // （pending 若还存在说明上次的 helper 没完成，放弃本次更新，下次再检。）
        internal static void CleanupUpdateLeftovers()
        {
            try
            {
                var target = ResolveInstalledAssemblyPath();
                if (target != null)
                {
                    var old = target + ".old";
                    if (System.IO.File.Exists(old)) System.IO.File.Delete(old);
                }
            }
            catch { }
            try
            {
                var pending = System.IO.Path.Combine(BepInEx.Paths.GameRootPath, "Mods", "_updates", "pending-Mayday.HostControl.dll");
                if (System.IO.File.Exists(pending)) System.IO.File.Delete(pending);
            }
            catch { }
        }

        // 当前加载的程序集所在目录即包内 Mods 目录；MelonLoader 从字节加载，Location 可能为空，故兜底走固定包路径。
        private static string ResolveInstalledAssemblyPath()
        {
            var candidates = new List<string>();
            try
            {
                var location = typeof(Plugin).Assembly.Location;
                if (!string.IsNullOrEmpty(location)) candidates.Add(location);
            }
            catch { }
            candidates.Add(Path.Combine(BepInEx.Paths.GameRootPath, "Mods", "MaydayPkg.mayday-host-control", "Mods", "Mayday.HostControl.dll"));
            foreach (var candidate in candidates)
            {
                try { if (File.Exists(candidate)) return candidate; } catch { }
            }
            return null;
        }

        private static void StartUpdateCheck()
        {
            lock (UpdateGate)
            {
                if (UpdateStatus == UpdateCheckStatus.Checking) return;
                UpdateStatus = UpdateCheckStatus.Checking;
                UpdateLatestVersion = string.Empty;
                UpdateReleaseUrl = string.Empty;
            }
            try
            {
                var thread = new System.Threading.Thread(CheckUpdateWorker) { IsBackground = true, Name = "MaydayHostControlUpdateCheck" };
                thread.Start();
            }
            catch (Exception e)
            {
                Log?.LogWarning("[MaydayHostControl] update check thread failed: " + e.Message);
                lock (UpdateGate) UpdateStatus = UpdateCheckStatus.Failed;
                UpdateRefreshPending = true;
            }
        }

        // 官方 Mono profile 里 HttpWebRequest.Timeout / ReadWriteTimeout 只有 getter。
        private static void TrySetRequestTimeout(HttpWebRequest request, int milliseconds)
        {
            try
            {
                var timeout = AccessTools.PropertySetter(typeof(HttpWebRequest), "Timeout");
                timeout?.Invoke(request, new object[] { milliseconds });
            }
            catch { }
            try
            {
                var rw = AccessTools.PropertySetter(typeof(HttpWebRequest), "ReadWriteTimeout");
                rw?.Invoke(request, new object[] { milliseconds });
            }
            catch { }
        }

        // 官方 1.x 把 UIToggle.Visual() 收成私有方法：反射刷新，失败不影响功能。
        private static void ToggleVisual(Mayday.UI.UIToggle toggle)
        {
            if (toggle == null) return;
            try { AccessTools.Method(typeof(Mayday.UI.UIToggle), "Visual")?.Invoke(toggle, null); } catch { }
        }
        private static void CheckUpdateWorker()
        {
            var status = UpdateCheckStatus.Failed;
            var latest = string.Empty;
            var assetUrl = string.Empty;   // 现在装的是对象 key（Mayday-Host-Control/xxx.maydaymod）
            var assetName = string.Empty;
            var detail = string.Empty;
            try
            {
                // 更新源=自有对象桶：mods 桶 Mayday-Host-Control/version.json 描述最新包。
                // 游戏内 TLS 不可用（裁剪版 Mono 缺 MonoSslStream），S3 一律走 system curl。
                int code;
                var body = ReportMod.S3Get(UpdateBucket, UpdateVersionKey, out code);
                if (code == 404 || (code == 200 && (body == null || body.Length == 0)))
                {
                    status = UpdateCheckStatus.NoRelease;
                    detail = "version.json not found";
                }
                else if (code != 200)
                {
                    detail = "HTTP " + code;
                }
                else
                {
                    var root = JObject.Parse(body);
                    latest = ExtractVersion((string)root["version"]);
                    var file = System.IO.Path.GetFileName((((string)root["file"]) ?? string.Empty).Trim());
                    if (latest.Length == 0 || file.Length == 0)
                    {
                        status = UpdateCheckStatus.NoRelease;
                        detail = "bad version.json";
                    }
                    else
                    {
                        status = CompareVersions(latest, Version) > 0 ? UpdateCheckStatus.Available : UpdateCheckStatus.UpToDate;
                        assetUrl = UpdatePrefix + file;
                        assetName = file;
                    }
                }
            }
            catch (Exception e)
            {
                Log?.LogWarning("[MaydayHostControl] update check failed: " + e.Message);
                status = UpdateCheckStatus.Failed;
                detail = e.Message;
            }
            lock (UpdateGate)
            {
                UpdateStatus = status;
                UpdateLatestVersion = latest;
                UpdateAssetUrl = assetUrl;
                UpdateAssetName = assetName;
                UpdateError = detail;
                UpdateCheckedUtc = DateTime.UtcNow;
            }
            UpdateRefreshPending = true;
            LogEvent("update-check", "status=" + status + " latest=" + (latest.Length > 0 ? latest : "-") + " key=" + (assetUrl.Length > 0 ? assetUrl : "-") + " checkedUtc=" + UpdateCheckedUtc.ToString("O"));
        }

        private static string ExtractVersion(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return string.Empty;
            // 任意段数（1.2.1 与 1.2.1.1 都要整段取出，旧的三段正则会把 1.2.1.1 截成 1.2.1）
            var match = System.Text.RegularExpressions.Regex.Match(raw, @"\d+(?:\.\d+)+");
            return match.Success ? match.Value : string.Empty;
        }

        // 版本按点分段逐段比较，支持任意段数（1.2.1 vs 1.2.1.1）。
        private static int CompareVersions(string left, string right)
        {
            var lp = SplitVersion(left);
            var rp = SplitVersion(right);
            var n = Math.Max(lp.Length, rp.Length);
            for (var i = 0; i < n; i++)
            {
                var a = i < lp.Length ? lp[i] : 0;
                var b = i < rp.Length ? rp[i] : 0;
                if (a != b) return a.CompareTo(b);
            }
            return 0;
        }

        private static int[] SplitVersion(string value)
        {
            if (string.IsNullOrEmpty(value)) return Array.Empty<int>();
            var parts = value.Split('.');
            var nums = new List<int>(parts.Length);
            foreach (var part in parts)
            {
                int n;
                nums.Add(int.TryParse(part, out n) ? n : 0);
            }
            return nums.ToArray();
        }

        private static void RunPanelAction(Func<string> action) => RunPanelAction(action, false);

        private static void RunPanelLocalizedAction(Func<string> action) => RunPanelAction(action, true);

        private static void RunPanelAction(Func<string> action, bool alreadyLocalized)
        {
            try
            {
                var result = action();
                ReportStatus(alreadyLocalized ? result : Loc.RecoveryMessage(result));
            }
            catch (Exception e)
            {
                ReportStatus(Loc.T("Action failed: {0}", e.Message));
                Log?.LogError("[MaydayHostControl] GUI action failed: " + e);
            }
            RebuildContent();
        }

        // 房间页不再有“状态”行：结果统一用游戏官方通知条（Mayday.Notify）反馈。
        private static void ReportStatus(string message)
        {
            GuiStatus = message ?? string.Empty;
            if (string.IsNullOrEmpty(GuiStatus)) return;
            try { Mayday.Notify.Local(GuiStatus, Mayday.NotifyKind.Info, new object[0]); } catch { }
        }

        private static UIText NativeDisplayRow(Transform parent, string label, string value, bool wrap = false, bool danger = false)
        {
            var row = UIF.Row(parent, "DisplayRow." + label, 64f, 14f, UIF.Pad(10, 6, 0, 0));
            var labelText = NativeFlowText(row, "Label", label ?? string.Empty, UITheme.SizeBody,
                danger ? UITheme.Red : UITheme.Ink, TextAlignmentOptions.Left, false);
            UIF.LE(labelText.gameObject, -1f, -1f, 0f, -1f, 360f, -1f);

            var valueText = NativeFlowText(row, "Value", value ?? string.Empty, UITheme.SizeBody,
                danger ? UITheme.Red : UITheme.InkSoft, TextAlignmentOptions.Right, wrap);
            UIF.LE(valueText.gameObject, -1f, 64f, 1f, 0f, 360f, 36f);
            return valueText;
        }

        private static void LayoutLocalizedTabs(Transform parent)
        {
            if (GuiNavButtons == null) return;
            // 帮助页是纯信息页：建房配置 / 房内成员 / 房主三种会话都显示。
            var visible = PanelOpenedForDefaults ? new[] { 2, 4, HelpTabIndex } : IsMemberSession
                ? new[] { 0, SettingsTabIndex, HelpTabIndex } : Enumerable.Range(0, GuiNavButtons.Length).ToArray();
            for (var i = 0; i < GuiNavButtons.Length; i++)
                if (GuiNavButtons[i] != null) GuiNavButtons[i].gameObject.SetActive(visible.Contains(i));
        }

        private static float MeasureTextHeight(TMP_Text text, float width)
        {
            text.enableAutoSizing = false;
            text.enableWordWrapping = true;
            text.overflowMode = TextOverflowModes.Overflow;
            return Mathf.Ceil(text.GetPreferredValues(text.text ?? string.Empty, Mathf.Max(1f, width), 3.4028235E+38f).y) + 2f;
        }

        private static bool AdaptiveLayoutDirty = true;
        private static Vector2 AdaptiveLayoutSize;
        private static void RefreshAdaptiveLayout(bool force = false)
        {
            if (GuiContent == null) return;
            // 只有页面重建或窗口尺寸变化才重排；不再按 150ms 轮询全量重建。
            var screenSize = new Vector2(Screen.width, Screen.height);
            if (screenSize != AdaptiveLayoutSize)
            {
                AdaptiveLayoutSize = screenSize;
                AdaptiveLayoutDirty = true;
            }
            if (!force && !AdaptiveLayoutDirty) return;
            AdaptiveLayoutDirty = false;
            Canvas.ForceUpdateCanvases();
            LayoutRebuilder.ForceRebuildLayoutImmediate(GuiContent);
            foreach (var card in GuiContent.GetComponentsInChildren<RectTransform>())
            {
                if (card.name.StartsWith("Overview.Metric."))
                    LayoutRebuilder.ForceRebuildLayoutImmediate(card);
            }
            // Read text widths only after parent and card layout have settled.
            foreach (var text in GuiContent.GetComponentsInChildren<TMP_Text>())
            {
                var node = text.transform;
                var parent = node.parent;
                if (node.name.StartsWith("NativeSection.")) continue;
                if (parent != null && parent.parent != null && parent.parent.name.StartsWith("OfficialSettingRow.")) continue;
                if (parent == null || parent.GetComponent<VerticalLayoutGroup>() == null) continue;
                var element = text.GetComponent<LayoutElement>();
                if (element == null) continue;
                var rect = text.GetComponent<RectTransform>();
                var width = rect.rect.width;
                if (width <= 1f) continue;
                var height = MeasureTextHeight(text, width);
                element.minHeight = height;
                element.preferredHeight = height;
                element.flexibleHeight = 0f;
            }
            foreach (var row in GuiContent.GetComponentsInChildren<LayoutElement>())
            {
                var rowNode = row.transform;
                if (rowNode.name.StartsWith("OfficialSettingRow.")) continue;
                if (rowNode.name.StartsWith("SettingRow.") || rowNode.name.StartsWith("Ban."))
                {
                    var textColumn = rowNode.Find("Texts");
                    var targetHeight = row.preferredHeight;
                    if (textColumn != null)
                    {
                        float textHeight = 0f;
                        foreach (var text in textColumn.GetComponentsInChildren<TMP_Text>())
                        {
                            var textElement = text.GetComponent<LayoutElement>();
                            var rect = text.GetComponent<RectTransform>();
                            if (textElement != null && rect != null && rect.rect.width > 1f)
                            {
                                var required = MeasureTextHeight(text, rect.rect.width);
                                textElement.minHeight = required;
                                textElement.preferredHeight = required;
                                textHeight += required;
                            }
                        }
                        var stack = textColumn.GetComponent<VerticalLayoutGroup>();
                        if (stack != null) textHeight += stack.padding.top + stack.padding.bottom + Mathf.Max(0, textColumn.childCount - 1) * stack.spacing;
                        targetHeight = Mathf.Max(targetHeight, textHeight + 12f);
                    }
                    row.minHeight = targetHeight;
                    row.preferredHeight = targetHeight;
                }
            }
            foreach (var layout in GuiContent.GetComponentsInChildren<VerticalLayoutGroup>())
            {
                var node = layout.transform;
                var element = node.GetComponent<LayoutElement>();
                if (element == null || !node.name.StartsWith("Overview.Metric.")) continue;
                var rect = node.GetComponent<RectTransform>();
                var width = rect.rect.width - layout.padding.left - layout.padding.right;
                if (width <= 1f) continue;
                var height = (float)(layout.padding.top + layout.padding.bottom);
                for (var i = 0; i < node.childCount; i++)
                {
                    var text = node.GetChild(i).GetComponent<TMP_Text>();
                    if (text == null) continue;
                    var required = MeasureTextHeight(text, width);
                    var textElement = text.GetComponent<LayoutElement>();
                    if (textElement != null)
                    {
                        textElement.layoutPriority = 10;
                        textElement.minHeight = required;
                        textElement.preferredHeight = required;
                        textElement.flexibleHeight = 0f;
                    }
                    height += required;
                }
                height += Mathf.Max(0, node.childCount - 1) * layout.spacing;
                element.layoutPriority = 10;
                element.minHeight = height;
                element.preferredHeight = height;
            }
            foreach (var layout in GuiContent.GetComponentsInChildren<HorizontalLayoutGroup>())
            {
                var node = layout.transform;
                var element = node.GetComponent<LayoutElement>();
                if (node.name == "Overview.RoomGrid")
                {
                    var cards = new List<LayoutElement>();
                    var height = 0;
                    for (var i = 0; i < node.childCount; i++)
                    {
                        var child = node.GetChild(i).GetComponent<RectTransform>();
                        if (child == null) continue;
                        var card = child.GetComponent<LayoutElement>();
                        if (card != null) cards.Add(card);
                        height = Math.Max(height, Mathf.CeilToInt(LayoutUtility.GetPreferredHeight(child)));
                    }
                    foreach (var card in cards)
                    {
                        card.minHeight = height;
                        card.preferredHeight = height;
                        card.flexibleHeight = 0f;
                        var cardRect = card.transform as RectTransform;
                        if (cardRect != null) cardRect.sizeDelta = new Vector2(cardRect.sizeDelta.x, height);
                    }
                    element.minHeight = height;
                    element.preferredHeight = height;
                    LayoutRebuilder.MarkLayoutForRebuild(node as RectTransform);
                    continue;
                }
                if (element == null) continue;
                if (node.name == "Overview.MetricRow" || node.name.StartsWith("SettingRow.") || node.name.StartsWith("Ban."))
                {
                    float needed = 0f;
                    for (var i = 0; i < node.childCount; i++)
                    {
                        var child = node.GetChild(i).GetComponent<RectTransform>();
                        if (child == null) continue;
                        var childElement = child.GetComponent<LayoutElement>();
                        if (node.name.StartsWith("Overview.") && childElement != null)
                        {
                            childElement.minHeight = 0f;
                            childElement.preferredHeight = -1f;
                            childElement.minWidth = 0f;
                            childElement.preferredWidth = 0f;
                        }
                        needed = Mathf.Max(needed, LayoutUtility.GetPreferredHeight(child));
                    }
                    var height = needed + layout.padding.top + layout.padding.bottom;
                    element.minHeight = height;
                    element.preferredHeight = height;
                }
                if (node.name == "OfficialControl") continue;
                if (node.name == "Control")
                {
                    float width = layout.padding.left + layout.padding.right;
                    for (var i = 0; i < node.childCount; i++)
                    {
                        var child = node.GetChild(i).GetComponent<RectTransform>();
                        if (child != null) width += LayoutUtility.GetPreferredWidth(child);
                    }
                    width += Mathf.Max(0, node.childCount - 1) * layout.spacing;
                    element.minWidth = width;
                    element.preferredWidth = width;
                }
            }
        }

        private static UIText NativeFlowText(Transform parent, string name, string value, float size, Color color, TextAlignmentOptions alignment, bool wrap)
        {
            return UIF.Text(parent, name, value ?? string.Empty, size, color, alignment, false, wrap);
        }

        private static UIText NativeText(Transform parent, string name, string value, float size, Color color, TextAlignmentOptions alignment, float x, float y, float width, float height, bool wrap)
        {
            var text = NativeFlowText(parent, name, value, size, color, alignment, wrap);
            UIF.At(text.Rect, UIF.TopLeft, new Vector2(x, -y), new Vector2(width, height));
            return text;
        }

        private static UIButton NativeFooterButton(Transform parent, string name, string label, ButtonStyle style, float x, float width, Action action)
        {
            var button = UIF.Button(parent, name, label, NativeAction(action), style);
            UIF.LE(button.gameObject, 0f, UITheme.ButtonHeight, 1f);
            return button;
        }

        private static bool HasEliminatedPlayers()
        {
            if (!NetworkServer.activeHost) return false;
            foreach (var pair in Online.ToArray())
            {
                if (pair.Key == null || pair.Value == null || pair.Value.Pending || IsLocalHostConnection(pair.Key)) continue;
                var identity = pair.Key.identity;
                if (identity == null) continue;
                var player = identity.GetComponent<Mayday.PlayerNet>();
                if (player != null && IsPlayerEliminated(player)) return true;
            }
            return false;
        }

        private static void LayoutFooterButtons()
        {
            // Footer's HLayout owns placement; no manual coordinates, font shrinking or hover overrides.
        }

        private static float GetFooterActionButtonWidth(UIButton button, string label)
        {
            var text = button != null ? button.GetComponentInChildren<TMP_Text>() : null;
            var footerWidth = GuiFooterRoot != null ? GuiFooterRoot.rect.width : 1100f;
            var closeWidth = CloseFooterButton != null
                ? CloseFooterButton.GetComponent<RectTransform>().rect.width
                : 220f;
            var available = Mathf.Max(1f, footerWidth - closeWidth - 56f);
            if (text == null) return Mathf.Min(available, 220f);
            text.enableAutoSizing = false;
            text.enableWordWrapping = false;
            text.overflowMode = TextOverflowModes.Ellipsis;
            text.text = label ?? string.Empty;
            var preferred = text.GetPreferredValues(text.text, 3.4028235E+38f, UITheme.ButtonHeight).x;
            var width = Mathf.Min(available, Mathf.Ceil(preferred + 48f));
            UIF.LE(button.gameObject, width, UITheme.ButtonHeight);
            return width;
        }

        private static UIButton NativeButton(Transform parent, string name, string label, ButtonStyle style, float x, float y, float width, float height, Action action)
        {
            var button = UIF.Button(parent, name, label, NativeAction(action), style, width, height,
                new GlyphId?(), -1f, -1f);
            UIF.At(button.GetComponent<RectTransform>(), UIF.TopLeft, new Vector2(x, -y), new Vector2(width, height));
            return button;
        }

        private static UIButton NativeButton(Transform parent, string name, string label, ButtonStyle style, float width, float height, Action action)
        {
            height = UITheme.ButtonHeight;
            var button = UIF.Button(parent, name, label, NativeAction(action), style, width, height,
                new GlyphId?(), -1f, -1f);
            button.GetComponent<RectTransform>().sizeDelta = new Vector2(width, height);
            UIF.LE(button.gameObject, width, height);
            return button;
        }

        private static System.Action NativeAction(Action action)
        {
            return DelegateSupport.ConvertDelegate<System.Action>(action);
        }

        private static System.Action<int> NativeIntAction(Action<int> action)
        {
            return DelegateSupport.ConvertDelegate<System.Action<int>>(action);
        }

        private static System.Action<bool> NativeBoolAction(Action<bool> action)
        {
            return DelegateSupport.ConvertDelegate<System.Action<bool>>(action);
        }

        private static System.Action<string> NativeStringAction(Action<string> action)
        {
            return DelegateSupport.ConvertDelegate<System.Action<string>>(action);
        }

        private static bool CanHandleNativeBack()
        {
            if (!GuiVisible) return false;
            var root = UIRoot.Instance;
            var top = root != null ? root.TopScreen : null;
            return top == null || UnderlyingTopScreen == null || top == UnderlyingTopScreen;
        }

        private static bool TryEndFocusedRoomInput()
        {
            if (!GuiVisible || GuiTab != 2) return false;
            var nameInput = RoomNameInputField != null && RoomNameInputField.isFocused;
            var capacityInput = CapacityInputField != null && CapacityInputField.isFocused;
            if (!nameInput && !capacityInput) return false;

            if (nameInput) GuiRoomNameInput = RoomNameInputField.text ?? string.Empty;
            if (capacityInput)
                PendingCapacityText = new string((CapacityInputField.text ?? string.Empty).Where(char.IsDigit).Take(3).ToArray());

            if (nameInput) RoomNameInputField.DeactivateInputField();
            if (capacityInput) CapacityInputField.DeactivateInputField();
            RoomNameWasFocused = nameInput;
            CapacityWasFocused = capacityInput;
            RoomInputBlurRefreshPending = true;
            if (nameInput) GuiRoomNameInput = RoomNameInputField.text ?? string.Empty;
            if (capacityInput) PendingCapacityText = new string((CapacityInputField.text ?? string.Empty).Where(char.IsDigit).Take(3).ToArray());
            if (EventSystem.current != null) EventSystem.current.SetSelectedGameObject(null);
            return true;
        }

        internal static bool HandleNativeBack()
        {
            if (Time.frameCount <= SuppressBackThroughFrame) return true;
            if (!CanHandleNativeBack()) return false;
            if (TryEndFocusedRoomInput())
            {
                SuppressBackThroughFrame = Time.frameCount + 1;
                return true;
            }
            SuppressBackThroughFrame = Time.frameCount + 1;
            SetGuiVisible(false);
            return true;
        }

        private static void FocusCurrentTab()
        {
            if (GuiNavButtons != null && GuiTab >= 0 && GuiTab < GuiNavButtons.Length && GuiNavButtons[GuiTab] != null)
            {
                UIScreen.Select(GuiNavButtons[GuiTab].gameObject);
            }
        }
    }

    [HarmonyPatch]
    internal static class HostControlMouseAxisPatch
    {
        private static System.Reflection.MethodBase TargetMethod()
        {
            return AccessTools.Method(typeof(UnityEngine.Input), "GetAxis", new[] { typeof(string) });
        }

        [HarmonyPrefix]
        private static bool Prefix(string axisName, ref float __result)
        {
            if (!Plugin.ShouldSuppressGameplayMouseAxis(axisName)) return true;
            __result = 0f;
            return false;
        }
    }

    [HarmonyPatch]
    internal static class HostControlMouseAxisRawPatch
    {
        private static System.Reflection.MethodBase TargetMethod()
        {
            return AccessTools.Method(typeof(UnityEngine.Input), "GetAxisRaw", new[] { typeof(string) });
        }

        [HarmonyPrefix]
        private static bool Prefix(string axisName, ref float __result)
        {
            if (!Plugin.ShouldSuppressGameplayMouseAxis(axisName)) return true;
            __result = 0f;
            return false;
        }
    }

    [HarmonyPatch(typeof(Mayday.GameInput), "get_Blocked")]
    internal static class HostControlGameInputBlockPatch
    {
        [HarmonyPostfix]
        private static void Postfix(ref bool __result)
        {
            try { if (Plugin.ShouldBlockGameInput) __result = true; }
            catch { }
        }
    }

    internal static class CrewListScrollFix
    {
        private const float ViewportHeight = 620f;
        private const string ViewportName = "HostControlCrewViewport";
        private static readonly FieldInfo CrewListField = AccessTools.Field(typeof(Mayday.UI.PauseScreen), "crewList");

        internal static void Apply(Mayday.UI.PauseScreen screen)
        {
            if (screen == null || CrewListField == null) return;
            try
            {
                var list = CrewListField.GetValue(screen) as RectTransform;
                if (list == null || list.parent == null) return;
                if (list.parent.name == ViewportName) return;

                var parent = list.parent;
                var viewport = UIF.Rect(ViewportName, parent);
                viewport.anchorMin = list.anchorMin;
                viewport.anchorMax = list.anchorMax;
                viewport.pivot = list.pivot;
                viewport.anchoredPosition = list.anchoredPosition;
                viewport.sizeDelta = list.sizeDelta;
                viewport.localScale = Vector3.one;
                viewport.localRotation = Quaternion.identity;
                viewport.SetSiblingIndex(list.GetSiblingIndex());

                var viewportElement = viewport.gameObject.AddComponent<LayoutElement>();
                viewportElement.preferredWidth = list.rect.width;
                viewportElement.preferredHeight = ViewportHeight;
                viewportElement.flexibleWidth = 1f;
                viewportElement.flexibleHeight = 0f;
                viewport.gameObject.AddComponent<RectMask2D>();

                list.SetParent(viewport, false);
                list.anchorMin = new Vector2(0f, 1f);
                list.anchorMax = new Vector2(1f, 1f);
                list.pivot = new Vector2(0.5f, 1f);
                list.anchoredPosition = Vector2.zero;
                list.sizeDelta = new Vector2(0f, ViewportHeight);
                ConfigureContent(list);

                var scroll = viewport.gameObject.AddComponent<ScrollRect>();
                scroll.content = list;
                scroll.viewport = viewport;
                scroll.horizontal = false;
                scroll.vertical = true;
                scroll.inertia = true;
                scroll.scrollSensitivity = 36f;
                scroll.movementType = ScrollRect.MovementType.Clamped;
                scroll.verticalNormalizedPosition = 1f;
                Plugin.Log?.LogInfo("[MaydayHostControl] PauseScreen crew list scroll viewport installed");
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[MaydayHostControl] crew list scroll fix failed: " + e);
            }
        }

        private static void ConfigureContent(RectTransform list)
        {
            if (list == null) return;
            var fitter = list.GetComponent<ContentSizeFitter>();
            if (fitter == null) fitter = list.gameObject.AddComponent<ContentSizeFitter>();
            fitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            var layout = list.GetComponent<VerticalLayoutGroup>();
            if (layout != null)
            {
                layout.childControlHeight = true;
                layout.childForceExpandHeight = false;
            }
            LayoutRebuilder.MarkLayoutForRebuild(list);
        }
    }

    [HarmonyPatch(typeof(Mayday.UI.PauseScreen), "Build")]
    internal static class PauseCrewScrollBuildPatch
    {
        [HarmonyPostfix]
        private static void Postfix(Mayday.UI.PauseScreen __instance) => CrewListScrollFix.Apply(__instance);
    }

    [HarmonyPatch(typeof(Mayday.UI.PauseScreen), "Update")]
    internal static class PauseCrewScrollUpdatePatch
    {
        [HarmonyPostfix]
        private static void Postfix(Mayday.UI.PauseScreen __instance) => CrewListScrollFix.Apply(__instance);
    }

    [HarmonyPatch(typeof(MainMenuScreen), "Build")]
    internal static class NativeMainMenuHostEntryPatch
    {
        [HarmonyPostfix]
        private static void Postfix(MainMenuScreen __instance)
        {
            Plugin.InstallMainMenuHostButton(__instance);
            Plugin.InstallGroupButtons(__instance);
        }
    }

    [HarmonyPatch(typeof(UIRoot), "HandleBack")]
    internal static class NativeHostControlBackPatch
    {
        [HarmonyPrefix]
        private static bool Prefix()
        {
            return !Plugin.HandleNativeBack();
        }
    }

    [HarmonyPatch(typeof(Mayday.UI.PauseScreen), "Build")]
    internal static class NativePauseMenuEntryPatch
    {
        [HarmonyPostfix]
        private static void Postfix(Mayday.UI.PauseScreen __instance)
        {
            Plugin.InstallPauseMenuButton(__instance);
        }
    }
}
