using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;

namespace MaydayHostControl
{
    // 举报去重 + 冷却账本，落盘在 blacklist\report-submitted.json（每条带时间戳）：
    //   1) 同举报人 + 同被举报人 + 同原因：保留期（24 小时）内只允许上传一次，防重复点击/重复提交；
    //   2) 同举报人 + 同被举报人：60 分钟冷却内只允许举报一次（换原因也不行）。
    // 只保留最近 24 小时的条目，避免文件无限膨胀。
    internal static class ReportDedup
    {
        internal sealed class Entry
        {
            public string Reporter;  // 举报人 SteamID
            public string Target;    // 被举报人 SteamID
            public string Reason;    // 举报原因（与界面按钮一致的原始串）
            public string Time;      // 记录时刻，UTC ISO-8601（"O" 格式）
        }

        // 拒绝提示的 locale key（英文原文）：Locales 里没有该 key 时按原样显示英文。
        // 界面走 RunPanelLocalizedAction，由 SubmitBlacklistReport 在返回前 Loc.T 本地化。
        internal const string RejectDuplicateKey = "This report has already been submitted";
        internal const string RejectCooldownKey = "You already reported this player in the last 60 minutes";

        private const int CooldownMinutes = 60;
        private const int RetentionHours = 24;

        private static readonly object Gate = new object();
        private static List<Entry> Entries = new List<Entry>();
        private static bool Loaded;

        private static string LedgerPath =>
            Path.Combine(BepInEx.Paths.GameRootPath, "blacklist", "report-submitted.json");

        // 判定并记录：返回 null = 允许提交；否则返回拒绝提示 key（不写入新条目）。
        // 举报人 SteamID 拿不到（为 0）时不拦截，避免误伤正常举报。
        internal static string TryRecord(ulong reporterSteamId, ulong targetSteamId, string reason)
        {
            if (targetSteamId == 0) return null;
            if (reporterSteamId == 0)
            {
                Plugin.LogEvent("report-dedup-skip", "target=" + targetSteamId + " reporter=0");
                return null;
            }
            lock (Gate)
            {
                LoadLocked();
                var now = DateTime.UtcNow;
                PruneLocked(now);
                var reporter = reporterSteamId.ToString();
                var target = targetSteamId.ToString();

                // 1) 完全相同的举报（同人 + 同目标 + 同原因）：重复提交直接拒绝。
                if (Entries.Any(e => e.Reporter == reporter && e.Target == target
                    && string.Equals(e.Reason, reason ?? string.Empty, StringComparison.Ordinal)))
                {
                    Plugin.LogEvent("report-dedup-reject", "kind=duplicate target=" + target
                        + " reporter=" + reporter + " reason=" + reason);
                    return RejectDuplicateKey;
                }

                // 2) 60 分钟冷却：同一举报人对同一被举报人，换原因也算。
                foreach (var e in Entries)
                {
                    if (e.Reporter != reporter || e.Target != target) continue;
                    DateTime at;
                    if (!TryParseUtc(e.Time, out at)) continue;
                    // 时间在未来（改过系统时钟）也按"仍在冷却内"处理，宁可多拦一次。
                    var age = now - at;
                    if (age.TotalMinutes >= CooldownMinutes) continue;
                    Plugin.LogEvent("report-dedup-reject", "kind=cooldown target=" + target
                        + " reporter=" + reporter + " reason=" + reason
                        + " leftMin=" + (CooldownMinutes - (int)age.TotalMinutes));
                    return RejectCooldownKey;
                }

                Entries.Add(new Entry
                {
                    Reporter = reporter,
                    Target = target,
                    Reason = reason ?? string.Empty,
                    Time = now.ToString("O")
                });
                SaveLocked();
                Plugin.LogEvent("report-dedup-record", "target=" + target + " reporter=" + reporter
                    + " reason=" + reason + " total=" + Entries.Count);
                return null;
            }
        }

        private static bool TryParseUtc(string text, out DateTime result)
        {
            return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out result);
        }

        // 丢弃超过保留期（24 小时）、时间无法解析、或时间明显在未来（>1 小时，记录时钟不对）的条目。
        private static void PruneLocked(DateTime now)
        {
            var removed = Entries.RemoveAll(e => e == null || string.IsNullOrEmpty(e.Target)
                || !TryParseUtc(e.Time, out var at)
                || (now - at).TotalHours > RetentionHours
                || (now - at).TotalHours < -1);
            if (removed > 0)
            {
                SaveLocked();
                Plugin.LogEvent("report-dedup-prune", "removed=" + removed);
            }
        }

        private static void LoadLocked()
        {
            if (Loaded) return;
            Loaded = true;
            try
            {
                if (!File.Exists(LedgerPath)) return;
                var list = JsonConvert.DeserializeObject<List<Entry>>(File.ReadAllText(LedgerPath, Encoding.UTF8));
                if (list != null) Entries = list.Where(x => x != null && !string.IsNullOrEmpty(x.Target)).ToList();
                Plugin.LogEvent("report-dedup-load", "entries=" + Entries.Count);
            }
            catch (Exception e) { Plugin.LogEvent("report-dedup-load-error", e.Message); }
        }

        private static void SaveLocked()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LedgerPath));
                File.WriteAllText(LedgerPath, JsonConvert.SerializeObject(Entries, Formatting.Indented),
                    new UTF8Encoding(false));
            }
            catch (Exception e) { Plugin.LogEvent("report-dedup-save-error", e.Message); }
        }
    }
}
