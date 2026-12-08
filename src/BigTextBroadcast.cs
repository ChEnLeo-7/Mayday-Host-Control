using System;
using System.Reflection;
using HarmonyLib;
using Mayday;
using Mayday.UI;
using Mirror;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;

namespace MaydayHostControl
{
    /// <summary>
    /// 中间白色大字广播（房主管理 · 新增功能，独立文件）。
    ///
    /// 玩家在游戏里按 "\" 打开一个输入框（自带遮罩与输入焦点），输入文字后：
    ///   回车   → 发送，所有人（含未装本 mod 的客户端）看到原生的中间白色大字；
    ///   Esc    → 取消关闭；
    ///   鼠标点「发送 / 取消」→ 等价于回车 / Esc；
    ///   空文本 → 只关闭不广播（不报错）。
    ///
    /// 走的是游戏自己的大字通道，样式与原生通知完全一致（同一套 BigMessageWidget：
    /// 居中、白色、默认约 3~4 秒），因此**不需要**新增任何 Mirror 消息：
    ///   服务端 GameState.ServerBigMessage(key, seconds, args)
    ///     → RpcBig（[ClientRpc]，includeOwner = true，广播给所有连接）
    ///     → 客户端 Format(key, args) → UIRequests.BigMessage(文本, 秒数, key)
    ///     → UIRoot.big.Show(...)（BigMessageWidget）
    ///   房主本机 = 服务端（Mirror 的 isHost），所以本机直接调用即可。
    ///
    /// 文本为什么能原样显示：Format() 在 args 为空时直接 `return Loc.T(key)`，
    /// 而 Loc.T 查不到 key 时返回 key 本身 —— 于是"把玩家原文当成 key"就能原样广播。
    /// 防御：万一玩家输入的文本恰好等于原版语言包里已有的某个 key（会被翻译），
    /// 改走 `key = "{0}" + args[0]`，由 string.Format 还原成原文。
    ///
    /// 键盘状态用 Harmony postfix 挂在 Mayday.UI.UIRoot.Update 上（不能用
    /// Plugin.OnUpdate —— 那个 override 已经写在 InGameGui.cs 里，本文件再写一个会编译冲突）。
    /// 屏蔽原生输入靠 UIState.PushExternal()/PopExternal()：会让 GameInput.Blocked
    /// 变 true 并解锁鼠标光标（UIState.Refresh 直接写 Cursor.lockState/visible）。
    ///
    /// 本文件未改动 Plugin.cs / InGameGui.cs / Locales 下任何文件。
    /// </summary>
    public sealed partial class Plugin
    {
        #region 大字广播 · 状态字段

        /// <summary>输入面板的根节点（null = 未打开）。同时用作"是否已打开"的判据。</summary>
        private static RectTransform BigTextRoot;

        /// <summary>全屏遮罩（独立于面板销毁，必须自己收尾）。</summary>
        private static RectTransform BigTextDimmerRoot;

        /// <summary>文本输入框。</summary>
        private static TMP_InputField BigTextField;

        /// <summary>字符计数文本。</summary>
        private static UIText BigTextCounter;

        /// <summary>是否已经 PushExternal —— 保证 Push/Pop 成对，避免污染游戏的输入屏蔽计数。</summary>
        private static bool BigTextPushed;

        /// <summary>上一帧 "\" 是否按住（做边沿检测，按住不放不会连开）。</summary>
        private static bool BigTextSlashHeld;

        /// <summary>打开瞬间是否处于游玩模式（用于上下文变化时自愈式关闭）。</summary>
        private static bool BigTextWasGameplay;

        /// <summary>广播时长（秒）。原生大字默认 3 秒，这里给 4 秒，仍在 BigMessageWidget 的 1~15 秒夹取范围内。</summary>
        private const float BigTextDuration = 4f;

        /// <summary>输入上限（字符）。</summary>
        private const int BigTextCharLimit = 60;

        /// <summary>面板宽度。</summary>
        private const float BigTextCardWidth = 760f;

