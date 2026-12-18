using System;
using System.Collections.Generic;
using System.Linq;
using Mayday.UI;
using Mayday;
using Mirror;
using Steamworks;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;

namespace MaydayHostControl
{
    public sealed partial class Plugin
    {
        private static CanvasGroup MainPanelInteraction;
        private static float NextPlayerCardRefresh;
        private static string PlayerCardSignature = string.Empty;
        private static string PlayerSearchText = string.Empty;
        private static TMP_InputField PlayerSearchInputField;
        private static bool PlayerSearchFocusPending;
        private static bool PlayerSearchDirty;
        private static float PlayerSearchDue;
        private sealed class AvatarBinding { public ulong Id; public RawImage Image; public TMP_Text Placeholder; public Texture2D RoundedTexture; }
        private static readonly List<AvatarBinding> PlayerAvatars = new();
        private static readonly Dictionary<ulong, Texture2D> AvatarTextureCache = new();
        private static readonly Color FriendBlue = new Color(0.13f, 0.39f, 0.73f, 1f);
        private static readonly Color EliminateYellow = new Color(0.94f, 0.72f, 0.18f, 1f);
        private static readonly Color KickRed = new Color(0.74f, 0.19f, 0.19f, 1f);
        private static readonly Color ReportOrange = new Color(0.85f, 0.45f, 0.12f, 1f);
        private static Sprite AvatarMaskSprite;


        private static UIButton CardAction(Transform parent, string name, string label, Color background, Color foreground, Action action)
        {
            var button = UIF.Button(parent, name, label, NativeAction(action), ButtonStyle.Secondary);
            SetPlayerActionColors(button, background, foreground);
            // Let the layout group share the available width without shrinking the theme font.
            UIF.LE(button.gameObject, 200f, UITheme.ButtonHeight, 1f, 0f, 0f, UITheme.ButtonHeight);
            var text = button.GetComponentInChildren<TMP_Text>();
            if (text != null)
            {
                // 单行显示：关掉折行，长文案自动缩字（保底省略号），避免按钮文字被挤成两行。
                var fontSizeMax = text.fontSize > 0f ? text.fontSize : UITheme.SizeBody;
                text.fontSizeMax = fontSizeMax;
                text.fontSizeMin = Mathf.Min(11f, fontSizeMax);
                text.enableAutoSizing = true;
                text.enableWordWrapping = false;
                text.overflowMode = TextOverflowModes.Ellipsis;
            }
            return button;
        }

        private static void SetPlayerActionColors(UIButton button, Color background, Color foreground)
        {
            if (background == UITheme.Teal || background == UITheme.TealDk)
            {
                UIF.Recolor(button, ButtonStyle.Primary);
                if (background == UITheme.Teal) return;
            }
            // Steam blue, respawn dark teal and elimination yellow retain semantic colors.
            // Use the official color API, retaining the native disabled and focus treatment.
            button.SetColors(background, Color.Lerp(background, UITheme.Ink, 0.07f),
                Color.Lerp(background, UITheme.Ink, 0.10f), foreground, foreground);
            button.bgSelected = background;
            button.fgSelected = foreground;
        }

        // 按 SteamID 缓存圆角头像：重建页面时复用，玩家离开后释放，避免贴图泄漏。
        private static Texture2D GetCachedAvatarTexture(ulong id, Texture source)
        {
            if (id == 0 || source == null) return null;
            Texture2D cached;
            if (AvatarTextureCache.TryGetValue(id, out cached))
            {
                if (cached != null) return cached;
                AvatarTextureCache.Remove(id);
            }
            var made = MakeRoundedAvatarTexture(source);
            if (made != null) AvatarTextureCache[id] = made;
            return made;
        }

