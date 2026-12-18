using System.Collections.Generic;
using TMPro;
using UnityEngine;

namespace MaydayHostControl
{
    /// <summary>
    /// 文字 → Texture2D：CPU 光栅化 TMP 网格（不再建相机 / RenderTexture / layer）。
    /// ForceMeshUpdate 同帧取回每个可见字符的四顶点与图集 UV，重心坐标 + 2x2 超采样
    /// 填进 Color32[]，同步返回 —— 旧路径「下一帧读回」的时序 / layer / 字形问题一并消失。
    /// 字体顺序沿用官方 UIFonts.Body → TMP_Settings.defaultFontAsset，CJK 靠全局 fallback 链；
    /// 逐字在「主字体 → fallback 链」里挑实际承载字形的图集（与 TMP 自己的选字一致）。
    /// </summary>
    internal static class GraffitiText
    {
        /// 一份字体图集的 CPU 像素（一次渲染内缓存，动态字形增长不会读到旧数据）。
        private sealed class Atlas
        {
            internal Color32[] Pixels;
            internal int W;
            internal int H;
            internal bool Sdf;
        }

        /// 同步渲染；返回 null 表示失败（调用方给 Loc.T("Could not render text")）。
        internal static Texture2D Render(string text, int pxW, int pxH)
        {
            if (string.IsNullOrEmpty(text) || pxW < 8 || pxH < 8) return null;
            GameObject go = null;
            try
            {
                go = new GameObject("HostControlGraffitiText");
                go.layer = 31;                       // 没有相机引用它；下面同帧 SetActive(false) 后销毁，绝不进渲染
                var tmp = go.AddComponent<TextMeshPro>();
                TMP_FontAsset font = null;
                try { font = Mayday.UI.UIFonts.Body; } catch (System.Exception) { }
                if (font == null)
                {
                    try { font = TMP_Settings.defaultFontAsset; } catch (System.Exception) { }
                }
                if (font == null) return null;
                tmp.font = font;
                tmp.text = text;
                tmp.color = Color.white;
                tmp.alignment = TextAlignmentOptions.Center;
                tmp.enableWordWrapping = true;
                tmp.enableAutoSizing = true;
                tmp.fontSizeMin = 8f;
                tmp.fontSizeMax = Mathf.Min(pxH * 0.5f, 160f);
                tmp.fontSize = tmp.fontSizeMax;
                tmp.rectTransform.sizeDelta = new Vector2(pxW, pxH);
                tmp.ForceMeshUpdate(true);            // 忽略 active 状态，强制重排
                var info = tmp.textInfo;
                if (info == null || info.characterCount == 0) return null;

                // 顶点坐标系自判：TMP 可能是「矩形中心为原点」（居中对齐时 min<0）
                // 或「左下角为原点」（全部 ≥0）。先扫可见顶点包围盒再定偏移。
                float minX = 1e9f;
                float minY = 1e9f;
                bool anyVisible = false;
                for (int i = 0; i < info.characterCount; i++)
                {
                    var c = info.characterInfo[i];
                    if (!c.isVisible) continue;
                    anyVisible = true;
                    float blx = c.vertex_BL.position.x, bly = c.vertex_BL.position.y;
                    float tlx = c.vertex_TL.position.x, tly = c.vertex_TL.position.y;
                    float trx = c.vertex_TR.position.x, try_ = c.vertex_TR.position.y;
                    float brx = c.vertex_BR.position.x, bry = c.vertex_BR.position.y;
                    float loX = Mathf.Min(Mathf.Min(blx, tlx), Mathf.Min(trx, brx));
                    float loY = Mathf.Min(Mathf.Min(bly, tly), Mathf.Min(try_, bry));
                    if (loX < minX) minX = loX;
                    if (loY < minY) minY = loY;
                }
                if (!anyVisible) return null;
                float offX = minX < -0.5f ? pxW * 0.5f : 0f;
                float offY = minY < -0.5f ? pxH * 0.5f : 0f;

                // 主字体 + 两级 fallback 链；图集按字体去重只读一次。
                var chain = new List<TMP_FontAsset>();
                AddFontChain(chain, font);
                var atlases = new Dictionary<TMP_FontAsset, Atlas>();

                var px = new Color32[pxW * pxH];
                int filled = 0;
                for (int i = 0; i < info.characterCount; i++)
                {
                    var c = info.characterInfo[i];
                    if (!c.isVisible) continue;
                    var atlas = ResolveAtlas(chain, atlases, c.character);
                    if (atlas == null) continue;      // 整条链都没有该字形（TMP 也只会画 .notdef）
                    if (FillQuad(px, pxW, pxH, c, offX, offY, atlas)) filled++;
                }
                if (filled == 0) return null;

                var tex = new Texture2D(pxW, pxH, TextureFormat.RGBA32, false);
                tex.SetPixels32(px);
                tex.Apply(false, false);
                return tex;
            }
            catch (System.Exception)
            {
                return null;
            }
            finally
            {
                if (go != null)
                {
                    go.SetActive(false);              // 本帧内先熄灭再销毁，绝无一帧闪现
                    UnityEngine.Object.Destroy(go);
                }
            }
        }