        /// <summary>面板高度（标题 24~66 + 说明 70~114 + 输入框 122~176 + 计数 182~204 + 按钮 214~276 + 底边距 24）。</summary>
        private const float BigTextCardHeight = 300f;

        #endregion

        #region 大字广播 · 每帧 tick

        /// <summary>
        /// 每帧 tick。由 <see cref="BigTextUiRootUpdatePatch"/> postfix 到
        /// Mayday.UI.UIRoot.Update（UIRoot 由 RuntimeInitializeOnLoadMethod(BeforeSceneLoad)
        /// 创建且 DontDestroyOnLoad，整局游戏每帧必然执行）。
        /// </summary>
        internal static void TickBigText()
        {
            var keyboard = Keyboard.current;
            if (keyboard == null)
            {
                BigTextSlashHeld = false;
                return;
            }

            // "\"（Key.Backslash）没有任何游戏动作绑定，是干净的空闲键；
            // 没有 InputAction 就没有 InputActionManager 之类的消费问题。
            var slashHeld = keyboard.backslashKey.isPressed;
            var slashPressed = slashHeld && !BigTextSlashHeld;
            BigTextSlashHeld = slashHeld;

            if (slashPressed)
            {
                // 与 InGameGui / ThirdPersonCamera 的快捷键处理保持一致：模组主面板打开、
                // 自己的键位捕获期间、或游戏窗口不在前台（GetAsyncKeyState 会读到"粘滞"
                // 状态）时一律不响应，避免和现有快捷键抢键。
                if (!GuiVisible && !GuiClosing && !GuiShortcutCapture && NativeInput.IsGameWindowForeground())
                {
                    if (BigTextRoot != null)
                    {
                        // 已打开：焦点还在输入框上就什么都不做（让 TMP 正常把 "\" 打进文本里），
                        // 只有焦点丢了才重新聚焦。
                        if (BigTextField == null || !BigTextField.isFocused)
                        {
                            FocusBigTextField();
                        }
                    }
                    else
                    {
                        OpenBigText();
                    }
                }
                return; // 这一帧的 "\" 已被消费，不再走下面的判断
            }

            if (BigTextRoot == null) return;

            // 回车发送 / Esc 取消：自己在这里判，不依赖 TMP 的结束编辑语义
            // （TMP 是否在自己的 Update 里吞掉回车并不确定，自己判是确定的；
            // 本 postfix 跑在 UIRoot.Update 之后、EventSystem/TMP 更新之前，
            // 发送或关闭之后字段已销毁，TMP 不会再处理这一帧的按键）。
            if (keyboard.enterKey.wasPressedThisFrame || keyboard.numpadEnterKey.wasPressedThisFrame)
            {
                SendBigText();
                return;
            }
            if (keyboard.escapeKey.wasPressedThisFrame)
            {
                LogEvent("bigtext", "event=cancel reason=escape");
                CloseBigText();
                return;
            }

            var root = UIRoot.Instance;
            // 自愈式收尾：界面被销毁、切出游玩模式、或原生界面（暂停/控制台/对话框）盖上来时
            // 主动关闭，避免留下一个把输入锁死、又被原生界面挡住的面板。
            var contextChanged = root == null || root.ScreenLayer == null
                || root.CurrentMode != UIRoot.Mode.Game
                || root.TopScreen != null
                || (root.Pause != null && root.Pause.IsOpen)
                || (root.Console != null && root.Console.IsOpen);
            if (contextChanged)
            {
                LogEvent("bigtext", "event=close reason=context-changed");
                CloseBigText();
                return;
            }

            // 焦点保底：TMP 只处理"输入框处于聚焦状态"时的按键，焦点一旦被别的
            // 东西抢走，打字就会漏进游戏。每帧检查并抢回来；同时重申
            // UIState.TextInputFocused —— 它既是 GameInput.Blocked 的独立成因，
            // 也是游戏里一堆 `!TextInputFocused` 守卫认的标志。
            if (BigTextField != null && !BigTextField.isFocused)
            {
                FocusBigTextField();
            }
            else
            {
                UIState.TextInputFocused = true;
            }

            // 光标保底：模组自己的 ReconcileCursorState（单一光标入口）不认识本面板，
            // 在"刚关掉原生菜单/刚切回窗口"的那一帧可能把光标重新锁上；这里每帧兜一次。
            if (Cursor.lockState != CursorLockMode.None) Cursor.lockState = CursorLockMode.None;
            if (!Cursor.visible) Cursor.visible = true;
        }