        private static void PruneAvatarTextureCache()
        {
            if (AvatarTextureCache.Count == 0) return;
            var live = new HashSet<ulong>();
            foreach (var player in Online.Values)
                if (player != null && player.SteamId != 0) live.Add(player.SteamId);
            var stale = new List<ulong>();
            foreach (var pair in AvatarTextureCache)
                if (!live.Contains(pair.Key)) stale.Add(pair.Key);
            foreach (var id in stale)
            {
                Texture2D texture;
                if (!AvatarTextureCache.TryGetValue(id, out texture)) continue;
                AvatarTextureCache.Remove(id);
                if (texture != null) UnityEngine.Object.Destroy(texture);
            }
        }

        private static Texture2D MakeRoundedAvatarTexture(Texture source)
        {
            if (source == null) return null;
            var width = source.width;
            var height = source.height;
            if (width < 1 || height < 1) return null;
            var readback = new Texture2D(width, height, TextureFormat.RGBA32, false);
            readback.name = "HostControlAvatarReadback";
            readback.hideFlags = HideFlags.HideAndDontSave;
            var renderTexture = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
            var previousActive = RenderTexture.active;
            Color32[] pixels;
            try
            {
                Graphics.Blit(source, renderTexture);
                RenderTexture.active = renderTexture;
                readback.ReadPixels(new Rect(0f, 0f, width, height), 0, 0, false);
                readback.Apply(false, false);
                pixels = readback.GetPixels32();
            }
            catch
            {
                UnityEngine.Object.Destroy(readback);
                return null;
            }
            finally
            {
                RenderTexture.active = previousActive;
                RenderTexture.ReleaseTemporary(renderTexture);
            }
            UnityEngine.Object.Destroy(readback);
            const float radiusFraction = 0.125f;
            var radius = Mathf.Min(width, height) * radiusFraction;
            for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var dx = x < radius ? radius - 0.5f - x : x >= width - radius ? x - (width - radius - 0.5f) : 0f;
                var dy = y < radius ? radius - 0.5f - y : y >= height - radius ? y - (height - radius - 0.5f) : 0f;
                var distance = Mathf.Sqrt(dx * dx + dy * dy);
                var coverage = distance <= radius - 0.5f ? 1f : distance >= radius + 0.5f ? 0f : radius + 0.5f - distance;
                var index = y * width + x;
                var pixel = pixels[index];
                pixel.a = (byte)Mathf.RoundToInt(pixel.a * coverage);
                pixels[index] = pixel;
            }
            var rounded = new Texture2D(width, height, TextureFormat.RGBA32, false);
            rounded.name = "HostControlRoundedAvatar";
            rounded.hideFlags = HideFlags.HideAndDontSave;
            rounded.SetPixels32(pixels);
            rounded.Apply(false, true);
            return rounded;
        }

        private static Sprite GetAvatarMaskSprite()
        {
            if (AvatarMaskSprite != null) return AvatarMaskSprite;
            const int textureSize = 64;
            const float radius = 8f;
            var texture = new Texture2D(textureSize, textureSize, TextureFormat.RGBA32, false);
            texture.name = "HostControlAvatarRoundedMask";
            texture.hideFlags = HideFlags.HideAndDontSave;
            var pixels = new Color32[textureSize * textureSize];
            var cornerCenter = textureSize - radius - 0.5f;
            for (var y = 0; y < textureSize; y++)
            for (var x = 0; x < textureSize; x++)
            {
                var dx = x < radius ? radius - 0.5f - x : x >= textureSize - radius ? x - cornerCenter : 0f;
                var dy = y < radius ? radius - 0.5f - y : y >= textureSize - radius ? y - cornerCenter : 0f;
                var distance = Mathf.Sqrt(dx * dx + dy * dy);
                var alpha = distance <= radius - 0.5f ? 1f : distance >= radius + 0.5f ? 0f : radius + 0.5f - distance;
                pixels[y * textureSize + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(alpha * 255f));
            }
            texture.SetPixels32(pixels);
            texture.Apply(false, false);
            AvatarMaskSprite = Sprite.Create(texture, new Rect(0f, 0f, textureSize, textureSize), new Vector2(0.5f, 0.5f), textureSize, 0, SpriteMeshType.Tight);
            AvatarMaskSprite.name = "HostControlAvatarRoundedMask";
            AvatarMaskSprite.hideFlags = HideFlags.HideAndDontSave;
            return AvatarMaskSprite;
        }

