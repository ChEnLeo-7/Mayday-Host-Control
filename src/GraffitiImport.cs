using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Mayday;
using Mayday.Systems;
using Mirror;
using TMPro;
using UnityEngine;

namespace MaydayHostControl
{
    /// <summary>
    /// 涂鸦导入管线 + 面板动作入口：文件夹 / 剪贴板 / 选文件 / 文字 → 解码 → 栅格化 → 节流发射。
    /// 文字走 GraffitiText 的 CPU 同步光栅化（同一帧出纹理，不再有下一帧读回 / RenderTexture / layer）。
    /// 剪贴板与选文件走 PowerShell 子进程写结果文件，Tick 轮询（绝不主线程等待）。
    /// 发射节流：每帧最多 100 条 / 32KB。走 ServerStroke 的后半段（直接 Append + 反射 RpcStroke 广播），
    /// 不经过其 20 条·8192B/秒 限速闸（该闸只约束客户端提交路径），总量由预留预算控制。
    /// 每次成功批次在会话内留一条记录（GraffitiSlot：id 组 + 缩略图），供面板逐条删除。
    /// </summary>
    internal static class GraffitiImport
    {
        internal const int CharLimit = 40;
        private const int TextPxW = 640;
        private const int TextPxH = 256;
        // 给玩家留的涂鸦预算：300 条 / 8KB。
        private const int ReserveStrokes = 300;
        private const int ReserveBytes = 8192;
        private const int MaxImageBytes = 4194304;
        // 会话内记录上限：超出丢最旧（连同缩略图一起销毁）。
        private const int MaxSlots = 24;

        /// 文字输入草稿（面板每次切页都会重建控件，草稿必须存这里）。
        internal static string PendingText = string.Empty;
        /// 状态行（面板注入时赋值，InGameGui.ResetOverviewReferences 时置空）。
        internal static TMP_Text StatusText;
        internal static string StatusMessage = "";

        /// 会话内记录（面板格子）：id 组 + 来源 + 名称 + 缩略图。
        internal static readonly List<GraffitiSlot> Slots = new List<GraffitiSlot>();
        /// 记录变化回调（面板注入一次；回调内部必须容忍面板已销毁）。
        internal static Action SlotsChanged;
        /// 记录版本号（每次增删 +1，面板据此决定是否重建格子）。
        internal static int SlotsVersion;

        internal static string FolderPath
        {
            get
            {
                try { return Path.Combine(BepInEx.Paths.GameRootPath, "Mods", "Graffiti"); }
                catch (System.Exception) { return "Mods/Graffiti"; }
            }
        }

        private static readonly Queue<byte[]> Pending = new Queue<byte[]>();
        private static int _total;
        private static int _done;
        private static bool _noSticker;
        private static bool _stop;
        private static LookStrokeStream _batchStream;

        // 本批次的记录素材：id 在发射循环里逐条收，缩略图在 StartFromTexture（源纹理还活着）时抓好。
        private static readonly List<ushort> _recIds = new List<ushort>();
        private static Texture2D _pendingThumb;
        private static GraffitiSource _pendingSource;
        private static string _pendingName;

        // 剪贴板 / 选文件子进程（PowerShell 写结果文件，Tick 轮询）。
        private static Process _clipProc;
        private static string _clipPs;
        private static string _clipOut;
        private static float _clipDeadline;
        private static string _clipPendingPath;
        private static Process _pickProc;
        private static string _pickPs;
        private static string _pickOut;
        private static float _pickDeadline;
        private static string _pickPendingPath;

        private static bool Busy { get { return _total > 0 || Pending.Count > 0; } }

        // ---------- 入口动作 ----------