        /// <summary>面板是否处于打开状态（供 HandleBack/HandleStart 的 prefix 判断）。</summary>
        internal static bool BigTextIsOpen => BigTextRoot != null;

        #endregion

        #region 大字广播 · 打开 / 关闭

        /// <summary>打开输入面板。</summary>
        private static void OpenBigText()
        {
            var root = UIRoot.Instance;
            if (root == null || root.ScreenLayer == null)
            {
                LogEvent("bigtext", "event=open-skipped reason=no-ui-root");
                return;
            }

            if (BigTextRoot != null)
            {
                FocusBigTextField();
                return;
            }

            // 按需求只在游玩时可用（"玩家在游戏里按 \"）；主菜单/结算等界面直接忽略。
            BigTextWasGameplay = root.CurrentMode == UIRoot.Mode.Game;
            if (!BigTextWasGameplay)
            {
                LogEvent("bigtext", "event=open-skipped reason=not-in-game");
                return;
            }

            // 原生界面（暂停菜单/控制台/对话框）开着时不叠上去，避免互相遮挡。
            if (root.TopScreen != null ||
                (root.Pause != null && root.Pause.IsOpen) ||
                (root.Console != null && root.Console.IsOpen))
            {
                LogEvent("bigtext", "event=open-skipped reason=native-ui-open");
                return;
            }

            // 不叠在 Kovan 反馈面板上：它开着时 OnOpened() 会禁用 EventSystem 的
            // 输入模块并清掉 TextInputFocused，本面板的按钮/输入框会点不动。
            // 此检查只能放在开门禁里——本文件给 KovanHooks.PanelOwnsKeys 打了补丁
            // （面板开着时恒返回 true），若把它放进 TickBigText 的 contextChanged
            // 会形成"打开当帧即关"的死循环。
            if (Mayday.KovanHooks.PanelOwnsKeys)
            {
                LogEvent("bigtext", "event=open-skipped reason=kovan-panel-open");
                return;
            }

            // 只有房主（= 服务端，Mirror 的 isHost）能发；普通客户端没有本 mod 的代码，
            // 自然也不会有这个输入框。
            if (!NetworkServer.activeHost)
            {
                LogEvent("bigtext", "event=open-skipped reason=not-host");
                // 这时不是服务端，ServerBigMessage 带 [Server] 特性，客户端调用会被 Mirror
                // 拦下并报错 —— 所以提示改走 UIRequests（纯本地显示，只给自己看）。
                ShowLocalHint(BigTextLoc("BigText.NotHost", "只有主机可以广播大字。", "Only the host can broadcast."));
                return;
            }

            // 游玩时挂在 ScreenLayer（可点层级）。
            var overlay = root.ScreenLayer;

            BigTextDimmerRoot = UIF.Dimmer(overlay, 0.55f).rectTransform;

            var window = UIF.Rect("BigTextWindow", overlay);
            window.Stretch();
            BigTextRoot = window;

            var card = UIF.Panel(window, "BigTextCard", UITheme.Paper, UITheme.RadiusLarge, true, true).Root;
            UIF.At(card, UIF.Center, Vector2.zero, new Vector2(BigTextCardWidth, BigTextCardHeight));

            NativeText(card, "BigTextTitle",
                BigTextLoc("BigText.Title", "广播大字", "Broadcast a message"),
                UITheme.SizeHeader, UITheme.Navy, TextAlignmentOptions.Left,
                28f, 24f, 704f, 42f, false);

            NativeText(card, "BigTextHint",
                BigTextLoc("BigText.Hint", "回车发送 · Esc 取消 · 未安装本 mod 的玩家同样能看到",
                           "Enter sends · Esc cancels · visible to players without this mod"),
                UITheme.SizeSmall, UITheme.InkSoft, TextAlignmentOptions.Left,
                28f, 70f, 704f, 44f, true);

            // 输入框：UIF.Input 自带字符上限、单行、纯文本（richText=false）、
            // restoreOriginalTextOnEscape、结束编辑的回调，以及 UIInputFocus 组件
            // （自动把 UIState.TextInputFocused 跟字段焦点同步，组件失活时自动复位）。
            // 回车发送与 Esc 取消都在上面的 tick 里自己判，不依赖 TMP 的结束编辑语义。
            BigTextField = UIF.Input(card, "BigTextField",
                string.Empty,
                BigTextLoc("BigText.Placeholder", "输入要广播的文字…", "Type the message to broadcast…"),
                BigTextCharLimit, BigTextFieldEdited, 704f, 54f);
            if (BigTextField == null)
            {
                LogEvent("bigtext", "event=open-skipped reason=input-creation-failed");
                CloseBigText();
                return;
            }
            BigTextField.transform.parent = card;
            UIF.At((RectTransform)BigTextField.transform, UIF.TopLeft, new Vector2(28f, -122f), new Vector2(704f, 54f));

            BigTextCounter = NativeText(card, "BigTextCounter", string.Empty,
                UITheme.SizeTiny, UITheme.InkFaint, TextAlignmentOptions.Right,
                28f, 182f, 704f, 22f, false);

            NativeButton(card, "BigTextSend",
                BigTextLoc("BigText.Send", "发送", "Send"),
                ButtonStyle.Primary, 28f, 214f, 436f, 62f, SendBigText);

            NativeButton(card, "BigTextCancel",
                BigTextLoc("BigText.Cancel", "取消", "Cancel"),
                ButtonStyle.Ghost, 480f, 214f, 252f, 62f, () => CloseBigText());

            window.SetAsLastSibling();

            // 屏蔽原生输入：PushExternal 会让 GameInput.Blocked 变 true，并让 UIState.Refresh
            // 解锁鼠标光标（Refresh 直接写 Cursor.lockState / Cursor.visible，全项目只有它写）。
            UIState.PushExternal();
            BigTextPushed = true;
            UIState.TextInputFocused = false; // 真值由下面的聚焦流程决定

            FocusBigTextField();
            BigTextFieldCount(BigTextField.text ?? string.Empty);

            LogEvent("bigtext", $"event=open mode={(BigTextWasGameplay ? "game" : "menu")} limit={BigTextCharLimit}");
        }

