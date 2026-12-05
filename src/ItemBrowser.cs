using System;
using System.Collections.Generic;
using System.Linq;
using Mayday;
using Mayday.UI;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace MaydayHostControl
{
    public sealed partial class Plugin
    {
        private const int ItemsTabIndex = 3;
        private const int SettingsTabIndex = 4;

        private sealed class ItemEntry
        {
            public string Id;
            public string NameKey;
            public string Name;
            public Mayday.ItemCategory Category;
            public bool Implemented;
            public bool Special;
        }

        private sealed class ItemTileView
        {
            public UIButton Button;
            public TMP_Text Name;
            public TMP_Text Check;
            public TMP_Text Favorite;
        }

        private static readonly List<ItemEntry> ItemEntries = new();
        private static readonly List<GrantTarget> ItemTargets = new();
        private static readonly Dictionary<string, ItemTileView> ItemTileViews = new();
        private static EventSystem ItemTileEventSystem;
        private static PointerEventData ItemTilePointer;
        private static System.Collections.Generic.List<RaycastResult> ItemTileRaycastHits;
        private static readonly List<UIButton> ItemHoverButtons = new();
        private static UIButton ItemPointerButton;
        private static UISelector ItemPointerSelector;
        private static readonly List<UIButton> ItemChipButtons = new();
        private static readonly List<string> ItemChipValues = new();
        private static readonly HashSet<string> ItemFavorites = new(StringComparer.OrdinalIgnoreCase);
        private static bool ItemFavoritesPage;
        private static float ItemSearchFocusClearAt;
        private static UIButton ItemFavoritesHeaderButton;
        private static UIButton ItemDockFavoriteButton;
        private static Image ItemDockFavoriteEmptyIcon;
        private static Image ItemDockFavoriteFullIcon;
        private static UIButton ItemDeliverySettingsButton;
        private static RectTransform ItemDeliveryFooterSpacer;
        private static RectTransform ItemDestHighlight;

        private static bool ItemCatalogBuilt;
        private static string ItemSearchText = string.Empty;
        private static string ItemCategoryFilter = string.Empty;
        private static bool ItemSearchDirty;
        private static bool ItemIdSearchDirty;
        private static float ItemIdSearchDue;
        private static float ItemSearchDue;
        private static int ItemQuantity = 1;
        private static int ItemDestination;
        private static string ItemSelectedId = string.Empty;
        private static string ItemCustomId;
        private static ItemEntry ItemSelectedEntry;
        private static bool ItemSpecialArmed;
        private static float ItemSpecialArmedUntil;
        private static string ItemStatus = string.Empty;
        private static bool ItemStatusError;
        private static float ItemStatusUntil;

        private static RectTransform ItemGridRoot;
        private const int ItemGridColumns = 5;
        private const int ItemGridVisibleRows = 3;
        private const float ItemGridPadding = 7f;
        private const float ItemGridBottomSafetyInset = 4f;
        private const float ItemTileHeight = 112f;
        private const float ItemColumnGap = 8f;
        private const float ItemRowGap = 5f;
        private const float ItemHoverDarken = 0.07f;
        private static readonly List<RectTransform> ItemGridRows = new();
        private static ScrollRect ItemGridScroll;
        private static RectTransform ItemSearchRow;
        private static RectTransform ItemIdRow;
        private static RectTransform ItemDockRoot;
        private static RectTransform ItemDockDivider;
        private static RectTransform ItemDockIconRoot;
        private static Image ItemDockIcon;
        private static TMP_Text ItemDockIconFallback;
        private static TMP_Text ItemDockName;
        private static TMP_Text ItemDockMeta;
        private static TMP_Text ItemQuantityText;
        private static TMP_InputField ItemQuantityInput;
        private static TMP_Text ItemTargetCaptionLabel;
        private static UIButton ItemTargetCaptionButton;
        private static GameObject ItemPopupRoot;
        private static TMP_InputField ItemIdPopupInput;
        private static TMP_Text ItemDeliverySummaryLabel;
        private static TMP_InputField ItemDeliveryQtyInput;
        private static TMP_Text ItemDeliveryCopyHint;
        private static float ItemDeliveryCopyUntil;
        private static UIButton ItemDeliveryTargetButton;
        private static TMP_Text ItemDeliveryTargetLabel;
        private static UISelector ItemDeliveryDestSelector;
        private static Transform ItemDeliveryTargetControl;
        private static Transform ItemDeliveryDestinationControl;
        private static TMP_InputField ItemSearchInput;
        private static TMP_InputField ItemIdInput;
        private static UIButton ItemSpawnButton;
        private static UIButton ItemBackpackButton;
        private static UIButton ItemGroundButton;
        private static UIButton ItemQuantityMinusButton;
        private static UIButton ItemQuantityPlusButton;

        private static readonly string[] ItemChipDefinitions =
        {
            string.Empty, "Cabin", "Galley", "Cleaning", "Maintenance", "Luggage", "Crate", "Misc"
        };

        private static void NoRaycast(UIText text)
        {
            var tmp = text != null ? text.GetComponent<TMP_Text>() : null;
            if (tmp != null) tmp.raycastTarget = false;
        }

        private static UIButton ItemTextButton(Transform parent, string name, string label, ButtonStyle style,
            float x, float y, float width, float height, Action action, float fontSize)
        {
            var button = UIF.Button(parent, name, label, NativeAction(action), style, width, height,
                new GlyphId?(), fontSize, -1f);
            UIF.At(button.GetComponent<RectTransform>(), UIF.TopLeft, new Vector2(x, -y), new Vector2(width, height));
            UIF.LE(button.gameObject, width, height, 0f, 0f, width, height);
            TrackItemHoverButton(button);
            return button;
        }

        // Business accents remain explicit; native hover, press, ring and motion stay factory-owned.
        private static void SetItemActionColors(UIButton button, Color background, Color foreground)
        {
            if (button == null) return;
            button.bgNormal = background;
            button.bgSelected = background;
            button.fgNormal = foreground;
            button.fgSelected = foreground;
            button.Snap();
        }

        private static void TrackItemHoverButton(UIButton button)
        {
            if (button == null || ItemHoverButtons.Contains(button)) return;
            if (button.Ring != null) button.Ring.raycastTarget = false;
            ItemHoverButtons.Add(button);
        }

        private static float ItemButtonWidth(UIButton button, float minimum = 48f, float padding = 32f)
        {
            var text = button.GetComponentInChildren<TMP_Text>();
            return text == null ? minimum : Mathf.Max(minimum,
                Mathf.Ceil(text.GetPreferredValues(text.text, 3.4028235E+38f, 3.4028235E+38f).x + padding));
        }

        private static void PlaceItemButton(UIButton button, float x, float y, float width, float height)
        {
            UIF.At(button.GetComponent<RectTransform>(), UIF.TopLeft, new Vector2(x, -y), new Vector2(width, height));
            var layout = button.GetComponent<LayoutElement>();
            if (layout == null) return;
            layout.minWidth = layout.preferredWidth = width;
            layout.minHeight = layout.preferredHeight = height;
        }

        private static void BuildItems()
        {
            var itemLayout = GuiContent.GetComponent<VerticalLayoutGroup>();
            if (itemLayout != null) itemLayout.spacing = 0f;
            CloseItemPopup();
            DestroyItemDock();
            EnsureItemEntries();
            ItemGridRows.Clear();
            RefreshItemNames(Loc.LanguageCodes[Loc.CurrentIndex]);
            BuildItemTargets();
            EnsureItemFavoritesHeaderButton();
            BuildItemSpacer(10f);

            if (ItemEntries.Count == 0)
            {
                NativeDisplayRow(GuiContent, Loc.T("Items"), Loc.T("No eligible items available"), true);
                return;
            }

            if (ItemFavoritesPage)
            {
                BuildItemFavoritesHeader();
                BuildItemSpacer(12f);
                if (!HasCatalogFavorites())
                {
                    BuildItemFavoritesEmpty();
                    return;
                }
            }
            else
            {
                BuildItemSearchRow();
                BuildItemSpacer(6f);
                BuildItemChipsRow();
                BuildItemSpacer(6f);
                ItemSearchFocusClearAt = Time.unscaledTime + 0.05f;
            }

            BuildItemGrid();
            BuildItemDock();
            UpdateItemChipStyles();
            RefreshItemGrid();
            UpdateItemDock();
            if (ItemSearchInput != null) ItemSearchInput.DeactivateInputField();
            if (EventSystem.current != null) EventSystem.current.SetSelectedGameObject(null);
        }

        private static void EnsureItemFavoritesHeaderButton()
        {
            if (ItemFavoritesHeaderButton != null)
            {
                ItemFavoritesHeaderButton.gameObject.SetActive(true);
                SetFavoritePageButtonStyle();
                return;
            }
            ItemFavoritesHeaderButton = ItemTextButton(GuiCardRoot, "ItemFavoritesHeader",
                "☆  " + Loc.T("Favorites"), ButtonStyle.Secondary, 930f, 30f, 160f, 52f,
                ShowItemFavoritesPage, UITheme.SizeBody);
            var width = ItemButtonWidth(ItemFavoritesHeaderButton, 96f);
            PlaceItemButton(ItemFavoritesHeaderButton, 1082f - width, 30f, width, 52f);
            SetFavoritePageButtonStyle();
        }

        private static void SetFavoritePageButtonStyle()
        {
            if (ItemFavoritesHeaderButton == null) return;
            var selected = ItemFavoritesPage;
            // Selected state reads as filled star, matching the dock's favourite glyph.
            var label = (selected ? "★  " : "☆  ") + Loc.T("Favorites");
            var text = ItemFavoritesHeaderButton.GetComponentInChildren<TMP_Text>();
            if (text != null && !string.Equals(text.text, label, StringComparison.Ordinal))
            {
                text.text = label;
                var width = ItemButtonWidth(ItemFavoritesHeaderButton, 96f);
                PlaceItemButton(ItemFavoritesHeaderButton, 1082f - width, 30f, width, 52f);
            }
            ItemFavoritesHeaderButton.SetSelected(selected);
            SetItemActionColors(ItemFavoritesHeaderButton,
                selected ? UITheme.TealDk : UITheme.PaperDk,
                selected ? Color.white : UITheme.Ink);
        }

        private static void BuildItemSpacer(float height)
        {
            var spacer = UIF.Rect("ItemSpacer", GuiContent);
            UIF.LE(spacer.gameObject, -1f, height, 1f, 0f, -1f, height);
        }

        private static int CatalogFavoriteCount()
        {
            var count = 0;
            for (var i = 0; i < ItemEntries.Count; i++)
                if (IsFavorite(ItemEntries[i].Id)) count++;
            return count;
        }

        private static bool HasCatalogFavorites()
        {
            return CatalogFavoriteCount() > 0;
        }

        private static void ShowItemFavoritesPage()
        {
            ItemFavoritesPage = true;
            SetFavoritePageButtonStyle();
            ItemCategoryFilter = string.Empty;
            ItemSearchText = string.Empty;
            ItemSearchDirty = false;
            ItemSelectedId = string.Empty;
            ItemSelectedEntry = null;
            ItemCustomId = null;
            ItemSpecialArmed = false;
            RebuildContent();
        }

        private static void ShowItemPage()
        {
            ItemFavoritesPage = false;
            SetFavoritePageButtonStyle();
            RebuildContent();
        }

        private static void BuildItemFavoritesHeader()
        {
            var row = UIF.Rect("ItemFavoritesHeader", GuiContent);
            UIF.LE(row.gameObject, -1f, 34f, 1f, 0f, -1f, 34f);

            var back = ItemTextButton(row, "ItemFavoritesBack", "< " + Loc.T("Items"), ButtonStyle.Ghost,
                0f, 1f, 120f, 30f, ShowItemPage, UITheme.SizeSmall);
            PlaceItemButton(back, 0f, 1f, ItemButtonWidth(back), 30f);
            SetItemActionColors(back, new Color(0f, 0f, 0f, 0f), UITheme.Ink);

            // The favorites title is already carried by the tab row and the header button, so the page
            // header only needs a back control on the left and the saved count on the right.
            var favoriteCount = CatalogFavoriteCount();
            if (favoriteCount > 0)
            {
                var count = NativeFlowText(row, "ItemFavoritesCount", "★  " + favoriteCount, UITheme.SizeTiny,
                    UITheme.Gold, TextAlignmentOptions.Right, false);
                NoRaycast(count);
                UIF.At(count.Rect, new Vector2(1f, 1f), new Vector2(-2f, -5f), new Vector2(90f, 24f));
            }

            var divider = UIF.Rect("ItemFavoritesHeaderLine", row);
            var dividerImage = divider.gameObject.AddComponent<Image>();
            dividerImage.color = UITheme.WithAlpha(UITheme.Ink, 0.10f);
            dividerImage.raycastTarget = false;
            divider.anchorMin = new Vector2(0f, 0f);
            divider.anchorMax = new Vector2(1f, 0f);
            divider.pivot = new Vector2(0.5f, 0f);
            divider.anchoredPosition = Vector2.zero;
            divider.sizeDelta = new Vector2(0f, 1f);
        }

        private static void BuildItemFavoritesEmpty()
        {
            var empty = UIF.Rect("ItemFavoritesEmpty", GuiContent);
            // Fill the remaining content height so the hint sits in the middle of the page instead of
            // hugging the header when nothing is saved yet.
            UIF.LE(empty.gameObject, -1f, 360f, 1f, 1f, -1f, 360f);
            UIF.VLayout(empty.gameObject, 12f, UIF.Pad(0), TextAnchor.MiddleCenter, true, true, false, false);

            var glyph = UIF.Glyph(empty, "ItemFavoritesEmptyGlyph", GlyphId.StarEmpty, UITheme.InkSoft, 96f);
            UIF.LE(glyph.gameObject, 96f, 96f, 0f, 0f, 96f, 96f);
            var title = NativeFlowText(empty, "ItemFavoritesEmptyTitle", Loc.T("No favorites yet"), UITheme.SizeBody,
                UITheme.Ink, TextAlignmentOptions.Center, false);
            NoRaycast(title);
            UIF.LE(title.gameObject, -1f, 30f, 1f, 0f, 1f, 30f);
            var hint = NativeFlowText(empty, "ItemFavoritesEmptyHint",
                Loc.T("Tap the star on an item to save it here"), UITheme.SizeTiny, UITheme.InkSoft,
                TextAlignmentOptions.Center, false);
            NoRaycast(hint);
            UIF.LE(hint.gameObject, -1f, 20f, 1f, 0f, 1f, 20f);
        }

        private static void BuildItemTargets()
        {
            ItemTargets.Clear();
            Mayday.PlayerNet host = null;
            var local = Mirror.NetworkServer.localConnection;
            if (local != null && local.identity != null) host = local.identity.GetComponent<Mayday.PlayerNet>();
            if (host == null)
            {
                var all = Mayday.PlayerNet.All;
                if (all != null)
                {
                    for (var i = 0; i < all.Count; i++)
                    {
                        var candidate = all[i];
                        if (candidate != null && candidate.isLocalPlayer) { host = candidate; break; }
                    }
                }
            }
            if (Mirror.NetworkServer.activeHost && host != null) ItemTargets.Add(new GrantTarget { Key = "host", Name = Loc.T("Host (local)"), Player = host });
            foreach (var pair in Online.Where(x => x.Value != null && x.Value.SteamId != 0).OrderBy(x => x.Key.connectionId))
            {
                var player = GetLivePlayer(pair.Value.SteamId);
                if (player == null || player == host) continue;
                ItemTargets.Add(new GrantTarget
                {
                    Key = pair.Value.SteamId.ToString(),
                    Name = string.IsNullOrWhiteSpace(pair.Value.Name) ? Loc.T("Unnamed player") : pair.Value.Name,
                    Player = player
                });
            }
            if (ItemTargets.Count == 0 || !ItemTargets.Any(x => x.Key == SelectedGrantSteamId))
                SelectedGrantSteamId = ItemTargets.Count > 0 ? ItemTargets[0].Key : string.Empty;
        }

        private static void BuildItemTargetRow()
        {
            var control = NewNativeSettingRow(GuiContent, "ItemTarget", Loc.T("Target player"), string.Empty, 64f);
            var names = ItemTargets.Count > 0
                ? ItemTargets.Select(x => x.Name).ToArray()
                : new[] { "—" };
            var index = ItemTargets.FindIndex(x => x.Key == SelectedGrantSteamId);
            if (index < 0) index = 0;
            UIF.Selector(control, "ItemTargetSelector", (names), index,
                NativeIntAction(value =>
                {
                    if (value < 0 || value >= ItemTargets.Count) return;
                    SelectedGrantSteamId = ItemTargets[value].Key;
                }), 360f);

            var divider = UIF.Rect("ItemTargetDivider", control.parent);
            UIF.At(divider, UIF.TopLeft, new Vector2(0f, -63f), new Vector2(1116f, 1f));
            var dividerImage = divider.gameObject.AddComponent<Image>();
            dividerImage.color = UITheme.WithAlpha(UITheme.Teal, 0.55f);
            dividerImage.raycastTarget = false;
        }

        private static void BuildItemSearchRow()
        {
            ItemSearchRow = UIF.Rect("ItemSearchRow", GuiContent);
            UIF.LE(ItemSearchRow.gameObject, -1f, 64f, 1f, 0f, -1f, 64f);

            ItemSearchInput = UIF.Input(ItemSearchRow, "ItemSearchInput", ItemSearchText,
                Loc.T("Search by name or ID"), 48,
                NativeStringAction(value =>
                {
                    ItemSearchText = value ?? string.Empty;
                    // 输入停顿 1.5s 后才搜索；回车立即搜索。失焦不再触发。
                    ItemSearchDirty = true;
                    ItemSearchDue = Time.unscaledTime + 1.5f;
                }), 1000f, 52f);
            ItemSearchInput.onSubmit.AddListener(_ => ApplyItemSearchNow());
            UIF.At(ItemSearchInput.GetComponent<RectTransform>(), UIF.TopLeft, new Vector2(0f, -6f), new Vector2(1000f, 52f));
            ItemSearchInput.pointSize = UITheme.SizeBody;
            if (ItemSearchInput.textComponent != null) ItemSearchInput.textComponent.fontSize = UITheme.SizeBody;
            var searchPlaceholder = ItemSearchInput.placeholder as TMP_Text;
            if (searchPlaceholder != null) searchPlaceholder.fontSize = UITheme.SizeBody;

            var idToggle = ItemTextButton(ItemSearchRow, "ItemIdToggle", Loc.T("By ID"), ButtonStyle.Ghost,
                0f, 6f, 80f, 52f, ShowItemIdPopup, UITheme.SizeBody);
            var idToggleWidth = ItemButtonWidth(idToggle, 64f);
            PlaceItemButton(idToggle, 1092f - idToggleWidth, 6f, idToggleWidth, 52f);
            ItemSearchInput.GetComponent<RectTransform>().SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, 1080f - idToggleWidth);
            SetItemActionColors(idToggle, new Color(0f, 0f, 0f, 0f), UITheme.InkSoft);
        }

        private static void BuildItemIdRow()
        {
            ItemIdRow = UIF.Rect("ItemIdRow", GuiContent);
            UIF.LE(ItemIdRow.gameObject, -1f, 56f, 1f, 0f, -1f, 56f);
            ItemIdRow.gameObject.SetActive(false);

            var line = UIF.Rect("ItemIdLine", ItemIdRow);
            var lineImage = line.gameObject.AddComponent<Image>();
            lineImage.color = UITheme.WithAlpha(UITheme.Ink, 0.10f);
            lineImage.raycastTarget = false;
            UIF.At(line, UIF.TopLeft, new Vector2(0f, 0f), new Vector2(1092f, 1f));

            var label = NativeFlowText(ItemIdRow, "ItemIdLabel", Loc.T("Item ID"), UITheme.SizeBody, UITheme.Ink,
                TextAlignmentOptions.Left, false);
            NoRaycast(label);
            UIF.At(label.Rect, UIF.TopLeft, new Vector2(0f, -16f), new Vector2(140f, 32f));

            ItemIdInput = UIF.Input(ItemIdRow, "ItemIdInput", string.Empty, Loc.T("Enter item ID"), 64,
                NativeStringAction(_ => { }), 380f, 38f);
            UIF.At(ItemIdInput.GetComponent<RectTransform>(), UIF.TopLeft, new Vector2(520f, -9f), new Vector2(380f, 38f));
            ItemIdInput.pointSize = UITheme.SizeSmall;
            if (ItemIdInput.textComponent != null) ItemIdInput.textComponent.fontSize = UITheme.SizeSmall;
            var idPlaceholder = ItemIdInput.placeholder as TMP_Text;
            if (idPlaceholder != null) idPlaceholder.fontSize = UITheme.SizeSmall;

            var use = ItemTextButton(ItemIdRow, "ItemIdUse", Loc.T("Use"), ButtonStyle.Secondary,
                0f, 9f, 80f, 38f, ApplyItemIdInput, UITheme.SizeTiny);
            var cancel = ItemTextButton(ItemIdRow, "ItemIdCancel", Loc.T("Cancel"), ButtonStyle.Ghost,
                0f, 9f, 80f, 38f, () => ShowItemIdRow(false), UITheme.SizeTiny);
            var cancelWidth = ItemButtonWidth(cancel, 64f);
            var useWidth = ItemButtonWidth(use, 64f);
            var useX = 1092f - cancelWidth - useWidth - 8f;
            PlaceItemButton(use, useX, 9f, useWidth, 38f);
            PlaceItemButton(cancel, 1092f - cancelWidth, 9f, cancelWidth, 38f);
            UIF.At(ItemIdInput.GetComponent<RectTransform>(), UIF.TopLeft,
                new Vector2(520f, -9f), new Vector2(useX - 532f, 38f));
        }

        private static void ShowItemIdRow(bool open)
        {
            if (ItemSearchRow == null || ItemIdRow == null) return;
            ItemSearchRow.gameObject.SetActive(!open);
            ItemIdRow.gameObject.SetActive(open);
            if (open)
            {
                if (ItemIdInput != null)
                {
                    ItemIdInput.text = string.Empty;
                    ItemIdInput.ActivateInputField();
                }
            }
            else if (EventSystem.current != null)
            {
                EventSystem.current.SetSelectedGameObject(null);
            }
        }

        // 按 ID 弹窗提交：回车或输入停顿 1.5s 后应用，失焦不再触发。
        private static void CommitItemIdPopup()
        {
            ItemIdSearchDirty = false;
            var idValue = ItemIdPopupInput != null ? ItemIdPopupInput.text : string.Empty;
            ApplyItemId(idValue);
            CloseItemPopup();
        }

        private static void ApplyItemIdInput()
        {
            ApplyItemId(ItemIdInput != null ? ItemIdInput.text : string.Empty);
        }

        private static void ApplyItemId(string raw)
        {
            var id = (raw ?? string.Empty).Trim();
            if (id.Length == 0)
            {
                SetItemStatus(Loc.T("Please enter an item ID"), true);
                return;
            }
            if (id.Length > 128) id = id.Substring(0, 128);
            ItemEntry known = null;
            for (var i = 0; i < ItemEntries.Count; i++)
            {
                if (string.Equals(ItemEntries[i].Id, id, StringComparison.OrdinalIgnoreCase)) { known = ItemEntries[i]; break; }
            }
            if (known != null) SelectItem(known);
            else SelectCustomItem(id);
        }

        private static void BuildItemChipsRow()
        {
            var scroll = UIF.Scroll(GuiContent, "ItemChipsRow", out var content, pad: UIF.Pad(0));
            UIF.LE(scroll.gameObject, -1f, 58f, 1f, 0f, -1f, 58f);
            scroll.horizontal = true;
            scroll.vertical = false;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 30f;
            if (scroll.verticalScrollbar != null) scroll.verticalScrollbar.gameObject.SetActive(false);
            UIF.Stretch(scroll.viewport, 0f, 0f, 0f, 0f);
            if (scroll.viewport.GetComponent<RectMask2D>() == null)
                scroll.viewport.gameObject.AddComponent<RectMask2D>();
            // UIF.Scroll creates a VerticalLayoutGroup. LayoutGroup disallows another layout group,
            // even when disabled: give horizontal chips a fresh content root instead of mixing both.
            var verticalContent = content;
            content = UIF.Rect("HorizontalChipsContent", scroll.viewport);
            scroll.content = content;
            verticalContent.gameObject.SetActive(false);
            UnityEngine.Object.Destroy(verticalContent.gameObject);
            UIF.HLayout(content.gameObject, 4f, UIF.Pad(6, 6, 7, 7), TextAnchor.MiddleLeft,
                true, true, false, false);
            var fitter = content.GetComponent<ContentSizeFitter>();
            if (fitter == null) fitter = content.gameObject.AddComponent<ContentSizeFitter>();
            fitter.enabled = true;
            fitter.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
            fitter.verticalFit = ContentSizeFitter.FitMode.Unconstrained;
            content.anchorMin = new Vector2(0f, 0f);
            content.anchorMax = new Vector2(0f, 1f);
            content.pivot = new Vector2(0f, 1f);
            content.anchoredPosition = Vector2.zero;
            content.sizeDelta = Vector2.zero;
            ItemChipButtons.Clear();
            ItemChipValues.Clear();

            for (var i = 0; i < ItemChipDefinitions.Length; i++)
            {
                var value = ItemChipDefinitions[i];
                var captured = value;
                var label = value.Length == 0 ? Loc.T("All") : ItemCategoryLabel(value);
                var button = UIF.Button(content, "ItemChip." + (value.Length == 0 ? "All" : value), label,
                    NativeAction(() =>
                    {
                        ItemCategoryFilter = captured;
                        UpdateItemChipStyles();
                        RefreshItemGrid();
                        // 官方 UIButton 在 Highlighted/Selected 状态会给底色叠 Lerp(bgSelected, white, 0.12)，
                        // 分类 chip 一直保持焦点就会像被一层白膜盖住；点完把焦点交还，让它回到实心青色。
                        ReleaseItemChipFocus();
                    }), ButtonStyle.Tab, 64f, 44f, new GlyphId?(), UITheme.SizeSmall, -1f);
                var buttonLayout = button.GetComponent<HorizontalLayoutGroup>();
                var padding = buttonLayout != null ? buttonLayout.padding.horizontal : 32f;
                var width = ItemButtonWidth(button, 64f, padding);
                UIF.LE(button.gameObject, width, 44f, 0f, 0f, width, 44f);
                TrackItemHoverButton(button);
                ItemChipButtons.Add(button);
                ItemChipValues.Add(value);
            }
        }

        private static void UpdateItemChipStyles()
        {
            for (var i = 0; i < ItemChipButtons.Count && i < ItemChipValues.Count; i++)
            {
                var selected = string.Equals(ItemChipValues[i], ItemCategoryFilter, StringComparison.Ordinal);
                ItemChipButtons[i].SetSelected(selected);
            }
        }

        // 分类 chip 是“选中即筛选”的按钮，不需要长期持有键盘焦点：
        // 交还焦点后 UIButton 从 Selected 状态回到 Normal，底色恢复为纯 bgSelected，也不再有选中环。
        private static void ReleaseItemChipFocus()
        {
            var eventSystem = EventSystem.current;
            if (eventSystem == null) return;
            var current = eventSystem.currentSelectedGameObject;
            if (current == null) return;
            for (var i = 0; i < ItemChipButtons.Count; i++)
            {
                var chip = ItemChipButtons[i];
                if (chip != null && chip.gameObject == current)
                {
                    eventSystem.SetSelectedGameObject(null);
                    return;
                }
            }
        }

        private static void BuildItemGrid()
        {
            ItemGridScroll = UIF.Scroll(GuiContent, "ItemGridScroll", out ItemGridRoot, pad: UIF.Pad(0));
            var initialHeight = ItemGridPadding * 2f + ItemGridVisibleRows * ItemTileHeight + (ItemGridVisibleRows - 1) * ItemRowGap;
            UIF.LE(ItemGridScroll.gameObject, -1f, initialHeight, 1f, 0f, -1f, initialHeight);
            ItemGridScroll.horizontal = false;
            ItemGridScroll.vertical = true;
            ItemGridScroll.movementType = ScrollRect.MovementType.Clamped;
            ItemGridScroll.scrollSensitivity = 30f;
            // Keep the viewport width stable when filtering hides the native scrollbar.
            ItemGridScroll.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.AutoHide;

            const float scrollbarWidth = 8f;
            const float scrollbarInset = 5f;
            const float scrollbarGap = 8f;
            var viewport = ItemGridScroll.viewport;
            UIF.Stretch(viewport, 0f, 0f, scrollbarWidth + scrollbarInset + scrollbarGap, 0f);
            var scrollbar = ItemGridScroll.verticalScrollbar;
            if (scrollbar != null)
            {
                var scrollbarRect = scrollbar.GetComponent<RectTransform>();
                scrollbarRect.SetParent(ItemGridScroll.transform, false);
                scrollbarRect.anchorMin = new Vector2(1f, 0f);
                scrollbarRect.anchorMax = Vector2.one;
                scrollbarRect.offsetMin = new Vector2(-(scrollbarWidth + scrollbarInset), ItemGridPadding);
                scrollbarRect.offsetMax = new Vector2(-scrollbarInset, -ItemGridPadding);
                scrollbarRect.SetAsLastSibling();
                foreach (var graphic in scrollbar.GetComponentsInChildren<Graphic>(true))
                    graphic.raycastTarget = true;
            }
            // The grid places its rows explicitly, so disable the factory's list layout.
            var layout = ItemGridRoot.GetComponent<VerticalLayoutGroup>();
            if (layout != null) layout.enabled = false;
            var fitter = ItemGridRoot.GetComponent<ContentSizeFitter>();
            if (fitter != null) fitter.enabled = false;
            ItemGridRoot.anchorMin = new Vector2(0f, 1f);
            ItemGridRoot.anchorMax = new Vector2(1f, 1f);
            ItemGridRoot.pivot = new Vector2(0.5f, 1f);
            ItemGridRoot.anchoredPosition = Vector2.zero;
            ItemGridRoot.sizeDelta = new Vector2(0f, initialHeight);
        }

        private static void FitItemGrid()
        {
            if (ItemGridScroll == null || ItemGridRoot == null || ItemDockDivider == null || GuiContent == null) return;
            var grid = ItemGridScroll.GetComponent<RectTransform>();
            // Measure in the shared content space: the grid's own height must not feed back into its budget.
            var gridTop = GuiContent.InverseTransformPoint(grid.TransformPoint(new Vector3(0f, grid.rect.yMax, 0f))).y;
            var dividerTop = GuiContent.InverseTransformPoint(ItemDockDivider.TransformPoint(
                new Vector3(0f, ItemDockDivider.rect.yMax, 0f))).y;
            var availableHeight = Mathf.Min(gridTop - GuiContent.rect.yMin,
                gridTop - dividerTop - ItemGridPadding);
            // 三行必须完整、第四行一点都不能露头：视口高度取“第三行底部”和“第四行顶部”之间的中点。
            // 这些数值都由网格真实使用的 ItemGridPadding / ItemTileHeight / ItemRowGap 推出，
            // 行数与字号变化（其他语言）时会自动跟着算。
            var rowCount = ItemGridRows.Count;
            var thirdRowBottom = ItemGridPadding + (ItemGridVisibleRows - 1) * (ItemTileHeight + ItemRowGap) + ItemTileHeight;
            var fourthRowTop = ItemGridPadding + ItemGridVisibleRows * (ItemTileHeight + ItemRowGap);
            var allRowsHeight = rowCount == 0 ? 48f : ItemGridPadding * 2f + rowCount * ItemTileHeight +
                Mathf.Max(0, rowCount - 1) * ItemRowGap;
            var desiredHeight = rowCount > ItemGridVisibleRows
                ? Mathf.Floor((thirdRowBottom + fourthRowTop) * 0.5f)
                : allRowsHeight;
            var viewportHeight = Mathf.Min(desiredHeight, Mathf.Max(1f, availableHeight - ItemGridBottomSafetyInset));
            var element = grid.GetComponent<LayoutElement>();
            if (element != null && !Mathf.Approximately(element.preferredHeight, viewportHeight))
            {
                element.minHeight = element.preferredHeight = viewportHeight;
                LayoutRebuilder.ForceRebuildLayoutImmediate(GuiContent);
            }

            for (var index = 0; index < ItemGridRows.Count; index++)
            {
                var row = ItemGridRows[index];
                row.anchoredPosition = new Vector2(0f, -(ItemGridPadding + index * (ItemTileHeight + ItemRowGap)));
                row.sizeDelta = new Vector2(-2f * ItemGridPadding, ItemTileHeight);
            }
            var rows = ItemGridRows.Count;
            var contentHeight = rows == 0 ? 48f : ItemGridPadding * 2f + rows * ItemTileHeight +
                Mathf.Max(0, rows - 1) * ItemRowGap;
            ItemGridRoot.sizeDelta = new Vector2(0f, contentHeight);
        }

        // 回车 / 1.5s 停顿后的立即搜索（blur 不再参与）。
        private static void ApplyItemSearchNow()
        {
            if (ItemSearchInput != null) ItemSearchText = ItemSearchInput.text ?? string.Empty;
            ItemSearchDirty = false;
            RefreshItemGrid();
        }

        private static void RefreshItemGrid()
        {
            if (ItemGridRoot == null) return;
            for (var i = ItemGridRoot.childCount - 1; i >= 0; i--)
            {
                var child = ItemGridRoot.GetChild(i).gameObject;
                child.SetActive(false);
                UnityEngine.Object.Destroy(child);
            }
            ItemTileViews.Clear();
            ItemGridRows.Clear();

            if (ItemGridScroll != null) ItemGridScroll.StopMovement();
            ItemGridRoot.anchoredPosition = Vector2.zero;
            var filtered = new List<ItemEntry>();
            for (var i = 0; i < ItemEntries.Count; i++)
                if (ItemMatchesFilter(ItemEntries[i])) filtered.Add(ItemEntries[i]);

            var rowCount = Mathf.CeilToInt(filtered.Count / (float)ItemGridColumns);
            if (filtered.Count == 0)
            {
                if (ItemFavoritesPage && !HasCatalogFavorites())
                {
                    BuildItemFavoritesEmpty();
                    return;
                }
                var empty = NativeFlowText(ItemGridRoot, "ItemGridEmpty", Loc.T("No matching items"),
                    UITheme.SizeSmall, UITheme.InkSoft, TextAlignmentOptions.Center, false);
                empty.Rect.anchorMin = new Vector2(0f, 1f);
                empty.Rect.anchorMax = Vector2.one;
                empty.Rect.offsetMin = new Vector2(0f, -48f);
                empty.Rect.offsetMax = Vector2.zero;
                FitItemGrid();
                return;
            }

            for (var r = 0; r < rowCount; r++)
            {
                var row = UIF.Rect("ItemRow." + r, ItemGridRoot);
                row.anchorMin = new Vector2(0f, 1f);
                row.anchorMax = new Vector2(1f, 1f);
                row.pivot = new Vector2(0.5f, 1f);
                row.anchoredPosition = new Vector2(0f, -(ItemGridPadding + r * (ItemTileHeight + ItemRowGap)));
                row.sizeDelta = new Vector2(0f, ItemTileHeight);
                ItemGridRows.Add(row);
                for (var c = 0; c < ItemGridColumns; c++)
                {
                    var index = r * ItemGridColumns + c;
                    if (index >= filtered.Count) break;
                    CreateItemTile(row, filtered[index], c);
                }
            }

            LayoutRebuilder.ForceRebuildLayoutImmediate(GuiContent);
            FitItemGrid();
            if (string.IsNullOrEmpty(ItemSelectedId) && string.IsNullOrEmpty(ItemCustomId))
                SelectItem(filtered[0]);
            else
                UpdateItemTileSelection();
        }

        private static bool ItemMatchesFilter(ItemEntry entry)
        {
            if (entry == null) return false;
            if (ItemFavoritesPage) return IsFavorite(entry.Id);
            if (!string.IsNullOrEmpty(ItemCategoryFilter) &&
                !string.Equals(entry.Category.ToString(), ItemCategoryFilter, StringComparison.Ordinal)) return false;
            if (string.IsNullOrWhiteSpace(ItemSearchText)) return true;
            var value = ItemSearchText.Trim();
            return Contains(entry.Name, value) || Contains(entry.Id, value) || Contains(ItemCategoryLabel(entry.Category.ToString()), value);
        }

        private static bool Contains(string source, string value)
        {
            return !string.IsNullOrEmpty(source) && source.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void CreateItemTile(Transform parent, ItemEntry entry, int column)
        {
            var stage = "button-call";
            try
            {
                var button = UIF.Button(parent, "ItemTile." + entry.Id, string.Empty,
                    NativeAction(() => SelectItem(entry)), ButtonStyle.Secondary, 0f, ItemTileHeight,
                    new GlyphId?(), UITheme.SizeSmall, -1f);
                stage = "button-layout";
                var visual = button.GetComponent<RectTransform>();
                UIF.IgnoreLayout(button.gameObject);
                visual.anchorMin = new Vector2(column / (float)ItemGridColumns, 0f);
                visual.anchorMax = new Vector2((column + 1f) / ItemGridColumns, 1f);
                visual.offsetMin = new Vector2(column * ItemColumnGap / ItemGridColumns, 0f);
                visual.offsetMax = new Vector2(-(ItemGridColumns - 1 - column) * ItemColumnGap / ItemGridColumns, 0f);
                // Keep item art independent of UIButton.Icon: native foreground transitions tint Icon.
                if (button.Label != null) button.Label.gameObject.SetActive(false);
                if (button.Bg != null) button.Bg.raycastPadding = Vector4.zero;
                TrackItemHoverButton(button);

                stage = "icon";
                var sprite = GetItemIcon(entry.Id);
                if (sprite != null)
                {
                    var image = UIF.Image(visual, "Icon", sprite, Color.white, true);
                    image.raycastTarget = false;
                    image.preserveAspect = true;
                    PositionItemTileIcon(image.rectTransform);
                }
                else
                {
                    var initials = GetItemInitials(entry);
                    var fallback = NativeFlowText(visual, "IconFallback", initials, 18f, UITheme.InkSoft,
                        TextAlignmentOptions.Center, false);
                    NoRaycast(fallback);
                    PositionItemTileIcon(fallback.Rect);
                }

                // The native background is the sole hit surface; drag events still bubble to ScrollRect.
                stage = "name";
                var name = NativeFlowText(visual, "Name", entry.Name, UITheme.SizeTiny, UITheme.InkSoft,
                    TextAlignmentOptions.Center, false);
                NoRaycast(name);
                name.Rect.anchorMin = new Vector2(0f, 0.09f);
                name.Rect.anchorMax = new Vector2(1f, 0.38f);
                name.Rect.offsetMin = new Vector2(4f, 0f);
                name.Rect.offsetMax = new Vector2(-4f, 0f);
                var nameText = name.GetComponent<TMP_Text>();
                if (nameText != null)
                {
                    nameText.enableWordWrapping = false;
                    nameText.overflowMode = TextOverflowModes.Ellipsis;
                    nameText.richText = false;
                }

                stage = "check";
                var check = NativeFlowText(visual, "Check", "✓", 18f, UITheme.Teal, TextAlignmentOptions.Center, false);
                NoRaycast(check);
                UIF.IgnoreLayout(check.gameObject);
                UIF.At(check.Rect, new Vector2(1f, 1f), new Vector2(-4f, -8f), new Vector2(20f, 20f));
                check.gameObject.SetActive(false);

                stage = "favorite-star";
                var favorite = NativeFlowText(visual, "Favorite", "★", 16f, UITheme.Gold, TextAlignmentOptions.Center, false);
                NoRaycast(favorite);
                UIF.At(favorite.Rect, new Vector2(1f, 1f), new Vector2(-4f, -8f), new Vector2(22f, 22f));
                favorite.gameObject.SetActive(false);

                if (entry.Special)
                {
                    stage = "badge";
                    var badge = NativeFlowText(visual, "Special", Loc.T("Special"), UITheme.SizeTiny, UITheme.Orange,
                        TextAlignmentOptions.Left, false);
                    NoRaycast(badge);
                    UIF.IgnoreLayout(badge.gameObject);
                    UIF.At(badge.Rect, UIF.TopLeft, new Vector2(8f, -8f), new Vector2(72f, 18f));
                    if (badge.Tmp != null)
                    {
                        badge.Tmp.enableAutoSizing = true;
                        badge.Tmp.fontSizeMax = UITheme.SizeTiny;
                        badge.Tmp.fontSizeMin = Mathf.Max(9f, UITheme.SizeTiny * 0.75f);
                        badge.Tmp.enableWordWrapping = false;
                        badge.Tmp.overflowMode = TextOverflowModes.Ellipsis;
                    }
                }

                ItemTileViews[entry.Id] = new ItemTileView
                {
                    Button = button,
                    Name = nameText,
                    Check = check.GetComponent<TMP_Text>(),
                    Favorite = favorite.GetComponent<TMP_Text>(),
                };
            }
            catch (Exception e)
            {
                Log?.LogError("[MaydayHostControl] item tile failed stage=" + stage + " id=" + entry.Id + " " + e);
                throw;
            }
        }

        private static void PositionItemTileIcon(RectTransform icon)
        {
            icon.anchorMin = new Vector2(0.5f, 0.39f);
            icon.anchorMax = new Vector2(0.5f, 0.95f);
            icon.offsetMin = new Vector2(-32f, 0f);
            icon.offsetMax = new Vector2(32f, 0f);
        }

        private static GameObject GetItemPointerHit()
        {
            var eventSystem = EventSystem.current;
            if (!GuiVisible || GuiTab != ItemsTabIndex ||
                !Application.isFocused || eventSystem == null ||
                !NativeInput.TryGetCursorPosition(out var position) ||
                position.x < 0f || position.x >= Screen.width || position.y <= 0f || position.y > Screen.height)
                return null;

            if (ItemTilePointer == null || ItemTileEventSystem != eventSystem)
            {
                ItemTileEventSystem = eventSystem;
                ItemTilePointer = new PointerEventData(eventSystem);
                ItemTileRaycastHits = new System.Collections.Generic.List<RaycastResult>();
            }

            // Resolve the topmost UI hit even when the input module has not sent PointerExit.
            ItemTilePointer.position = position;
            eventSystem.RaycastAll(ItemTilePointer, ItemTileRaycastHits);
            GameObject hit = null;
            for (var i = 0; i < ItemTileRaycastHits.Count; i++)
            {
                hit = ItemTileRaycastHits[i].gameObject;
                if (hit != null) break;
            }
            ItemTileRaycastHits.Clear();
            return hit;
        }

        private static void RefreshItemPointerVisuals()
        {
            if (ItemHoverButtons.Count == 0 && (!GuiVisible || GuiTab != ItemsTabIndex)) return;
            var hit = GetItemPointerHit();
            var hoveredButton = hit != null ? hit.GetComponentInParent<UIButton>() : null;
            if (hoveredButton != null && !ItemHoverButtons.Contains(hoveredButton)) hoveredButton = null;
            var hoveredSelector = hit != null ? hit.GetComponentInParent<UISelector>() : null;
            if (hoveredSelector != ItemDeliveryDestSelector) hoveredSelector = null;

            var eventSystem = EventSystem.current;
            var selectedObject = eventSystem != null ? eventSystem.currentSelectedGameObject : null;
            // Native pointer enter can also take focus. Drop pointer-owned focus on exit,
            // without clearing keyboard focus on a different control.
            if (selectedObject != null &&
                ((ItemPointerButton != null && ItemPointerButton != hoveredButton && selectedObject == ItemPointerButton.gameObject) ||
                 (ItemPointerSelector != null && ItemPointerSelector != hoveredSelector && selectedObject == ItemPointerSelector.gameObject)))
            {
                eventSystem.SetSelectedGameObject(null);
                selectedObject = eventSystem.currentSelectedGameObject;
            }
            // Reconcile missing native exits (overlay, focus loss, scroll) through the public handler.
            if (ItemPointerButton != null && ItemPointerButton != hoveredButton && ItemTilePointer != null)
                ItemPointerButton.OnPointerExit(ItemTilePointer);
            ItemPointerButton = hoveredButton;
            ItemPointerSelector = hoveredSelector;
            for (var i = ItemHoverButtons.Count - 1; i >= 0; i--)
            {
                var button = ItemHoverButtons[i];
                if (button == null) ItemHoverButtons.RemoveAt(i);
            }
        }

        private static bool IsItemTileSelected(string id) => string.IsNullOrEmpty(ItemCustomId) &&
            string.Equals(id, ItemSelectedId, StringComparison.Ordinal);

        private static void UpdateItemTileButtonSelection(string id, ItemTileView view)
        {
            if (view.Button != null) view.Button.SetSelected(IsItemTileSelected(id));
        }

        private static void UpdateItemTileSelection()
        {
            foreach (var pair in ItemTileViews)
            {
                var selected = IsItemTileSelected(pair.Key);
                UpdateItemTileButtonSelection(pair.Key, pair.Value);
                if (pair.Value.Name != null) pair.Value.Name.color = selected ? Color.white : UITheme.InkSoft;
                if (pair.Value.Check != null) pair.Value.Check.gameObject.SetActive(selected);
                if (pair.Value.Favorite != null)
                    pair.Value.Favorite.gameObject.SetActive(!selected && IsFavorite(pair.Key));
            }
        }

        private static void SelectItem(ItemEntry entry)
        {
            if (entry == null) return;
            ItemCustomId = null;
            ItemSelectedId = entry.Id;
            ItemSelectedEntry = entry;
            ItemSpecialArmed = false;
            UpdateItemTileSelection();
            UpdateItemDock();
        }

        private static void SelectCustomItem(string id)
        {
            ItemCustomId = id;
            ItemSelectedId = string.Empty;
            ItemSelectedEntry = null;
            ItemSpecialArmed = false;
            UpdateItemTileSelection();
            UpdateItemDock();
        }

        private static void BuildItemDock()
        {
            if (GuiCardRoot == null || GuiFooterRoot == null) return;

            var line = UIF.Rect("ItemDockDivider", GuiCardRoot);
            var lineImage = line.gameObject.AddComponent<Image>();
            lineImage.color = UITheme.WithAlpha(UITheme.Ink, 0.10f);
            lineImage.raycastTarget = false;
            UIF.At(line, UIF.TopLeft, new Vector2(32f, -702f), new Vector2(1116f, 1f));
            ItemDockDivider = line;

            ItemDockRoot = UIF.Rect("ItemDock", GuiCardRoot);
            UIF.At(ItemDockRoot, UIF.TopLeft, new Vector2(32f, -714f), new Vector2(1116f, 64f));
            var dock = ItemDockRoot;
            UIF.HLayout(dock.gameObject, 12f, UIF.Pad(12, 0, 0, 0), TextAnchor.MiddleLeft,
                true, true, false, false);

            ItemDockIconRoot = UIF.Rect("ItemDockIcon", dock);
            UIF.LE(ItemDockIconRoot.gameObject, 40f, 40f, 0f, 0f, 40f, 40f);
            ItemDockIcon = ItemDockIconRoot.gameObject.AddComponent<Image>();
            ItemDockIcon.raycastTarget = false;
            ItemDockIcon.preserveAspect = true;
            ItemDockIcon.enabled = false;
            var fallback = NativeFlowText(ItemDockIconRoot, "Fallback", "?", 20f, UITheme.InkFaint,
                TextAlignmentOptions.Center, false);
            NoRaycast(fallback);
            UIF.At(fallback.Rect, UIF.TopLeft, Vector2.zero, new Vector2(40f, 40f));
            ItemDockIconFallback = fallback.GetComponent<TMP_Text>();

            var info = UIF.Rect("ItemDockInfo", dock);
            UIF.LE(info.gameObject, 0f, 54f, 1f, 0f, 0f, 54f);
            UIF.VLayout(info.gameObject, 0f, UIF.Pad(0), TextAnchor.MiddleLeft, true, true, false, false);
            var name = NativeFlowText(info, "ItemDockName", string.Empty, UITheme.SizeBody, UITheme.Ink,
                TextAlignmentOptions.Left, false);
            var meta = NativeFlowText(info, "ItemDockMeta", string.Empty, UITheme.SizeTiny, UITheme.InkSoft,
                TextAlignmentOptions.Left, false);
            UIF.LE(name.gameObject, 0f, 30f, 1f, 0f, 0f, 30f);
            UIF.LE(meta.gameObject, 0f, 20f, 1f, 0f, 0f, 20f);
            NoRaycast(name);
            NoRaycast(meta);
            ItemDockName = name.GetComponent<TMP_Text>();
            ItemDockMeta = meta.GetComponent<TMP_Text>();
            ItemDockName.enableAutoSizing = true;
            ItemDockName.fontSizeMax = UITheme.SizeBody;
            ItemDockName.fontSizeMin = UITheme.SizeSmall * 0.7f;
            ItemDockName.enableWordWrapping = false;
            ItemDockName.overflowMode = TextOverflowModes.Truncate;
            ItemDockMeta.enableAutoSizing = true;
            ItemDockMeta.fontSizeMax = UITheme.SizeTiny;
            ItemDockMeta.fontSizeMin = UITheme.SizeTiny * 0.7f;
            ItemDockMeta.enableWordWrapping = false;
            ItemDockMeta.overflowMode = TextOverflowModes.Truncate;

            ItemDockFavoriteButton = UIF.Button(dock, "ItemDockFavorite", string.Empty,
                NativeAction(ToggleSelectedFavorite), ButtonStyle.Ghost, 54f, 44f,
                new GlyphId?(), UITheme.SizeSmall, -1f);
            UIF.LE(ItemDockFavoriteButton.gameObject, 54f, 44f, 0f, 0f, 54f, 44f);
            TrackItemHoverButton(ItemDockFavoriteButton);
            SetItemActionColors(ItemDockFavoriteButton, new Color(0f, 0f, 0f, 0f), UITheme.InkFaint);
            BuildItemDockFavoriteGlyphs(ItemDockFavoriteButton.transform);

            ItemDeliverySettingsButton = UIF.Button(GuiFooterRoot, "ItemDeliverySettings", Loc.T("Delivery settings"),
                NativeAction(ShowItemDeliveryPopup), ButtonStyle.Ghost, 0f, 48f,
                new GlyphId?(GlyphId.Gear), -1f, -1f);
            // 宽度不再拉满：由 FitItemDeliverySettingsWidth 按当前语言文案算，基准取“关闭面板”的实际宽度。
            // 右边放一个弹性占位，把这个按钮钉在页脚左端，“关闭面板”仍在右端。
            UIF.LE(ItemDeliverySettingsButton.gameObject, 0f, 48f, 0f, 0f, 0f, 48f);
            ItemDeliverySettingsButton.transform.SetSiblingIndex(0);
            ItemDeliveryFooterSpacer = UIF.Rect("ItemDeliveryFooterSpacer", GuiFooterRoot);
            UIF.LE(ItemDeliveryFooterSpacer.gameObject, 0f, 1f, 1f, 0f, 0f, 1f);
            ItemDeliveryFooterSpacer.SetSiblingIndex(1);
            TrackItemHoverButton(ItemDeliverySettingsButton);
            if (ItemDeliverySettingsButton.Bg != null) ItemDeliverySettingsButton.Bg.raycastTarget = true;
            SetItemActionColors(ItemDeliverySettingsButton, Color.clear, UITheme.InkSoft);
            ItemDeliverySummaryLabel = ItemDeliverySettingsButton.GetComponentInChildren<TMP_Text>();
            if (ItemDeliverySummaryLabel != null)
            {
                ItemDeliverySummaryLabel.enableAutoSizing = false;
                ItemDeliverySummaryLabel.fontSize = UITheme.SizeTiny;
                ItemDeliverySummaryLabel.enableWordWrapping = false;
                ItemDeliverySummaryLabel.overflowMode = TextOverflowModes.Ellipsis;
                ItemDeliverySummaryLabel.margin = new Vector4(0f, 0f, 4f, 0f);
                ItemDeliverySummaryLabel.raycastTarget = false;
            }

            ItemSpawnButton = UIF.Button(dock, "ItemSpawn", Loc.T("Spawn {0}", ItemQuantity),
                NativeAction(SpawnSelectedItem), ButtonStyle.Primary, 240f, 52f,
                new GlyphId?(), UITheme.SizeSmall, -1f);
            UIF.LE(ItemSpawnButton.gameObject, 240f, 52f, 0f, 0f, 0f, 52f);
            TrackItemHoverButton(ItemSpawnButton);
            SetItemActionColors(ItemSpawnButton, UITheme.Navy, Color.white);
            ItemSpawnButton.fgDisabled = UITheme.InkSoft;
            ItemSpawnButton.bgDisabled = UITheme.PaperDk;
        }

        private static void BuildItemDockFavoriteGlyphs(Transform dock)
        {
            // Keep sprites centred inside the layout-owned favourite button.
            const float iconSize = 30f;
            var size = new Vector2(iconSize, iconSize);

            ItemDockFavoriteEmptyIcon = UIF.Glyph(dock, "ItemDockFavoriteEmpty", GlyphId.StarEmpty,
                UITheme.InkFaint, iconSize);
            UIF.IgnoreLayout(ItemDockFavoriteEmptyIcon.gameObject);
            UIF.At(ItemDockFavoriteEmptyIcon.rectTransform, new Vector2(0.5f, 0.5f), Vector2.zero, size);
            ItemDockFavoriteEmptyIcon.raycastTarget = false;
            ItemDockFavoriteEmptyIcon.preserveAspect = true;

            ItemDockFavoriteFullIcon = UIF.Glyph(dock, "ItemDockFavoriteFull", GlyphId.Star,
                UITheme.Gold, iconSize);
            UIF.IgnoreLayout(ItemDockFavoriteFullIcon.gameObject);
            UIF.At(ItemDockFavoriteFullIcon.rectTransform, new Vector2(0.5f, 0.5f), Vector2.zero, size);
            ItemDockFavoriteFullIcon.raycastTarget = false;
            ItemDockFavoriteFullIcon.preserveAspect = true;
            ItemDockFavoriteFullIcon.gameObject.SetActive(false);
        }

        private static void UpdateItemDeliverySummary()
        {
            if (ItemDeliverySummaryLabel == null) return;
            var destination = ItemDestination == 1 ? Loc.T("Ground") : Loc.T("Backpack");
            var summary = Loc.T("{0} items", ItemQuantity) + " · " + destination + " · " + CurrentItemTargetName();
            ItemDeliverySummaryLabel.richText = false;
            ItemDeliverySummaryLabel.text = summary;
            if (ItemDeliverySettingsButton != null && ItemDeliverySettingsButton.Label != null)
                ItemDeliverySettingsButton.Label.Align = TextAlignmentOptions.Left;
            FitItemDeliverySettingsWidth();
        }

        // 发放入口按钮：基准宽度跟“关闭面板”按钮的实际宽度一致（不写死），再按当前语言文案自适应增长。
        private static void FitItemDeliverySettingsWidth()
        {
            var button = ItemDeliverySettingsButton;
            if (button == null || ItemDeliverySummaryLabel == null) return;

            var baseWidth = 220f;
            var closeRect = CloseFooterButton != null ? CloseFooterButton.GetComponent<RectTransform>() : null;
            if (closeRect != null && closeRect.rect.width > 1f) baseWidth = closeRect.rect.width;

            // 先让 TMP 按当前文案真算一次宽度：GetPreferredValues 对中英混排会偏小，
            // 用 preferredWidth 兜底，保证按钮宽度一定覆盖完整文字（不允许省略号）。
            ItemDeliverySummaryLabel.ForceMeshUpdate();
            var textWidth = Mathf.Max(
                ItemDeliverySummaryLabel.preferredWidth,
                ItemDeliverySummaryLabel.GetPreferredValues(ItemDeliverySummaryLabel.text, 3.4028235E+38f, 48f).x);
            if (textWidth <= 1f) textWidth = 0f;

            // 官方 UIF.Button 的标签位：左 18 + 图标字号*1.15 + 10，右 14；再留 20 余量。
            var labelFont = ItemDeliverySummaryLabel.fontSize > 1f ? ItemDeliverySummaryLabel.fontSize : UITheme.SizeTiny;
            var inset = 18f + labelFont * 2.15f + 10f + 14f + 20f;
            var width = Mathf.Ceil(Mathf.Max(baseWidth, textWidth + inset));

            var footerWidth = GuiFooterRoot != null && GuiFooterRoot.rect.width > 1f ? GuiFooterRoot.rect.width : 1100f;
            width = Mathf.Min(width, Mathf.Max(baseWidth, footerWidth - baseWidth - 24f));

            var rect = button.GetComponent<RectTransform>();
            if (rect == null) return;
            var layout = button.GetComponent<LayoutElement>();
            var unchanged = Mathf.Abs(rect.sizeDelta.x - width) < 0.5f
                && (layout == null || Mathf.Abs(layout.preferredWidth - width) < 0.5f);
            if (unchanged) return;
            rect.sizeDelta = new Vector2(width, 48f);
            UIF.LE(button.gameObject, width, 48f, 0f, 0f, width, 48f);
        }

        // 发放设置：外壳与行照官方 DialogScreen / ListScreen 的几何复刻——
        // 卡片 760 宽、圆角 24；Head 104 高（y -26），标题 38pt，关闭按钮 52pt 贴右上；
        // 内容从 y=138 起；行用官方 SettingsScreen.RowBase（440 宽控件槽）；页脚是官方 DialogScreen 的两枚 62 高按钮。
        private static void ShowItemDeliveryPopup()
        {
            if (ItemSearchInput != null) ItemSearchInput.DeactivateInputField();
            if (EventSystem.current != null) EventSystem.current.SetSelectedGameObject(null);

            const float popupWidth = 760f;
            const float contentLeft = 30f;
            const float contentTop = ItemPopupContentTop;
            const float rowWidth = popupWidth - ItemPopupSideL - ItemPopupSideR;
            const float rowHeight = 64f;
            const float rowGap = 6f;
            const float controlW = 420f;
            const float controlH = 52f;
            const float identityH = 88f;
            const float footerH = 62f;

            var entry = GetSelectedItemEntry();
            var id = GetSelectedItemId();
            if (entry == null && !string.IsNullOrEmpty(id))
                entry = ItemEntries.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal));

            var firstRowTop = contentTop + identityH + 12f;
            var popupHeight = firstRowTop + rowHeight * 3f + rowGap * 2f + 24f + footerH + 30f;
            var panel = OpenItemPopup("ItemDeliveryPopup", popupWidth, popupHeight, Loc.T("Delivery settings"));

            BuildDeliveryIdentity(panel, entry, id, contentLeft, contentTop, rowWidth, identityH);

            var targetSlot = AddDeliverySettingRow(panel, "DeliveryTarget", Loc.T("Target player"), firstRowTop, contentLeft, rowWidth);
            ItemDeliveryTargetControl = panel;
            if (ItemTargets.Count > 1)
            {
                ItemDeliveryTargetButton = UIF.Button(targetSlot, "DeliveryTargetButton", CurrentItemTargetName(),
                    NativeAction(ShowDeliveryTargetPopup), ButtonStyle.Secondary, controlW, controlH,
                    new GlyphId?(), UITheme.SizeBody, -1f);
                UIF.LE(ItemDeliveryTargetButton.gameObject, controlW, controlH, 0f, 0f, controlW, controlH);
                TrackItemHoverButton(ItemDeliveryTargetButton);
                ItemDeliveryTargetLabel = ItemDeliveryTargetButton.Label != null ? ItemDeliveryTargetButton.Label.Tmp : null;
            }
            else
            {
                var targetText = UIF.Text(targetSlot, "DeliveryTargetValue",
                    ItemTargets.Count > 0 ? CurrentItemTargetName() : Loc.T("No target"),
                    UITheme.SizeBody, ItemTargets.Count > 0 ? UITheme.Ink : UITheme.InkSoft,
                    TextAlignmentOptions.Right, false, false);
                targetText.Ellipsis();
                UIF.LE(targetText.gameObject, controlW, controlH, 0f, 0f, controlW, controlH);
                NoRaycast(targetText);
                ItemDeliveryTargetLabel = targetText.Tmp;
            }

            var qtySlot = AddDeliverySettingRow(panel, "DeliveryQuantity", Loc.T("Quantity"), firstRowTop + rowHeight + rowGap, contentLeft, rowWidth);
            ItemQuantityMinusButton = UIF.Button(qtySlot, "DeliveryQtyMinus", "−",
                NativeAction(() => AdjustItemQuantity(-1)), ButtonStyle.Ghost, controlH, controlH,
                new GlyphId?(), UITheme.SizeBody, -1f);
            UIF.LE(ItemQuantityMinusButton.gameObject, controlH, controlH, 0f, 0f, controlH, controlH);
            TrackItemHoverButton(ItemQuantityMinusButton);

            ItemDeliveryQtyInput = UIF.Input(qtySlot, "DeliveryQtyInput", ItemQuantity.ToString(), "1", 48,
                NativeStringAction(value =>
                {
                    if (!int.TryParse(value, out var parsed)) return;
                    ItemQuantity = Mathf.Clamp(parsed, 1, 99);
                    UpdateQuantityStepButtons();
                    UpdateItemDock();
                }), 120f, controlH);
            ItemDeliveryQtyInput.pointSize = UITheme.SizeBody;
            var qtyText = ItemDeliveryQtyInput.textComponent;
            if (qtyText != null)
            {
                qtyText.enableAutoSizing = false;
                qtyText.alignment = TextAlignmentOptions.Center;
            }
            ItemDeliveryQtyInput.caretColor = UITheme.Ink;

            ItemQuantityPlusButton = UIF.Button(qtySlot, "DeliveryQtyPlus", "+",
                NativeAction(() => AdjustItemQuantity(1)), ButtonStyle.Ghost, controlH, controlH,
                new GlyphId?(), UITheme.SizeBody, -1f);
            UIF.LE(ItemQuantityPlusButton.gameObject, controlH, controlH, 0f, 0f, controlH, controlH);
            TrackItemHoverButton(ItemQuantityPlusButton);
            UpdateQuantityStepButtons();

            var destSlot = AddDeliverySettingRow(panel, "DeliveryDest", Loc.T("Destination"), firstRowTop + (rowHeight + rowGap) * 2f, contentLeft, rowWidth);
            ItemDeliveryDestinationControl = panel;
            UISelector destinationSelector = null;
            destinationSelector = UIF.Selector(destSlot, "DeliveryDestSelector",
                (new[] { Loc.T("Backpack"), Loc.T("Ground") }),
                ItemDestination, NativeIntAction(value =>
                {
                    ItemDestination = value == 1 ? 1 : 0;
                    UpdateItemDock();
                }), controlW);
            ItemDeliveryDestSelector = destinationSelector;
            FitItemSelectorWidth(destinationSelector, new[] { Loc.T("Backpack"), Loc.T("Ground") }, 180f, 420f);
            StyleDeliveryArrow(destinationSelector.Prev);
            StyleDeliveryArrow(destinationSelector.Next);

            // 页脚：官方 DialogScreen 的按钮排——水平内距 -96、贴合底部 30、间距 18、居中均分。
            var footerButtons = UIF.Rect("DeliveryButtons", panel);
            footerButtons.anchorMin = new Vector2(0f, 0f);
            footerButtons.anchorMax = new Vector2(1f, 0f);
            footerButtons.pivot = new Vector2(0.5f, 0f);
            footerButtons.sizeDelta = new Vector2(-96f, footerH);
            footerButtons.anchoredPosition = new Vector2(0f, 30f);
            UIF.HLayout(footerButtons.gameObject, 18f, null, TextAnchor.MiddleCenter, true, true, true, true);
            var cancel = UIF.Button(footerButtons, "DeliveryCancel", Loc.T("Cancel"),
                NativeAction(CloseItemPopup), ButtonStyle.Secondary, 0f, footerH, new GlyphId?(), -1f, -1f);
            TrackItemHoverButton(cancel);
            var done = UIF.Button(footerButtons, "DeliveryDone", Loc.T("Done"),
                NativeAction(CloseItemPopup), ButtonStyle.Primary, 0f, footerH, new GlyphId?(), -1f, -1f);
            TrackItemHoverButton(done);
        }

        // 官方列表项的结构（ListScreen.MakeRow）：56 图标 + 27pt 标题 + 17pt 副标题。
        private static void BuildDeliveryIdentity(Transform panel, ItemEntry entry, string id,
            float left, float top, float width, float height)
        {
            const float iconSize = 56f;
            var root = UIF.Rect("DeliveryIdentity", panel);
            UIF.At(root, UIF.TopLeft, new Vector2(left, -top), new Vector2(width, height));

            var iconHost = UIF.Panel(root, "DeliveryIcon", UITheme.PaperDk, 16f, false, false);
            UIF.At(iconHost.Root, UIF.TopLeft, new Vector2(0f, -16f), new Vector2(iconSize, iconSize));
            var sprite = GetItemIcon(id);
            if (sprite != null)
            {
                var image = UIF.Image(iconHost.Root, "Icon", sprite, Color.white, false);
                image.preserveAspect = true;
                UIF.At(image.rectTransform, UIF.TopLeft, new Vector2(6f, -6f), new Vector2(iconSize - 12f, iconSize - 12f));
            }
            else
            {
                var fallback = UIF.Text(iconHost.Root, "Fallback", GetDeliveryInitials(entry, id), 20f,
                    UITheme.InkFaint, TextAlignmentOptions.Center, false, false);
                UIF.Stretch(fallback.Rect);
                NoRaycast(fallback);
            }

            var name = UIF.Text(root, "DeliveryName", entry != null ? entry.Name : Loc.T("Custom item"),
                27f, UITheme.Ink, TextAlignmentOptions.Left, true, false);
            name.Ellipsis();
            UIF.At(name.Rect, UIF.TopLeft, new Vector2(iconSize + 16f, -14f), new Vector2(width - iconSize - 240f, 34f));
            NoRaycast(name);

            var idLine = string.IsNullOrEmpty(id) ? Loc.T("No item selected") : Loc.T("Item ID") + ": " + id;
            var idText = UIF.Text(root, "DeliveryId", idLine, 17f, UITheme.InkFaint,
                TextAlignmentOptions.Left, true, false);
            idText.Ellipsis();
            UIF.At(idText.Rect, UIF.TopLeft, new Vector2(iconSize + 16f, -50f), new Vector2(width - iconSize - 240f, 24f));
            NoRaycast(idText);

            ItemDeliveryCopyHint = null;
            ItemDeliveryCopyUntil = 0f;
            if (string.IsNullOrEmpty(id)) return;
            var copyId = id;
            var copy = UIF.Button(root, "DeliveryCopyIdButton", Loc.T("Click to copy ID"),
                NativeAction(() => CopyDeliveryId(copyId)), ButtonStyle.Ghost, 0f, 40f, new GlyphId?(), UITheme.SizeTiny, -1f);
            var copyWidth = ItemButtonWidth(copy, 140f, 32f);
            UIF.At(copy.GetComponent<RectTransform>(), UIF.TopLeft,
                new Vector2(width - copyWidth, -24f), new Vector2(copyWidth, 40f));
            TrackItemHoverButton(copy);
            ItemDeliveryCopyHint = copy.GetComponentInChildren<TMP_Text>();
        }

        private static string DeliveryColor(Color color, string value)
        {
            return "<color=#" + ColorUtility.ToHtmlStringRGB(color) + ">" + value + "</color>";
        }

        private static string GetDeliveryInitials(ItemEntry entry, string id)
        {
            var key = entry != null ? entry.Id : id;
            if (!string.IsNullOrEmpty(key))
            {
                try
                {
                    var initials = Mayday.UI.ItemIcons.Initials(key);
                    if (!string.IsNullOrWhiteSpace(initials)) return initials;
                }
                catch { }
            }
            if (entry != null && !string.IsNullOrEmpty(entry.Name)) return entry.Name.Substring(0, 1);
            if (!string.IsNullOrEmpty(key)) return key.Substring(0, 1).ToUpperInvariant();
            return "?";
        }

        // 官方 UISelector 的宽度按当前语言最长选项计算（不写死像素），再夹到给定区间。
        private static void FitItemSelectorWidth(UISelector selector, string[] options, float min, float max)
        {
            if (selector == null || options == null || options.Length == 0) return;
            var rect = selector.GetComponent<RectTransform>();
            if (rect == null) return;
            var height = rect.sizeDelta.y > 1f ? rect.sizeDelta.y : 52f;
            var label = selector.ValueLabel != null ? selector.ValueLabel.Tmp : null;
            var widest = 0f;
            for (var i = 0; i < options.Length; i++)
            {
                var width = label != null
                    ? label.GetPreferredValues(options[i], 3.4028235E+38f, height).x
                    : options[i].Length * 14f;
                widest = Mathf.Max(widest, width);
            }
            var arrows = 0f;
            if (selector.Prev != null) arrows += selector.Prev.GetComponent<RectTransform>().rect.width;
            if (selector.Next != null) arrows += selector.Next.GetComponent<RectTransform>().rect.width;
            if (arrows <= 1f) arrows = 88f;
            var fitted = Mathf.Ceil(Mathf.Clamp(widest + arrows + 32f, min, max));
            rect.sizeDelta = new Vector2(fitted, height);
            UIF.LE(selector.gameObject, fitted, height, 0f, 0f, fitted, height);
        }
        private static void StyleItemSelector(UISelector selector)
        {
            if (selector == null) return;
            try
            {
                var value = selector.ValueLabel;
                if (value != null)
                {
                    if (value.Tmp != null)
                    {
                        value.Tmp.enableAutoSizing = false;
                        value.Tmp.fontSize = UITheme.SizeSmall;
                        value.Tmp.enableWordWrapping = true;
                        value.Tmp.overflowMode = TextOverflowModes.Overflow;
                    }
                }
                StyleDeliveryArrow(selector.Prev);
                StyleDeliveryArrow(selector.Next);
            }
            catch (Exception e)
            {
                Log?.LogWarning("[MaydayHostControl] delivery selector style failed: " + e.Message);
            }
        }

        private static void EnsureDeliverySelectorStyles()
        {
            EnsureDeliverySelectorStyle(ItemDeliveryDestSelector);
            if (ItemDeliveryTargetLabel != null && ItemTargets.Count > 0)
                ItemDeliveryTargetLabel.text = CurrentItemTargetName();
        }

        private static void EnsureDeliverySelectorStyle(UISelector selector)
        {
            if (selector == null) return;
            var value = selector.ValueLabel;
            if (value == null) return;
            if (value.Tmp != null && value.Tmp.fontStyle != FontStyles.Normal) StyleItemSelector(selector);
        }

        private static void StyleDeliveryArrow(UIButton button)
        {
            TrackItemHoverButton(button);
        }

        // 行结构直接用官方设置行（SettingsScreen.RowBase）：行高 64、标签 26pt、控件槽 440×56 右对齐，
        // 与房间页/官方设置页同构；这里只负责把行摆到弹窗里的绝对位置。
        private static RectTransform AddDeliverySettingRow(Transform panel, string name, string label,
            float top, float rowLeft, float rowWidth)
        {
            // 官方设置行（SettingsScreen.RowBase）：行高 64、标签 26pt、控件槽 440×56 右对齐，不再改槽宽。
            var control = NewNativeSettingRow(panel, name, label, null, 64f);
            var row = control != null ? control.parent as RectTransform : null;
            if (row != null)
                UIF.At(row, UIF.TopLeft, new Vector2(rowLeft, -top), new Vector2(rowWidth, 64f));
            return control as RectTransform;
        }

        private static void CopyDeliveryId(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            try
            {
                GUIUtility.systemCopyBuffer = id;
                if (ItemDeliveryCopyHint != null)
                {
                    ItemDeliveryCopyHint.text = Loc.T("ID copied");
                    ItemDeliveryCopyHint.color = UITheme.TealDk;
                }
                ItemDeliveryCopyUntil = Time.unscaledTime + 2f;
            }
            catch (Exception e)
            {
                Log?.LogWarning("[MaydayHostControl] copy item id failed: " + e.Message);
            }
        }

        private static void ResetDeliveryCopyHint()
        {
            ItemDeliveryCopyUntil = 0f;
            if (ItemDeliveryCopyHint == null) return;
            ItemDeliveryCopyHint.text = Loc.T("Click to copy ID");
            ItemDeliveryCopyHint.color = UITheme.InkSoft;
        }

        private static string CurrentItemTargetName()
        {
            var target = ItemTargets.Find(x => x.Key == SelectedGrantSteamId);
            return target != null ? target.Name : Loc.T("No target");
        }

        private static void BuildItemTargetCaption(Transform dock)
        {
            ItemTargetCaptionButton = null;
            ItemTargetCaptionLabel = null;
            var name = CurrentItemTargetName();
            var multiple = ItemTargets.Count > 1;
            var color = ItemTargets.Count == 0 ? UITheme.Red : UITheme.InkSoft;
            var text = name + (multiple ? "  >" : string.Empty);
            var label = NativeFlowText(dock, "ItemTargetCaption", text, 15f, color,
                TextAlignmentOptions.Left, false);
            NoRaycast(label);
            UIF.At(label.Rect, UIF.TopLeft, new Vector2(832f, -20f), new Vector2(92f, 24f));
            ItemTargetCaptionLabel = label.GetComponent<TMP_Text>();
            if (ItemTargetCaptionLabel != null)
            {
                ItemTargetCaptionLabel.enableWordWrapping = false;
                ItemTargetCaptionLabel.overflowMode = TextOverflowModes.Ellipsis;
            }

            if (!multiple) return;
            var hit = UIF.Button(dock, "ItemTargetCaptionHit", string.Empty, NativeAction(ShowDeliveryTargetPopup),
                ButtonStyle.Ghost, 92f, 24f, new GlyphId?(), -1f, -1f);
            if (hit.Bg != null)
            {
                hit.Bg.color = new Color(1f, 1f, 1f, 0f);
                hit.Bg.raycastTarget = true;
            }
            hit.SetColors(new Color(0f, 0f, 0f, 0f),
                Color.Lerp(Color.clear, UITheme.Ink, ItemHoverDarken),
                Color.Lerp(Color.clear, UITheme.Ink, 0.10f),
                new Color(0f, 0f, 0f, 0f), new Color(0f, 0f, 0f, 0f));
            hit.Snap();
            UIF.At(hit.GetComponent<RectTransform>(), UIF.TopLeft, new Vector2(832f, -20f), new Vector2(92f, 24f));
            ItemTargetCaptionButton = hit;
        }

        private static void RefreshItemTargetCaption()
        {
            if (ItemTargetCaptionLabel != null)
            {
                var multiple = ItemTargets.Count > 1;
                ItemTargetCaptionLabel.text = CurrentItemTargetName() + (multiple ? "  >" : string.Empty);
                var color = ItemTargets.Count == 0 ? UITheme.Red : UITheme.InkSoft;
                ItemTargetCaptionLabel.color = color;
                if (ItemTargetCaptionButton != null)
                    SetItemActionColors(ItemTargetCaptionButton, new Color(0f, 0f, 0f, 0f), color);
            }
            if (ItemSpawnButton != null)
                ItemSpawnButton.SetInteractable(ItemTargets.Count > 0 &&
                    (ItemSelectedEntry != null || !string.IsNullOrEmpty(ItemCustomId)));
        }

        private static void CloseItemPopup()
        {
            if (ItemPopupRoot != null)
            {
                UnityEngine.Object.Destroy(ItemPopupRoot);
                ItemPopupRoot = null;
            }
            ItemIdPopupInput = null;
            ItemIdSearchDirty = false;
            ItemDeliveryQtyInput = null;
            ItemDeliveryCopyHint = null;
            ItemDeliveryCopyUntil = 0f;
            ItemDeliveryTargetButton = null;
            ItemDeliveryTargetLabel = null;
            ItemDeliveryDestSelector = null;
        }

        // 弹窗外壳照官方 ListScreen 的几何：遮罩 0.45、卡片圆角 24、Head 104 高（y -26）、
        // 标题 38pt（左距 64、下 52）、关闭按钮 52pt 贴右上角。
        private const float ItemPopupContentTop = 138f;
        private const float ItemPopupSideL = 30f;
        private const float ItemPopupSideR = 26f;
        private const float ItemPopupRowHeight = 80f;

        private static Transform OpenItemPopup(string name, float width, float height, string title)
        {
            CloseItemPopup();
            var overlay = UIF.Rect(name + "Overlay", GuiCardRoot);
            // 遮罩要盖满整个屏幕：给一个远大于面板的矩形，避免在卡片外沿露出一圈可见边界（看起来像多余阴影）。
            UIF.At(overlay, UIF.Center, Vector2.zero, new Vector2(4000f, 4000f));
            overlay.SetAsLastSibling();
            UIF.Dimmer(overlay, 0.45f).raycastTarget = true;
            ItemPopupRoot = overlay.gameObject;

            var panel = UIF.Panel(overlay, name + "Panel", UITheme.Paper, 24f, true, true);
            UIF.At(panel.Root, UIF.Center, Vector2.zero, new Vector2(width, height));

            var head = UIF.Rect("Head", panel.Root);
            head.anchorMin = new Vector2(0f, 1f);
            head.anchorMax = new Vector2(1f, 1f);
            head.pivot = new Vector2(0.5f, 1f);
            head.sizeDelta = new Vector2(-72f, 104f);
            head.anchoredPosition = new Vector2(0f, -26f);

            var titleText = UIF.Text(head, "Title", title, 38f, UITheme.Ink, TextAlignmentOptions.TopLeft, true, false);
            titleText.Ellipsis();
            UIF.Stretch(titleText.Rect, 40f, 0f, 0f, 52f);
            NoRaycast(titleText);

            var close = UIF.IconButton(head, "Close", GlyphId.Cross, NativeAction(CloseItemPopup),
                ButtonStyle.Ghost, 52f);
            UIF.At(close.GetComponent<RectTransform>(), UIF.TopRight, new Vector2(8f, 6f), new Vector2(52f, 52f));
            TrackItemHoverButton(close);
            SetItemActionColors(close, new Color(0f, 0f, 0f, 0f), UITheme.InkSoft);
            return panel.Root;
        }

        private static void ShowDeliveryTargetPopup()
        {
            if (ItemSearchInput != null) ItemSearchInput.DeactivateInputField();
            const float width = 760f;
            const float rowHeight = ItemPopupRowHeight;
            const float scrollbarGutter = 18f;
            var visibleRows = Mathf.Clamp(ItemTargets.Count, 1, 8);
            var height = ItemPopupContentTop + visibleRows * rowHeight + 40f;
            var panel = OpenItemPopup("DeliveryTargetPopup", width, height, Loc.T("Select target player"));
            var contentWidth = width - ItemPopupSideL - ItemPopupSideR;
            var listHeight = height - ItemPopupContentTop - 40f;
            var scroll = UIF.Scroll(panel, "DeliveryTargetScroll", out var content, pad: UIF.Pad(0));
            UIF.At(scroll.GetComponent<RectTransform>(), UIF.TopLeft,
                new Vector2(ItemPopupSideL, -ItemPopupContentTop), new Vector2(contentWidth, listHeight));
            scroll.horizontal = false;
            scroll.vertical = true;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.AutoHide;
            var fits = ItemTargets.Count <= visibleRows;
            var rowWidth = fits ? contentWidth : contentWidth - scrollbarGutter;
            if (fits && scroll.verticalScrollbar != null)
                scroll.verticalScrollbar.gameObject.SetActive(false);
            UIF.At(content, UIF.TopLeft, Vector2.zero, new Vector2(rowWidth, ItemTargets.Count * rowHeight));
            for (var i = 0; i < ItemTargets.Count; i++)
            {
                var target = ItemTargets[i];
                var selected = target.Key == SelectedGrantSteamId;
                var row = UIF.Button(content, "DeliveryTargetRow" + i, target.Name,
                    NativeAction(() =>
                    {
                        SelectedGrantSteamId = target.Key;
                        if (ItemDeliveryTargetLabel != null) ItemDeliveryTargetLabel.text = CurrentItemTargetName();
                        if (ItemDeliveryTargetButton != null)
                            ItemDeliveryTargetButton.SetInteractable(ItemTargets.Count > 1);
                        RefreshItemTargetCaption();
                        UpdateItemDock();
                        CloseItemPopup();
                    }), ButtonStyle.Row, rowWidth, rowHeight, new GlyphId?(), -1f, 16f);
                UIF.At(row.GetComponent<RectTransform>(), UIF.TopLeft,
                    new Vector2(0f, -(i * rowHeight)), new Vector2(rowWidth, rowHeight));
                row.SetSelected(selected);
                // 官方 ListScreen 的选中标记：左侧 8 宽、上下各缩 18 的青色条。
                var accent = UIF.Round(row.transform, "Accent", UITheme.Teal, 5f, false);
                var accentRect = accent.rectTransform;
                accentRect.anchorMin = new Vector2(0f, 0f);
                accentRect.anchorMax = new Vector2(0f, 1f);
                accentRect.pivot = new Vector2(0f, 0.5f);
                accentRect.sizeDelta = new Vector2(8f, -18f);
                accentRect.anchoredPosition = new Vector2(10f, 0f);
                accent.raycastTarget = false;
                accent.gameObject.SetActive(selected);
                var rowText = row.GetComponentInChildren<TMP_Text>();
                if (rowText != null)
                {
                    rowText.margin = new Vector4(32f, 0f, 8f, 0f);
                    rowText.enableAutoSizing = false;
                    rowText.fontSize = 27f;
                    rowText.richText = false;
                    rowText.enableWordWrapping = false;
                    rowText.overflowMode = TextOverflowModes.Ellipsis;
                }
                TrackItemHoverButton(row);
            }
        }
        private static void ShowItemIdPopup()
        {
            if (ItemSearchInput != null) ItemSearchInput.DeactivateInputField();
            const float width = 440f;
            const float footerH = 62f;
            var contentWidth = width - ItemPopupSideL - ItemPopupSideR;
            var height = ItemPopupContentTop + 52f + 24f + footerH + 30f;
            var panel = OpenItemPopup("ItemIdPopup", width, height, Loc.T("Spawn by ID"));
            ItemIdPopupInput = UIF.Input(panel, "ItemIdPopupInput", string.Empty, Loc.T("Enter item ID"), 64,
                null, contentWidth, 52f);
            ItemIdPopupInput.onValueChanged.AddListener(_ =>
            {
                ItemIdSearchDirty = true;
                ItemIdSearchDue = Time.unscaledTime + 1.5f;
            });
            ItemIdPopupInput.onSubmit.AddListener(_ => CommitItemIdPopup());
            UIF.At(ItemIdPopupInput.GetComponent<RectTransform>(), UIF.TopLeft,
                new Vector2(ItemPopupSideL, -ItemPopupContentTop), new Vector2(contentWidth, 52f));
            ItemIdPopupInput.pointSize = UITheme.SizeBody;

            var footerButtons = UIF.Rect("ItemIdPopupButtons", panel);
            footerButtons.anchorMin = new Vector2(0f, 0f);
            footerButtons.anchorMax = new Vector2(1f, 0f);
            footerButtons.pivot = new Vector2(0.5f, 0f);
            footerButtons.sizeDelta = new Vector2(-96f, footerH);
            footerButtons.anchoredPosition = new Vector2(0f, 30f);
            UIF.HLayout(footerButtons.gameObject, 18f, null, TextAnchor.MiddleCenter, true, true, true, true);
            var cancel = UIF.Button(footerButtons, "ItemIdPopupCancel", Loc.T("Cancel"),
                NativeAction(CloseItemPopup), ButtonStyle.Secondary, 0f, footerH, new GlyphId?(), -1f, -1f);
            TrackItemHoverButton(cancel);
            var use = UIF.Button(footerButtons, "ItemIdPopupUse", Loc.T("Use"),
                NativeAction(CommitItemIdPopup), ButtonStyle.Primary, 0f, footerH, new GlyphId?(), -1f, -1f);
            TrackItemHoverButton(use);
            if (ItemIdPopupInput != null) ItemIdPopupInput.ActivateInputField();
        }
        private static void DestroyItemDock()
        {
            if (ItemDockRoot != null)
            {
                ItemDockRoot.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(ItemDockRoot.gameObject);
            }
            if (ItemDockDivider != null)
            {
                ItemDockDivider.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(ItemDockDivider.gameObject);
            }
            // Tear down only the item-owned entry; the shared footer and Close button stay alive.
            if (ItemDeliverySettingsButton != null)
            {
                ItemDeliverySettingsButton.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(ItemDeliverySettingsButton.gameObject);
            }
            if (ItemDeliveryFooterSpacer != null)
            {
                ItemDeliveryFooterSpacer.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(ItemDeliveryFooterSpacer.gameObject);
            }
            ItemDeliveryFooterSpacer = null;
            ItemDockRoot = null;
            ItemDockDivider = null;
            ItemDockIconRoot = null;
            ItemDockIcon = null;
            ItemDockIconFallback = null;
            ItemDockName = null;
            ItemDockMeta = null;
            ItemQuantityText = null;
            ItemQuantityInput = null;
            ItemTargetCaptionLabel = null;
            ItemTargetCaptionButton = null;
            ItemDeliverySummaryLabel = null;
            ItemDeliveryQtyInput = null;
            ItemDockFavoriteButton = null;
            ItemDockFavoriteEmptyIcon = null;
            ItemDockFavoriteFullIcon = null;
            ItemDeliverySettingsButton = null;
            ItemDestHighlight = null;
            ItemSpawnButton = null;
            ItemBackpackButton = null;
            ItemGroundButton = null;
        }

        private static void UpdateQuantityStepButtons()
        {
            if (ItemQuantityMinusButton != null) ItemQuantityMinusButton.SetInteractable(ItemQuantity > 1);
            if (ItemQuantityPlusButton != null) ItemQuantityPlusButton.SetInteractable(ItemQuantity < 99);
        }


        private static void AdjustItemQuantity(int delta)
        {
            ItemQuantity = Mathf.Clamp(ItemQuantity + delta, 1, 99);
            UpdateQuantityStepButtons();
            UpdateItemDock();
        }

        private static void UpdateItemSpawnLabel()
        {
            if (ItemSpawnButton == null) return;
            var spawnText = ItemSpawnButton.GetComponentInChildren<TMP_Text>();
            if (spawnText == null) return;
            spawnText.text = ItemSpecialArmed ? Loc.T("Click again to confirm") : Loc.T("Spawn {0}", ItemQuantity);
            // Width is owned by the dock layout, including confirmation/localized labels.
        }

        private static void SetItemDestination(int destination)
        {
            ItemDestination = destination == 1 ? 1 : 0;
            UpdateItemDock();
        }

        private static void UpdateDestinationButtons()
        {
            var clear = new Color(0f, 0f, 0f, 0f);
            var onBag = ItemDestination == 0;
            if (ItemDestHighlight != null)
                UIF.At(ItemDestHighlight, UIF.TopLeft, new Vector2(onBag ? 730f : 820f, -19f), new Vector2(88f, 26f));
            if (ItemBackpackButton != null)
                SetItemActionColors(ItemBackpackButton, clear, onBag ? UITheme.TealDk : UITheme.Ink);
            if (ItemGroundButton != null)
                SetItemActionColors(ItemGroundButton, clear, onBag ? UITheme.Ink : UITheme.TealDk);
        }

        private static ItemEntry GetSelectedItemEntry()
        {
            if (!string.IsNullOrEmpty(ItemCustomId)) return null;
            if (ItemSelectedEntry != null && string.Equals(ItemSelectedEntry.Id, ItemSelectedId, StringComparison.Ordinal))
                return ItemSelectedEntry;
            for (var i = 0; i < ItemEntries.Count; i++)
                if (string.Equals(ItemEntries[i].Id, ItemSelectedId, StringComparison.Ordinal)) return ItemEntries[i];
            return null;
        }

        private static string GetSelectedItemId()
        {
            return !string.IsNullOrEmpty(ItemCustomId) ? ItemCustomId : (GetSelectedItemEntry() != null ? ItemSelectedId : string.Empty);
        }

        private static void UpdateItemDock()
        {
            var entry = GetSelectedItemEntry();
            var custom = ItemCustomId;
            var hasItem = custom != null || entry != null;
            var special = custom != null || (entry != null && entry.Special);

            if (ItemDockName != null)
                ItemDockName.text = custom != null ? Loc.T("Custom item") : (entry != null ? entry.Name : Loc.T("No item selected"));
            if (ItemDockName != null)
                ItemDockName.color = UITheme.Ink;

            if (ItemDockIcon != null)
            {
                var sprite = custom != null ? null : GetItemIcon(entry != null ? entry.Id : string.Empty);
                ItemDockIcon.sprite = sprite;
                ItemDockIcon.enabled = sprite != null;
            }
            if (ItemDockIconFallback != null)
                ItemDockIconFallback.gameObject.SetActive(ItemDockIcon == null || ItemDockIcon.sprite == null);

            var favorite = entry != null && IsFavorite(entry.Id);
            if (ItemDockFavoriteButton != null)
            {
                // The favourite glyph is the centred sprite pair built in BuildItemDock; the button's
                // own text label stays empty so no second, off-centre star is drawn underneath it.
                if (ItemDockFavoriteEmptyIcon != null)
                    ItemDockFavoriteEmptyIcon.gameObject.SetActive(!favorite);
                if (ItemDockFavoriteFullIcon != null)
                    ItemDockFavoriteFullIcon.gameObject.SetActive(favorite);
                ItemDockFavoriteButton.SetInteractable(entry != null);
                SetItemActionColors(ItemDockFavoriteButton, new Color(0f, 0f, 0f, 0f),
                    favorite ? UITheme.Gold : UITheme.InkFaint);
            }

            UpdateItemSpawnLabel();
            UpdateItemDeliverySummary();
            if (ItemDeliveryQtyInput != null && !ItemDeliveryQtyInput.isFocused)
                ItemDeliveryQtyInput.SetTextWithoutNotify(ItemQuantity.ToString());
            UpdateItemDockMeta(entry, custom, special);

            if (ItemSpawnButton != null)
                ItemSpawnButton.SetInteractable(hasItem && ItemTargets.Count > 0);
        }

        private static void UpdateItemDockMeta(ItemEntry entry, string custom, bool special)
        {
            if (ItemDockMeta == null) return;
            if (!string.IsNullOrEmpty(ItemStatus) && Time.unscaledTime < ItemStatusUntil)
            {
                ItemDockMeta.text = ItemStatus;
                ItemDockMeta.color = ItemStatusError ? UITheme.Red : UITheme.Green;
                return;
            }
            ItemDockMeta.color = UITheme.InkSoft;
            if (custom != null)
            {
                ItemDockMeta.text = custom + (special ? " · " + Loc.T("Special") : string.Empty);
                return;
            }
            if (entry == null)
            {
                ItemDockMeta.text = string.Empty;
                return;
            }
            var meta = ItemCategoryLabel(entry.Category.ToString());
            if (special) meta += " · " + Loc.T("Special");
            ItemDockMeta.text = meta;
        }

        private static void SetItemStatus(string text, bool error)
        {
            ItemStatus = text ?? string.Empty;
            ItemStatusError = error;
            ItemStatusUntil = Time.unscaledTime + 5f;
            UpdateItemDockMeta(GetSelectedItemEntry(), ItemCustomId, ItemCustomId != null || (ItemSelectedEntry != null && ItemSelectedEntry.Special));
        }

        private static void SpawnSelectedItem()
        {
            var target = ItemTargets.Find(x => x.Key == SelectedGrantSteamId);
            var player = ResolveItemTargetPlayer(target);
            if (player == null)
            {
                SetItemStatus(Loc.T("Target player is not online"), true);
                UpdateItemDock();
                return;
            }
            var id = GetSelectedItemId();
            if (string.IsNullOrEmpty(id))
            {
                SetItemStatus(Loc.T("No item selected"), true);
                UpdateItemDock();
                return;
            }
            var entry = GetSelectedItemEntry();
            var special = ItemCustomId != null || (entry != null && entry.Special);
            if (special && !ItemSpecialArmed)
            {
                ItemSpecialArmed = true;
                ItemSpecialArmedUntil = Time.unscaledTime + 3f;
                SetItemStatus(Loc.T("Special item: click again to confirm"), false);
                UpdateItemDock();
                return;
            }
            ItemSpecialArmed = false;

            var result = SpawnItemsUnrestricted(player, id, ItemQuantity, ItemDestination);
            SetItemStatus(result.Text, !result.Ok);
            LogEvent("item-granted", "steam=" + player.SteamId + " item=" + id + " requested=" + ItemQuantity +
                " destination=" + (ItemDestination == 0 ? "backpack" : "ground") + " ok=" + result.Ok);
            UpdateItemDock();
        }

        private static Mayday.PlayerNet ResolveItemTargetPlayer(GrantTarget target)
        {
            if (target == null) return null;
            if (target.Key == "host")
            {
                var local = Mirror.NetworkServer.localConnection;
                if (local != null && local.identity != null) return local.identity.GetComponent<Mayday.PlayerNet>();
                var all = Mayday.PlayerNet.All;
                if (all != null)
                    for (var i = 0; i < all.Count; i++)
                        if (all[i] != null && all[i].isLocalPlayer) return all[i];
                return null;
            }
            if (ulong.TryParse(target.Key, out var steamId)) return GetLivePlayer(steamId);
            return target.Player;
        }

        private static (string Text, bool Ok) SpawnItemsUnrestricted(Mayday.PlayerNet player, string itemId, int quantity, int destination)
        {
            if (!Mirror.NetworkServer.activeHost) return (Loc.T("Only the host can grant items"), false);
            if (player == null || quantity < 1 || quantity > 99) return (Loc.T("Invalid item grant request"), false);
            if (player.Inventory == null || player.ViewTransform == null) return (Loc.T("Target player is not online"), false);

            var granted = 0;
            var world = 0;
            var failed = 0;
            var free = destination == 0 ? Math.Max(0, player.Inventory.FreeSlotCount()) : 0;
            var inventoryCount = Math.Min(quantity, free);
            for (var i = 0; i < inventoryCount; i++)
            {
                try
                {
                    var item = player.Inventory.ServerGive(itemId, null);
                    if (item == null) failed++;
                    else granted++;
                }
                catch (Exception e)
                {
                    failed++;
                    LogEvent("item-grant-inventory-error", "item=" + itemId + " error=" + e.Message);
                }
            }

            var groundCount = quantity - granted - failed;
            var anchor = player.ViewTransform;
            var forward = anchor.forward;
            forward.y = 0f;
            if (forward.sqrMagnitude < 0.01f) forward = player.transform.forward;
            forward.Normalize();
            var right = Vector3.Cross(Vector3.up, forward).normalized;
            for (var i = 0; i < groundCount; i++)
            {
                try
                {
                    var offset = forward * (1.2f + (i % 4) * 0.35f) + right * ((i / 4) * 0.4f - 0.6f);
                    var position = anchor.position + offset;
                    position.y = Mathf.Max(position.y, player.transform.position.y + 0.15f);
                    var rotation = Quaternion.Euler(0f, anchor.eulerAngles.y, 0f);
                    var managed = new Action<Mayday.Item>(item =>
                    {
                        if (item == null) return;
                        item.NetworkinWorld = true;
                        item.NetworkisUsing = false;
                        item.Networkattach = default(Mayday.AttachState);
                        item.NetworksyncPos = position;
                        item.NetworksyncRot = rotation;
                        item.ServerTeleport(position, rotation);
                    });
                    var init = DelegateSupport.ConvertDelegate<System.Action<Mayday.Item>>(managed);
                    var spawned = Mayday.Item.ServerSpawn(itemId, position, rotation, init, true);
                    if (spawned == null) failed++;
                    else world++;
                }
                catch (Exception e)
                {
                    failed++;
                    LogEvent("item-grant-world-error", "item=" + itemId + " error=" + e.Message);
                }
            }

            if (failed == 0)
                return (Loc.T("Granted item result: inventory {0}, ground {1}", granted, world), true);
            return (Loc.T("Granted item partial result: inventory {0}, ground {1}, failed {2}", granted, world, failed), false);
        }

        private static void RefreshItemUi()
        {
            if (ItemDeliveryCopyUntil > 0f && Time.unscaledTime >= ItemDeliveryCopyUntil)
                ResetDeliveryCopyHint();
            if (ItemSearchFocusClearAt > 0f && Time.unscaledTime >= ItemSearchFocusClearAt)
            {
                ItemSearchFocusClearAt = 0f;
                if (ItemSearchInput != null) ItemSearchInput.DeactivateInputField();
                if (EventSystem.current != null) EventSystem.current.SetSelectedGameObject(null);
            }
            if (!GuiVisible || GuiTab != ItemsTabIndex) return;
            EnsureDeliverySelectorStyles();
            if (ItemSearchDirty && Time.unscaledTime >= ItemSearchDue)
            {
                ItemSearchDirty = false;
                RefreshItemGrid();
            }
            if (ItemIdSearchDirty && ItemIdPopupInput != null && Time.unscaledTime >= ItemIdSearchDue)
                CommitItemIdPopup();
            if (ItemSpecialArmed && Time.unscaledTime > ItemSpecialArmedUntil)
            {
                ItemSpecialArmed = false;
                UpdateItemDock();
            }
            if (ItemStatus.Length > 0 && Time.unscaledTime > ItemStatusUntil)
            {
                ItemStatus = string.Empty;
                UpdateItemDock();
            }
        }

        private static void ResetItemUi()
        {
            DestroyItemDock();
            ItemGridRoot = null;
            ItemSearchRow = null;
            ItemIdRow = null;
            ItemSearchInput = null;
            ItemIdInput = null;
            ItemGridScroll = null;
            ItemQuantityMinusButton = null;
            ItemQuantityPlusButton = null;
            ItemChipButtons.Clear();
            ItemChipValues.Clear();
            ItemTileViews.Clear();
            ItemTileEventSystem = null;
            ItemTilePointer = null;
            ItemTileRaycastHits = null;
            ItemHoverButtons.Clear();
            ItemPointerButton = null;
            ItemPointerSelector = null;
            ItemStatus = string.Empty;
            ItemSearchDirty = false;
            ItemSpecialArmed = false;
            ItemDeliveryCopyHint = null;
            ItemDeliveryCopyUntil = 0f;
            ItemDeliveryTargetButton = null;
            ItemDeliveryTargetLabel = null;
            ItemDeliveryDestSelector = null;
        }

        private static void EnsureItemEntries()
        {
            if (ItemCatalogBuilt && ItemEntries.Count > 0) return;
            ItemEntries.Clear();
            try
            {
                var all = Mayday.ItemCatalog.All;
                if (all == null || all.Count == 0)
                {
                    
                    all = Mayday.ItemCatalog.All;
                }
                ItemCatalogBuilt = true;
                if (all == null) return;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < all.Count; i++)
                {
                    var info = all[i];
                    if (info == null || string.IsNullOrWhiteSpace(info.id)) continue;
                    if (!seen.Add(info.id)) continue;
                    var entry = new ItemEntry
                    {
                        Id = info.id,
                        NameKey = info.NameKey,
                        Name = info.id,
                        Category = info.category,
                        Implemented = SafeItemImplemented(info.id),
                        Special = IsSpecialItem(info)
                    };
                    ItemEntries.Add(entry);
                }
                RefreshItemNames(Loc.LanguageCodes[Loc.CurrentIndex]);
                ItemEntries.Sort((a, b) =>
                {
                    var byCategory = ItemCategoryRank(a.Category).CompareTo(ItemCategoryRank(b.Category));
                    return byCategory != 0 ? byCategory : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                });
                LogEvent("item-catalog", "total=" + all.Count + " unique=" + ItemEntries.Count);
            }
            catch (Exception e)
            {
                Log?.LogWarning("[MaydayHostControl] 物品目录构建失败: " + e.Message);
            }
        }

        private static void RefreshItemNames(string panelLanguage)
        {
            var nativeCode = panelLanguage switch
            {
                "zh-CN" => "schinese", "en" => "en", "fr" => "french", "de" => "german",
                "es" => "spanish", "pt-BR" => "brazilian", "tr" => "tr", "ru" => "russian",
                "ja" => "japanese", "ko" => "koreana", "pl" => "polish", _ => "en"
            };
            foreach (var entry in ItemEntries)
            {
                var name = ItemNameLocalization.Get(entry.NameKey, entry.Id, panelLanguage);
                entry.Name = string.IsNullOrWhiteSpace(name) ? entry.Id : name;
            }
        }

        private static int ItemCategoryRank(Mayday.ItemCategory category)
        {
            switch (category)
            {
                case Mayday.ItemCategory.Cabin: return 0;
                case Mayday.ItemCategory.Galley: return 1;
                case Mayday.ItemCategory.Cleaning: return 2;
                case Mayday.ItemCategory.Maintenance: return 3;
                case Mayday.ItemCategory.Luggage: return 4;
                case Mayday.ItemCategory.Crate: return 5;
                default: return 6;
            }
        }

        private static bool SafeItemImplemented(string id)
        {
            try { return Mayday.ItemCatalog.Get(id) != null; }
            catch { return false; }
        }

        private static bool IsSpecialItem(Mayday.ItemInfo info)
        {
            if (info == null) return true;
            var id = (info.id ?? string.Empty).ToLowerInvariant();
            var keys = new[]
            {
                "bomb", "hijack", "defib", "vest", "seat_kit", "sticky", "pax", "carry"
            };
            for (var i = 0; i < keys.Length; i++)
                if (id.Contains(keys[i])) return true;
            return false;
        }

        private static Sprite GetItemIcon(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            try { return Mayday.UI.ItemIcons.Get(id); }
            catch { return null; }
        }

        private static string GetItemInitials(ItemEntry entry)
        {
            try
            {
                var initials = Mayday.UI.ItemIcons.Initials(entry.Id);
                if (!string.IsNullOrWhiteSpace(initials)) return initials;
            }
            catch { }
            return entry.Name.Length > 0 ? entry.Name.Substring(0, 1) : "?";
        }

        private static bool IsFavorite(string id)
        {
            return !string.IsNullOrEmpty(id) && ItemFavorites.Contains(id);
        }

        private static void ToggleFavorite(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            if (!ItemFavorites.Add(id)) ItemFavorites.Remove(id);
            if (ItemFavoritesConfig != null)
            {
                ItemFavoritesConfig.Value = string.Join(",", ItemFavorites);
                Settings.Save();
            }
        }

        private static void ToggleSelectedFavorite()
        {
            var entry = GetSelectedItemEntry();
            if (entry == null) return;
            ToggleFavorite(entry.Id);
            if (ItemFavoritesPage)
            {
                if (!HasCatalogFavorites())
                {
                    RebuildContent();
                    return;
                }
                ItemSelectedId = string.Empty;
                ItemSelectedEntry = null;
                ItemCustomId = null;
                RefreshItemGrid();
                UpdateItemDock();
                return;
            }
            UpdateItemDock();
            UpdateItemTileSelection();
        }

        private static string ItemCategoryLabel(string category)
        {
            if (string.IsNullOrEmpty(category)) return Loc.T("All");
            return Loc.T(category);
        }

    }
}