        // 该 Mono profile 裁剪了 StringInfo.GetNextTextElement：取首个字符（代理对安全）。
        private static string FirstGrapheme(string value)
        {
            if (string.IsNullOrEmpty(value)) return "?";
            return char.IsHighSurrogate(value[0]) && value.Length > 1 ? value.Substring(0, 2) : value.Substring(0, 1);
        }
        private static void AddSteamAvatar(Transform parent, ulong id, string displayName, List<AvatarBinding> bindings, float size = 56f)
        {
            var root = UIF.Panel(parent, "SteamAvatar", UITheme.Paper, UITheme.RadiusSmall, false, false).Root;
            UIF.LE(root.gameObject, size, size, 0f, 0f, size, size);
            var maskGraphic = root.GetComponent<Image>();
            if (maskGraphic != null)
            {
                maskGraphic.sprite = GetAvatarMaskSprite();
                maskGraphic.type = Image.Type.Simple;
                maskGraphic.color = Color.white;
                maskGraphic.raycastTarget = false;
            }
            var mask = root.gameObject.AddComponent<Mask>();
            mask.showMaskGraphic = false;
            var initial = string.IsNullOrWhiteSpace(displayName) ? "?" : FirstGrapheme(displayName);
            var placeholder = NativeFlowText(root, "Initial", initial, UITheme.SizeBody, UITheme.InkSoft, TextAlignmentOptions.Center, false).GetComponent<TMP_Text>();
            UIF.Stretch(placeholder.GetComponent<RectTransform>());
            placeholder.raycastTarget = false;
            var photo = UIF.Rect("Photo", root);
            UIF.Stretch(photo);
            var image = photo.gameObject.AddComponent<RawImage>();
            image.raycastTarget = false;
            image.enabled = false;
            bindings.Add(new AvatarBinding { Id = id, Image = image, Placeholder = placeholder });
        }

        private static RectTransform PersonCard(Transform parent, string name, out RectTransform texts, out RectTransform actions, bool compactCard = false)
        {
            var card = UIF.Panel(parent, name, UITheme.PaperDk, UITheme.RadiusSmall, false, false).Root;
            var cardHeight = Mathf.Max(compactCard ? 76f : 68f, UITheme.ButtonHeight + 8f);
            UIF.LE(card.gameObject, -1f, cardHeight, 1f, 0f, 0f, cardHeight);
            UIF.HLayout(card.gameObject, 8f, UIF.Pad(8, 8, 4, 4), TextAnchor.MiddleLeft, true, true, false, false);
            texts = null;
            actions = null;
            return card;
        }

        private static void PersonColumns(RectTransform card, out RectTransform texts, out RectTransform actions, bool compactCard = false)
        {
            texts = UIF.Rect("Texts", card);
            // 名字列加宽到 190，配合单行省略号，避免长名字折行把卡片撑高。
            UIF.LE(texts.gameObject, 190f, -1f, 1f, 0f, 190f, 0f);
            UIF.VLayout(texts.gameObject, 3f, UIF.Pad(0), TextAnchor.MiddleLeft, true, true, true, false);
            actions = UIF.Rect("Actions", card);
            UIF.LE(actions.gameObject, -1f, -1f, 4f, 0f, 0f, 0f);
            UIF.HLayout(actions.gameObject, compactCard ? 8f : 6f, UIF.Pad(0), TextAnchor.MiddleRight, true, true, false, false);
        }

        private static bool IsSteamFriend(ulong steamId)
        {
            if (steamId == 0) return false;
            try
            {
                return SteamFriends.GetFriendRelationship(new CSteamID(steamId)) == EFriendRelationship.k_EFriendRelationshipFriend;
            }
            catch
            {
                return false;
            }
        }

