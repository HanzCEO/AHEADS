using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace MissionGunner
{
    internal static partial class Inventory
    {
        private static BackpackView _backpackView;

        private static void OpenBackpackView()
        {
            if (_backpackView == null || _backpackView.Overlay.Root == null) { _backpackView = new BackpackView(); }
            _backpackView.Open();
        }

        private static void RefreshBackpackView(Actor player)
        {
            if (Time.unscaledTime >= _nextVicinityScan)
            {
                ScanVicinity(player);
                _nextVicinityScan = Time.unscaledTime + 0.2f;
                _backpackView.SyncVicinity();
            }
            _backpackView.Tick(player);
        }

        private static void HideBackpackView()
        {
            if (_backpackView == null) { return; }
            if (_backpackView.Overlay.Root == null) { _backpackView = null; }
            else { _backpackView.Hide(); }
        }

        private static void DestroyBackpackView()
        {
            var view = _backpackView;
            _backpackView = null;
            if (view != null) { view.Overlay.Destroy(); }
        }

        internal static void CloseInventoryFromUi()
        {
            _cancelBackpackFrame = Time.frameCount;
            CloseBackpack();
        }

        private sealed partial class BackpackView
        {
            private static readonly string[] EquipmentLabels = { "Primary", "Sidearm", "Gear 1", "Gear 2", "Gear 3" };
            private static string Controls
            {
                get
                {
                    return "Drag to move     /     " + AheadsInput.Label(AheadsInput.Action.Rotate) +
                        "  Rotate     /     Double-click  Quick transfer     /     " + AheadsInput.Label(AheadsInput.Action.UseItem) + "  Use";
                }
            }

            internal readonly TacticalOverlay Overlay = new TacticalOverlay("MissionGunner.Inventory", HudLayers.InventoryOrder, true);
            private readonly Panel _vicinity;
            private readonly Panel _backpack;
            private readonly Panel _equipped;
            private readonly Text _heading;
            private readonly Text _close;
            private readonly Image _closeHit;
            private readonly Text _status;
            private readonly Image _footerRule;
            private readonly Text _empty;
            private readonly RectTransform _grid;
            private readonly Image[] _cells = new Image[InventoryGrid.Columns * InventoryGrid.Rows];
            private readonly TileView[] _slots = new TileView[EquipmentLabels.Length];
            private readonly Dictionary<InventoryEntry, TileView> _stored = new Dictionary<InventoryEntry, TileView>();
            private readonly Dictionary<InventoryItem, TileView> _nearby = new Dictionary<InventoryItem, TileView>();
            private readonly List<TileView> _packedLoot = new List<TileView>();
            private readonly List<int> _lootRows = new List<int>();
            private readonly ScrollRect _scroll;
            private readonly RectTransform _viewport;
            private readonly RectTransform _lootContent;
            private readonly Scrollbar _scrollbar;
            private InventoryLayout _layout;
            private Actor _player;
            private bool _dirty = true;
            private bool _resetScroll;
            private int _occupied = -1;
            internal bool Dragging { get { return _drag != null; } }

            internal BackpackView()
            {
                var root = Overlay.Root;
                var scrim = TacticalOverlay.Gradient(root, "Scene tint", new Color32(9, 15, 18, 190));
                TacticalOverlay.Stretch(scrim.rectTransform);
                scrim.raycastTarget = true;
                _heading = TacticalOverlay.SingleLine(root, "Title", 43, TacticalOverlay.Paper,
                    TextAnchor.MiddleLeft, true);
                _heading.text = "Inventory";
                _closeHit = TacticalOverlay.Block(root, "Close", TacticalOverlay.Well, true);
                var button = _closeHit.gameObject.AddComponent<Button>();
                button.targetGraphic = _closeHit;
                var colors = button.colors;
                colors.highlightedColor = new Color(1.5f, 1.4f, 1.2f, 1f);
                colors.colorMultiplier = 1f;
                button.colors = colors;
                button.onClick.AddListener(CloseInventoryFromUi);
                _close = TacticalOverlay.SingleLine(_closeHit.rectTransform, "Shortcut", 15, TacticalOverlay.Paper,
                    TextAnchor.MiddleCenter);
                TacticalOverlay.Stretch(_close.rectTransform);

                _vicinity = new Panel(root, "Vicinity");
                _backpack = new Panel(root, "Backpack");
                _equipped = new Panel(root, "Equipped");
                _grid = TacticalOverlay.Node(_backpack.Root, "Backpack grid");
                for (int i = 0; i < _cells.Length; i++)
                {
                    _cells[i] = TacticalOverlay.Block(_grid, "Cell", TacticalOverlay.Well);
                }
                for (int i = 0; i < _slots.Length; i++)
                {
                    _slots[i] = new TileView(this, _equipped.Root, EquipmentLabels[i], true);
                    _slots[i].Slot = i;
                }

                var scrollArea = TacticalOverlay.Block(_vicinity.Root, "Loot scroll", Color.clear, true);
                _scroll = scrollArea.gameObject.AddComponent<ScrollRect>();
                // The native weapon icon shader supports stencil masks.
                var viewport = TacticalOverlay.Block(scrollArea.rectTransform, "Viewport", Color.white);
                _viewport = viewport.rectTransform;
                TacticalOverlay.Stretch(_viewport);
                viewport.gameObject.AddComponent<Mask>().showMaskGraphic = false;
                _lootContent = TacticalOverlay.Node(_viewport, "Nearby items");
                _scroll.viewport = _viewport;
                _scroll.content = _lootContent;
                _scroll.horizontal = false;
                _scroll.movementType = ScrollRect.MovementType.Clamped;
                _scroll.inertia = false;

                var track = TacticalOverlay.Block(_vicinity.Root, "Scroll track", TacticalOverlay.Well, true);
                var sliding = TacticalOverlay.Node(track.rectTransform, "Handle travel");
                TacticalOverlay.Stretch(sliding);
                var thumb = TacticalOverlay.Block(sliding, "Scroll handle", TacticalOverlay.Hairline, true);
                // Scrollbar drives the anchors. Clear the default rect offsets so the thumb fits the track.
                TacticalOverlay.Stretch(thumb.rectTransform);
                _scrollbar = track.gameObject.AddComponent<Scrollbar>();
                _scrollbar.direction = Scrollbar.Direction.BottomToTop;
                _scrollbar.handleRect = thumb.rectTransform;
                _scrollbar.targetGraphic = thumb;
                _scroll.verticalScrollbar = _scrollbar;
                _scroll.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.AutoHide;

                _empty = TacticalOverlay.SingleLine(_vicinity.Root, "Empty vicinity", 15, TacticalOverlay.Muted,
                    TextAnchor.MiddleLeft);
                _empty.text = "No reachable loot";
                _vicinity.Detail.text = "0";
                _footerRule = TacticalOverlay.Block(root, "Footer divider", TacticalOverlay.Hairline);
                _status = TacticalOverlay.SingleLine(root, "Controls", 15, TacticalOverlay.Muted, TextAnchor.MiddleLeft);
                CreateDragAndTooltip(root);
            }

            internal void Open()
            {
                var localEvents = Overlay.Root.GetComponent<EventSystem>();
                if (EventSystem.current == null && localEvents == null)
                {
                    localEvents = Overlay.Root.gameObject.AddComponent<EventSystem>();
                    localEvents.sendNavigationEvents = false;
                    Overlay.Root.gameObject.AddComponent<StandaloneInputModule>();
                }
                if (localEvents != null) { localEvents.enabled = EventSystem.current == null || EventSystem.current == localEvents; }
                Overlay.Open();
                _close.text = AheadsInput.Label(AheadsInput.Action.Inventory) + "   Close";
                _resetScroll = true;
                _dirty = true;
                _noticeUntil = 0f;
                _pointed = null;
                _lastClickItem = null;
                CancelDrag();
                ClearHover();
            }

            internal void Hide()
            {
                _pointed = null;
                _player = null;
                CancelDrag();
                ClearHover();
                Overlay.Hide();
            }

            internal void Tick(Actor player)
            {
                _player = player;
                bool geometryChanged = Overlay.Update(800f, 760f);
                if (_dirty || geometryChanged)
                {
                    _dirty = false;
                    _layout = new InventoryLayout(Overlay.Safe);
                    ApplyLayout();
                }
                SyncBackpack();
                SyncEquipment();
                TickInteraction();
            }

            private void ApplyLayout()
            {
                _vicinity.Place(_layout.Vicinity);
                _backpack.Place(_layout.Backpack);
                _equipped.Place(_layout.Equipped);
                TacticalOverlay.Place(_heading.rectTransform, _layout.Title);
                TacticalOverlay.Place(_closeHit.rectTransform, _layout.Close);
                TacticalOverlay.Place(_footerRule.rectTransform, _layout.FooterRule);
                TacticalOverlay.Place(_status.rectTransform, _layout.Footer);
                TacticalOverlay.Place(_grid, _layout.LocalGrid);
                for (int i = 0; i < _cells.Length; i++)
                {
                    TacticalOverlay.Place(_cells[i].rectTransform, _layout.CellRect(i % InventoryGrid.Columns,
                        i / InventoryGrid.Columns, 1, 1));
                }
                TacticalOverlay.Place((RectTransform)_scroll.transform, _layout.LocalViewport);
                TacticalOverlay.Place((RectTransform)_scrollbar.transform, _layout.LocalScrollbar);
                TacticalOverlay.Place(_empty.rectTransform, new Rect(14f, 54f, _layout.Vicinity.width - 28f, 26f));
                _scroll.scrollSensitivity = _layout.Cell * 0.72f;
                LayoutVicinity();
            }

            private void SyncBackpack()
            {
                int occupied = 0;
                foreach (var entry in Backpack.Entries)
                {
                    TileView tile;
                    if (!_stored.TryGetValue(entry, out tile))
                    {
                        tile = new TileView(this, _grid, "Stored item");
                        _stored.Add(entry, tile);
                    }
                    tile.SetStored(entry);
                    tile.SetBounds(_layout.CellRect(entry.X, entry.Y, entry.Columns, entry.Rows), _layout.Cell);
                    for (int y = 0; y < entry.Rows; y++)
                    {
                        for (int x = 0; x < entry.Columns; x++)
                        {
                            if (entry.Occupies(x, y, entry.Rotated)) { occupied++; }
                        }
                    }
                }
                PruneStoredTiles();
                if (occupied != _occupied)
                {
                    _occupied = occupied;
                    _backpack.Detail.text = occupied + " / " + _cells.Length;
                }
            }

            private readonly List<InventoryEntry> _removedEntries = new List<InventoryEntry>();
            private void PruneStoredTiles()
            {
                _removedEntries.Clear();
                foreach (var pair in _stored)
                {
                    if (!Backpack.Entries.Contains(pair.Key)) { _removedEntries.Add(pair.Key); }
                }
                foreach (var key in _removedEntries)
                {
                    _stored[key].Remove();
                    _stored.Remove(key);
                }
            }

            private void SyncEquipment()
            {
                for (int i = 0; i < _slots.Length; i++)
                {
                    var tile = _slots[i];
                    var weapon = WeaponAt(_player, i);
                    var supply = EquippedSupply(_player, i);
                    string label = EquipmentLabels[i];
                    if (weapon == null && supply == null)
                    {
                        for (int slot = EquipmentSlots.FirstGear; slot < _slots.Length; slot++)
                        {
                            int mask = EquipmentMask(_player, EquipmentDefinition(_player, slot), slot);
                            if ((mask & (1 << i)) == 0) { continue; }
                            label = "Used by " + EquipmentLabels[slot];
                            break;
                        }
                    }
                    tile.SetEquipment(weapon, supply, label);
                    tile.SetBounds(_layout.EquipmentSlot(i), _layout.Cell);
                }
            }

            private readonly List<InventoryItem> _removedLoot = new List<InventoryItem>();
            internal void SyncVicinity()
            {
                if (_packedLoot.Count == Vicinity.Count)
                {
                    int same = 0;
                    while (same < Vicinity.Count && _packedLoot[same].Ground == Vicinity[same]) { same++; }
                    if (same == Vicinity.Count) { return; }
                }
                _packedLoot.Clear();
                _lootRows.Clear();
                foreach (var item in Vicinity)
                {
                    TileView tile;
                    if (!_nearby.TryGetValue(item, out tile))
                    {
                        tile = new TileView(this, _lootContent, "Nearby item");
                        _nearby.Add(item, tile);
                    }
                    tile.SetGround(item);
                    PackLoot(tile.Footprint);
                    _packedLoot.Add(tile);
                }
                _removedLoot.Clear();
                foreach (var pair in _nearby)
                {
                    if (!Vicinity.Contains(pair.Key)) { _removedLoot.Add(pair.Key); }
                }
                foreach (var key in _removedLoot)
                {
                    _nearby[key].Remove();
                    _nearby.Remove(key);
                }
                _vicinity.Detail.text = _packedLoot.Count.ToString();
                _empty.gameObject.SetActive(_packedLoot.Count == 0);
                _dirty = true;
            }

            private void PackLoot(InventoryEntry entry)
            {
                int rows = _lootRows.Count;
                for (int y = 0; y <= rows; y++)
                {
                    for (int x = 0; x <= InventoryGrid.Columns - entry.Columns; x++)
                    {
                        if (!LootFits(entry, x, y)) { continue; }
                        while (_lootRows.Count < y + entry.Rows) { _lootRows.Add(0); }
                        for (int row = 0; row < entry.Rows; row++)
                        {
                            for (int col = 0; col < entry.Columns; col++)
                            {
                                if (entry.Occupies(col, row, false)) { _lootRows[y + row] |= 1 << (x + col); }
                            }
                        }
                        entry.X = x;
                        entry.Y = y;
                        return;
                    }
                }
            }

            private bool LootFits(InventoryEntry entry, int x, int y)
            {
                for (int row = 0; row < entry.Rows && y + row < _lootRows.Count; row++)
                {
                    for (int col = 0; col < entry.Columns; col++)
                    {
                        if (entry.Occupies(col, row, false) && (_lootRows[y + row] & (1 << (x + col))) != 0)
                        {
                            return false;
                        }
                    }
                }
                return true;
            }

            private void LayoutVicinity()
            {
                var viewport = _layout.LocalViewport;
                float height = Mathf.Max(viewport.height, _lootRows.Count * _layout.Cell);
                float offset = _resetScroll ? 0f : Mathf.Clamp(_lootContent.anchoredPosition.y, 0f, height - viewport.height);
                _resetScroll = false;
                TacticalOverlay.Place(_lootContent, new Rect(0f, -offset, viewport.width, height));
                foreach (var tile in _packedLoot)
                {
                    var entry = tile.Footprint;
                    tile.SetBounds(_layout.CellRect(entry.X, entry.Y, entry.Columns, entry.Rows), _layout.Cell);
                }
            }

            private sealed class Panel
            {
                internal readonly RectTransform Root;
                internal readonly Text Detail;
                private readonly Text _title;
                private readonly Image _rule;

                internal Panel(RectTransform parent, string title)
                {
                    Root = TacticalOverlay.Node(parent, title);
                    var surface = TacticalOverlay.Gradient(Root, "Glass", TacticalOverlay.Glass);
                    TacticalOverlay.Stretch(surface.rectTransform);
                    _title = TacticalOverlay.SingleLine(Root, "Heading", 19, TacticalOverlay.Paper, TextAnchor.MiddleLeft, true);
                    _title.text = title;
                    Detail = TacticalOverlay.SingleLine(Root, "Count", 14, TacticalOverlay.Muted, TextAnchor.MiddleRight);
                    _rule = TacticalOverlay.Block(Root, "Header divider", TacticalOverlay.Hairline);
                }

                internal void Place(Rect rect)
                {
                    TacticalOverlay.Place(Root, rect);
                    TacticalOverlay.Place(_title.rectTransform, new Rect(13f, 2f, rect.width - 105f, 36f));
                    TacticalOverlay.Place(Detail.rectTransform, new Rect(rect.width - 90f, 2f, 76f, 36f));
                    TacticalOverlay.Place(_rule.rectTransform, new Rect(12f, 38f, rect.width - 24f, 1f));
                }
            }
        }
    }
}