        /// <summary>关闭输入面板并还原输入屏蔽状态。</summary>
        /// <summary>
        /// NativeInput 是本类（partial）的私有嵌套类，同一类型内可直接 typeof；
        /// 供 BigTextNativeKeyStatePatch.TargetMethod 取 GetAsyncKeyState
        /// （编译引用集里 Type.GetNestedTypes 不存在，命名空间级补丁类也看不到 NativeInput）。
        /// </summary>
        internal static MethodBase NativeInputGetAsyncKeyStateMethod()
        {
            try { return AccessTools.Method(typeof(NativeInput), "GetAsyncKeyState"); }
            catch { return null; }
        }

        private static void CloseBigText()
        {
            var window = BigTextRoot;
            var dimmer = BigTextDimmerRoot;
            var field = BigTextField;
            BigTextRoot = null;
            BigTextDimmerRoot = null;
            BigTextField = null;
            BigTextCounter = null;

            // 先让输入框正常收尾（仍在激活状态时调用，TMP 自己的 OnDisable 也会做一次，
            // 重复调用是幂等的），再失活销毁：UIInputFocus.OnDisable 会在字段失活时把
            // UIState.TextInputFocused 复位，避免留下"还有文本焦点"的僵尸状态
            // （僵尸状态会让游戏的 TextEntryOwnsEsc 一直吞掉 Esc）。
            if (field != null)
            {
                try { field.DeactivateInputField(); }
                catch (Exception) { /* 输入框已失活等情况，忽略 */ }
            }
            if (window != null)
            {
                window.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(window);
            }
            if (dimmer != null)
            {
                dimmer.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(dimmer.gameObject);
            }

            UIState.TextInputFocused = false;
            if (BigTextPushed)
            {
                BigTextPushed = false;
                UIState.PopExternal(); // 与 Open 时的 PushExternal 成对，会顺带 Refresh 光标/锁
            }

            LogEvent("bigtext", "event=close");
        }