        /// 导入图片：取 Mods/Graffiti 文件夹里最新写入的 png/jpg/jpeg。
        internal static string ApplyFromFolder()
        {
            if (!NetworkServer.activeHost) return Loc.T("Host only");
            if (Busy) return StatusMessage;
            try
            {
                Directory.CreateDirectory(FolderPath);
                if (!Directory.Exists(FolderPath)) return Loc.T("No image found in the graffiti folder");
                string chosen = null;
                DateTime newest = DateTime.MinValue;
                foreach (var file in Directory.GetFiles(FolderPath))
                {
                    var ext = Path.GetExtension(file);
                    if (!string.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase)) continue;
                    var write = File.GetLastWriteTimeUtc(file);
                    if (write >= newest) { newest = write; chosen = file; }
                }
                if (chosen == null) return Loc.T("No image found in the graffiti folder");
                return ApplyBytes(File.ReadAllBytes(chosen), GraffitiSource.Folder, Path.GetFileNameWithoutExtension(chosen));
            }
            catch (System.Exception e)
            {
                return Loc.T("Action failed: {0}", e.Message);
            }
        }

        /// 文字涂鸦：同步光栅化 → 同帧栅格化发射（发射本身仍在 Tick 里节流推进）。
        internal static string ApplyText()
        {
            if (!NetworkServer.activeHost) return Loc.T("Host only");
            if (Busy) return StatusMessage;
            var text = (PendingText ?? string.Empty).Trim();
            if (text.Length == 0) return Loc.T("Text is empty");
            if (text.Length > CharLimit) return Loc.T("Text too long");
            if (!GraffitiSession.EnsureAuthor()) return Loc.T("Host only");
            try
            {
                // 空间预检：先按剩余预算给出明确失败（渲染同步，先检省一次光栅化）。
                var srv = PlaneLookStore.Drawing;
                if (LookStroke.MaxStrokes - srv.Count - ReserveStrokes < 8 ||
                    LookStroke.MaxStreamBytes - srv.Bytes - ReserveBytes < 256)
                {
                    return Loc.T("Not enough space for graffiti ({0} left)",
                        Math.Max(0, LookStroke.MaxStrokes - srv.Count - ReserveStrokes));
                }
                var tex = GraffitiText.Render(text, TextPxW, TextPxH);
                if (tex == null) return Loc.T("Could not render text");
                try { return StartFromTexture(tex, true, GraffitiSource.Text, text); }
                finally { UnityEngine.Object.Destroy(tex); }
            }
            catch (System.Exception)
            {
                return Loc.T("Could not render text");
            }
        }

        /// 剪贴板导入：子进程取剪贴板位图存 PNG，Tick 轮询结果（不阻塞主线程）。
        internal static string StartClipboardImport()
        {
            if (!NetworkServer.activeHost) return Loc.T("Host only");
            if (_clipProc != null || _pickProc != null) return StatusMessage;
            string ps = null, outFile = null;
            try
            {
                if (!MakeJob("clip", out ps, out outFile)) return Loc.T("Action failed: {0}", "clipboard");
                File.WriteAllText(ps, ClipScript, new UTF8Encoding(false));
                var p = LaunchJob(ps, "-NoProfile -STA -WindowStyle Hidden -ExecutionPolicy Bypass -File \"" +
                    ps + "\" -Out \"" + outFile + "\"");
                if (p == null) { CleanupJob(ps, outFile); return Loc.T("Action failed: {0}", "clipboard"); }
                _clipProc = p;
                _clipPs = ps;
                _clipOut = outFile;
                _clipDeadline = Time.realtimeSinceStartup + 10f;
                var msg = Loc.T("Reading clipboard...");
                SetStatus(msg);
                return msg;
            }
            catch (System.Exception e)
            {
                CleanupJob(ps, outFile);
                return Loc.T("Action failed: {0}", e.Message);
            }
        }