        private static void PersonText(Transform parent, string name, string value, float size, Color color)
        {
            var text = NativeFlowText(parent, name, value, size, color, TextAlignmentOptions.Left, true).GetComponent<TMP_Text>();
            text.richText = false;
            // 玩家卡片里的文字一律单行显示，过长用省略号截断：
            // 之前不限制宽度会让名字/状态折成两行，把整张卡撑高。
            text.enableWordWrapping = false;
            text.overflowMode = TextOverflowModes.Ellipsis;
            UIF.LE(text.gameObject, -1f, size + 8f, 1f, 0f, 1f, 0f);
        }

        private static string CurrentPlayerSignature()
        {
            // 房主也要进签名：否则房主死亡/复活不会触发重建，房主卡上的 Respawn/Eliminate 按钮会停留在旧状态
            // （Online 里没有房主，只靠远程玩家变化时机才刷新）。
            var host = LocalHostPlayer();
            var hostPart = host != null
                ? host.NetworkSteamId + ":" + (IsPlayerEliminated(host) ? "dead" : "alive")
                : "nohost";
            return hostPart + "|" + string.Join("|", Online.OrderBy(x => x.Key.connectionId).Select(x =>
            {
                var player = GetLivePlayer(x.Value.SteamId);
                return x.Value.SteamId + ":" + x.Value.Name + ":" + (player == null ? "pending" : IsPlayerEliminated(player).ToString());
            }));
        }

        private static void BuildPlayerSearchRow()
        {
            var row = UIF.Rect("PlayerSearchRow", GuiContent);
            UIF.LE(row.gameObject, -1f, UITheme.ButtonHeight, 1f, 0f, 0f, UITheme.ButtonHeight);
            UIF.HLayout(row.gameObject, 16f, UIF.Pad(0), TextAnchor.MiddleLeft, true, true, false, false);
            PlayerSearchInputField = UIF.Input(row, "PlayerSearchInput", PlayerSearchText,
                Loc.T("Search by name or ID"), 64,
                NativeStringAction(value =>
                {
                    PlayerSearchText = value ?? string.Empty;
                    PlayerSearchDirty = true;
                    PlayerSearchDue = Time.unscaledTime + 0.45f;
                }));
            UIF.LE(PlayerSearchInputField.gameObject, 500f, 50f, 2f, 0f, 0f, 50f);
            var tpAllButton = UIF.Button(row, "TpAllToHost", Loc.T("TP all players to host"),
                NativeAction(() => RunPanelAction(TpAllToHost)), ButtonStyle.Secondary);
            UIF.LE(tpAllButton.gameObject, 300f, UITheme.ButtonHeight, 1f, 0f, 0f, UITheme.ButtonHeight);
            var blacklistButton = UIF.Button(row, "BlacklistManager", Loc.T("Blacklist manager"),
                NativeAction(OpenBlacklistWindow), ButtonStyle.Secondary);
            UIF.LE(blacklistButton.gameObject, 260f, UITheme.ButtonHeight, 1f, 0f, 0f, UITheme.ButtonHeight);
        }