        /// <summary>
        /// 把焦点交给输入框（打开时、以及面板已打开时重复按 "\" 都会调用）。
        /// </summary>
        private static void FocusBigTextField()
        {
            var field = BigTextField;
            if (field == null) return;

            field.Select();
            field.ActivateInputField();
            field.caretPosition = field.text != null ? field.text.Length : 0;
            field.onValueChanged.Invoke(field.text ?? string.Empty); // 刷新字符计数
            field.onEndEdit.Invoke(field.text ?? string.Empty);       // 同步 UIState.TextInputFocused
            UIState.TextInputFocused = true;
        }

        #endregion

        #region 大字广播 · 发送

        /// <summary>回车 / 点「发送」：把输入框里的文字用原生大字通道广播给所有客户端。</summary>
        private static void SendBigText()
        {
            var field = BigTextField;
            if (field == null)
            {
                CloseBigText();
                return;
            }

            var raw = field.text ?? string.Empty;
            var text = raw.Trim();

            if (text.Length == 0)
            {
                // 空文本 / 纯空白：只关闭，不广播，也不报错。
                LogEvent("bigtext", "event=send-skipped reason=empty");
                CloseBigText();
                return;
            }

            // 长度限制兜底（TMP 已有 characterLimit，这里再截一次，保证广播出去的一定 <= 60）。
            var visible = text.Length > BigTextCharLimit ? text.Substring(0, BigTextCharLimit) : text;
            if (visible.Length != text.Length)
            {
                LogEvent("bigtext", $"event=trimmed from={text.Length} to={visible.Length}");
            }

            var server = GameState.Instance;
            if (server == null)
            {
                LogEvent("bigtext", "event=send-failed reason=no-game-state");
                CloseBigText();
                return;
            }

            try
            {
                // 主路径：把玩家原文当 key、args 空 → 客户端 Format() 走 Loc.T(key)，
                // 未知名 key 原样返回 → 所有客户端（含未装本 mod 的）看到原文。
                // 兜底：这段文本恰好是原版语言包里已有的 key（会被翻译成别的语言），
                // 改用 "{0}" 占位 + args[0]，由 string.Format 还原成原文。
                if (Mayday.Loc.Has(visible))
                {
                    server.ServerBigMessage("{0}", BigTextDuration, new[] { visible });
                    LogEvent("bigtext", $"event=send via=args length={visible.Length} text={Shorten(visible)}");
                }
                else
                {
                    server.ServerBigMessage(visible, BigTextDuration, Array.Empty<string>());
                    LogEvent("bigtext", $"event=send via=key length={visible.Length} text={Shorten(visible)}");
                }
            }
            catch (Exception ex)
            {
                LogEvent("bigtext", $"event=send-failed exception={ex.GetType().Name} message={ex.Message}");
            }

            CloseBigText();
        }

        /// <summary>给日志用的短文本（只留前 12 个字符，避免刷屏）。</summary>
        private static string Shorten(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Length <= 12 ? value : value.Substring(0, 12) + "…";
        }

        /// <summary>非房主时的就地提示：走 UIRequests（纯本地大字，只显示给自己，不发网络）。</summary>
        private static void ShowLocalHint(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            try
            {
                UIRequests.BigMessage(text, BigTextDuration);
            }
            catch (Exception ex)
            {
                LogEvent("bigtext", $"event=hint-failed exception={ex.GetType().Name}");
            }
        }

        #endregion

        #region 大字广播 · 输入框回调