        /// 选文件：子进程弹 OpenFileDialog（结果 = 所选路径），Tick 轮询（对话框可挂 5 分钟，绝不等待）。
        internal static string StartFilePick()
        {
            if (!NetworkServer.activeHost) return Loc.T("Host only");
            if (_clipProc != null || _pickProc != null) return StatusMessage;
            string ps = null, outFile = null;
            try
            {
                if (!MakeJob("pick", out ps, out outFile)) return Loc.T("Action failed: {0}", "file dialog");
                File.WriteAllText(ps, PickScript, new UTF8Encoding(false));
                var dir = FindImageFolder();
                var dirArg = dir.Length > 0 ? " -Dir \"" + dir + "\"" : "";
                var p = LaunchJob(ps, "-NoProfile -STA -WindowStyle Hidden -ExecutionPolicy Bypass -File \"" +
                    ps + "\" -Out \"" + outFile + "\"" + dirArg);
                if (p == null) { CleanupJob(ps, outFile); return Loc.T("Action failed: {0}", "file dialog"); }
                _pickProc = p;
                _pickPs = ps;
                _pickOut = outFile;
                _pickDeadline = Time.realtimeSinceStartup + 300f;
                var msg = Loc.T("Selecting image file...");
                SetStatus(msg);
                return msg;
            }
            catch (System.Exception e)
            {
                CleanupJob(ps, outFile);
                return Loc.T("Action failed: {0}", e.Message);
            }
        }

        /// 清除涂鸦：摘掉全部注入笔画、放回被替换贴纸、清掉全部会话内记录。
        internal static string ClearGraffiti()
        {
            if (!NetworkServer.activeHost) return Loc.T("Host only");
            Pending.Clear();
            _total = 0;
            _done = 0;
            _stop = false;
            _batchStream = null;
            _recIds.Clear();
            DestroyPendingThumb();
            GraffitiSession.Clear();
            ClearSlots();
            var msg = Loc.T("Graffiti cleared");
            SetStatus(msg);
            return msg;
        }

        /// 单条删除：按 id 从流里摘（内部含撞号校验与删光后贴纸回放），记录同步收敛。
        internal static string RemoveSlot(GraffitiSlot slot)
        {
            if (slot == null) return StatusMessage;
            if (!NetworkServer.activeHost) return Loc.T("Host only");
            GraffitiSession.RemoveIds(slot.Ids);
            if (Slots.Remove(slot))
            {
                SlotsVersion++;
                if (slot.Thumb != null) UnityEngine.Object.Destroy(slot.Thumb);
                NotifySlotsChanged();
            }
            var msg = Loc.T("Sticker removed");
            SetStatus(msg);
            return msg;
        }

        // ---------- 栅格化与发射 ----------

        private static string StartFromTexture(Texture2D tex, bool isText, GraffitiSource source, string name)
        {
            if (!GraffitiSession.EnsureAuthor()) return Loc.T("Host only");
            var srv = PlaneLookStore.Drawing;
            int availStrokes = LookStroke.MaxStrokes - srv.Count - ReserveStrokes;
            int availBytes = LookStroke.MaxStreamBytes - srv.Bytes - ReserveBytes;
            if (availStrokes < 8 || availBytes < 128)
                return Loc.T("Not enough space for graffiti ({0} left)", Math.Max(0, availStrokes));

            bool foundSticker = GraffitiSession.PrepareAnchor();
            List<byte[]> strokes;
            try
            {
                strokes = GraffitiRaster.Build(tex, GraffitiSession.AnchorCm, GraffitiSession.AnchorCls,
                    GraffitiSession.AnchorSide, new Color32(255, 255, 255, 255), availStrokes, availBytes);
            }
            catch (System.Exception)
            {
                strokes = new List<byte[]>();
            }
            if (strokes.Count == 0)
            {
                GraffitiSession.AbandonPending();
                return isText ? Loc.T("Could not render text") : Loc.T("Image is blank");
            }

            // 构建成功 → 此刻才摘贴纸、进队列（失败路径不破坏原状）。
            GraffitiSession.CommitStickerRemoval();
            // 会话内记录素材：此刻源纹理还活着（调用方返回后才销毁），先抓好缩略图。
            DestroyPendingThumb();
            _pendingThumb = MakeThumb(tex);
            _pendingSource = source;
            _pendingName = name;
            _recIds.Clear();
            Pending.Clear();
            for (int i = 0; i < strokes.Count; i++) Pending.Enqueue(strokes[i]);
            _total = strokes.Count;
            _done = 0;
            _stop = false;
            _noSticker = !foundSticker;
            _batchStream = srv;
            SetStatus(Loc.T("Importing graffiti: {0}/{1}", 0, _total));
            return StatusMessage;
        }

