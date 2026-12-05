using System;

namespace MaydayHostControl
{
    /// <summary>
    /// Mono 端口说明：官方正式版已从旧后端切到 Unity Mono（Managed\*.dll，无 GameAssembly.dll）。
    /// 原互操作层的 DelegateSupport.ConvertDelegate&lt;T&gt; 只把托管委托包装成游戏侧委托，
    /// 在 Mono 下托管委托就是游戏要的类型，因此这里退化为恒等转换，保留调用点以减小改动面。
    /// </summary>
    internal static class DelegateSupport
    {
        internal static T ConvertDelegate<T>(Delegate source) where T : class
        {
            if (source == null) return null;
            if (source is T typed) return typed;
            return Delegate.CreateDelegate(typeof(T), source.Target, source.Method) as T;
        }
    }
}
