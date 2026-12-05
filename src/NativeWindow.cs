using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

namespace MaydayHostControl
{
    /// <summary>
    /// 官方 Mono profile 的 System.dll / mscorlib 是裁剪过的：
    /// 没有 Process.MainWindowHandle、Process.Id、Directory.Delete、File.WriteAllLines、Single.PositiveInfinity。
    /// 这里用 Win32 + 逐文件遍历补齐同等能力，避免依赖被裁剪的 BCL 成员。
    /// </summary>
    internal static class NativeWindow
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindWindow(string className, string windowName);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();

        internal static uint CurrentProcessId() => GetCurrentProcessId();

        /// <summary>优先按 Unity 窗口标题（= Application.productName）查找主窗口。</summary>
        internal static IntPtr GameWindowHandle()
        {
            try
            {
                var title = Application.productName;
                if (!string.IsNullOrEmpty(title))
                {
                    var byTitle = FindWindow(null, title);
                    if (byTitle != IntPtr.Zero) return byTitle;
                }
                var byClass = FindWindow("UnityWndClass", null);
                if (byClass != IntPtr.Zero) return byClass;
            }
            catch { }
            return IntPtr.Zero;
        }
    }

    internal static class IOCompat
    {
        internal static void WriteAllLines(string path, IEnumerable<string> lines)
        {
            File.WriteAllText(path, string.Join(Environment.NewLine, lines), new UTF8Encoding(false));
        }

        internal static void WriteAllLines(string path, IEnumerable<string> lines, Encoding encoding)
        {
            File.WriteAllText(path, string.Join(Environment.NewLine, lines), encoding);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RemoveDirectory(string path);

        // 该 profile 同时裁剪了 SearchOption，这里手写遍历
        private static IEnumerable<string> AllFiles(string root)
        {
            foreach (var file in Directory.GetFiles(root)) yield return file;
            foreach (var dir in Directory.GetDirectories(root))
                foreach (var nested in AllFiles(dir)) yield return nested;
        }

        private static List<string> AllDirectories(string root)
        {
            var result = new List<string>();
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                foreach (var child in Directory.GetDirectories(dir))
                {
                    result.Add(child);
                    stack.Push(child);
                }
            }
            return result;
        }

        /// <summary>递归删除目录（该 profile 裁剪了 Directory.Delete，用 Win32 补）。</summary>
        internal static void DeleteDirectory(string path)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return;
            foreach (var file in AllFiles(path))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); File.Delete(file); } catch { }
            }
            var dirs = AllDirectories(path);
            dirs.Sort((a, b) => b.Length.CompareTo(a.Length));
            foreach (var dir in dirs) RemoveDirectory(dir);
            RemoveDirectory(path);
        }
    }
}