        // ---------- 字体链与图集 ----------

        private static void AddFontChain(List<TMP_FontAsset> chain, TMP_FontAsset font)
        {
            if (font == null || chain.Contains(font)) return;
            chain.Add(font);
            try
            {
                var own = font.fallbackFontAssetTable;
                if (own != null)
                {
                    for (int i = 0; i < own.Count; i++) AddFontChain(chain, own[i]);
                }
            }
            catch (System.Exception) { }
            try
            {
                var global = TMP_Settings.fallbackFontAssets;
                if (global != null)
                {
                    for (int i = 0; i < global.Count; i++) AddFontChain(chain, global[i]);
                }
            }
            catch (System.Exception) { }
        }

        private static Atlas ResolveAtlas(List<TMP_FontAsset> chain, Dictionary<TMP_FontAsset, Atlas> cache, char c)
        {
            for (int i = 0; i < chain.Count; i++)
            {
                var f = chain[i];
                if (f == null) continue;
                bool has;
                try { has = f.HasCharacter(c); } catch (System.Exception) { has = false; }
                if (!has) continue;
                Atlas atlas;
                if (!cache.TryGetValue(f, out atlas))
                {
                    atlas = LoadAtlas(f);
                    cache[f] = atlas;
                }
                if (atlas != null && atlas.Pixels != null) return atlas;
            }
            return null;
        }

