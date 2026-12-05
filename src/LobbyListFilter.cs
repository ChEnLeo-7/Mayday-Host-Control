using HarmonyLib;
using Mayday;
using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace MaydayHostControl
{
    // 房间列表「隐藏锁定房」过滤器：
    // 拦截 LobbyBrowserScreen.SetLobbies，过滤掉带密码锁的大厅，然后照常显示。
    // 锁定判定：大厅数据里 KeyPass 有值（宿主发布密码），或名字带锁标记。
    internal static class LobbyListFilter
    {
        internal static bool HideLocked;

        internal static List<LobbyInfo> Filter(List<LobbyInfo> lobbies)
        {
            if (!HideLocked || lobbies == null) return lobbies;
            try
            {
                var result = new List<LobbyInfo>(lobbies.Count);
                var removed = 0;
                foreach (var info in lobbies)
                {
                    if (IsLocked(info)) { removed++; continue; }
                    result.Add(info);
                }
                if (removed > 0) Plugin.LogEvent("lobby-filter", "hidden=" + removed + " shown=" + result.Count);
                return result;
            }
            catch (Exception e)
            {
                Plugin.LogEvent("lobby-filter-error", e.GetType().Name + ": " + e.Message);
                return lobbies;
            }
        }

        private static bool IsLocked(LobbyInfo info)
        {
            try
            {
                // 名字里带锁标记也算锁定（官方 LobbySetup.LockMark 是 "1"）。
                if (!string.IsNullOrEmpty(info.name) && info.name.EndsWith(Mayday.LobbySetup.LockMark, StringComparison.Ordinal))
                    return true;
            }
            catch { }
            try
            {
                // 直接问 Steam：这个大厅有没有发布密码数据。
                var lobby = new Steamworks.CSteamID(info.id);
                if (!lobby.IsValid()) return false;
                var pass = Steamworks.SteamMatchmaking.GetLobbyData(lobby, Mayday.Net.SteamLobbyService.KeyPass);
                return !string.IsNullOrEmpty(pass);
            }
            catch { return false; }
        }
    }

    [HarmonyPatch]
    internal static class LobbyBrowserFilterPatch
    {
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Mayday.UI.LobbyBrowserScreen), "SetLobbies")]
        private static void PreSetLobbies(ref List<LobbyInfo> lobbies) => lobbies = LobbyListFilter.Filter(lobbies);
    }
}
