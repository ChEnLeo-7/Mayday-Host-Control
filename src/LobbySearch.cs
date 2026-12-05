using Mayday;
using Mayday.UI;
using Steamworks;
using System;
using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace MaydayHostControl
{
    // F8 面板里的「搜索 Steam 房间」：调用游戏自己的大厅列表接口，结果按名字/人数显示，可点进房间。
    public sealed partial class Plugin
    {
        private static RectTransform LobbySearchWindow;
        private static RectTransform LobbySearchList;
        private static TMP_Text LobbySearchStatus;
        private static readonly List<LobbyInfo> LastLobbyList = new List<LobbyInfo>();
        private static bool LobbySearchPublicOnly = false;

        internal static void OpenLobbySearchWindow()
        {
            if (LobbySearchWindow != null) CloseLobbySearchWindow();
            if (GuiRoot == null)
            {
                try { SetGuiVisible(true); } catch { }
            }
            if (GuiRoot == null) return;

            LobbySearchWindow = UIF.Rect("LobbySearchWindow", GuiRoot);
            UIF.Stretch(LobbySearchWindow);
            UIF.Dimmer(LobbySearchWindow, 0.55f);
            var card = UIF.Panel(LobbySearchWindow, "Card", UITheme.Paper, UITheme.RadiusLarge, true, true).Root;
            UIF.At(card, UIF.Center, Vector2.zero, new Vector2(900f, 660f));

            NativeText(card, "Title", Loc.T("Search Steam rooms"), UITheme.SizeHeader, UITheme.Navy,
                TextAlignmentOptions.Left, 28f, 18f, 700f, 46f, false);
            LobbySearchStatus = NativeText(card, "Status", Loc.T("Press refresh to query Steam."), UITheme.SizeSmall,
                UITheme.InkSoft, TextAlignmentOptions.Left, 28f, 66f, 840f, 30f, false).GetComponent<TMP_Text>();

            NativeButton(card, "LobbyRefresh", Loc.T("Refresh"), ButtonStyle.Primary,
                28f, 104f, 190f, 50f, RefreshLobbyList);
            NativeButton(card, "LobbyFilterPublic", Loc.T("Only rooms with slots"), ButtonStyle.Secondary,
                228f, 104f, 260f, 50f, () => SetLobbySearchFilter(true));
            NativeButton(card, "LobbyFilterAll", Loc.T("Show all"), ButtonStyle.Secondary,
                498f, 104f, 180f, 50f, () => SetLobbySearchFilter(false));

            var scroll = UIF.Scroll(card, "LobbyScroll", out var lobbyContent, pad: UIF.Pad(0));
            UIF.At(scroll.GetComponent<RectTransform>(), UIF.TopLeft, new Vector2(28f, -170f), new Vector2(844f, 400f));
            LobbySearchList = lobbyContent;
            UIF.VLayout(LobbySearchList.gameObject, 8f, UIF.Pad(4, 4, 4, 4), TextAnchor.UpperLeft, true, true, false, false);
            scroll.vertical = true;
            scroll.horizontal = false;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 30f;
            UIF.Stretch(scroll.viewport, 0f, 0f, 0f, 0f);

            NativeButton(card, "LobbySearchClose", Loc.T("Close panel"), ButtonStyle.Ghost,
                28f, 590f, 844f, 52f, CloseLobbySearchWindow);

            try
            {
                NetFlow.OnLobbyList -= OnLobbyListArrived;
                NetFlow.OnLobbyList += OnLobbyListArrived;
            }
            catch (Exception e) { LogEvent("lobby-search-sub-error", e.Message); }

            RefreshLobbyList();
            LobbySearchWindow.SetAsLastSibling();
        }

        private static void SetLobbySearchFilter(bool slotsOnly)
        {
            LobbySearchPublicOnly = slotsOnly;
            RebuildLobbyRows();
        }

        private static void RefreshLobbyList()
        {
            try
            {
                if (LobbySearchStatus != null) LobbySearchStatus.text = Loc.T("Querying Steam...");
                NetFlow.RefreshLobbies();
                LogEvent("lobby-search", "requested");
            }
            catch (Exception e)
            {
                LogEvent("lobby-search-error", e.GetType().Name + ": " + e.Message);
                if (LobbySearchStatus != null) LobbySearchStatus.text = Loc.T("Action failed: {0}", e.Message);
            }
        }

        private static void OnLobbyListArrived(List<LobbyInfo> list)
        {
            try
            {
                LastLobbyList.Clear();
                if (list != null)
                {
                    for (var i = 0; i < list.Count; i++) LastLobbyList.Add(list[i]);
                }
                var total = LastLobbyList.Count;
                var shown = RebuildLobbyRows();
                LogEvent("lobby-search", "received=" + total + " shown=" + shown);
                if (LobbySearchStatus != null)
                    LobbySearchStatus.text = Loc.T("Found {0} room(s)", shown);

                var mine = LocalLobbyIdSafe();
                if (mine != 0)
                {
                    var present = false;
                    for (var i = 0; i < LastLobbyList.Count; i++)
                        if (LastLobbyList[i].id == mine) { present = true; break; }
                    LogEvent("lobby-search", "own lobby present=" + present + " id=" + mine);
                }
            }
            catch (Exception e) { LogEvent("lobby-search-error", e.GetType().Name + ": " + e.Message); }
        }

        private static ulong LocalLobbyIdSafe()
        {
            try
            {
                var s = LobbyService;
                if (s != null && s.InLobby && s.Lobby.IsValid()) return s.Lobby.m_SteamID;
            }
            catch { }
            return 0;
        }

        private static int RebuildLobbyRows()
        {
            if (LobbySearchList == null) return 0;
            for (var i = LobbySearchList.childCount - 1; i >= 0; i--)
                UnityEngine.Object.Destroy(LobbySearchList.GetChild(i).gameObject);

            // 与游戏原生列表一致：完全保持 Steam 返回的原始顺序（Steam 按地理距离从近到远排），
            // 不做任何本地重排。只按过滤条件剔除不要的条目。
            var rows = new List<LobbyInfo>();
            for (var i = 0; i < LastLobbyList.Count; i++)
            {
                var info = LastLobbyList[i];
                if (info.id == 0) continue;
                if (LobbySearchPublicOnly && info.max > 0 && info.members >= info.max) continue;
                rows.Add(info);
            }

            if (rows.Count == 0)
            {
                var empty = NativeFlowText(LobbySearchList, "LobbyEmpty",
                    Loc.T("No rooms found. Try Show all, or refresh in a moment."),
                    UITheme.SizeBody, UITheme.InkSoft, TextAlignmentOptions.Left, true);
                UIF.LE(empty.gameObject, -1f, 40f, 1f, 0f, 1f, 40f);
                return 0;
            }

            for (var k = 0; k < rows.Count; k++)
            {
                var info = rows[k];
                var row = UIF.Rect("Lobby." + info.id, LobbySearchList);
                UIF.LE(row.gameObject, -1f, 56f, 1f, 0f, -1f, 56f);
                UIF.HLayout(row.gameObject, 10f, UIF.Pad(6, 6, 6, 6), TextAnchor.MiddleLeft, true, true, false, false);

                var name = string.IsNullOrWhiteSpace(info.name) ? Loc.T("Unnamed room") : info.name;
                // 前面带序号，方便和游戏原生列表逐条对照顺序。
                var label = (k + 1) + ". " + name + "   " + info.members + "/" + info.max
                    + (string.IsNullOrEmpty(info.version) ? string.Empty : "   v" + info.version);
                var nameText = NativeFlowText(row, "Label", label, UITheme.SizeBody, UITheme.Ink,
                    TextAlignmentOptions.Left, false);
                UIF.LE(nameText.gameObject, 0f, 44f, 1f, 0f, 0f, 44f);

                var lobbyId = info.id;
                NativeButton(row, "Join", Loc.T("Join"), ButtonStyle.Primary, 140f, 44f,
                    () => JoinLobbyById(lobbyId));
            }
            return rows.Count;
        }

        private static void JoinLobbyById(ulong lobbyId)
        {
            try
            {
                LogEvent("lobby-join-request", "id=" + lobbyId);
                NetFlow.JoinLobby(lobbyId);
                CloseLobbySearchWindow();
            }
            catch (Exception e) { LogEvent("lobby-join-error", e.GetType().Name + ": " + e.Message); }
        }

        private static void CloseLobbySearchWindow()
        {
            if (LobbySearchWindow == null) return;
            try { NetFlow.OnLobbyList -= OnLobbyListArrived; } catch { }
            LobbySearchWindow.gameObject.SetActive(false);
            UnityEngine.Object.Destroy(LobbySearchWindow.gameObject);
            LobbySearchWindow = null;
            LobbySearchList = null;
            LobbySearchStatus = null;
        }
    }
}