        /// 每帧推进：子进程轮询 → 待贴结果落地 → 记录自愈 → 节流发射 → 完成播报。关面板也继续跑。
        internal static void Tick()
        {
            try
            {
                TickClipboardProcess();
                TickFilePickProcess();
                DrainPending();
                ValidateSlots();
                if (_total > 0)
                {
                    int frames = 0;
                    int bytes = 0;
                    while (Pending.Count > 0 && frames < 100 && bytes < 32768)
                    {
                        var next = Pending.Peek();
                        if (!ReferenceEquals(PlaneLookStore.Drawing, _batchStream)) { _stop = true; break; }
                        if (!GraffitiSession.Emit(next)) { _stop = true; break; }
                        Pending.Dequeue();
                        // Emit 已就地 SetId → 直接收 id，与 InjectedIds 同一条字节。
                        _recIds.Add(LookStroke.Id(next));
                        _done++;
                        bytes += next.Length;
                        frames++;
                    }
                    if (Pending.Count == 0 || _stop)
                    {
                        int emitted = _done;
                        GraffitiSession.FlushResend();
                        _total = 0;
                        _done = 0;
                        _stop = false;
                        _batchStream = null;
                        if (emitted == 0)
                        {
                            Fail(Loc.T("Not enough space for graffiti ({0} left)", 0));
                        }
                        else
                        {
                            var msg = Loc.T("Graffiti applied: {0} strokes", emitted);
                            if (_noSticker) msg = msg + " · " + Loc.T("No sticker to replace");
                            SetStatus(msg);
                            AddSlot();
                        }
                    }
                    else
                    {
                        SetStatus(Loc.T("Importing graffiti: {0}/{1}", _done, _total));
                    }
                }
            }
            catch (System.Exception)
            {
                Fail(Loc.T("Action failed: {0}", "graffiti"));
                Pending.Clear();
                _total = 0;
                _done = 0;
                _batchStream = null;
            }
        }

        // ---------- 剪贴板 / 选文件子进程轮询 ----------

        // 老版 System.dll 的 Process 没有 Kill()/Id —— 只能拿句柄走 Win32 结束。
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(System.IntPtr hProcess, uint uExitCode);

        private static void KillProcess(Process p)
        {
            if (p == null || p.HasExited) return;
            TerminateProcess(p.Handle, 1);
        }

        private static void TickClipboardProcess()
        {
            var p = _clipProc;
            if (p == null) return;
            bool timedOut = false;
            bool exited;
            try { exited = p.HasExited; } catch (System.Exception) { exited = true; }
            if (!exited && Time.realtimeSinceStartup >= _clipDeadline)
            {
                try { KillProcess(p); } catch (System.Exception) { }
                exited = true;
                timedOut = true;
            }
            if (!exited) return;
            _clipProc = null;
            var ps = _clipPs;
            var outFile = _clipOut;
            _clipPs = null;
            _clipOut = null;
            try { p.Dispose(); } catch (System.Exception) { }
            if (timedOut) { CleanupJob(ps, outFile); SetStatus(Loc.T("Action failed: {0}", "clipboard")); return; }
            // 退出后再读结果文件（脚本写文件在退出之前完成，避免读到半截）。
            string content = null;
            try
            {
                if (outFile != null && File.Exists(outFile)) content = File.ReadAllText(outFile, Encoding.UTF8);
            }
            catch (System.Exception) { content = null; }
            CleanupJob(ps, outFile);
            if (content == null || content.Trim().Length == 0)
            {
                // 无结果文件 = 剪贴板里没有图（或取图异常）。
                SetStatus(Loc.T("No image in clipboard"));
                return;
            }
            _clipPendingPath = content.Trim();
        }

