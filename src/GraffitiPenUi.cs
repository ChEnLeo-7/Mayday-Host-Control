// GraffitiPenUi.cs — 涂鸦工具面板注入（报告 C.4 方案）。
// LookDrawPanel.Show 是 internal，patch 走字符串 TargetMethod + Prepare 守卫（报告 H1）；
// 面板跨子页切换不销毁，每次 Show 都会走到 Inject：幂等补建 + 刷新状态引用。
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Mayday.UI;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace MaydayHostControl
{
    /// 贴纸面板里注入的网格动作格 / 状态条 / 文字输入行 / 记录格子。
    internal static class GraffitiPenUi
    {
        private static RectTransform _marker;      // HostGraffiti：幂等探测锚点（root 直接子物体）
        private static RectTransform _row;         // 文字输入行（默认隐藏）
        private static RectTransform _status;      // 状态条容器
        private static UIText _label;              // 状态文案
        private static TMP_InputField _input;      // 文字输入框
        private static RectTransform _content;     // stickerContent
        private static readonly List<RectTransform> _actionCells = new List<RectTransform>();
        private static readonly List<RectTransform> _slotCells = new List<RectTransform>();

        internal static void Inject(object panel)
        {
            try
            {
                if (panel == null) return;
                var root = Field(panel, "root") as RectTransform;
                var box = Field(panel, "stickerBox") as RectTransform;
                var content = Field(panel, "stickerContent") as RectTransform;
                if (root == null || box == null || content == null) return;

                if (Alive() && root.Find("HostGraffiti") != null)
                {
                    Refresh(content);   // 面板还在：只刷新引用与文案
                    return;
                }

                Teardown();
                Build(root, box, content);
                Refresh(content);
                Plugin.LogEvent("graffiti", "Host pen UI injected into LookDrawPanel");
            }
            catch (Exception ex)
            {
                Plugin.LogEvent("graffiti", "Pen UI inject failed: " + ex.Message);
            }
        }

        private static void Build(RectTransform root, RectTransform box, RectTransform content)
        {
            _content = content;

            // 幂等锚点（报告 C.4：root.Find("HostGraffiti")）。
            _marker = UIF.Rect("HostGraffiti", root);
            _marker.sizeDelta = Vector2.zero;
            UIF.IgnoreLayout(_marker.gameObject);

            float boxW = Mathf.Max(480f, box.rect.width);

            // ---- 状态条：压在贴纸网格底部（stickerBox 直接子物体，只随面板 Show 刷新）----
            _status = UIF.Rect("HostGraffitiStatus", box);
            _status.At(UIF.BottomLeft, new Vector2(0f, 0f), new Vector2(0f, 0f),
                new Vector2(boxW - 8f, 26f));
            _status.SetAsLastSibling();
            UIF.IgnoreLayout(_status.gameObject);
            var bg = UIF.Round(_status, "Bg", UITheme.HudPanel, 8f, false);
            bg.rectTransform.Stretch();
            _label = UIF.Text(_status, "Msg", GraffitiImport.StatusMessage, 21f, UITheme.HudText);
            _label.Rect.Stretch(10f, 0f, 10f, 0f);
            _label.Ellipsis();

            // ---- 文字输入行：默认隐藏，点「文字涂鸦」展开；底板 raycast 拦截，避免点穿到格子 ----
            _row = UIF.Rect("HostGraffitiTextRow", box);
            _row.At(UIF.BottomLeft, new Vector2(0f, 0f), new Vector2(0f, 26f),
                new Vector2(boxW - 8f, 54f));
            _row.SetAsLastSibling();
            UIF.IgnoreLayout(_row.gameObject);
            var rowBg = UIF.Round(_row, "Bg", UITheme.HudPanel, 10f, true);
            rowBg.rectTransform.Stretch();

            float inputW = Mathf.Max(80f, boxW - 8f - 140f - 12f);
            _input = UIF.Input(_row, "Input", GraffitiImport.PendingText, Loc.T("Enter text"),
                GraffitiImport.CharLimit, v => GraffitiImport.PendingText = v ?? string.Empty,
                inputW, 50f);
            ((RectTransform)_input.transform).At(UIF.Left, new Vector2(0f, 0.5f),
                new Vector2(4f, 0f), new Vector2(inputW, 50f));
            var apply = UIF.Button(_row, "Apply", Loc.T("Apply graffiti"), ApplyPendingText,
                ButtonStyle.Primary, 140f, 50f, null, 21f);
            ((RectTransform)apply.transform).At(UIF.Right, new Vector2(1f, 0.5f),
                new Vector2(-4f, 0f), new Vector2(140f, 50f));
            _row.gameObject.SetActive(false);

            // ---- 五个动作格（贴纸网格前 5 格，报告 C.4）----
            AddAction(content, "HostGraffitiImport", Loc.T("Import image"), ImportFolder, ButtonStyle.Secondary);
            AddAction(content, "HostGraffitiText", Loc.T("Text graffiti"), ToggleTextRow, ButtonStyle.Secondary);
            AddAction(content, "HostGraffitiClip", Loc.T("Clipboard"), ImportClipboard, ButtonStyle.Secondary);
            AddAction(content, "HostGraffitiFile", Loc.T("Choose file"), ImportFile, ButtonStyle.Secondary);
            AddAction(content, "HostGraffitiClear", Loc.T("Clear graffiti"), ClearAll, ButtonStyle.Danger);

            // 记录格子回调（注入一次；Teardown 里成对卸掉，回调内部容忍面板已销毁）。
            GraffitiImport.SlotsChanged -= RebuildSlots;
            GraffitiImport.SlotsChanged += RebuildSlots;
        }

        private static void AddAction(Transform content, string name, string text, Action cb, ButtonStyle style)
        {
            var cell = (RectTransform)UIF.Button(content, name, text, cb, style, 58f, 58f, null, 9f, 10f).transform;
            _actionCells.Add(cell);
        }

        // ---------- 动作 ----------

        private static void ImportFolder()
        {
            GraffitiImport.SetStatus(GraffitiImport.ApplyFromFolder());
        }

        private static void ImportClipboard()
        {
            GraffitiImport.SetStatus(GraffitiImport.StartClipboardImport());
        }

        private static void ImportFile()
        {
            GraffitiImport.SetStatus(GraffitiImport.StartFilePick());
        }

        private static void ClearAll()
        {
            GraffitiImport.SetStatus(GraffitiImport.ClearGraffiti());
        }

        private static void ToggleTextRow()
        {
            if (_row == null) return;
            bool wasActive = _row.gameObject.activeSelf;
            _row.gameObject.SetActive(true);
            // 只在刚展开时回填草稿，避免打断正在输入的内容。
            if (!wasActive && _input != null) _input.text = GraffitiImport.PendingText;
        }

        private static void ApplyPendingText()
        {
            if (_input != null) GraffitiImport.PendingText = _input.text ?? string.Empty;
            GraffitiImport.SetStatus(GraffitiImport.ApplyText());
            if (_row != null) _row.gameObject.SetActive(false);
        }

        private static void RemoveClicked(GraffitiSlot slot)
        {
            GraffitiImport.SetStatus(GraffitiImport.RemoveSlot(slot));
        }

        // ---------- 记录格子 ----------

        /// 整体重建记录格子（GraffitiImport.SlotsChanged 回调；面板可能已销毁，全部判空）。
        private static void RebuildSlots()
        {
            try
            {
                var content = _content;
                if (content == null) return;    // 面板已销毁
                for (int i = 0; i < _slotCells.Count; i++)
                    if (_slotCells[i] != null) UnityEngine.Object.Destroy(_slotCells[i].gameObject);
                _slotCells.Clear();

                var slots = GraffitiImport.Slots;
                for (int i = 0; i < slots.Count; i++)
                    _slotCells.Add(BuildSlotCell(content, slots[i], i));

                EnforceOrder();
            }
            catch (Exception ex)
            {
                Plugin.LogEvent("graffiti", "Slot cells rebuild failed: " + ex.Message);
            }
        }

        private static RectTransform BuildSlotCell(Transform content, GraffitiSlot slot, int index)
        {
            var cell = (RectTransform)UIF.Button(content, "HostGraffitiSlot_" + index, "", null,
                ButtonStyle.Secondary, 58f, 58f, null, 10f, 10f).transform;

            if (slot.Thumb != null)
            {
                var icon = UIF.Rect("Icon", cell);
                icon.Stretch(5f, 5f, 5f, 5f);
                UIF.IgnoreLayout(icon.gameObject);
                var img = icon.gameObject.AddComponent<RawImage>();
                img.raycastTarget = false;
                img.texture = slot.Thumb;
            }

            // 删除键：贴右上角，悬停露出。16px 宽按钮的默认 Label 拉伸是负宽，必须重新铺满。
            var remove = UIF.Button(cell, "Remove", "✕", () => RemoveClicked(slot),
                ButtonStyle.Danger, 16f, 16f, null, 12f);
            var xRt = (RectTransform)remove.transform;
            xRt.At(UIF.TopRight, new Vector2(1f, 1f), new Vector2(-1f, -1f), new Vector2(16f, 16f));
            UIF.IgnoreLayout(xRt.gameObject);
            remove.Label.Rect.Stretch();
            xRt.gameObject.SetActive(false);

            // 悬停组件与 UIButton 共存（ExecuteEvents 不冒泡，发给同一 GO 的所有实现者）。
            var hover = cell.gameObject.AddComponent<GraffitiSlotHover>();
            hover.Target = xRt.gameObject;

            return cell;
        }

        /// 我们的格子永远排在游戏贴纸前面（BuildCells 是追加式，新格子会排到我们后面）。
        private static void EnforceOrder()
        {
            var content = _content;
            if (content == null) return;
            int index = 0;
            for (int i = 0; i < _actionCells.Count; i++)
                if (_actionCells[i] != null) _actionCells[i].SetSiblingIndex(index++);
            for (int i = 0; i < _slotCells.Count; i++)
                if (_slotCells[i] != null) _slotCells[i].SetSiblingIndex(index++);
        }

        // ---------- 维护 ----------

        /// 每次 Show：重挂状态引用、同步文案、重建记录格子。
        private static void Refresh(RectTransform content)
        {
            _content = content;
            if (_label != null)
            {
                GraffitiImport.StatusText = _label.Tmp;
                _label.Text = GraffitiImport.StatusMessage;
            }
            RebuildSlots();
            EnforceOrder();
        }

        private static bool Alive()
        {
            return _marker != null && _status != null && _label != null && _row != null
                && _input != null && _actionCells.Count == 5;
        }

        private static void Teardown()
        {
            GraffitiImport.SlotsChanged -= RebuildSlots;
            for (int i = 0; i < _actionCells.Count; i++)
                if (_actionCells[i] != null) UnityEngine.Object.Destroy(_actionCells[i].gameObject);
            _actionCells.Clear();
            for (int i = 0; i < _slotCells.Count; i++)
                if (_slotCells[i] != null) UnityEngine.Object.Destroy(_slotCells[i].gameObject);
            _slotCells.Clear();
            if (_row != null) UnityEngine.Object.Destroy(_row.gameObject);
            if (_status != null) UnityEngine.Object.Destroy(_status.gameObject);
            if (_marker != null) UnityEngine.Object.Destroy(_marker.gameObject);
            _row = null;
            _status = null;
            _label = null;
            _input = null;
            _content = null;
            _marker = null;
        }

        private static object Field(object panel, string name)
        {
            var f = AccessTools.Field(panel.GetType(), name);
            return f == null ? null : f.GetValue(panel);
        }
    }

    /// 格子悬停时露出右上角删除键。
    internal sealed class GraffitiSlotHover : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
    {
        internal GameObject Target;

        public void OnPointerEnter(PointerEventData eventData)
        {
            if (Target != null) Target.SetActive(true);
        }

        public void OnPointerExit(PointerEventData eventData)
        {
            if (Target != null) Target.SetActive(false);
        }
    }

    /// 报告 C.4：Show 是 internal，不能 typeof 直取，用字符串 TargetMethod + Prepare 守卫（报告 H1）。
    [HarmonyPatch]
    internal static class GraffitiPenShowPatch
    {
        private static MethodBase TargetMethod()
        {
            return AccessTools.Method("Mayday.UI.LookDrawPanel:Show");
        }

        private static bool Prepare()
        {
            return TargetMethod() != null;
        }

        [HarmonyPostfix]
        private static void Postfix(object __instance)
        {
            GraffitiPenUi.Inject(__instance);
        }
    }
}