        private static Atlas LoadAtlas(TMP_FontAsset font)
        {
            var atlas = new Atlas();
            try
            {
                var mat = font.material;
                atlas.Sdf = mat != null && mat.shader != null &&
                            mat.shader.name.IndexOf("Distance Field") >= 0;
            }
            catch (System.Exception) { }
            Texture2D tex = null;
            try { tex = font.material.mainTexture as Texture2D; } catch (System.Exception) { }
            if (tex == null || tex.width < 1 || tex.height < 1) return null;
            try
            {
                // 字图集一般可读；动态字体在 ForceMeshUpdate 时已把字形烤进去。
                atlas.Pixels = tex.GetPixels32();
                atlas.W = tex.width;
                atlas.H = tex.height;
                return atlas;
            }
            catch (System.Exception) { }
            // 图集不可读（导入型图集关了 Read/Write）→ GPU 拷一份可读副本（一次性，不是文字渲染路径）。
            RenderTexture rt = null;
            var prev = RenderTexture.active;
            try
            {
                rt = RenderTexture.GetTemporary(tex.width, tex.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
                Graphics.Blit(tex, rt);
                RenderTexture.active = rt;
                var copy = new Texture2D(tex.width, tex.height, TextureFormat.RGBA32, false);
                copy.ReadPixels(new Rect(0f, 0f, tex.width, tex.height), 0, 0, false);
                copy.Apply(false, false);
                atlas.Pixels = copy.GetPixels32();
                atlas.W = copy.width;
                atlas.H = copy.height;
                UnityEngine.Object.Destroy(copy);
                return atlas;
            }
            catch (System.Exception)
            {
                atlas.Pixels = null;
                return null;
            }
            finally
            {
                RenderTexture.active = prev;
                if (rt != null) RenderTexture.ReleaseTemporary(rt);
            }
        }

        // ---------- 光栅化 ----------

        private static bool FillQuad(Color32[] px, int pxW, int pxH, TMP_CharacterInfo c, float offX, float offY, Atlas atlas)
        {
            float ax = c.vertex_BL.position.x + offX, ay = c.vertex_BL.position.y + offY;
            float bx = c.vertex_TL.position.x + offX, by = c.vertex_TL.position.y + offY;
            float cx = c.vertex_TR.position.x + offX, cy = c.vertex_TR.position.y + offY;
            float dx = c.vertex_BR.position.x + offX, dy = c.vertex_BR.position.y + offY;
            float uax = c.vertex_BL.uv.x, uay = c.vertex_BL.uv.y;
            float ubx = c.vertex_TL.uv.x, uby = c.vertex_TL.uv.y;
            float ucx = c.vertex_TR.uv.x, ucy = c.vertex_TR.uv.y;
            float udx = c.vertex_BR.uv.x, udy = c.vertex_BR.uv.y;

            float loX = Mathf.Min(Mathf.Min(ax, bx), Mathf.Min(cx, dx));
            float hiX = Mathf.Max(Mathf.Max(ax, bx), Mathf.Max(cx, dx));
            float loY = Mathf.Min(Mathf.Min(ay, by), Mathf.Min(cy, dy));
            float hiY = Mathf.Max(Mathf.Max(ay, by), Mathf.Max(cy, dy));
            int ix0 = Mathf.Max(0, Mathf.FloorToInt(loX));
            int ix1 = Mathf.Min(pxW - 1, Mathf.CeilToInt(hiX));
            int iy0 = Mathf.Max(0, Mathf.FloorToInt(loY));
            int iy1 = Mathf.Min(pxH - 1, Mathf.CeilToInt(hiY));
            if (ix0 > ix1 || iy0 > iy1) return false;

            bool any = false;
            for (int iy = iy0; iy <= iy1; iy++)
            {
                for (int ix = ix0; ix <= ix1; ix++)
                {
                    float cov = 0f;
                    for (int s = 0; s < 4; s++)     // 2x2 超采样抗锯齿
                    {
                        float sx = ix + (((s & 1) == 0) ? 0.25f : 0.75f);
                        float sy = iy + (((s & 2) == 0) ? 0.25f : 0.75f);
                        float wA, wB, wC;
                        if (Bary(sx, sy, ax, ay, bx, by, cx, cy, out wA, out wB, out wC))
                        {
                            cov += Sample(atlas, uax * wA + ubx * wB + ucx * wC, uay * wA + uby * wB + ucy * wC);
                        }
                        else if (Bary(sx, sy, ax, ay, cx, cy, dx, dy, out wA, out wB, out wC))
                        {
                            cov += Sample(atlas, uax * wA + ucx * wB + udx * wC, uay * wA + ucy * wB + udy * wC);
                        }
                    }
                    cov *= 0.25f;
                    if (cov <= 0f) continue;
                    int a = Mathf.Clamp(Mathf.RoundToInt(cov * 255f), 0, 255);
                    int idx = iy * pxW + ix;
                    if (px[idx].a >= a) continue;
                    px[idx] = new Color32(255, 255, 255, (byte)a);
                    any = true;
                }
            }
            return any;
        }

        /// 重心坐标：返回 true 表示点在三角形内，wA/wB/wC 是三个顶点的权重。
        private static bool Bary(float px, float py,
            float ax, float ay, float bx, float by, float cx, float cy,
            out float wA, out float wB, out float wC)
        {
            float v0x = bx - ax, v0y = by - ay;
            float v1x = cx - ax, v1y = cy - ay;
            float v2x = px - ax, v2y = py - ay;
            float den = v0x * v1y - v1x * v0y;
            if (den > -1e-9f && den < 1e-9f) { wA = 0f; wB = 0f; wC = 0f; return false; }
            float inv = 1f / den;
            float i1 = (v2x * v1y - v1x * v2y) * inv;
            float i2 = (v0x * v2y - v2x * v0y) * inv;
            wA = 1f - i1 - i2;
            wB = i1;
            wC = i2;
            return wA >= -0.0005f && wB >= -0.0005f && wC >= -0.0005f;
        }

        /// 采样图集 alpha → 覆盖率。SDF 字体 0.5 是字形边缘，做窄带线性过渡；
        /// 位图字体 alpha 即覆盖率。
        private static float Sample(Atlas atlas, float u, float v)
        {
            if (atlas.Pixels == null || atlas.W < 1 || atlas.H < 1) return 0f;
            int ax = (int)(u * atlas.W);
            int ay = (int)(v * atlas.H);
            if (ax < 0) ax = 0; else if (ax >= atlas.W) ax = atlas.W - 1;
            if (ay < 0) ay = 0; else if (ay >= atlas.H) ay = atlas.H - 1;
            float a = atlas.Pixels[ay * atlas.W + ax].a / 255f;
            if (!atlas.Sdf) return a;
            float t = (a - 0.45f) * 10f;
            if (t <= 0f) return 0f;
            if (t >= 1f) return 1f;
            return t;
        }
    }
}
