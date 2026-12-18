using System.Collections.Generic;
using Mayday;
using UnityEngine;

namespace MaydayHostControl
{
    /// <summary>
    /// 把一张小图（RGBA32，建议 ≤512²）栅格化成普通 pen 笔画。
    /// 方法：二值掩膜（透明通道有内容按 alpha 判墨，否则按亮度）→ 网格步进降采样 →
    /// 每个「多数为墨」的格子生成一条单点笔画（LookStroke.Line count=1，渲染端 AddLine 对
    /// count=1 画一个 dab 圆点）。预算自适应：步进从 1 开始递增，直到条数与字节数都进预算。
    /// 颜色统一白色；笔刷半径 = 半格厘米（钳 3..45，size 参数按约定传 1000+半径）。
    /// </summary>
    internal static class GraffitiRaster
    {
        // 单点笔画字节数 = 12 头 + 4 坐标。
        private const int BytesPerStroke = 16;

        internal static List<byte[]> Build(Texture2D tex, Vector2 anchor, LookClass cls, byte side,
            Color32 colour, int maxStrokes, int maxBytes)
        {
            var result = new List<byte[]>();
            if (tex == null) return result;
            int w = tex.width;
            int h = tex.height;
            if (w < 1 || h < 1) return result;

            Color32[] px;
            try { px = tex.GetPixels32(); }
            catch (System.Exception) { return result; }

            bool useAlpha = false;
            for (int i = 0; i < px.Length; i++)
            {
                if (px[i].a < 250) { useAlpha = true; break; }
            }

            var region = LookCanvas.Region(cls, side);
            if (!region.Valid) return result;

            // 目标区域：贴进区域的 80%，保持原图宽高比。
            float maxW = region.sizeCm.x * 0.8f;
            float maxH = region.sizeCm.y * 0.8f;
            float boxW = maxW;
            float boxH = boxW * h / w;
            if (boxH > maxH) { boxH = maxH; boxW = boxH * w / h; }
            // 锚点内收，保证整块不越界（贴纸靠边时整体平移，避免点堆到边框）。
            float cx = Mathf.Clamp(anchor.x, boxW * 0.5f, region.sizeCm.x - boxW * 0.5f);
            float cy = Mathf.Clamp(anchor.y, boxH * 0.5f, region.sizeCm.y - boxH * 0.5f);

            for (int step = 1; step <= 64; step++)
            {
                int gw = (w + step - 1) / step;
                int gh = (h + step - 1) / step;
                var points = new List<Vector2>();
                for (int gy = 0; gy < gh; gy++)
                {
                    for (int gx = 0; gx < gw; gx++)
                    {
                        if (!CellInk(px, w, h, gx, gy, step, useAlpha)) continue;
                        // 格子中心 → 归一化 → 目标框（图像顶行 → cm +y 向上）。
                        float u = ((gx + 0.5f) * step) / w;
                        float v = ((gy + 0.5f) * step) / h;
                        if (u > 1f) u = 1f;
                        if (v > 1f) v = 1f;
                        float cmX = cx + (u - 0.5f) * boxW;
                        float cmY = cy + (0.5f - v) * boxH;
                        points.Add(new Vector2(
                            Mathf.Clamp(cmX, 0f, region.sizeCm.x),
                            Mathf.Clamp(cmY, 0f, region.sizeCm.y)));
                    }
                }
                if (points.Count == 0) return result; // 整图无墨
                int bytes = points.Count * BytesPerStroke;
                if (points.Count <= maxStrokes && bytes <= maxBytes)
                {
                    float cellW = boxW / gw;
                    float cellH = boxH / gh;
                    int radius = Mathf.RoundToInt(Mathf.Min(cellW, cellH) * 0.5f);
                    if (radius < 3) radius = 3;
                    if (radius > 45) radius = 45;
                    int size = 1000 + radius;
                    for (int i = 0; i < points.Count; i++)
                    {
                        var stroke = LookStroke.Line(LookTool.Pen, size, cls, side, colour, points, i, 1, 0);
                        if (stroke != null) result.Add(stroke);
                    }
                    return result;
                }
            }
            return result; // 步进到 64 仍超预算 → 空（调用方报空间不足）
        }

        private static bool CellInk(Color32[] px, int w, int h, int gx, int gy, int step, bool useAlpha)
        {
            int x0 = gx * step;
            int y0 = gy * step;
            int x1 = Mathf.Min(x0 + step, w);
            int y1 = Mathf.Min(y0 + step, h);
            int ink = 0;
            int total = 0;
            for (int y = y0; y < y1; y++)
            {
                int row = y * w;
                for (int x = x0; x < x1; x++)
                {
                    var p = px[row + x];
                    total++;
                    if (useAlpha ? p.a >= 128 : (p.r + p.g + p.b) < 456) ink++;
                }
            }
            return total > 0 && ink * 2 >= total;
        }
    }
}
