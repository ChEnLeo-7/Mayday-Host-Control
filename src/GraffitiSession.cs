using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Mayday;
using Mayday.Systems;
using UnityEngine;

namespace MaydayHostControl
{
    /// <summary>
    /// 涂鸦会话：一次「临时替换最后一个涂装贴纸 + 注入图片/文字笔画」的生命周期。
    /// 持久化边界只有 PlaneLookStore.Save()：Save 窗口内用 LookStrokeStream.ToBytes 前缀把注入笔画
    /// 过滤掉、并把被替换的贴纸原样写回 —— 磁盘保持原样；会话内流里贴纸被摘除、由涂鸦顶替。
    /// 换档 / Load 之后注入笔画与当前流不再同引用 → 会话作废（Drop），不污染新档。
    /// </summary>
    internal static class GraffitiSession
    {
        // 本次会话注入的笔画（与流内数组同一引用 —— 区分「我们的笔画」与 id 撞号的新笔画）。
        internal static readonly List<ushort> InjectedIds = new List<ushort>();
        internal static readonly List<byte[]> InjectedBytes = new List<byte[]>();
        // 被替换掉的最后一条 sticker（原始克隆，含原 id/author）；会话期间不在流里，只在 Save 时写回。
        internal static byte[] RemovedSticker;

        // 锚点：新涂鸦以被替换贴纸的质心为中心；没有贴纸则退化为机身侧面中心。
        internal static LookClass AnchorCls = LookClass.Fuselage;
        internal static byte AnchorSide;
        internal static Vector2 AnchorCm;
        internal static bool AnchorFromSticker;

        private static ushort _pendingStickerId;
        private static byte[] _pendingSticker;
        private static int _author = -1;
        private static bool _resendNeeded;

        private static bool _filterActive;
        private static readonly HashSet<ushort> FilterIds = new HashSet<ushort>();

        private static MethodInfo _serverDrawChanged;
        private static MethodInfo _rpcStroke;
        private static MethodInfo _rpcRemove;
        private static MethodInfo _serverResendAll;

        private static LookStrokeStream Stream => PlaneLookStore.Drawing;
        private static PlaneLookNet Net => PlaneLookNet.Instance;

        // ---------- 反射辅助（官方私有成员一律走 AccessTools） ----------

        private static void Resolve()
        {
            if (_serverDrawChanged != null) return;
            _serverDrawChanged = AccessTools.Method(typeof(PlaneLookNet), "ServerDrawChanged");
            _rpcStroke = AccessTools.Method(typeof(PlaneLookNet), "RpcStroke", new[] { typeof(byte[]), typeof(ushort) });
            _rpcRemove = AccessTools.Method(typeof(PlaneLookNet), "RpcRemove", new[] { typeof(ushort) });
            _serverResendAll = AccessTools.Method(typeof(PlaneLookNet), "ServerResendAll", new[] { typeof(bool) });
        }

        internal static bool HostAuthor(out byte author)
        {
            author = 0;
            try
            {
                var method = AccessTools.Method(typeof(PlaneLookNet), "MyAuthor");
                if (method == null) return false;
                var value = method.Invoke(null, null);
                if (value is byte b && b < 254) { author = b; return true; }
            }
            catch (System.Exception) { }
            return false;
        }

        internal static bool EnsureAuthor()
        {
            if (_author >= 0) return true;
            byte author;
            if (!HostAuthor(out author)) return false;
            _author = author;
            return true;
        }

        private static void NotifyChanged()
        {
            Resolve();
            var net = Net;
            if (net == null || _serverDrawChanged == null) { _resendNeeded = true; return; }
            _serverDrawChanged.Invoke(net, null);
        }

        private static void SendStroke(byte[] stroke)
        {
            Resolve();
            var net = Net;
            if (net == null || _rpcStroke == null) { _resendNeeded = true; return; }
            _rpcStroke.Invoke(net, new object[] { stroke, PlaneLook.NoPreview });
        }

        private static void SendRemove(ushort id)
        {
            Resolve();
            var net = Net;
            if (net == null || _rpcRemove == null) { _resendNeeded = true; return; }
            _rpcRemove.Invoke(net, new object[] { id });
        }

        // 任一反射失败 → 批次结束时做一次全量快照同步（退化路线 H3）。
        internal static void FlushResend()
        {
            if (!_resendNeeded) return;
            _resendNeeded = false;
            try
            {
                Resolve();
                var net = Net;
                if (net != null && _serverResendAll != null) _serverResendAll.Invoke(net, new object[] { true });
            }
            catch (System.Exception) { }
        }

        // ---------- 锚点探测与贴纸摘除 ----------

