using Mayday;
using Mayday.UI;
using Mirror;
using Steamworks;
using TMPro;
using UnityEngine;
using System;

namespace MaydayHostControl
{
    public sealed partial class Plugin
    {
        private static RectTransform ReportWindow;
        private static ulong ReportTargetSteamId;
        private static string ReportTargetName = string.Empty;
        // true = 举报并踢出（原生"屏蔽"入口）；false = 只举报不踢出（模组独立按钮）。
        private static bool ReportKickAfterSubmit = true;

        internal static void OpenReportWindow(ulong steamId, string displayName) =>
            OpenReportWindow(steamId, displayName, true);

        internal static void OpenReportOnlyWindow(ulong steamId, string displayName) =>
            OpenReportWindow(steamId, displayName, false);

        internal static void OpenReportWindow(ulong steamId, string displayName, bool kickAfter)
        {
            if (ReportWindow != null) CloseReportWindow();
            // 从暂停菜单直接进来时，主面板可能还没创建：先把面板打开，保证 GuiRoot 存在。
            if (GuiRoot == null)
            {
                try { SetGuiVisible(true); } catch { }
            }
            if (GuiRoot == null) return;
            ReportTargetSteamId = steamId;
            ReportTargetName = displayName ?? string.Empty;
            ReportKickAfterSubmit = kickAfter;

            ReportWindow = UIF.Rect("ReportWindow", GuiRoot);
            UIF.Stretch(ReportWindow);
            UIF.Dimmer(ReportWindow, 0.55f);
            var card = UIF.Panel(ReportWindow, "Card", UITheme.Paper, UITheme.RadiusLarge, true, true).Root;
            UIF.At(card, UIF.Center, Vector2.zero, new Vector2(760f, 560f));
            NativeText(card, "Title", Loc.T("Blacklist and report"), UITheme.SizeHeader, UITheme.Navy,
                TextAlignmentOptions.Left, 28f, 20f, 704f, 48f, false);
            NativeText(card, "Target", ReportTargetName, UITheme.SizeBody, UITheme.InkSoft,
                TextAlignmentOptions.Left, 28f, 70f, 704f, 34f, false);
            NativeText(card, "Prompt",
                Loc.T(kickAfter
                    ? "Pick a reason. The player is kicked and blacklisted either way."
                    : "Pick a reason. Only a report is sent; the player stays in the room."),
                UITheme.SizeSmall, UITheme.InkSoft, TextAlignmentOptions.Left, 28f, 108f, 704f, 32f, true);

            var y = 150f;
            foreach (var reason in ReportMod.Reasons)
            {
                var captured = reason;
                NativeButton(card, "Reason." + captured, captured, ButtonStyle.Secondary,
                    40f, y, 680f, 54f,
                    () => RunPanelAction(() => SubmitBlacklistReport(captured)));
                y += 64f;
            }

            NativeButton(card, "ReportCancel", Loc.T("Cancel"), ButtonStyle.Ghost,
                40f, y + 10f, 680f, 54f, CloseReportWindow);
            ReportWindow.SetAsLastSibling();
        }

        private static void CloseReportWindow()
        {
            if (ReportWindow == null) return;
            ReportWindow.gameObject.SetActive(false);
            UnityEngine.Object.Destroy(ReportWindow.gameObject);
            ReportWindow = null;
        }

        // 按当前模式处理：举报并踢出（默认）或只举报。
        private static string SubmitBlacklistReport(string reason)
        {
            var steamId = ReportTargetSteamId;
            var name = ReportTargetName;
            var kickAfter = ReportKickAfterSubmit;
            CloseReportWindow();
            if (steamId == 0) return Loc.T("Player is no longer online");

            var kicked = false;
            var player = GetLivePlayer(steamId);

            if (kickAfter)
            {
                // 举报并踢出：先在本地拉黑（游戏会用这份名单拒绝再次加入），再走官方 Ban/Kick。
                if (player != null)
                {
                    try
                    {
                        ReportMod.AddBlacklist(steamId, name, reason);
                        if (Mayday.CrewModeration.Ban(player)) kicked = true;
                        else if (Mayday.CrewModeration.Kick(player)) kicked = true;
                        else if (player.connectionToClient != null)
                        {
                            player.connectionToClient.Disconnect();
                            kicked = true;
                        }
                    }
                    catch (Exception e) { LogEvent("blacklist-kick-error", e.Message); }
                }
                else
                {
                    ReportMod.AddBlacklist(steamId, name, reason);
                }
            }
            // 仅举报模式：不写黑名单、不踢人，只提交举报。

            var localName = string.Empty;
            ulong localSteam = 0;
            try
            {
                var local = PlayerNet.Local;
                if (local != null)
                {
                    localName = local.DisplayName;
                    localSteam = local.NetworkSteamId;
                }
                if (localSteam == 0)
                {
                    var sid = SteamUser.GetSteamID();
                    if (sid.IsValid()) localSteam = sid.m_SteamID;
                }
                if (string.IsNullOrEmpty(localName) && localSteam != 0)
                    localName = SteamFriends.GetPersonaName();
            }
            catch { }

            ReportMod.SubmitReport(steamId, name, reason, localName, localSteam);
            LogEvent("blacklist-report", "steam=" + steamId + " reason=" + reason + " kicked=" + kicked + " mode=" + (kickAfter ? "kick" : "report-only"));
            return kickAfter
                ? Loc.T("Blacklisted {0} ({1})", name, reason)
                : Loc.T("Reported {0} ({1})", name, reason);
        }
    }
}