        private static void BuildPlayerCards()
        {
            PlayerAvatars.Clear();
            PruneAvatarTextureCache();
            var listLayout = GuiContent.GetComponent<VerticalLayoutGroup>();
            if (listLayout != null) listLayout.spacing = 6f;
            PlayerCardSignature = CurrentPlayerSignature();
            BuildPlayerSearchRow();
            var playerQuery = (PlayerSearchText ?? string.Empty).Trim();
            // 占位连接（profile 未到、SteamId 仍为 0）不进列表：TP/踢出/物品目标都依赖 SteamId。
            var onlinePlayers = Online.Where(pair => pair.Value != null && pair.Value.SteamId != 0).ToArray();

            // 房主自己也进列表（单独渲染一张卡片，操作按钮按"自己"裁剪）。
            var hostSelf = LocalHostPlayer();
            var hostSteamId = hostSelf != null ? hostSelf.NetworkSteamId : LocalHostSteamIdSafe();
            var hostName = hostSelf != null && !string.IsNullOrWhiteSpace(hostSelf.DisplayName)
                ? hostSelf.DisplayName
                : Loc.T("Host (you)");

            var matchesQuery = new Func<ulong, string, bool>((sid, name) =>
                playerQuery.Length == 0 ||
                (name ?? string.Empty).IndexOf(playerQuery, StringComparison.OrdinalIgnoreCase) >= 0 ||
                sid.ToString().IndexOf(playerQuery, StringComparison.OrdinalIgnoreCase) >= 0);

            var showHost = hostSteamId != 0 && matchesQuery(hostSteamId, hostName);
            var visiblePlayers = onlinePlayers.Where(pair => matchesQuery(pair.Value.SteamId, pair.Value.Name))
                .OrderBy(pair => pair.Key.connectionId).ToArray();

            var totalVisible = visiblePlayers.Length + (showHost ? 1 : 0);
            NativeSettingsSection(GuiContent, Loc.T("Online remote players ({0})", totalVisible));

            if (showHost)
            {
                var hostCard = PersonCard(GuiContent, "PlayerCard.host." + hostSteamId, out _, out _);
                AddSteamAvatar(hostCard, hostSteamId, hostName, PlayerAvatars, 48f);
                PersonColumns(hostCard, out var hostTexts, out var hostActions);
                PersonText(hostTexts, "Name", hostName + "  " + Loc.T("(Host)"), UITheme.SizeBody, UITheme.Ink);
                var hostDead = hostSelf != null && IsPlayerEliminated(hostSelf);
                PersonText(hostTexts, "State", hostSelf == null ? Loc.T("Player is not initialized")
                    : Loc.T(hostDead ? "Eliminated" : "Alive"), UITheme.SizeSmall, UITheme.InkSoft);

                // 房主自己的操作列：原来房主卡没有按钮列（连权限按钮都没有），现在补齐与普通卡同一套
                // 语义的按钮。权限按钮——房主默认机长，点一下降为乘务（房主自己之后也会被拦、弹大字），
                // 再点变回机长；点击结果由 RunPanelAction 弹提示并自动重建卡片。
                var hostCaptain = CockpitAccess.IsCaptain(hostSteamId);
                var hostCockpit = CardAction(hostActions, "Cockpit", hostCaptain ? Loc.T("Crew") : Loc.T("Captain"), UITheme.TealDk, Color.white,
                    () => RunPanelAction(() => CockpitAccess.ToggleBySteamId(hostSteamId)));
                hostCockpit.SetInteractable(true);
                // 购物 / 升级权限：禁止 ↔ 允许 切换（一个按钮同时管商店买物资与技能树升级飞机）。
                // 默认人人可买，点一下把目标加入禁止名单；按钮文字显示点击后的目标状态（与机长按钮同款语义）。
                var hostShopBlocked = ShopAccess.IsBlocked(hostSteamId);
                var hostShop = CardAction(hostActions, "ShopBlock", hostShopBlocked ? Loc.T("Allow purchases") : Loc.T("Block purchases"), UITheme.Orange, Color.white,
                    () => RunPanelAction(() => ShopAccess.ToggleBySteamId(hostSteamId)));
                hostShop.SetInteractable(true);
                // 房主死后可自我重生（RespawnManagedPlayer 里房主走专用复活路径）。
                if (hostDead)
                    CardAction(hostActions, "Respawn", Loc.T("Respawn"), UITheme.TealDk, Color.white,
                        () => RunPanelAction(() => RespawnManagedPlayer(hostSteamId)));
                var hostTp = CardAction(hostActions, "TP", Loc.T("TP"), UITheme.Teal, Color.white, () => OpenTpWindow(hostSteamId));
                hostTp.SetInteractable(hostSelf != null && !hostDead);
                CardAction(hostActions, "SteamProfile", Loc.T("Steam profile"), FriendBlue, Color.white,
                    () => RunPanelAction(() => OpenSteamProfile(hostSteamId)));
                // 淘汰按钮：用户明确要求房主能淘汰自己，照做（死后用上面的 Respawn 或面板的复活按钮回来）。
                var hostEliminate = CardAction(hostActions, "Eliminate", Loc.T("Eliminate"), EliminateYellow, UITheme.Ink,
                    () => RunPanelAction(() => EliminateManagedPlayer(hostSteamId)));
                hostEliminate.SetInteractable(hostSelf != null && !hostDead);
                // 拉黑 / 举报 / 加好友仍然不给房主（不能举报、拉黑自己，见下面循环里的 hostTarget 跳过）。
            }

            if (onlinePlayers.Length == 0 && !showHost)
            {
                var emptyState = UIF.Rect("Players.EmptyState", GuiContent);
                UIF.LE(emptyState.gameObject, -1f, 440f, 1f, 0f, 1f, 440f);
                UIF.VLayout(emptyState.gameObject, 18f, UIF.Pad(0), TextAnchor.MiddleCenter, true, true, false, false);
                var glyph = UIF.Glyph(emptyState, "EmptyPlayersGlyph", GlyphId.Users, UITheme.InkSoft, 112f);
                UIF.LE(glyph.gameObject, 112f, 112f, 0f, 0f, 112f, 112f);
                var empty = NativeFlowText(emptyState, "Players.Empty", Loc.T("No remote players online."), UITheme.SizeBody, UITheme.InkSoft, TextAlignmentOptions.Center, true);
                UIF.LE(empty.gameObject, -1f, 42f, 1f, 0f, 1f, 42f);
                return;
            }
            if (visiblePlayers.Length == 0 && !showHost)
            {
                PersonText(GuiContent, "Players.NoMatch", Loc.T("WC.NoSearchResults"), UITheme.SizeBody, UITheme.InkSoft);
                return;
            }
            foreach (var pair in visiblePlayers)
            {
                var id = pair.Value.SteamId;
                var displayName = string.IsNullOrWhiteSpace(pair.Value.Name) ? Loc.T("Unnamed player") : pair.Value.Name;
                var player = GetLivePlayer(id);
                var dead = player != null && IsPlayerEliminated(player);
                var card = PersonCard(GuiContent, "PlayerCard." + id, out _, out _);
                AddSteamAvatar(card, id, displayName, PlayerAvatars, 48f);
                PersonColumns(card, out var texts, out var actions);
                PersonText(texts, "Name", displayName, UITheme.SizeBody, UITheme.Ink);
                PersonText(texts, "State", player == null ? Loc.T("Player is not initialized") : Loc.T(dead ? "Eliminated" : "Alive"), UITheme.SizeSmall, UITheme.InkSoft);
                var hostTarget = IsLocalHostSteamId(id);
                // 驾驶舱权限：机长 ↔ 乘务 切换。房主卡在上面单独渲染、有同一套按钮；这里的 hostTarget
                // 只剩「跳过好友/拉黑/举报」两个用途（不能举报、拉黑自己）。点击结果由 RunPanelAction 弹提示并自动重建卡片。
                var captain = CockpitAccess.IsCaptain(id);
                var cockpitAction = CardAction(actions, "Cockpit", captain ? Loc.T("Crew") : Loc.T("Captain"), UITheme.TealDk, Color.white,
                    () => RunPanelAction(() => CockpitAccess.ToggleBySteamId(id)));
                cockpitAction.SetInteractable(player != null);
                // 购物 / 升级权限：禁止 ↔ 允许 切换（一个按钮同时管商店买物资与技能树升级飞机）。
                // 默认人人可买，点一下把目标加入禁止名单；按钮文字显示点击后的目标状态（与机长按钮同款语义）。
                var shopBlocked = ShopAccess.IsBlocked(id);
                var shopAction = CardAction(actions, "ShopBlock", shopBlocked ? Loc.T("Allow purchases") : Loc.T("Block purchases"), UITheme.Orange, Color.white,
                    () => RunPanelAction(() => ShopAccess.ToggleBySteamId(id)));
                shopAction.SetInteractable(player != null);
                if (dead)
                    CardAction(actions, "Respawn", Loc.T("Respawn"), UITheme.TealDk, Color.white, () => RunPanelAction(() => RespawnManagedPlayer(id)));
                var tpAction = CardAction(actions, "TP", Loc.T("TP"), UITheme.Teal, Color.white, () => OpenTpWindow(id));
                tpAction.SetInteractable(player != null && !dead);
                CardAction(actions, "SteamProfile", Loc.T("Steam profile"), FriendBlue, Color.white, () => RunPanelAction(() => OpenSteamProfile(id)));
                if (!hostTarget && !IsSteamFriend(id))
                    CardAction(actions, "AddFriend", Loc.T("Add friend"), FriendBlue, Color.white, () => RunPanelAction(() => AddSteamFriend(id)));
                var eliminate = CardAction(actions, "Eliminate", Loc.T("Eliminate"), EliminateYellow, UITheme.Ink, () => RunPanelAction(() => EliminateManagedPlayer(id)));
                eliminate.SetInteractable(player != null && !dead);
                if (!hostTarget)
                {
                    // 踢出：强制断开该玩家（原生 Kick → 底层 Disconnect 兜底），并把他放进 5 分钟
                    // 临时拒连名单 —— 与黑名单拒连同一个 IsBanned 鉴权补丁拦截，按 SteamId 判定、过期自动放行。
                    var kick = CardAction(actions, "Kick", Loc.T("Kick"), KickRed, Color.white,
                        () => RunPanelLocalizedAction(() => KickManagedPlayer(id)));
                    kick.SetInteractable(player != null);
                    // 拉黑：立即写入本地黑名单（鉴权补丁据此拒绝其再次连接，与在线名单同语义），
                    // 同时强制断开其连接（若已断开则记录状态，提交举报时向房主确认），并弹出举报窗口；
                    // 提交举报时用所选原因更新黑名单条目。
                    var block = CardAction(actions, "Block", Loc.T("Ban"), KickRed, Color.white,
                        () => OpenBlockedReportWindow(id, displayName));
                    block.SetInteractable(true);
                    // 独立举报按钮：只提交举报，不踢人、不写黑名单（除非刚从「拉黑」进来）。
                    var reportOnly = CardAction(actions, "ReportOnly", Loc.T("Report"), ReportOrange, Color.white,
                        () => OpenReportOnlyWindow(id, displayName));
                    reportOnly.SetInteractable(true);
                }
            }
        }