        /// 只读探测：找流里最后一条 sticker，记录锚点与待摘除贴纸（此时尚未从流里移除）。
        /// 没有贴纸 → 锚点退化为机身侧面中心，返回 false。
        internal static bool PrepareAnchor()
        {
            var srv = Stream;
            int index = -1;
            for (int i = srv.Count - 1; i >= 0; i--)
            {
                if (LookStroke.Tool(srv[i]) == LookTool.Sticker) { index = i; break; }
            }
            _pendingSticker = null;
            _pendingStickerId = 0;
            if (index >= 0)
            {
                var stroke = srv[index];
                var region = LookCanvas.Region(LookStroke.Class(stroke), LookStroke.Side(stroke));
                if (region.Valid)
                {
                    var point = LookStroke.Point(stroke, 0);
                    AnchorCls = LookStroke.Class(stroke);
                    AnchorSide = LookStroke.Side(stroke);
                    AnchorCm = new Vector2(
                        Mathf.Clamp(point.x, 0f, region.sizeCm.x),
                        Mathf.Clamp(point.y, 0f, region.sizeCm.y));
                    AnchorFromSticker = true;
                    _pendingSticker = (byte[])stroke.Clone();
                    _pendingStickerId = LookStroke.Id(stroke);
                    return true;
                }
            }
            var fallback = LookCanvas.Region(LookClass.Fuselage, 0);
            AnchorCls = LookClass.Fuselage;
            AnchorSide = 0;
            AnchorCm = new Vector2(fallback.sizeCm.x * 0.5f, fallback.sizeCm.y * 0.5f);
            AnchorFromSticker = false;
            return false;
        }

        /// 涂鸦构建成功后才真正摘掉贴纸（保证失败路径不破坏原状）。
        internal static void CommitStickerRemoval()
        {
            if (_pendingSticker == null) return;
            RemovedSticker = _pendingSticker;
            var id = _pendingStickerId;
            _pendingSticker = null;
            _pendingStickerId = 0;
            if (id == 0) return;
            var srv = Stream;
            if (srv.RemoveId(id))
            {
                NotifyChanged();
                SendRemove(id);
            }
        }

        internal static void AbandonPending()
        {
            _pendingSticker = null;
            _pendingStickerId = 0;
        }

        /// 逐条发射（Tick 节流）：SetId/SetAuthor → Append → ServerDrawChanged + RpcStroke。
        /// Append 返回非 None（Full）时返回 false，让调用方停止发射。
        internal static bool Emit(byte[] stroke)
        {
            if (!EnsureAuthor()) return false;
            var srv = Stream;
            LookStroke.SetId(stroke, srv.NextId());
            LookStroke.SetAuthor(stroke, (byte)_author);
            if (srv.Append(stroke) != LookRefusal.None) return false;
            InjectedIds.Add(LookStroke.Id(stroke));
            InjectedBytes.Add(stroke);
            try { NotifyChanged(); SendStroke(stroke); }
            catch (System.Exception) { _resendNeeded = true; }
            return true;
        }

        /// 清除涂鸦：摘掉全部注入笔画，并把被替换的贴纸放回流里（分配新 id 防冲突）。
        internal static void Clear()
        {
            var srv = Stream;
            for (int i = 0; i < InjectedIds.Count; i++)
            {
                var id = InjectedIds[i];
                if (srv.RemoveId(id))
                {
                    try { NotifyChanged(); SendRemove(id); }
                    catch (System.Exception) { _resendNeeded = true; }
                }
            }
            if (RemovedSticker != null)
            {
                var sticker = (byte[])RemovedSticker.Clone();
                LookStroke.SetId(sticker, srv.NextId());
                if (srv.Append(sticker) == LookRefusal.None)
                {
                    try { NotifyChanged(); SendStroke(sticker); }
                    catch (System.Exception) { _resendNeeded = true; }
                }
            }
            FlushResend();
            Drop();
        }

        /// <summary>
        /// 按条（一次导入 = 一组笔画 id）移除；返回实际移除条数。
        /// 只删「流里同一引用」的我们自己的笔画（id 撞号的他人笔画不会被误删）；
        /// InjectedIds / InjectedBytes 必须同下标删除，否则 Save 过滤的引用校验会失配 → 误 Drop()。
        /// </summary>
        internal static int RemoveIds(IReadOnlyList<ushort> ids)
        {
            if (ids == null || ids.Count == 0) return 0;
            var srv = Stream;
            if (srv == null) return 0;
            int removed = 0;
            for (int i = 0; i < ids.Count; i++)
            {
                int idx = srv.IndexOfId(ids[i]);
                if (idx < 0) continue;                                   // 已被别人 / 清空移除
                int own = InjectedIds.IndexOf(ids[i]);
                if (own < 0 || !ReferenceEquals(srv[idx], InjectedBytes[own])) continue;  // 撞号，不是我们的
                if (!srv.RemoveId(ids[i])) continue;
                InjectedIds.RemoveAt(own);
                InjectedBytes.RemoveAt(own);
                removed++;
                try { NotifyChanged(); SendRemove(ids[i]); }
                catch (System.Exception) { _resendNeeded = true; }
            }
            FlushResend();
            // 全部删光 → 把被替换的贴纸放回（会话内恢复原状；锚点字段不动，下次导入会重新摘它）。
            if (InjectedIds.Count == 0 && RemovedSticker != null) RestoreRemovedSticker();
            return removed;
        }

