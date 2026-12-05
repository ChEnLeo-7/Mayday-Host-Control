using Mayday.UI;
using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace MaydayHostControl
{
    // 玩家页「TP 全部到房主」旁边的黑名单管理器：
    // 看模组黑名单、解除条目、手工按 SteamID 添加、手动触发在线黑名单同步。
    public sealed partial class Plugin
    {
        private static RectTransform BlacklistWindow;
        private static RectTransform BlacklistListContent;
        private static TMP_Text BlacklistStatusText;
        private static TMP_InputField BlacklistSteamInput;
        private static TMP_InputField BlacklistNoteInput;
        // 界面缓存：避免每帧重建列表/重设文本。
        private static string BlacklistStatusCache;
        private static int BlacklistRevisionCache = -1;

        // 每帧调用：在线同步状态文字实时刷新；黑名单内容变了才重建列表。
        internal static void TickBlacklistWindow()
        {
            if (BlacklistWindow == null) return;
            var status = Loc.T("Entries: {0}", ReportMod.BlacklistCount)
                + "    " + Loc.T("Sync: {0}", ReportMod.OnlineSyncStatus);
            if (BlacklistStatusText != null && BlacklistStatusCache != status)
            {
                BlacklistStatusCache = status;
                BlacklistStatusText.text = status;
            }
            if (BlacklistRevisionCache != ReportMod.BlacklistRevision)
                RefreshBlacklistWindow();
        }

        internal static void OpenBlacklistWindow()
        {
            if (BlacklistWindow != null) CloseBlacklistWindow();
            if (GuiRoot == null)
            {
                try { SetGuiVisible(true); } catch { }
            }
            if (GuiRoot == null) return;

            BlacklistWindow = UIF.Rect("BlacklistWindow", GuiRoot);
            UIF.Stretch(BlacklistWindow);
            UIF.Dimmer(BlacklistWindow, 0.55f);
            var card = UIF.Panel(BlacklistWindow, "Card", UITheme.Paper, UITheme.RadiusLarge, true, true).Root;
            UIF.At(card, UIF.Center, Vector2.zero, new Vector2(940f, 700f));

            NativeText(card, "Title", Loc.T("Blacklist manager"), UITheme.SizeHeader, UITheme.Navy,
                TextAlignmentOptions.Left, 28f, 18f, 700f, 46f, false);
            BlacklistStatusText = NativeText(card, "Status", string.Empty, UITheme.SizeSmall, UITheme.InkSoft,
                TextAlignmentOptions.Left, 28f, 66f, 884f, 30f, false).GetComponent<TMP_Text>();

            NativeButton(card, "BlRefresh", Loc.T("Refresh list"), ButtonStyle.Secondary,
                28f, 104f, 200f, 50f, RefreshBlacklistWindow);
            NativeButton(card, "BlSyncNow", Loc.T("Sync now"), ButtonStyle.Primary,
                238f, 104f, 190f, 50f, () =>
                {
                    ReportMod.ForceOnlineSync();
                    RefreshBlacklistWindow();
                });
            NativeButton(card, "BlSyncNative", Loc.T("Sync game blocklist"), ButtonStyle.Secondary,
                438f, 104f, 280f, 50f, () =>
                {
                    ReportMod.SyncNativeBlacklist();
                    RefreshBlacklistWindow();
                });

            var scroll = UIF.Scroll(card, "BlScroll", out var content, pad: UIF.Pad(0));
            UIF.At(scroll.GetComponent<RectTransform>(), UIF.TopLeft, new Vector2(28f, -170f), new Vector2(884f, 350f));
            BlacklistListContent = content;
            UIF.VLayout(BlacklistListContent.gameObject, 6f, UIF.Pad(4, 4, 4, 4), TextAnchor.UpperLeft, true, true, false, false);
            scroll.vertical = true;
            scroll.horizontal = false;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 30f;
            UIF.Stretch(scroll.viewport, 0f, 0f, 0f, 0f);

            BlacklistSteamInput = UIF.Input(card, "BlSteamId", string.Empty,
                Loc.T("SteamID (17 digits)"), 20,
                NativeStringAction(value => { }), 340f, 50f);
            UIF.At(BlacklistSteamInput.GetComponent<RectTransform>(), UIF.TopLeft, new Vector2(28f, -536f), new Vector2(340f, 50f));
            BlacklistSteamInput.contentType = TMP_InputField.ContentType.IntegerNumber;

            BlacklistNoteInput = UIF.Input(card, "BlNote", string.Empty,
                Loc.T("Note (optional)"), 40,
                NativeStringAction(value => { }), 320f, 50f);
            UIF.At(BlacklistNoteInput.GetComponent<RectTransform>(), UIF.TopLeft, new Vector2(382f, -536f), new Vector2(320f, 50f));

            NativeButton(card, "BlAdd", Loc.T("Add"), ButtonStyle.Primary,
                716f, 536f, 196f, 50f, AddBlacklistFromInputs);

            NativeButton(card, "BlClose", Loc.T("Close panel"), ButtonStyle.Ghost,
                28f, 620f, 884f, 52f, CloseBlacklistWindow);

            RefreshBlacklistWindow();
            BlacklistWindow.SetAsLastSibling();
        }

        private static void AddBlacklistFromInputs()
        {
            var steamText = BlacklistSteamInput != null ? BlacklistSteamInput.text : string.Empty;
            var note = BlacklistNoteInput != null ? BlacklistNoteInput.text : string.Empty;
            string error;
            if (!ReportMod.AddBlacklistByText(steamText, note, note, out error))
            {
                if (BlacklistStatusText != null) BlacklistStatusText.text = Loc.T("Invalid SteamID");
                return;
            }
            if (BlacklistSteamInput != null) BlacklistSteamInput.text = string.Empty;
            if (BlacklistNoteInput != null) BlacklistNoteInput.text = string.Empty;
            RefreshBlacklistWindow();
        }

        private static void RefreshBlacklistWindow()
        {
            if (BlacklistListContent == null) return;
            for (var i = BlacklistListContent.childCount - 1; i >= 0; i--)
                UnityEngine.Object.Destroy(BlacklistListContent.GetChild(i).gameObject);

            var entries = ReportMod.SnapshotBlacklist();
            BlacklistRevisionCache = ReportMod.BlacklistRevision;
            if (BlacklistStatusText != null)
            {
                BlacklistStatusCache = Loc.T("Entries: {0}", entries.Count)
                    + "    " + Loc.T("Sync: {0}", ReportMod.OnlineSyncStatus);
                BlacklistStatusText.text = BlacklistStatusCache;
            }

            if (entries.Count == 0)
            {
                var empty = NativeFlowText(BlacklistListContent, "BlEmpty", Loc.T("No blacklist entries yet."),
                    UITheme.SizeBody, UITheme.InkSoft, TextAlignmentOptions.Left, true);
                UIF.LE(empty.gameObject, -1f, 40f, 1f, 0f, 1f, 40f);
                return;
            }

            foreach (var entry in entries)
            {
                var row = UIF.Rect("Bl." + entry.SteamId, BlacklistListContent);
                UIF.LE(row.gameObject, -1f, 54f, 1f, 0f, -1f, 54f);
                UIF.HLayout(row.gameObject, 10f, UIF.Pad(6, 6, 6, 6), TextAnchor.MiddleLeft, true, true, false, false);

                var name = string.IsNullOrWhiteSpace(entry.Name) ? Loc.T("Unnamed player") : entry.Name;
                var reason = string.IsNullOrWhiteSpace(entry.Reason) ? "-" : entry.Reason;
                var source = entry.InOnlineOnly ? Loc.T("Online")
                    : (entry.InOnline ? Loc.T("Local & online") : Loc.T("Local"));
                var label = name + "   " + entry.SteamId + "   " + reason + "   "
                    + source + "   " + ShortTime(entry.Time);
                var text = NativeFlowText(row, "Label", label, UITheme.SizeSmall, UITheme.Ink,
                    TextAlignmentOptions.Left, false);
                UIF.LE(text.gameObject, 0f, 44f, 1f, 0f, 0f, 44f);

                var steamId = entry.SteamId;
                NativeButton(row, "Remove", Loc.T("Remove"), ButtonStyle.Secondary, 132f, 44f,
                    () =>
                    {
                        ReportMod.RemoveBlacklist(steamId);
                        RefreshBlacklistWindow();
                    });
            }
        }

        private static string ShortTime(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "-";
            DateTime parsed;
            if (DateTime.TryParse(raw, null, System.Globalization.DateTimeStyles.RoundtripKind, out parsed))
                return parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            return raw.Length > 16 ? raw.Substring(0, 16) : raw;
        }

        private static void CloseBlacklistWindow()
        {
            if (BlacklistWindow == null) return;
            BlacklistWindow.gameObject.SetActive(false);
            UnityEngine.Object.Destroy(BlacklistWindow.gameObject);
            BlacklistWindow = null;
            BlacklistListContent = null;
            BlacklistStatusText = null;
            BlacklistSteamInput = null;
            BlacklistNoteInput = null;
            BlacklistStatusCache = null;
            BlacklistRevisionCache = -1;
        }
    }
}