        // 房主（本机）的 SteamId：优先从连接身份取，取不到退回 Steam 客户端。
        private static ulong LocalHostSteamIdSafe()
        {
            try
            {
                var player = LocalHostPlayer();
                if (player != null && player.NetworkSteamId != 0) return player.NetworkSteamId;
            }
            catch { }
            try
            {
                var sid = Steamworks.SteamUser.GetSteamID();
                return sid.IsValid() ? sid.m_SteamID : 0UL;
            }
            catch { return 0; }
        }

        private static void UpdatePlayerCardUi()
        {
            if (PlayerSearchFocusPending && PlayerSearchInputField != null)
            {
                PlayerSearchFocusPending = false;
                try
                {
                    PlayerSearchInputField.ActivateInputField();
                    PlayerSearchInputField.caretPosition = (PlayerSearchInputField.text ?? string.Empty).Length;
                }
                catch { }
            }
            if (PlayerSearchDirty && Time.unscaledTime >= PlayerSearchDue && GuiTab == 1)
            {
                PlayerSearchDirty = false;
                PlayerSearchFocusPending = true;
                var scroll = GuiContent != null ? GuiContent.GetComponentInParent<ScrollRect>() : null;
                var position = scroll != null ? scroll.verticalNormalizedPosition : 1f;
                RebuildContent();
                Canvas.ForceUpdateCanvases();
                if (scroll != null) scroll.verticalNormalizedPosition = position;
            }
            if (Time.unscaledTime < NextPlayerCardRefresh) return;
            NextPlayerCardRefresh = Time.unscaledTime + 0.5f;
            if (GuiTab == 1 && CurrentPlayerSignature() != PlayerCardSignature)
            {
                var scroll = GuiContent.GetComponentInParent<ScrollRect>();
                var position = scroll != null ? scroll.verticalNormalizedPosition : 1f;
                RebuildContent();
                Canvas.ForceUpdateCanvases();
                if (scroll != null) scroll.verticalNormalizedPosition = position;
            }
            foreach (var binding in PlayerAvatars.ToArray())
            {
                if (binding.Image == null || binding.Id == 0) continue;
                try
                {
                    if (binding.RoundedTexture != null)
                    {
                        binding.Image.texture = binding.RoundedTexture;
                        binding.Image.enabled = true;
                        continue;
                    }
                    var texture = SteamAvatars.Get(binding.Id);
                    if (texture == null) continue;
                    binding.RoundedTexture = GetCachedAvatarTexture(binding.Id, texture);
                    if (binding.RoundedTexture == null)
                    {
                        LogEvent("avatar-rounding-skipped", "steamId=" + binding.Id + " readable=" + (texture as Texture2D)?.isReadable);
                        continue;
                    }
                    LogEvent("avatar-rounded", "steamId=" + binding.Id + " width=" + binding.RoundedTexture.width + " height=" + binding.RoundedTexture.height);
                    binding.Image.texture = binding.RoundedTexture;
                    binding.Image.enabled = true;
                    if (binding.Placeholder != null) binding.Placeholder.enabled = false;
                }
                catch { /* Steam may be unavailable; retain the placeholder. */ }
            }
            FitPersonCards(GuiContent);
        }