        private static void TickFilePickProcess()
        {
            var p = _pickProc;
            if (p == null) return;
            bool timedOut = false;
            bool exited;
            try { exited = p.HasExited; } catch (System.Exception) { exited = true; }
            if (!exited && Time.realtimeSinceStartup >= _pickDeadline)
            {
                try { KillProcess(p); } catch (System.Exception) { }
                exited = true;
                timedOut = true;
            }
            if (!exited) return;
            _pickProc = null;
            var ps = _pickPs;
            var outFile = _pickOut;
            _pickPs = null;
            _pickOut = null;
            try { p.Dispose(); } catch (System.Exception) { }
            if (timedOut) { CleanupJob(ps, outFile); SetStatus(Loc.T("Action failed: {0}", "file dialog")); return; }
            string content = null;
            try
            {
                if (outFile != null && File.Exists(outFile)) content = File.ReadAllText(outFile, Encoding.UTF8);
            }
            catch (System.Exception) { content = null; }
            CleanupJob(ps, outFile);
            if (content == null || content.Trim().Length == 0)
            {
                // 无结果文件 = 对话框被取消。
                SetStatus(Loc.T("Cancelled"));
                return;
            }
            var path = content.Trim();
            RememberImageFolder(Path.GetDirectoryName(path));
            _pickPendingPath = path;
        }

        /// 结果落地：渲染批次进行中就等它完成（StartFromTexture 不能打断进行中的批次），一次只贴一个。
        private static void DrainPending()
        {
            if (Busy) return;
            if (_clipPendingPath != null)
            {
                var path = _clipPendingPath;
                _clipPendingPath = null;
                SetStatus(ApplyImagePath(path, GraffitiSource.Clip, Loc.T("Clipboard")));
                return;
            }
            if (_pickPendingPath != null)
            {
                var path = _pickPendingPath;
                _pickPendingPath = null;
                SetStatus(ApplyImagePath(path, GraffitiSource.File, Path.GetFileNameWithoutExtension(path)));
            }
        }

        // ---------- 会话内记录（面板格子） ----------

        /// 批次完成 → 入册一条记录（id 组 + 缩略图），超上限丢最旧。
        private static void AddSlot()
        {
            if (_recIds.Count == 0) { DestroyPendingThumb(); return; }
            var slot = new GraffitiSlot
            {
                Ids = _recIds.ToArray(),
                Source = _pendingSource,
                Name = _pendingName,
                Thumb = _pendingThumb,
                At = Time.realtimeSinceStartup
            };
            _pendingThumb = null; // 所有权移交格子
            _recIds.Clear();
            while (Slots.Count >= MaxSlots)
            {
                var old = Slots[0];
                Slots.RemoveAt(0);
                if (old.Thumb != null) UnityEngine.Object.Destroy(old.Thumb);
            }
            Slots.Add(slot);
            SlotsVersion++;
            NotifySlotsChanged();
        }

        /// 自愈校验（覆盖换档 / PlaneLookStore.Load → GraffitiSession.Drop / 别人 clearMine·clearAll）：
        /// 首个 id 已不在流里 → 整条记录作废并销毁缩略图。约每 32 帧查一次。
        private static void ValidateSlots()
        {
            if (Slots.Count == 0) return;
            if ((Time.frameCount & 31) != 0) return;
            var srv = PlaneLookStore.Drawing;
            if (srv == null) return;
            bool changed = false;
            for (int i = Slots.Count - 1; i >= 0; i--)
            {
                var slot = Slots[i];
                if (slot.Ids == null || slot.Ids.Length == 0 || srv.IndexOfId(slot.Ids[0]) < 0)
                {
                    if (slot.Thumb != null) UnityEngine.Object.Destroy(slot.Thumb);
                    Slots.RemoveAt(i);
                    changed = true;
                }
            }
            if (changed) { SlotsVersion++; NotifySlotsChanged(); }
        }

