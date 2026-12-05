using HarmonyLib;
using Mayday;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace MaydayHostControl
{
    // 接管原生暂停菜单里的"拉黑"按钮：
    // 原生 HostToolClick 是"点两次才生效"（先 armed 再执行）的直接 Ban，
    // 这里改成——点一次就交给模组：踢出 + 写本地黑名单 + 弹举报窗口。
    // "踢出"按钮保持游戏原生行为不变。
    internal static class PauseBanHook
    {
        internal static bool TryIntercept(Mayday.UI.PauseScreen screen, object crewRow, object action)
        {
            try
            {
                if (screen == null || crewRow == null || action == null) return false;
                var actionName = action.ToString();
                if (actionName != "Ban") return false;
                var playerField = AccessTools.Field(crewRow.GetType(), "player");
                var player = playerField != null ? playerField.GetValue(crewRow) as PlayerNet : null;
                if (player == null) return false;
                var steamId = player.NetworkSteamId;
                if (steamId == 0) return false;
                // 房主自己不能拉黑自己。
                if (Plugin.IsLocalHostSteamId(steamId)) return false;

                // 先关掉暂停菜单，回到游戏内再弹模组的举报窗口。
                try { screen.Close(); } catch { }
                Plugin.OpenReportWindow(steamId, player.DisplayName);
                Plugin.LogEvent("pause-ban-hook", "steam=" + steamId + " name=" + player.DisplayName);
                return true;
            }
            catch (Exception e)
            {
                Plugin.LogEvent("pause-ban-hook-error", e.GetType().Name + ": " + e.Message);
                return false;
            }
        }
    }

    [HarmonyPatch]
    internal static class PauseScreenHostToolClickPatch
    {
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Mayday.UI.PauseScreen), "HostToolClick")]
        private static bool Prefix(Mayday.UI.PauseScreen __instance, object __0, object __1)
        {
            // 只拦 Ban；Kick 和 armed 状态下原生继续走。
            return !PauseBanHook.TryIntercept(__instance, __0, __1);
        }
    }

    // 拉黑已经完全由模组接管（举报窗口），把暂停菜单里每行的原生「屏蔽」图标按钮藏掉。
    [HarmonyPatch]
    internal static class PauseScreenHideBanPatch
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Mayday.UI.PauseScreen), "Build")]
        private static void PostBuild(Mayday.UI.PauseScreen __instance)
        {
            try
            {
                var rowsField = AccessTools.Field(typeof(Mayday.UI.PauseScreen), "rows");
                var rows = rowsField != null ? rowsField.GetValue(__instance) as System.Collections.IEnumerable : null;
                if (rows == null) return;
                var hidden = 0;
                foreach (var row in rows)
                {
                    if (row == null) continue;
                    var banField = AccessTools.Field(row.GetType(), "ban");
                    var button = banField != null ? banField.GetValue(row) as UnityEngine.Component : null;
                    if (button == null) continue;
                    button.gameObject.SetActive(false);
                    hidden++;
                }
                Plugin.LogEvent("pause-ban-hidden", "buttons=" + hidden);
                HideBannedView(__instance);
            }
            catch (Exception e)
            {
                Plugin.LogEvent("pause-ban-hidden-error", e.GetType().Name + ": " + e.Message);
            }
        }

        // 原生「屏蔽名单」整个出口都拿掉：小标签 bansChip、名单滚动区 bannedScroll。
        // 注意：这里绝不能调 ApplyKickBanView —— 它会回头调 RefreshBansChip，
        // 而 RefreshBansChip 的 prefix 又调本方法，会无限递归直接崩游戏。
        internal static void HideBannedView(Mayday.UI.PauseScreen screen)
        {
            if (screen == null) return;
            var t = typeof(Mayday.UI.PauseScreen);
            var showField = AccessTools.Field(t, "showBanned");
            if (showField != null) showField.SetValue(screen, false);

            HideChip(screen);

            var scrollField = AccessTools.Field(t, "bannedScroll");
            var scroll = scrollField != null ? scrollField.GetValue(screen) as UnityEngine.Component : null;
            if (scroll != null && scroll.gameObject.activeSelf) scroll.gameObject.SetActive(false);

            // 名单视图被藏掉后，把玩家列表切回可见，避免留一片空白。
            var crewField = AccessTools.Field(t, "crewList");
            var crew = crewField != null ? crewField.GetValue(screen) as UnityEngine.Component : null;
            if (crew != null && !crew.gameObject.activeSelf) crew.gameObject.SetActive(true);
        }

        internal static void HideChip(Mayday.UI.PauseScreen screen)
        {
            if (screen == null) return;
            var chipField = AccessTools.Field(typeof(Mayday.UI.PauseScreen), "bansChip");
            var chip = chipField != null ? chipField.GetValue(screen) as UnityEngine.Component : null;
            if (chip != null && chip.gameObject.activeSelf) chip.gameObject.SetActive(false);
        }
    }

    // RefreshBansChip 会在有人被封时把小标签重新点亮，这里直接跳过原逻辑。
    // prefix 里只做「隐藏 chip」这一件轻量的事，天然不会递归。
    [HarmonyPatch]
    internal static class PauseScreenRefreshBansChipPatch
    {
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Mayday.UI.PauseScreen), "RefreshBansChip")]
        private static bool Prefix(Mayday.UI.PauseScreen __instance)
        {
            try { PauseScreenHideBanPatch.HideChip(__instance); } catch { }
            return false;
        }
    }
}
