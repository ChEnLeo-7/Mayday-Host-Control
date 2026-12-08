using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Mayday;
using Mayday.Players;

namespace MaydayHostControl
{
    /// <summary>
    /// 「允许绑架」玩法（只装在房主机器上，全部逻辑跑在服务端）。
    ///
    /// 流程（五步，尽量复用游戏原生网络机制，这样没装 mod 的客户端也能看到尸体/人偶/复活）：
    ///   1) 房主面板「游戏性」区打开「允许绑架」开关（AllowKidnap，默认关，会话级）。
    ///   2) 打晕：原生近战空手把目标打倒/击晕（PlayerKnockdown.IsDown / PlayerNet.IsStunned）。
    ///      —— 原生近战与打倒都没有位置限制，机舱内（座位间/过道）照样能打倒，详见 TryTie 注释。
    ///   3) 捆：手持 duct_tape 对倒地玩家挥一下 → 服务端拦下原生 CmdMelee →
    ///      PlayerNet.ServerKill 淘汰（原生死亡通知 + 原生 player_carry 尸体自动出现）
    ///      → 胶带落地 → 手上出现 taped_hijacker 人偶（原生 prefab，内嵌被胶带裹住的劫机犯模型）。
    ///      —— 机舱室内能捆：唯一和位置有关的否决条件是「飞行中且尸体不在机身上」，
    ///      而机舱内部必然 IsOnPlane（IsInside 是它的子集），所以室内不拦；货舱仍拦，
    ///      因为原生尸体在货舱里根本生不出来（见 ServerTie 的注释）。
    ///   4) 解开（原「复活」语义）：任何人（被捆者本人除外）对着地上的尸体按 / 长按 E
    ///      （原生 CmdInteract → PlayerCarryItem.ServerInteract）→ 尸体所在位置原地复活
    ///      + 删人偶 + 清状态，日志关键字 kidnap untie。
    ///   5) 机舱救援：满足任一条持续 30 秒 → 服务端在机舱过道安全点（PlaneLayout.CabinSpawn）
    ///      自动复活 + 清人偶 + 清状态，日志关键字 kidnap rescue；期间条件消失就取消倒计时。
    ///      触发条：① 尸体被原生销毁/丢失（corpse == null，无条件，否则永久卡死）；
    ///      ② 离飞机中心超过 100 米（无条件，按原话）；
    ///      ③ 不在机舱内 **且** 飞行中（PlaneTelemetry.Airborne）——「扔出飞机」只在飞行中成立，
    ///      停机坪地面捆人不触发。
    ///
    /// 关于「长按 E」：原生的 tap/hold 全程在客户端本地判定，服务端收到的是同一条 CmdInteract、
    /// 同一个 action，两边无法区分；所以这里按「按一下和长按都算」处理，详见交付报告「风险点」。
    /// </summary>
    internal static class KidnapMod
    {
        /// <summary>捆人时手上拿的胶带（原生物品）。</summary>
        internal const string TapeItemId = "duct_tape";

        /// <summary>人偶（原生物品，prefab 内嵌「被胶带裹住的劫机犯」模型）。</summary>
        internal const string DollItemId = "taped_hijacker";

        // 死亡原因 key 只能用游戏自带的：客户端没装 mod，收不到我们自己新增的任何 locale key。
        private const string DeathCause = "cause.fell";

        /// <summary>机舱救援里「离飞机多远算远」（米，场景坐标，相对 PlaneLayout.PlaneCenter）。</summary>
        private const float RescueFarMeters = 100f;

        /// <summary>救援触发条件成立后给的窗口（秒）：期间条件一直成立才救援，条件消失就取消倒计时。</summary>
        private const float RescueDelaySeconds = 30f;

        /// <summary>面板开关（默认关，会话级，不落盘）。</summary>
        public static bool AllowKidnap;

        /// <summary>InGameGui 游戏性区创建的开关控件，由报告里的插入行赋值。</summary>
        public static Mayday.UI.UIToggle KidnapToggle;

        private sealed class KidnapState
        {
            public uint VictimNetId;
            public string VictimName;
            public uint DollNetId;
            public Item Doll;

            /// <summary>机舱救援倒计时的到点时刻（UnityEngine.Time.time）；0 = 没有进行中的倒计时。</summary>
            public float RescueAt;
        }