        private static void ClearSlots()
        {
            for (int i = 0; i < Slots.Count; i++)
            {
                var thumb = Slots[i].Thumb;
                if (thumb != null) UnityEngine.Object.Destroy(thumb);
            }
            Slots.Clear();
            SlotsVersion++;
            NotifySlotsChanged();
        }

        private static void NotifySlotsChanged()
        {
            var cb = SlotsChanged;
            if (cb != null)
            {
                try { cb(); } catch (System.Exception) { }
            }
        }

        /// 会话内记录用的缩略图（58x58，面板格子直接贴）。源纹理必须还活着。
        private static Texture2D MakeThumb(Texture2D src)
        {
            try
            {
                if (src == null) return null; // Unity 假 null：Destroy 之后 == null 为 true
                const int t = 58;
                var rt = RenderTexture.GetTemporary(t, t, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
                var prev = RenderTexture.active;
                try
                {
                    Graphics.Blit(src, rt);
                    RenderTexture.active = rt;
                    var thumb = new Texture2D(t, t, TextureFormat.RGBA32, false);
                    thumb.ReadPixels(new Rect(0f, 0f, t, t), 0, 0, false);
                    thumb.Apply(false, false);
                    return thumb;
                }
                finally
                {
                    RenderTexture.active = prev;
                    RenderTexture.ReleaseTemporary(rt);
                }
            }
            catch (System.Exception)
            {
                return null;
            }
        }

        private static void DestroyPendingThumb()
        {
            if (_pendingThumb != null)
            {
                UnityEngine.Object.Destroy(_pendingThumb);
                _pendingThumb = null;
            }
        }

        // ---------- 状态与失败 ----------

        private static void Fail(string message)
        {
            Pending.Clear();
            _total = 0;
            _done = 0;
            _stop = false;
            _batchStream = null;
            _recIds.Clear();
            DestroyPendingThumb();
            GraffitiSession.FlushResend();
            SetStatus(message);
        }

        internal static void SetStatus(string message)
        {
            StatusMessage = message;
            if (StatusText != null) StatusText.text = message;
        }

        // ---------- 解码与工具 ----------

        /// 解码一张已读入内存的图 → 统一缩到最长边 ≤512 → 贴回（文件夹 / 剪贴板 / 选文件共用一条路径）。
        private static string ApplyBytes(byte[] bytes, GraffitiSource source, string name)
        {
            if (bytes.Length > MaxImageBytes) return Loc.T("Image is too large");
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (!ImageConversion.LoadImage(tex, bytes, false))
            {
                UnityEngine.Object.Destroy(tex);
                return Loc.T("Unsupported image format; use PNG or JPG");
            }
            var fitted = Fit(tex, 512);
            if (fitted == null) return Loc.T("Unsupported image format; use PNG or JPG");
            try { return StartFromTexture(fitted, false, source, name); }
            finally { UnityEngine.Object.Destroy(fitted); }
        }

        private static string ApplyImagePath(string path, GraffitiSource source, string name)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                    return Loc.T("Action failed: {0}", "image file");
                return ApplyBytes(File.ReadAllBytes(path), source, name);
            }
            catch (System.Exception e)
            {
                return Loc.T("Action failed: {0}", e.Message);
            }
        }

        /// 解码后统一缩到最长边 ≤512（栅格化只需要这个分辨率）。
        private static Texture2D Fit(Texture2D src, int maxDim)
        {
            if (src == null) return null;
            int w = src.width;
            int h = src.height;
            if (w < 1 || h < 1) { UnityEngine.Object.Destroy(src); return null; }
            if (w <= maxDim && h <= maxDim) return src;
            float scale = maxDim / (float)Math.Max(w, h);
            int tw = Math.Max(1, Mathf.RoundToInt(w * scale));
            int th = Math.Max(1, Mathf.RoundToInt(h * scale));
            var rt = RenderTexture.GetTemporary(tw, th, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
            var prev = RenderTexture.active;
            Texture2D result = null;
            try
            {
                Graphics.Blit(src, rt);
                RenderTexture.active = rt;
                result = new Texture2D(tw, th, TextureFormat.RGBA32, false);
                result.ReadPixels(new Rect(0f, 0f, tw, th), 0, 0, false);
                result.Apply(false, false);
            }
            catch (System.Exception)
            {
                if (result != null) { UnityEngine.Object.Destroy(result); result = null; }
            }
            finally
            {
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);
                UnityEngine.Object.Destroy(src);
            }
            return result;
        }

        // ---------- 子进程作业（PowerShell 脚本 + 结果文件，全部纯 ASCII 临时路径） ----------

        private const string ClipScript =
            "param($Out)\r\n" +
            "Add-Type -AssemblyName System.Windows.Forms\r\n" +
            "Add-Type -AssemblyName System.Drawing\r\n" +
            "$img = [System.Windows.Forms.Clipboard]::GetImage()\r\n" +
            "if ($img -ne $null) { $img.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png) }\r\n";

        private const string PickScript =
            "param($Out, $Dir)\r\n" +
            "Add-Type -AssemblyName System.Windows.Forms\r\n" +
            "$d = New-Object System.Windows.Forms.OpenFileDialog\r\n" +
            "if ($Dir -and $Dir.Length -gt 0) { $d.InitialDirectory = $Dir }\r\n" +
            "$d.Filter = 'Images|*.png;*.jpg;*.jpeg|All files|*.*'\r\n" +
            "$d.TopMost = $true\r\n" +
            "if ($d.ShowDialog() -eq 'OK') { [System.IO.File]::WriteAllText($Out, $d.FileName, (New-Object System.Text.UTF8Encoding($false))) }\r\n";

        private static bool MakeJob(string tag, out string ps, out string outFile)
        {
            ps = null;
            outFile = null;
            try
            {
                var dir = Path.Combine(Path.GetTempPath(), "mayday-graffiti");
                Directory.CreateDirectory(dir);
                var name = tag + "-" + Guid.NewGuid().ToString("N");
                ps = Path.Combine(dir, name + ".ps1");
                outFile = Path.Combine(dir, name + ".out");
                return true;
            }
            catch (System.Exception)
            {
                ps = null;
                outFile = null;
                return false;
            }
        }

        private static void CleanupJob(string ps, string outFile)
        {
            try { if (ps != null) File.Delete(ps); } catch (System.Exception) { }
            try { if (outFile != null) File.Delete(outFile); } catch (System.Exception) { }
        }

        private static Process LaunchJob(string ps, string args)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                return Process.Start(psi);
            }
            catch (System.Exception)
            {
                return null;
            }
        }

        /// 打开对话框的初始目录：最近用过的图片文件夹 > 安装目录下的 images > 空（系统默认）。
        private static string FindImageFolder()
        {
            try
            {
                var dir = PlayerPrefs.GetString("mayday_host_control.last_image_dir", "");
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) return dir;
            }
            catch (System.Exception) { }
            try
            {
                var dir = Path.Combine(Path.GetDirectoryName(Application.dataPath) ?? "", "images");
                if (Directory.Exists(dir)) return dir;
            }
            catch (System.Exception) { }
            return "";
        }

        private static void RememberImageFolder(string dir)
        {
            try
            {
                if (!string.IsNullOrEmpty(dir)) PlayerPrefs.SetString("mayday_host_control.last_image_dir", dir);
            }
            catch (System.Exception) { }
        }
    }

    /// 一次导入的来源（面板记录用）。
    internal enum GraffitiSource : byte
    {
        Folder,
        File,
        Clip,
        Text
    }

    /// 会话内一条导入记录：id 组 + 来源 + 名称 + 缩略图（只活到清除涂鸦 / 换会话 / 被逐条删除）。
    internal sealed class GraffitiSlot
    {
        internal ushort[] Ids;
        internal GraffitiSource Source;
        internal string Name;
        internal Texture2D Thumb;
        internal float At;
    }
}