        /// <summary>
        /// 结束编辑（点到别处失焦、字段被销毁等）时触发。这里只负责把
        /// UIState.TextInputFocused 跟字段的真实焦点同步，回车发送与 Esc 取消
        /// 都在 TickBigText 里判。
        /// </summary>
        private static void BigTextFieldEdited(string value)
        {
            // 面板已关（销毁过程中 onEndEdit 会被触发一次）时不做事。
            if (BigTextRoot == null) return;

            var focused = BigTextField != null && BigTextField.isFocused;
            UIState.TextInputFocused = focused;
            LogEvent("bigtext", $"event=edit-focused focused={focused}");
        }

        /// <summary>字符计数（"12/60"）。</summary>
        private static void BigTextFieldCount(string value)
        {
            if (BigTextCounter == null) return;
            var length = value != null ? value.Length : 0;
            BigTextCounter.Text = $"{length}/{BigTextCharLimit}";
        }

        #endregion

        #region 大字广播 · 文案

        /// <summary>
        /// 取本功能的文案：先查模组自己的语言包（Loc.T 查不到 key 时返回 key 本身），
        /// 没有就按当前面板语言回退到内置的中/英文字。
        /// 本任务禁止改动 Locales\*.json，所以新 key 默认走回退；用户后续把
        /// BigText.Title / BigText.Hint / BigText.Send / BigText.Cancel /
        /// BigText.Placeholder / BigText.NotHost 加进语言包后会自动生效。
        /// </summary>
        private static string BigTextLoc(string key, string zh, string en)
        {
            var value = Loc.T(key);
            if (!string.IsNullOrEmpty(value) && value != key) return value;
            return Loc.LanguageCodes[Loc.CurrentIndex] == "zh-CN" ? zh : en;
        }

