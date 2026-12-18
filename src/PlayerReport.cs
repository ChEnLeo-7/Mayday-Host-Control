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
        // 打开窗口前已通过「拉黑」按钮写入黑名单：提交举报时用所选原因更新该条目。
        private static bool ReportBlockedOnOpen;
        // 拉黑入口打开时的断开结果（Disconnect* 常量，见 PlayerModeration）：
        // 0=未处理 1=已断开 2=打开时已离线 3=断开失败。提交举报时据此向房主确认。
        private static int BlacklistDisconnectState;

        internal static void OpenReportWindow(ulong steamId, string displayName) =>
            OpenReportWindow(steamId, displayName, true, false);

        internal static void OpenReportOnlyWindow(ulong steamId, string displayName) =>
            OpenReportWindow(steamId, displayName, false, false);

        // 玩家页「拉黑」入口：先写本地黑名单（立即生效），再强制断开其连接（若已断开则记录状态），
        // 最后弹举报窗口。此后连接鉴权直接拒绝该玩家（与在线名单同语义）。
        internal static void OpenBlockedReportWindow(ulong steamId, string displayName)
        {
            ReportMod.AddBlacklist(steamId, displayName, "手动拉黑");
            // 拉黑即断开：先登记结果，提交举报时再向房主回执（已断开 / 当时已离线）。
            BlacklistDisconnectState = DisconnectManagedPlayer(steamId);
            OpenReportWindow(steamId, displayName, false, true);
        }

        internal static void OpenReportWindow(ulong steamId, string displayName, bool kickAfter, bool blocked)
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
            ReportBlockedOnOpen = blocked;

            // 打开窗口即预热举报人公共 IP（后台一次，不阻塞 UI）；用户选原因前通常已取到。
            ReportMod.BeginPublicIpFetch();

            ReportWindow = UIF.Rect("ReportWindow", GuiRoot);
            UIF.Stretch(ReportWindow);
            UIF.Dimmer(ReportWindow, 0.55f);
            var card = UIF.Panel(ReportWindow, "Card", UITheme.Paper, UITheme.RadiusLarge, true, true).Root;
            UIF.At(card, UIF.Center, Vector2.zero, new Vector2(760f, 560f));
            NativeText(card, "Title", Loc.T("Blacklist and report"), UITheme.SizeHeader, UITheme.Navy,
                TextAlignmentOptions.Left, 28f, 20f, 704f, 48f, false);
            NativeText(card, "Target", ReportTargetName, UITheme.SizeBody, UITheme.InkSoft,
                TextAlignmentOptions.Left, 28f, 70f, 704f, 34f, false);
            // 拉黑入口打开时就已断开连接，提示语要与实际行为一致（否则文案说「玩家仍在房间里」）。
            var promptKey = kickAfter
                ? "Pick a reason. The player is kicked and blacklisted either way."
                : blocked
                    ? "Pick a reason. The player has been blacklisted and disconnected."
                    : "Pick a reason. Only a report is sent; the player stays in the room.";
            NativeText(card, "Prompt",
                Loc.T(promptKey),
                UITheme.SizeSmall, UITheme.InkSoft, TextAlignmentOptions.Left, 28f, 108f, 704f, 32f, true);

            var y = 150f;
            foreach (var reason in ReportMod.Reasons)
            {
                var captured = reason;
                NativeButton(card, "Reason." + captured, captured, ButtonStyle.Secondary,
                    40f, y, 680f, 54f,
                    () => RunPanelLocalizedAction(() => SubmitBlacklistReport(captured)));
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
            // 打开拉黑窗口时记下的断开结果（见 OpenBlockedReportWindow）：本条举报处理完即清，
            // 不会影响下一次拉黑的回执。
            var disconnectState = BlacklistDisconnectState;
            BlacklistDisconnectState = DisconnectPending;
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
            else if (ReportBlockedOnOpen)
            {
                // 拉黑入口：用所选举报原因更新黑名单条目（AddBlacklist 同 ID 覆盖）。
                ReportMod.AddBlacklist(steamId, name, reason);
                // 断开是在点「拉黑」时做的；若当时没断成功（或还没处理），提交时补一次，
                // 保证「拉黑 + 强制断开」两件事最终都完成。
                if (disconnectState == DisconnectPending || disconnectState == DisconnectFailed)
                    disconnectState = DisconnectManagedPlayer(steamId);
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

            // 返回 null = 举报已接受（记录并后台上传）；否则返回拒绝文案 key（英文原文）。
            // 统一走 RunPanelLocalizedAction：返回值必须是已本地化文本——RecoveryMessage 对含
            // 中文的字符串会替换成「恢复详情暂不可用」，成功提示的中文会被吞掉。
            var reject = ReportMod.SubmitReport(steamId, name, reason, localName, localSteam);
            var mode = kickAfter ? "kick" : (ReportBlockedOnOpen ? "block" : "report-only");
            if (reject != null)
            {
                LogEvent("blacklist-report-rejected", "steam=" + steamId + " reason=" + reason
                    + " key=" + reject + " mode=" + mode);
                return Loc.T(reject);
            }
            LogEvent("blacklist-report", "steam=" + steamId + " reason=" + reason + " kicked=" + kicked + " mode=" + mode + " disconnect=" + disconnectState);
            if (kickAfter) return Loc.T("Blacklisted {0} ({1})", name, reason);
            if (ReportBlockedOnOpen)
            {
                // 拉黑回执：把断开结果一并告诉房主 —— 本模组已断开 / 打开时已离线 / 断开失败。
                if (disconnectState == DisconnectDone)
                    return Loc.T("Blacklisted {0} ({1}) and disconnected", name, reason);
                if (disconnectState == DisconnectOffline)
                    return Loc.T("Blacklisted {0} ({1}); player was already offline", name, reason);
                if (disconnectState == DisconnectFailed)
                    return Loc.T("Blacklisted {0} ({1}); failed to disconnect", name, reason);
                return Loc.T("Blacklisted {0} ({1})", name, reason);
            }
            return Loc.T("Reported {0} ({1})", name, reason);
        }
    }
}