        /// 把被替换的最后一条贴纸放回流里（分配新 id 防冲突），成功后清空 RemovedSticker。
        private static void RestoreRemovedSticker()
        {
            var sticker = RemovedSticker;
            if (sticker == null) return;
            var srv = Stream;
            RemovedSticker = null;
            if (srv == null) return;
            var clone = (byte[])sticker.Clone();
            LookStroke.SetId(clone, srv.NextId());
            if (srv.Append(clone) == LookRefusal.None)
            {
                try { NotifyChanged(); SendStroke(clone); }
                catch (System.Exception) { _resendNeeded = true; }
            }
            FlushResend();
        }

        internal static void Drop()
        {
            InjectedIds.Clear();
            InjectedBytes.Clear();
            RemovedSticker = null;
            AbandonPending();
            FilterIds.Clear();
            _filterActive = false;
            AnchorFromSticker = false;
        }

        // ---------- Save 窗口过滤（ToBytes 前缀消费） ----------

        internal static bool FilterActive => _filterActive;

        internal static void BeginSaveFilter()
        {
            _filterActive = false;
            FilterIds.Clear();
            if (InjectedIds.Count == 0 && RemovedSticker == null) return;
            var srv = Stream;
            bool any = false;
            for (int i = 0; i < InjectedIds.Count; i++)
            {
                int idx = srv.IndexOfId(InjectedIds[i]);
                if (idx >= 0 && ReferenceEquals(srv[idx], InjectedBytes[i]))
                {
                    FilterIds.Add(InjectedIds[i]);
                    any = true;
                }
            }
            if (InjectedIds.Count > 0 && !any)
            {
                // 注入笔画整体不在当前流里：换档 / Load / 出厂重置 → 会话作废，旧贴纸不写入新档。
                Drop();
                return;
            }
            _filterActive = true;
        }

        internal static void EndSaveFilter()
        {
            _filterActive = false;
            FilterIds.Clear();
        }

        /// Save 窗口内替换 ToBytes 的返回值：滤掉注入笔画、把被替换贴纸追加回流尾（原 id/author 原样）。
        /// 单次消费：进入即复位标志，避免异常路径把过滤器永久卡开。
        internal static byte[] BuildFiltered(LookStrokeStream srv)
        {
            _filterActive = false;
            var kept = new List<byte[]>(srv.Count + 1);
            int total = 0;
            for (int i = 0; i < srv.Count; i++)
            {
                var s = srv[i];
                if (FilterIds.Contains(LookStroke.Id(s))) continue;
                kept.Add(s);
                total += s.Length;
            }
            if (RemovedSticker != null)
            {
                kept.Add(RemovedSticker);
                total += RemovedSticker.Length;
            }
            var blob = new byte[total];
            int offset = 0;
            for (int i = 0; i < kept.Count; i++)
            {
                System.Buffer.BlockCopy(kept[i], 0, blob, offset, kept[i].Length);
                offset += kept[i].Length;
            }
            return blob;
        }
    }

    // Save 窗口：序列化前过滤注入笔画、写回被替换贴纸；序列化后复位。
    [HarmonyPatch(typeof(PlaneLookStore), "Save")]
    internal static class GraffitiSavePatch
    {
        internal static void Prefix() => GraffitiSession.BeginSaveFilter();
        internal static void Postfix() => GraffitiSession.EndSaveFilter();
    }

    // 磁盘流拼装点：仅 Save 窗口内生效，单次消费；resync / 快照路径不受影响。
    [HarmonyPatch(typeof(LookStrokeStream), "ToBytes")]
    internal static class GraffitiToBytesPatch
    {
        internal static bool Prefix(LookStrokeStream __instance, ref byte[] __result)
        {
            if (!GraffitiSession.FilterActive) return true;
            __result = GraffitiSession.BuildFiltered(__instance);
            return false;
        }
    }

    // 换档 / 重新读档后会话作废（兜底；ToBytes 的引用校验是主防线）。
    [HarmonyPatch(typeof(PlaneLookStore), "Load")]
    internal static class GraffitiLoadPatch
    {
        internal static void Postfix() => GraffitiSession.Drop();
    }
}