        #endregion
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 以下三个 Harmony 补丁与 InGameGui.cs 里的补丁类同一风格（放在命名空间级）。
    // MelonLoader 会对本程序集自动 PatchAll，因此不需要改 Plugin.cs。
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// 每帧 tick 挂载点。UIRoot 是 [DefaultExecutionOrder(-300)]，它的 Update 先跑，
    /// postfix 在其之后执行；这里用 postfix 而非 prefix，是因为 Esc 当帧
    /// HandleBack() 会先于本 tick 执行，prefix 会把"刚打开"误判成未打开而放行暂停菜单。
    /// </summary>
    [HarmonyPatch(typeof(Mayday.UI.UIRoot), "Update")]
    internal static class BigTextUiRootUpdatePatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            try { Plugin.TickBigText(); }
            catch (Exception ex) { Plugin.LogEvent("bigtext", $"event=tick-failed exception={ex.GetType().Name} message={ex.Message}"); }
        }
    }

    /// <summary>
    /// 面板打开时吞掉 Esc：否则 UIRoot.HandleBack 会去开暂停菜单
    /// （GameInput.PauseDown → RawDown 不检查 Blocked，游戏任何地方都拦不住）。
    /// 与已存在的 NativeHostControlBackPatch（InGameGui.cs:3431，模组主面板用）互不冲突：
    /// Harmony 会跑所有返回 bool 的 prefix，全部为 true 才执行原方法。
    /// </summary>
    [HarmonyPatch(typeof(Mayday.UI.UIRoot), "HandleBack")]
    internal static class BigTextHandleBackPatch
    {
        [HarmonyPrefix]
        private static bool Prefix()
        {
            try { return !Plugin.BigTextIsOpen; }
            catch { return true; }
        }
    }

    /// <summary>
    /// 面板打开时吞掉手柄 Start 键：UIRoot.Update 里的 HandleStart() 同样不看
    /// GameInput.Blocked，会直接 Pause.Open()。目前没有其它补丁挂在这个方法上。
    /// </summary>
    [HarmonyPatch(typeof(Mayday.UI.UIRoot), "HandleStart")]
    internal static class BigTextHandleStartPatch
    {
        [HarmonyPrefix]
        private static bool Prefix()
        {
            try { return !Plugin.BigTextIsOpen; }
            catch { return true; }
        }
    }

    /// <summary>
    /// 本面板打开期间跳过模组自己的"单一光标入口"（InGameGui.ReconcileCursorState）：
    /// 它只认识模组主面板与原生界面，不认识本面板，会在"刚关掉原生菜单 / 刚切回窗口 /
    /// 关掉模组主面板"的那一帧把光标重新锁上，导致鼠标点不到「发送」。
    /// 跳过后由本面板自己的 PushExternal + 每帧兜底维持光标解锁；面板关闭后该方法恢复原逻辑。
    /// </summary>
    [HarmonyPatch(typeof(Plugin), "ReconcileCursorState")]
    internal static class BigTextReconcileCursorPatch
    {
        [HarmonyPrefix]
        private static bool Prefix()
        {
            if (!Plugin.BigTextIsOpen) return true;
            try
            {
                if (Cursor.lockState != CursorLockMode.None) Cursor.lockState = CursorLockMode.None;
                if (!Cursor.visible) Cursor.visible = true;
            }
            catch (Exception) { /* 光标状态写入失败不影响主流程 */ }
            return false;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 输入隔离补丁（仅在 BigTextIsOpen 为真时生效，面板关闭当帧即全部失效）。
    //
    // 三层隔离：
    //   1) 打开面板时 UIState.PushExternal() → GameInput.Blocked 恒 true
    //      （已存在），挡住游戏所有"看 Blocked"的 getter：视角/移动/交互/
    //      热键栏/滚轮/手柄轴…；
    //   2) 下面的 KovanHooks.PanelOwnsKeys 补丁 → 游戏里 78 处"裸键鼠但只认
    //      PanelOwnsKeys"的消费点全部让位：DefibPicker 裸数字键与左右键、
    //      UIRoot 手柄输入与 PauseDown、世界按钮 LocalTapped、DevMenu、
    //      F7/F8、TabPanelDriver 平板…；
    //   3) NativeInput.GetAsyncKeyState 补丁 → 本模组自己的裸热键全部读 0：
    //      L=强制自动驾驶、V/C=第三人称、H/J=相机飞行、F7=隐藏HUD、
    //      F12=主面板、MMB=Ping瞄准、相机飞行的 WASD/Space/Ctrl/Shift。
    //
    // Esc 的唯一出口仍是 TickBigText 里的 keyboard.escapeKey → CloseBigText：
    // 该 tick 挂在 UIRoot.Update 的 postfix 上（HandleBack/HandleStart 在
    // Update 体内先执行、已被前缀吞掉），且早于 EventSystem/TMP 的同帧
    // 处理——关闭当帧字段已销毁，TMP 不会再吃掉这次 Esc。
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 游戏总闸：面板打开期间宣告"键盘归本面板接管"。
    /// KovanHooks.PanelOwnsKeys 是游戏自带的"面板接管键盘"标志（只读属性），
    /// 面板打开期间恒返回 true，让那 78 处只认它的裸键鼠消费者全部让位；
    /// 面板关闭立即恢复原值。
    /// </summary>
    [HarmonyPatch(typeof(Mayday.KovanHooks), "get_PanelOwnsKeys")]
    internal static class BigTextPanelOwnsKeysPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(ref bool __result)
        {
            try
            {
                if (!Plugin.BigTextIsOpen) return true;
                __result = true;
                return false;
            }
            catch { return true; }
        }
    }

    /// <summary>
    /// 本模组自己的热键通道（InGameGui 里的私有 static NativeInput，
    /// P/Invoke user32!GetAsyncKeyState）。模组所有裸键盘/鼠标键读取都走它，
    /// 一律不看 GameInput.Blocked —— 这正是"打字触发动作"的直接来源。
    /// 面板打开期间一律返回 0，关闭后立即恢复真实按键状态。
    /// </summary>
    [HarmonyPatch]
    internal static class BigTextNativeKeyStatePatch
    {
        private static MethodBase TargetMethod()
        {
            // NativeInput 是 Plugin 的私有嵌套类；补丁类在命名空间级看不到它，
            // 由 Plugin partial 内的辅助方法直接 typeof（编译引用集无 Type.GetNestedTypes）。
            return Plugin.NativeInputGetAsyncKeyStateMethod();
        }

        private static bool Prepare() => TargetMethod() != null;

        [HarmonyPrefix]
        private static bool Prefix(ref short __result)
        {
            try
            {
                if (!Plugin.BigTextIsOpen) return true;
                __result = 0;
                return false;
            }
            catch { return true; }
        }
    }

    /// <summary>
    /// 电影镜头 PirateCam.AnyInput（私有实例方法）：游戏用"任意键鼠输入"把
    /// 正在播放的电影镜头切成 "input" 跳过。面板打开期间打字不应有此效果。
    /// </summary>
    [HarmonyPatch]
    internal static class BigTextPirateCamAnyInputPatch
    {
        private static MethodBase TargetMethod()
        {
            var type = AccessTools.TypeByName("Mayday.Players.PirateCam");
            if (type == null) return null;
            return AccessTools.Method(type, "AnyInput");
        }

        private static bool Prepare() => TargetMethod() != null;

        [HarmonyPrefix]
        private static bool Prefix(ref bool __result)
        {
            try
            {
                if (!Plugin.BigTextIsOpen) return true;
                __result = false;
                return false;
            }
            catch { return true; }
        }
    }

    /// <summary>
    /// Kovan 反馈面板快捷键 F2（打开反馈面板）。KovanFeedback.Tick 直读
    /// KovanKeys.F2Down，不检查任何 Blocked/TextInputFocused。Kovan.Feedback
    /// 是独立 DLL、本 csproj 不引用它，故用字符串在运行时定位；类型不存在时
    /// 由 Prepare 安全跳过，绝不影响 PatchAll。
    /// </summary>
    [HarmonyPatch]
    internal static class BigTextKovanF2DownPatch
    {
        private static MethodBase TargetMethod()
        {
            var type = AccessTools.TypeByName("Kovan.KovanKeys");
            if (type == null) return null;
            return AccessTools.Method(type, "get_F2Down");
        }

        private static bool Prepare() => TargetMethod() != null;

        [HarmonyPrefix]
        private static bool Prefix(ref bool __result)
        {
            try
            {
                if (!Plugin.BigTextIsOpen) return true;
                __result = false;
                return false;
            }
            catch { return true; }
        }
    }

    /// <summary>Kovan 反馈面板快捷键 F3（快速标记），同上。</summary>
    [HarmonyPatch]
    internal static class BigTextKovanF3DownPatch
    {
        private static MethodBase TargetMethod()
        {
            var type = AccessTools.TypeByName("Kovan.KovanKeys");
            if (type == null) return null;
            return AccessTools.Method(type, "get_F3Down");
        }

        private static bool Prepare() => TargetMethod() != null;

        [HarmonyPrefix]
        private static bool Prefix(ref bool __result)
        {
            try
            {
                if (!Plugin.BigTextIsOpen) return true;
                __result = false;
                return false;
            }
            catch { return true; }
        }
    }

    /// <summary>
    /// 手柄和弦（UIRoot.Update 无条件调用的 PadReportChord.Tick，读的是裸
    /// Gamepad、不看 Blocked/PanelOwnsKeys）：L3+R3 按住 1 秒会直接
    /// KovanFeedback.Open()——它会禁用 EventSystem 并清掉 TextInputFocused，
    /// 本面板的按钮会瞬间失灵。面板打开期间整段吞掉（含 L3+R3 双击快速标记）。
    /// </summary>
    [HarmonyPatch]
    internal static class BigTextPadReportChordPatch
    {
        private static MethodBase TargetMethod()
        {
            var type = AccessTools.TypeByName("Mayday.UI.PadReportChord");
            if (type == null) return null;
            return AccessTools.Method(type, "Tick");
        }

        private static bool Prepare() => TargetMethod() != null;

        [HarmonyPrefix]
        private static bool Prefix()
        {
            try { return !Plugin.BigTextIsOpen; }
            catch { return true; }
        }
    }
}