        // 受害者 netId -> 绑架状态
        private static readonly Dictionary<uint, KidnapState> States = new Dictionary<uint, KidnapState>();

        // PlayerInteractor.player 是 private 字段，Harmony 取一次缓存起来（每次挥击读一次，开销可忽略）
        private static readonly FieldInfo InteractorPlayerField = AccessTools.Field(typeof(PlayerInteractor), "player");

        // ServerRevive 是同步发事件的：在我们自己那几次复活调用期间挂一个「原因」，
        // 让 OnServerRevived / ClearState 打出 kidnap untie、kidnap rescue，而不是笼统的 revived。
        // 只在 ServerRevive 调用期间非空（调用处 try/finally 复位），服务端单线程，没有并发问题。
        private static string ClearReasonHint;

        static KidnapMod()
        {
            try
            {
                // 任何方式的复活（包括别人拿除颤仪）都要把人偶删掉，否则人活了人偶还留着。
                PlayerNet.ServerRevived += OnServerRevived;
                Log("init hooked=ServerRevived interactor-player=" + (InteractorPlayerField != null));
                LogPatchStatus();
            }
            catch (Exception e)
            {
                Log("init-error " + e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>还有没有在绑状态（给 Item.DisplayName 后置补丁做最便宜的短路）。</summary>
        internal static bool AnyKidnap
        {
            get { return States.Count > 0; }
        }

        /// <summary>面板开关回调：关掉时把在绑状态清干净，之后一切回到原生行为。</summary>
        internal static void SetAllowKidnap(bool value)
        {
            AllowKidnap = value;
            Log("toggle=" + value);
            if (!value)
            {
                foreach (uint id in new List<uint>(States.Keys))
                {
                    ClearState(id, "toggle-off");
                }
            }
        }

        // ---------------------------------------------------------------- 捆

        /// <summary>
        /// 挥击命中时尝试「捆」。返回 true = 已处理，前缀要跳过原生近战。
        /// </summary>
        internal static bool TryTie(PlayerInteractor interactor, uint crew)
        {
            try
            {
                if (!AllowKidnap || !Mirror.NetworkServer.active) return false;
                if (interactor == null || crew == 0) return false;

                PlayerNet killer = (InteractorPlayerField != null)
                    ? InteractorPlayerField.GetValue(interactor) as PlayerNet
                    : null;
                if (killer == null || killer.IsDead) return false;

                PlayerInventory inv = killer.Inventory;
                Item tape = (inv != null) ? inv.Carried : null;
                // 手上不是胶带：完全交给原生，不打日志（免得每次挥拳都刷一条）
                if (tape == null || tape.ItemId != TapeItemId) return false;

                PlayerNet victim = PlayerNet.Find(crew);
                if (victim == null || victim == killer || victim.IsDead) return false;

                // 「打晕」= 原生倒地 / 原生昏迷 / 原生硬直，三者任一即可捆
                if (!PlayerKnockdown.IsDown(victim) && !PlayerKnockdown.IsFainted(victim) && !victim.IsStunned)
                {
                    // 还没打晕：交给原生近战把人打倒；留条日志方便测试时确认触发条件。
                    Log("refuse not-down victim=" + victim.netId + "/" + victim.DisplayName);
                    return false;
                }

                return ServerTie(killer, inv, victim);
            }
            catch (Exception e)
            {
                Log("tie-error " + e.GetType().Name + ": " + e.Message);
                return false;
            }
        }

        private static bool ServerTie(PlayerNet killer, PlayerInventory inv, PlayerNet victim)
        {
            // 前置：复刻原生 PlayerCarryItem.ServerSpawnFor 的判空，别把人淘汰了却出不来尸体。
            if (!PlayerCarryItem.Available)
            {
                Log("refuse no-corpse-prefab");
                return false;
            }
            if (PlaneTelemetry.Crashed)
            {
                Log("refuse plane-crashed");
                return false;
            }
            GameState state = GameState.Instance;
            if (state != null && state.Phase == GamePhase.GameOver)
            {
                Log("refuse game-over");
                return false;
            }
            // 唯一和位置有关的否决条件：飞行中尸体必须生在机身上（复刻原生 ServerSpawnFor 的判据）。
            // 机舱室内必然通过——PlaneLayout.IsInside（机舱内部）是 IsOnPlane 的子集，判的又是同一个
            // 位置采样（victim.transform.position + up*0.5），所以「机舱内打倒 + 挥胶带」不会被这里
            // 拦下；货舱 UnderBayDeck 除外：那儿原生生不出尸体，捆了也只会走回滚。
            if (PlaneTelemetry.Airborne && !PlaneLayout.IsOnPlane(victim.transform.position + UnityEngine.Vector3.up * 0.5f))
            {
                Log("refuse off-plane victim=" + victim.netId);
                return false;
            }

            // 理论上不会重复（人已经死了），真出现就先把旧状态清干净。
            if (States.ContainsKey(victim.netId)) ClearState(victim.netId, "re-tie");

            UnityEngine.Vector3 spot = victim.transform.position;
            float yaw = victim.transform.eulerAngles.y;

            victim.ServerKill(DeathCause);

            PlayerCarryItem corpse = PlayerCarryItem.For(victim);
            if (corpse == null)
            {
                // 理论上不会发生：回滚，别把人卡成永久淘汰。
                Log("warn no-corpse-after-kill rollback victim=" + victim.netId);
                victim.ServerRevive(spot, yaw, null);
                return false;
            }

            // 胶带先离手落地（不销毁，还能捡回来），再把人偶放到手上。
            try
            {
                inv.ServerDropActive(inv.FrontDropSpot(), UnityEngine.Vector3.zero);
            }
            catch (Exception e)
            {
                Log("warn drop-tape-failed " + e.GetType().Name + ": " + e.Message);
            }

            Item doll = null;
            try
            {
                doll = inv.ServerGive(DollItemId, it => it.NetworkTag = victim.netId);
            }
            catch (Exception e)
            {
                Log("warn give-doll-failed " + e.GetType().Name + ": " + e.Message);
            }

            KidnapState st = new KidnapState
            {
                VictimNetId = victim.netId,
                VictimName = victim.DisplayName,
                Doll = doll
            };
            if (doll != null) st.DollNetId = doll.netId;
            States[victim.netId] = st;

            // 测试用：inside = 尸体是不是在机舱内（IsInside），air = 当时是不是在飞行。
            // 机舱内捆人应当打出 inside=1，说明「室内能捆」这条没被否决条件拦下。
            bool inside = PlaneLayout.IsInside(spot + UnityEngine.Vector3.up * 0.5f);
            Log("tie victim=" + victim.netId + "/" + victim.DisplayName
                + " killer=" + killer.netId + "/" + killer.DisplayName
                + " corpse=" + corpse.netId + " doll=" + st.DollNetId
                + " inside=" + (inside ? 1 : 0) + " air=" + (PlaneTelemetry.Airborne ? 1 : 0));
            try
            {
                Sfx.PlayAll("tape_rip", spot + UnityEngine.Vector3.up * 0.4f, 1f, 0.85f);
            }
            catch (Exception e)
            {
                Log("warn sfx-failed " + e.GetType().Name + ": " + e.Message);
            }
            return true;
        }

        // ---------------------------------------------------------------- 解开

        /// <summary>
        /// 被捆的尸体：任何人（被捆者本人除外）按 / 长按 E = 解开。
        /// 返回 true = 已处理，前缀要跳过原生的「搬尸体」——被捆的尸体不再「被搬走」，只原地解开。
        /// </summary>
        internal static bool TryUntie(PlayerCarryItem corpse, PlayerNet reviver, int action)
        {
            try
            {
                if (!AllowKidnap || !Mirror.NetworkServer.active) return false;
                if (action != 0 || corpse == null) return false;

                PlayerNet victim = corpse.Owner;
                if (victim == null || !victim.IsDead) return false;
                // 不是我们绑的（普通死亡 / 别的玩法）→ 完全原生
                if (!States.ContainsKey(victim.netId)) return false;
                if (reviver != null && reviver == victim) return false; // 不能自救，原生也不允许死人交互

                // 解开 = 在尸体所在位置原地复活（spec：解开时尸体所在位置原地复活）
                UnityEngine.Vector3 spot = corpse.transform.position;
                float yaw = corpse.transform.eulerAngles.y;

                Log("untie victim=" + victim.netId + "/" + victim.DisplayName
                    + " by=" + (reviver != null ? reviver.netId + "/" + reviver.DisplayName : "unknown")
                    + " spot=" + spot.x.ToString("F1") + "," + spot.y.ToString("F1") + "," + spot.z.ToString("F1"));
                ClearReasonHint = "untie";
                try
                {
                    // ServerRevive → ServerRevived 事件 → OnServerRevived → 删人偶 + 清状态
                    victim.ServerRevive(spot, yaw, reviver);
                }
                finally
                {
                    ClearReasonHint = null;
                }
                ClearState(victim.netId, "untie-prefix"); // 兜底，幂等
                return true;
            }
            catch (Exception e)
            {
                Log("untie-error " + e.GetType().Name + ": " + e.Message);
                return false;
            }
        }

        // ---------------------------------------------------------------- 机舱救援

        /// <summary>
        /// 机舱救援（服务端每帧调用一次，由 KidnapRescueTickPatch 挂在 GameDirector.Update 上）。
        ///
        /// 触发条件（任一成立即算，严格对应「被扔出飞机或者离飞机 100 米之外」）：
        ///   · 尸体已经被原生销毁/丢失（corpse == null，比如掉出世界）—— 无条件触发，
        ///     否则被捆的人连尸体都没有、谁都解不开，会永久卡死（兜底，与飞行阶段无关）；
        ///   · 尸体离飞机中心超过 RescueFarMeters（100 米）—— 无条件触发（按原话，地面拖远也算）。
        ///     机舱坐标是场景坐标，飞机不移动，所以直接用静态 PlaneLayout.PlaneCenter 求距离即可；
        ///   · 尸体不在机舱内（PlaneLayout.IsInside(pos) 为假）**且** PlaneTelemetry.Airborne ——
        ///     「扔出飞机」只发生在飞行中：停机坪上捆人时人本来就在机舱外，不能因此触发救援，
        ///     否则在地上捆人 30 秒后受害者会被传进机舱。地面且 100 米内 → 不触发。
        ///
        /// 倒计时：条件成立 → 记一个 RescueDelaySeconds（30 秒）后的到点时刻；期间条件消失
        /// （比如尸体被别人搬回机舱）→ 把到点时刻清零（取消，下次条件再成立重新计 30 秒）；
        /// 到点时条件仍成立 → 在机舱过道安全点复活（PlaneLayout.CabinSpawn，和原生
        /// GameDirector.CrewToCabin / ConsoleCommands 用的是同一套点位）。
        /// </summary>
        internal static void RescueTick()
        {
            try
            {
                // 没在绑状态时只是一次字典判空，每帧开销可忽略。
                if (States.Count == 0 || !AllowKidnap || !Mirror.NetworkServer.active) return;

                GameState gs = GameState.Instance;
                if (gs != null && gs.Phase == GamePhase.GameOver) return;
                // 坠机后原生会把所有人救回机舱（PlaceCrewAtRescue / CrewToCabin → ServerRevive →
                // ServerRevived 事件清状态），这里让路，别和原生收尾抢。
                if (PlaneTelemetry.Crashed) return;

                foreach (uint id in new List<uint>(States.Keys))
                {
                    KidnapState st;
                    if (!States.TryGetValue(id, out st)) continue;

                    PlayerNet victim = PlayerNet.Find(id);
                    if (victim == null)
                    {
                        ClearState(id, "rescue-victim-gone");
                        continue;
                    }
                    if (!victim.IsDead)
                    {
                        ClearState(id, "rescue-already-alive");
                        continue;
                    }

                    PlayerCarryItem corpse = PlayerCarryItem.For(victim);
                    UnityEngine.Vector3 pos = (corpse != null) ? corpse.transform.position : victim.transform.position;
                    bool lost = corpse == null;                 // 无条件触发（尸体没了，谁也解不开）
                    bool inCabin = !lost && PlaneLayout.IsInside(pos);
                    bool airborne = PlaneTelemetry.Airborne;     // 「扔出飞机」只在飞行中成立
                    bool far = (pos - PlaneLayout.PlaneCenter).sqrMagnitude > RescueFarMeters * RescueFarMeters;
                    bool trouble = lost || far || (!inCabin && airborne);

                    if (!trouble)
                    {
                        // 地面捆人（非飞行、100 米内、尸体还在）不算「被扔出飞机」；
                        // 已经在倒计时的，条件一消失（搬回机舱/落回 100 米内/降落）就取消。
                        if (st.RescueAt != 0f)
                        {
                            st.RescueAt = 0f;
                            Log("rescue-cancel victim=" + id + "/" + victim.DisplayName + " back-in-cabin");
                        }
                        continue;
                    }

                    if (st.RescueAt == 0f)
                    {
                        st.RescueAt = UnityEngine.Time.time + RescueDelaySeconds;
                        Log("rescue-arm victim=" + id + "/" + victim.DisplayName
                            + " in=" + RescueDelaySeconds + "s lost=" + (lost ? 1 : 0)
                            + " in-cabin=" + (inCabin ? 1 : 0) + " air=" + (airborne ? 1 : 0)
                            + " far=" + (far ? 1 : 0)
                            + " pos=" + pos.x.ToString("F1") + "," + pos.y.ToString("F1") + "," + pos.z.ToString("F1"));
                        continue;
                    }

                    if (UnityEngine.Time.time < st.RescueAt) continue;
                    Rescue(id, victim, lost, inCabin, far);
                }
            }
            catch (Exception e)
            {
                Log("rescue-tick-error " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void Rescue(uint id, PlayerNet victim, bool lost, bool inCabin, bool far)
        {
            // 机舱安全点：原生复活点 CabinSpawn（过道中线，前舱一排），按玩家在 PlayerNet.All 里的
            // 序号错开，免得几个人救回来叠在同一个点上。
            int index = 0;
            try
            {
                int found = PlayerNet.All.IndexOf(victim);
                if (found >= 0) index = found;
            }
            catch (Exception e)
            {
                Log("rescue-index-error " + e.GetType().Name + ": " + e.Message);
            }

            UnityEngine.Vector3 spot = PlaneLayout.CabinSpawn(index);
            Log("rescue victim=" + id + "/" + victim.DisplayName
                + " lost=" + (lost ? 1 : 0) + " in-cabin=" + (inCabin ? 1 : 0)
                + " far=" + (far ? 1 : 0)
                + " spot=" + spot.x.ToString("F1") + "," + spot.y.ToString("F1") + "," + spot.z.ToString("F1"));

            ClearReasonHint = "rescue";
            try
            {
                victim.ServerRevive(spot, 0f, null);
            }
            finally
            {
                ClearReasonHint = null;
            }
            ClearState(id, "rescue-prefix"); // 兜底，幂等：正常情况下 ServerRevived 里已经清过了
        }

        // ---------------------------------------------------------------- 状态清理

        private static void OnServerRevived(PlayerNet victim, PlayerNet by)
        {
            try
            {
                if (victim == null || !States.ContainsKey(victim.netId)) return;
                if (ClearReasonHint != null)
                {
                    // 是我们自己触发的复活（解开 / 机舱救援）：调用处已经打过 kidnap untie / rescue，
                    // 这里只负责删人偶 + 清状态，日志关键字直接用那个原因。
                    ClearState(victim.netId, ClearReasonHint);
                    return;
                }
                // 别人（或原生玩法）把被捆的人救活了：普通死亡的复活也走这里。
                Log("revive victim=" + victim.netId + "/" + victim.DisplayName
                    + " by=" + (by != null ? by.netId + "/" + by.DisplayName : "game"));
                ClearState(victim.netId, "revived");
            }
            catch (Exception e)
            {
                Log("revive-hook-error " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void ClearState(uint victimNetId, string reason)
        {
            KidnapState st;
            if (!States.TryGetValue(victimNetId, out st)) return;
            States.Remove(victimNetId);
            DestroyDoll(st);
            PlayerNet victim = PlayerNet.Find(victimNetId);
            if (victim != null && victim.IsDead)
            {
                // 还没被救醒就清状态（关开关 / 重新捆）：顺手复活，别把人永久卡死。
                victim.ServerRevive(victim.transform.position, victim.transform.eulerAngles.y, null);
            }
            Log("clear victim=" + victimNetId + " reason=" + reason);
        }

        private static void DestroyDoll(KidnapState st)
        {
            try
            {
                if (st == null) return;
                Item doll = st.Doll;
                st.Doll = null;
                if (doll == null) return; // Unity 假空：人偶已经没了（比如掉出机外）
                PlayerNet holder = doll.Holder;
                PlayerInventory inv = (holder != null) ? holder.Inventory : null;
                if (inv != null && inv.Carried == doll) inv.ServerTakeActive(); // 先离手，免得槽位残留
                doll.ServerDestroy();
                Log("doll-destroyed net=" + st.DollNetId);
            }
            catch (Exception e)
            {
                Log("doll-destroy-error " + e.GetType().Name + ": " + e.Message);
            }
        }

        // ---------------------------------------------------------------- 人偶显示名

        /// <summary>人偶显示名：绑的是谁就显示谁的名字（只在装了 mod 的房主侧生效，见报告风险点）。</summary>
        internal static string DollNameFor(Item doll)
        {
            try
            {
                if (doll == null || doll.netId == 0 || States.Count == 0) return null;
                foreach (KidnapState st in States.Values)
                {
                    if (st.DollNetId != doll.netId) continue;
                    return string.IsNullOrEmpty(st.VictimName) ? null : st.VictimName;
                }
            }
            catch (Exception e)
            {
                Log("name-lookup-error " + e.GetType().Name + ": " + e.Message);
            }
            return null;
        }

        // ---------------------------------------------------------------- 交互提示

        /// <summary>
        /// 被捆尸体的交互提示：原生是「搬尸体 {玩家名}」，被捆的尸体改成「解开 {玩家名}」。
        /// 只改显示（GetPrompt 是纯客户端展示的字符串），动作本身仍走 TryUntie。
        /// </summary>
        internal static void OverrideUntiePrompt(PlayerCarryItem corpse, PlayerNet player, ref string prompt)
        {
            try
            {
                if (!AllowKidnap || corpse == null || player == null || player.IsDead) return;
                PlayerNet victim = corpse.Owner;
                if (victim == null || victim == player) return; // 自己的尸体原生就不给提示
                if (!States.ContainsKey(victim.netId)) return;   // 没绑过的尸体保持原生「搬尸体」
                string name = string.IsNullOrEmpty(victim.DisplayName) ? "?" : victim.DisplayName;
                prompt = UntiePromptText(name);
            }
            catch (Exception e)
            {
                Log("prompt-error " + e.GetType().Name + ": " + e.Message);
            }
        }

        // 文案先查 mod 自己的 Locales（lead 补上 key 后自动生效），查不到就按面板语言回退。
        // 注意：Loc.T(key, args) 在缺 key 时会拿 key 本身去 Format，而 key 里带 {0}，
        // 会拼出英文假翻译——所以必须先用不带参数的 T(key) 判断到底有没有翻译。
        private static string UntiePromptText(string name)
        {
            const string key = "Untie {0}";
            string template = Loc.T(key);
            if (string.IsNullOrEmpty(template) || template == key)
            {
                template = Loc.LanguageCodes[Loc.CurrentIndex] == "zh-CN" ? "解开 {0}" : "Untie {0}";
            }
            try
            {
                return string.Format(template, name);
            }
            catch (FormatException)
            {
                return template + " " + name;
            }
        }

        // ---------------------------------------------------------------- 杂项

        private static void LogPatchStatus()
        {
            try
            {
                MethodInfo melee = AccessTools.Method(typeof(PlayerInteractor),
                    "UserCode_CmdMelee__InteractRef__UInt32__Vector3__Vector3__Vector3__Byte__Byte__Byte__UInt32");
                MethodInfo corpse = AccessTools.Method(typeof(PlayerCarryItem), "ServerInteract");
                MethodInfo prompt = AccessTools.Method(typeof(PlayerCarryItem), "GetPrompt");
                MethodInfo itemName = AccessTools.Method(typeof(Item), "get_DisplayName");
                MethodInfo directorTick = AccessTools.Method(typeof(Mayday.Airport.GameDirector), "Update");
                Log("patch-check cmd-melee=" + (melee != null)
                    + " corpse-interact=" + (corpse != null)
                    + " corpse-prompt=" + (prompt != null)
                    + " item-name=" + (itemName != null)
                    + " director-update=" + (directorTick != null));
            }
            catch (Exception e)
            {
                Log("patch-check-error " + e.GetType().Name + ": " + e.Message);
            }
        }

        internal static void Log(string message)
        {
            try
            {
                Plugin.LogEvent("kidnap", message);
            }
            catch
            {
                // 日志绝不能把玩法带崩
            }
        }
    }

    // ---------------------------------------------------------------- Harmony 补丁

    /// <summary>捆：挥击命中时拦下原生近战，改成「淘汰 + 上人偶」。</summary>
    [HarmonyPatch]
    internal static class KidnapMeleePatch
    {
        [HarmonyPrefix]
        [HarmonyPatch(typeof(PlayerInteractor), "UserCode_CmdMelee__InteractRef__UInt32__Vector3__Vector3__Vector3__Byte__Byte__Byte__UInt32")]
        private static bool Prefix(PlayerInteractor __instance, uint crew)
        {
            try
            {
                return !KidnapMod.TryTie(__instance, crew);
            }
            catch (Exception e)
            {
                KidnapMod.Log("melee-prefix-error " + e.GetType().Name + ": " + e.Message);
                return true;
            }
        }
    }

    /// <summary>解开：拦下原生的「搬尸体」，改成「删人偶 + 尸体原地复活」。</summary>
    [HarmonyPatch]
    internal static class KidnapUntiePatch
    {
        [HarmonyPrefix]
        [HarmonyPatch(typeof(PlayerCarryItem), "ServerInteract")]
        private static bool Prefix(PlayerCarryItem __instance, PlayerNet player, int action)
        {
            try
            {
                return !KidnapMod.TryUntie(__instance, player, action);
            }
            catch (Exception e)
            {
                KidnapMod.Log("untie-prefix-error " + e.GetType().Name + ": " + e.Message);
                return true;
            }
        }
    }

    /// <summary>
    /// 交互提示：被捆的尸体把原生「搬尸体 {玩家名}」改成「解开 {玩家名}」。
    /// GetPrompt 只在本地玩家的交互 UI 上调用，所以只有装了 mod 的房主看得到这条提示
    /// （客户端行为不受影响，见交付报告「风险点」）。
    /// </summary>
    [HarmonyPatch]
    internal static class KidnapUntiePromptPatch
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(PlayerCarryItem), "GetPrompt")]
        private static void Postfix(PlayerCarryItem __instance, PlayerNet player, ref string __result)
        {
            try
            {
                // 原生判定不能交互（除颤仪 / 自己的尸体 / 没尸体）时返回 null：不碰，交给原生。
                if (__result == null) return;
                KidnapMod.OverrideUntiePrompt(__instance, player, ref __result);
            }
            catch (Exception e)
            {
                KidnapMod.Log("prompt-postfix-error " + e.GetType().Name + ": " + e.Message);
            }
        }
    }

    /// <summary>
    /// 机舱救援：借 GameDirector 的每帧 tick 做检查（只有开着「允许绑架」且有在绑状态时才有实际开销）。
    /// GameDirector 的 Update 内部就是 isServer → ServerTick，所以这里天然只在房主侧跑。
    /// </summary>
    [HarmonyPatch]
    internal static class KidnapRescueTickPatch
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Mayday.Airport.GameDirector), "Update")]
        private static void Postfix()
        {
            try
            {
                KidnapMod.RescueTick();
            }
            catch (Exception e)
            {
                KidnapMod.Log("rescue-postfix-error " + e.GetType().Name + ": " + e.Message);
            }
        }
    }

    /// <summary>人偶显示名：把原生的 “TapedHijacker” 换成被捆玩家的名字。</summary>
    [HarmonyPatch]
    internal static class KidnapDollNamePatch
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Item), "get_DisplayName")]
        private static void Postfix(Item __instance, ref string __result)
        {
            try
            {
                if (!KidnapMod.AnyKidnap || __instance == null) return;
                if (__instance.ItemId != KidnapMod.DollItemId) return;
                string name = KidnapMod.DollNameFor(__instance);
                if (!string.IsNullOrEmpty(name)) __result = name;
            }
            catch (Exception e)
            {
                KidnapMod.Log("name-postfix-error " + e.GetType().Name + ": " + e.Message);
            }
        }
    }
}