        private static void FitPersonCards(RectTransform content)
        {
            if (content == null) return;
            LayoutRebuilder.ForceRebuildLayoutImmediate(content);
            foreach (var group in content.GetComponentsInChildren<HorizontalLayoutGroup>())
            {
                if (!group.name.StartsWith("PlayerCard.")) continue;
                var texts = group.transform.Find("Texts");
                var actions = group.transform.Find("Actions");
                var element = group.GetComponent<LayoutElement>();
                if (texts == null || actions == null || element == null) continue;
                var height = UITheme.ButtonHeight;
                var textHeight = 0f;
                foreach (var text in texts.GetComponentsInChildren<TMP_Text>())
                {
                    var width = text.GetComponent<RectTransform>().rect.width;
                    var le = text.GetComponent<LayoutElement>();
                    if (width < 1f || le == null) continue;
                    var required = MeasureTextHeight(text, width);
                    le.minHeight = required;
                    le.preferredHeight = required;
                    textHeight += required;
                }
                textHeight += Mathf.Max(0, texts.childCount - 1) * 3f;
                height = Mathf.Max(height, textHeight);
                foreach (var button in actions.GetComponentsInChildren<UIButton>())
                {
                    var label = button.GetComponentInChildren<TMP_Text>();
                    var le = button.GetComponent<LayoutElement>();
                    if (label == null || le == null) continue;
                    // Keep UIF's label insets and font; only grow vertically for wrapped translations.
                    var width = label.GetComponent<RectTransform>().rect.width;
                    if (width < 1f) continue;
                    var required = Mathf.Max(UITheme.ButtonHeight,
                        Mathf.Ceil(label.GetPreferredValues(label.text ?? string.Empty, width, 3.4028235E+38f).y) + 8f);
                    le.minHeight = required;
                    le.preferredHeight = required;
                    height = Mathf.Max(height, required);
                }
                height += group.padding.top + group.padding.bottom;
                element.minHeight = height;
                element.preferredHeight = height;
            }
            LayoutRebuilder.MarkLayoutForRebuild(content);
        }
    }
}
