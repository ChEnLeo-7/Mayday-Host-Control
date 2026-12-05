[CmdletBinding()]
param([string]$Game = 'F:\S\Steam\steamapps\common\Mayday Airways')
$ErrorActionPreference='Stop'
$gui=Get-Content -LiteralPath (Join-Path $PSScriptRoot 'src\InGameGui.cs') -Raw
$items=Get-Content -LiteralPath (Join-Path $PSScriptRoot 'src\ItemBrowser.cs') -Raw
if(!$gui.Contains('GuiFooterRoot = footer;') -or !$gui.Contains('new Vector2(40f, -790f)')){throw 'Shared footer boundary missing'}
if(!$gui.Contains('new Vector2(NativeContentWidth, 510f)')){throw 'Items content must reserve Dock space'}
if($items.Contains('Mathf.Clamp((availableHeight - chromeHeight) / ItemGridVisibleRows, 1f, ItemTileHeight)')){throw 'Tile compression regression'}
if($items.Contains('PlaceItemButton(ItemSpawnButton, 1116f - width')){throw 'Spawn label must not override layout'}
if($items.Contains('new Vector2(48f, -802f)')){throw 'Legacy delivery position regression'}
if(!$items.Contains('GuiFooterRoot')){throw 'Delivery must use shared footer'}
# Fixed card-space design boundaries: content ends690, divider702, Dock714..778, Footer790..852.
$contentBottom=180+510; $dockTop=714; $dockBottom=714+64; $footerTop=790; $footerBottom=790+62
if($contentBottom -ge $dockTop -or $dockBottom -ge $footerTop -or $footerBottom -gt 860){throw 'Page regions overlap'}
# UIF.Scroll's VerticalLayoutGroup must not share a GameObject with HorizontalLayoutGroup.
$freshRoot=$items.IndexOf('content = UIF.Rect("HorizontalChipsContent", scroll.viewport);')
$horizontalCall=$items.IndexOf('UIF.HLayout(content.gameObject', $freshRoot)
if($freshRoot -lt 0 -or $horizontalCall -lt $freshRoot -or !$items.Contains('scroll.content = content;')){throw 'Horizontal chips must use a fresh ScrollRect content root'}
if($gui.Contains('contentWasVisible')){throw 'Page recovery must not depend on previous alpha'}
if(!$gui.Contains('RebuildContentCore();') -or $gui -notmatch '(?s)finally\s*\{\s*FinishAdaptiveLayoutAfterRebuild\(\);'){throw 'Page construction must always restore visibility'}
if($gui -notmatch '(?s)finally\s*\{\s*if \(GuiContentVisibility != null\).*?GuiContentVisibility.alpha = 1f;'){throw 'Layout exceptions must not strand content alpha'}
$edge=$gui.IndexOf('var shortcutPressed = shortcutDown && !GuiShortcutDown;')
$latch=$gui.IndexOf('GuiShortcutDown = shortcutDown;', $edge)
$open=$gui.IndexOf('if (shortcutPressed)', $edge)
if($edge -lt 0 -or $latch -lt $edge -or $latch -ge $open){throw 'Shortcut edge must be consumed before page construction'}
if(!$gui.Contains('footerLayout.childAlignment = TextAnchor.MiddleRight;') -or !$gui.Contains('footerLayout.childForceExpandWidth = false;')){throw 'Footer must stay right-aligned with fixed-width children'}
if($gui.Contains('UIF.Button(footer, "Close"')){throw 'Footer close button must stay removed'}
if(!$gui.Contains('UIF.IconButton(header, "ClosePanel"')){throw 'Header close button missing'}
if(!$gui.Contains('UIF.Button(card.Root, "EliminateAll", eliminateAllLabel') -or !$gui.Contains('Loc.T("Eliminate all")') -or !$gui.Contains('GetFooterActionButtonWidth(EliminateAllFooterButton, eliminateAllLabel)') -or !$gui.Contains('new Vector2(40f, -790f)')){throw 'Eliminate-all button must use localized text, measured width, and the footer-left position'}
Write-Host 'Items layout and panel lifecycle regression checks passed.'
