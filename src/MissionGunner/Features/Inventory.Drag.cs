using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace MissionGunner
{
    internal static partial class Inventory
    {
        private sealed partial class BackpackView
        {
            private enum Destination { None, Backpack, Equipment, Ground }

            private struct DropTarget
            {
                internal Destination Area;
                internal int X;
                internal int Y;
                internal int Slot;
                internal int Mask;
                internal InventoryEntry Swap;
                internal bool Valid;
            }

            private sealed class Drag
            {
                internal TileView Tile;
                internal InventoryEntry Stored;
                internal InventoryItem Ground;
                internal Weapon Weapon;
                internal InventoryEntry Supply;
                internal int Slot;
                internal InventoryEntry Shape;
                internal Vector2 Grip;
            }

            private Drag _drag;
            private TileView _ghost;
            private RectTransform _previews;
            private readonly List<Image> _previewCells = new List<Image>();
            private TileView _pointed;
            private TileView _hover;
            private float _hoverSince;
            private RectTransform _tooltip;
            private CanvasGroup _tooltipFade;
            private Text _tooltipName;
            private Text _tooltipDetail;
            private Text _tooltipAction;
            private Image _tooltipAccent;
            private float _noticeUntil;
            private string _notice;
            private object _lastClickItem;
            private float _lastClickAt;

            private void CreateDragAndTooltip(RectTransform root)
            {
                _previews = TacticalOverlay.Node(root, "Drop preview");
                _ghost = new TileView(null, root, "Dragged item");
                _ghost.Root.gameObject.SetActive(false);
                _tooltip = TacticalOverlay.Node(root, "Hovered item details");
                _tooltipFade = _tooltip.gameObject.AddComponent<CanvasGroup>();
                _tooltipFade.blocksRaycasts = false;
                var surface = TacticalOverlay.Block(_tooltip, "Surface", new Color32(18, 24, 27, 246));
                TacticalOverlay.Stretch(surface.rectTransform);
                _tooltipAccent = TacticalOverlay.Block(_tooltip, "Accent", TacticalOverlay.Accent);
                _tooltipName = TacticalOverlay.Label(_tooltip, "Name", 19, TacticalOverlay.Paper, TextAnchor.UpperLeft, true);
                _tooltipDetail = TacticalOverlay.Label(_tooltip, "Details", 14, TacticalOverlay.Muted, TextAnchor.UpperLeft);
                _tooltipAction = TacticalOverlay.Label(_tooltip, "Action", 13, TacticalOverlay.Accent, TextAnchor.MiddleLeft);
                _tooltip.gameObject.SetActive(false);
            }

            private void TickInteraction()
            {
                Vector2 pointer = Input.mousePosition;
                if (_drag != null)
                {
                    if (!Application.isFocused || (!Input.GetMouseButton(0) && !Input.GetMouseButtonUp(0)) || !DragIsLive())
                    {
                        CancelDrag();
                    }
                    else if (AheadsInput.Pressed(AheadsInput.Action.Rotate) && _drag.Shape.CanRotate)
                    {
                        _drag.Shape.Rotated = !_drag.Shape.Rotated;
                        Vector2 grip = _drag.Grip;
                        _drag.Grip = _drag.Shape.Rotated ? new Vector2(1f - grip.y, grip.x) : new Vector2(grip.y, 1f - grip.x);
                    }
                    MoveDrag(pointer);
                }
                else
                {
                    UpdateTooltip(pointer);
                    if (Application.isFocused && _hover != null && AheadsInput.Pressed(AheadsInput.Action.UseItem))
                    {
                        var supply = _hover.Supply ?? _hover.Stored;
                        if (supply != null && supply.Item != null && supply.Item.OnUse != null &&
                            !UseSupply(_player, supply, _hover.Slot)) { Notice("Cannot use this item now."); }
                    }
                }

                if (_drag == null)
                {
                    bool notice = Time.unscaledTime < _noticeUntil;
                    _status.text = notice ? _notice : Controls;
                    _status.color = notice ? TacticalOverlay.Accent : TacticalOverlay.Muted;
                }
            }

            private void Enter(TileView view)
            {
                if (!TileIsLive(view)) { return; }
                _pointed = view;
                if (_drag != null) { return; }
                ClearHover();
                _hover = view;
                _hoverSince = Time.unscaledTime;
                view.SetTone(TacticalOverlay.Hover);
            }

            private void Exit(TileView view)
            {
                if (_pointed == view) { _pointed = null; }
                if (_hover == view) { ClearHover(); }
            }

            private void ClearHover()
            {
                if (_hover != null && _hover.Root != null) { _hover.SetTone(TacticalOverlay.Tile); }
                _hover = null;
                if (_tooltip != null) { _tooltip.gameObject.SetActive(false); }
            }

            private bool TileIsLive(TileView tile)
            {
                if (_player == null || _player != LocalPlayer.actor || tile.Root == null ||
                    !tile.Root.gameObject.activeInHierarchy || !tile.HasItem) { return false; }
                if (tile.Stored != null) { return Backpack.Entries.Contains(tile.Stored); }
                if (tile.Slot >= 0) { return EquipmentIsLive(tile.Slot, tile.Weapon, tile.Supply); }
                return tile.Ground != null && tile.Ground.Pickable();
            }

            private bool DragIsLive()
            {
                if (_player == null || _player != LocalPlayer.actor) { return false; }
                if (_drag.Stored != null) { return Backpack.Entries.Contains(_drag.Stored); }
                if (_drag.Slot >= 0) { return EquipmentIsLive(_drag.Slot, _drag.Weapon, _drag.Supply); }
                return _drag.Ground != null && _drag.Ground.Pickable();
            }

            private bool EquipmentIsLive(int slot, Weapon weapon, InventoryEntry supply)
            {
                return weapon != null ? WeaponAt(_player, slot) == weapon :
                    supply != null && WeaponAt(_player, slot) == null && EquippedSupply(_player, slot) == supply;
            }

            private void BeginDrag(TileView tile, PointerEventData data)
            {
                if (_drag != null || !Application.isFocused || HudLayers.Foreground != HudScreen.Inventory ||
                    !CanAct(_player) || !TileIsLive(tile)) { return; }
                Vector2 local;
                if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(tile.Root, data.pressPosition,
                    data.pressEventCamera, out local)) { return; }
                Rect bounds = tile.Root.rect;
                ClearHover();
                _lastClickItem = null;
                _drag = new Drag
                {
                    Tile = tile, Stored = tile.Stored, Ground = tile.Ground, Weapon = tile.Weapon,
                    Supply = tile.Supply, Slot = tile.Slot,
                    Shape = new InventoryEntry
                    {
                        Item = tile.Footprint.Item, Weapon = tile.Footprint.Weapon, Rotated = tile.Footprint.Rotated
                    },
                    Grip = new Vector2(Mathf.Clamp01((local.x - bounds.xMin) / bounds.width),
                                       Mathf.Clamp01((bounds.yMax - local.y) / bounds.height))
                };
                tile.SetTone(TacticalOverlay.Well, 0.34f);
                _ghost.SetGhost(_drag.Shape);
                _ghost.SetTone(TacticalOverlay.Hover, 0.9f);
                _ghost.Root.gameObject.SetActive(true);
                MoveDrag(data.position);
            }

            private void CancelDrag()
            {
                if (_drag != null && _drag.Tile.Root != null) { _drag.Tile.SetTone(TacticalOverlay.Tile); }
                _drag = null;
                if (_ghost.Root != null) { _ghost.Root.gameObject.SetActive(false); }
                foreach (var cell in _previewCells)
                {
                    if (cell != null) { cell.gameObject.SetActive(false); }
                }
            }

            private void MoveDrag(Vector2 screen)
            {
                if (_drag == null) { return; }
                Vector2 pointer = Overlay.Pointer(screen);
                Rect ghost = GhostRect(pointer);
                Rect safe = Overlay.Safe;
                ghost.x = Mathf.Clamp(ghost.x, safe.xMin, Mathf.Max(safe.xMin, safe.xMax - ghost.width));
                ghost.y = Mathf.Clamp(ghost.y, safe.yMin, Mathf.Max(safe.yMin, safe.yMax - ghost.height));
                _ghost.SetBounds(ghost, _layout.Cell);
                var target = ResolveDrop(pointer);
                Preview(target);
                _status.text = DropHint(target);
                _status.color = target.Area == Destination.None ? TacticalOverlay.Muted :
                    (target.Valid ? TacticalOverlay.Valid : TacticalOverlay.Invalid);
            }

            private Rect GhostRect(Vector2 pointer)
            {
                var bounds = _layout.CellRect(0, 0, _drag.Shape.Columns, _drag.Shape.Rows);
                bounds.position = pointer - Vector2.Scale(_drag.Grip, bounds.size);
                return bounds;
            }

            private DropTarget ResolveDrop(Vector2 pointer)
            {
                var target = new DropTarget();
                var shape = _drag.Shape;
                Rect grid = _layout.Grid;
                if (grid.Contains(pointer))
                {
                    Vector2 origin = (GhostRect(pointer).position - grid.position) / _layout.Cell;
                    target.Area = Destination.Backpack;
                    target.X = Mathf.Clamp(Mathf.RoundToInt(origin.x), 0, InventoryGrid.Columns - shape.Columns);
                    target.Y = Mathf.Clamp(Mathf.RoundToInt(origin.y), 0, InventoryGrid.Rows - shape.Rows);
                    target.Valid = _drag.Stored != null
                        ? Backpack.CanReorder(_drag.Stored, target.X, target.Y, shape.Rotated, out target.Swap)
                        : Backpack.CanPlace(shape, target.X, target.Y, shape.Rotated);
                }
                else if (_layout.Equipped.Contains(pointer))
                {
                    target.Area = Destination.Equipment;
                    target.Slot = -1;
                    for (int i = 0; i < _slots.Length; i++)
                    {
                        Rect slot = InventoryLayout.Offset(_layout.EquipmentSlot(i), _layout.Equipped.position);
                        if (!slot.Contains(pointer)) { continue; }
                        target.Slot = i;
                        target.Mask = EquipmentMask(_player, shape.Definition, i);
                        target.Valid = target.Mask != 0 && i != _drag.Slot;
                        break;
                    }
                }
                else if (_layout.Vicinity.Contains(pointer))
                {
                    target.Area = Destination.Ground;
                    target.Valid = _drag.Stored != null || _drag.Slot >= 0;
                }
                return target;
            }

            private string DropHint(DropTarget target)
            {
                switch (target.Area)
                {
                    case Destination.Backpack:
                        if (!target.Valid) { return "This footprint does not fit here."; }
                        return target.Swap != null ? "Release to swap backpack items" : "Release to place in backpack";
                    case Destination.Equipment:
                        if (target.Slot == _drag.Slot && target.Slot >= 0) { return "Already in this slot"; }
                        if (!target.Valid) { return "Choose an equipment slot."; }
                        for (int i = 0; i < _slots.Length; i++)
                        {
                            if (i == _drag.Slot) { continue; }
                            int occupied = EquipmentMask(_player, EquipmentDefinition(_player, i), i);
                            if ((occupied & target.Mask) != 0)
                            {
                                return _drag.Slot >= 0 ? "Release to move and make room for displaced gear" :
                                    "Release to equip. Displaced gear goes to your backpack or nearby.";
                            }
                        }
                        return "Release to equip";
                    case Destination.Ground: return target.Valid ? "Release to drop at your feet" : "Drag loot to your backpack or equipment";
                    default: return "Drag over a destination     /     " + AheadsInput.Label(AheadsInput.Action.Rotate) + "  Rotate";
                }
            }

            private void Preview(DropTarget target)
            {
                int visible = 0;
                Color color = target.Valid ? TacticalOverlay.Valid : TacticalOverlay.Invalid;
                color.a = target.Valid ? 0.35f : 0.4f;
                if (target.Area == Destination.Backpack)
                {
                    var shape = _drag.Shape;
                    int x = target.X;
                    int y = target.Y;
                    for (int row = 0; row < shape.Rows; row++)
                    {
                        for (int col = 0; col < shape.Columns; col++)
                        {
                            if (x + col < 0 || x + col >= InventoryGrid.Columns || y + row < 0 ||
                                y + row >= InventoryGrid.Rows || !shape.Occupies(col, row, shape.Rotated)) { continue; }
                            Mark(ref visible, InventoryLayout.Offset(_layout.CellRect(x + col, y + row, 1, 1),
                                _layout.Grid.position), color);
                        }
                    }
                }
                else if (target.Area == Destination.Equipment && target.Slot >= 0)
                {
                    for (int i = 0; i < _slots.Length; i++)
                    {
                        if ((target.Mask & (1 << i)) == 0) { continue; }
                        Mark(ref visible, InventoryLayout.Offset(_layout.EquipmentSlot(i),
                            _layout.Equipped.position), color);
                    }
                }
                else if (target.Area == Destination.Ground && target.Valid)
                {
                    Mark(ref visible, new Rect(_layout.Vicinity.x + 12f, _layout.Vicinity.y + 38f,
                        _layout.Vicinity.width - 24f, 2f), TacticalOverlay.Valid);
                }
                for (int i = visible; i < _previewCells.Count; i++) { _previewCells[i].gameObject.SetActive(false); }
            }

            private void Mark(ref int index, Rect bounds, Color color)
            {
                if (index == _previewCells.Count)
                {
                    _previewCells.Add(TacticalOverlay.Block(_previews, "Valid footprint", color));
                }
                var graphic = _previewCells[index++];
                graphic.gameObject.SetActive(true);
                graphic.color = color;
                TacticalOverlay.Place(graphic.rectTransform, bounds);
            }

            private void EndDrag(Vector2 position)
            {
                if (_drag == null) { return; }
                if (!Application.isFocused || HudLayers.Foreground != HudScreen.Inventory ||
                    !CanAct(_player) || !DragIsLive() ||
                    (_drag.Ground != null && !InVicinity(_player, _drag.Ground)))
                {
                    Notice("That item is no longer available.");
                }
                else
                {
                    var target = ResolveDrop(Overlay.Pointer(position));
                    if (target.Area != Destination.None)
                    {
                        if (!target.Valid) { Notice(DropHint(target)); }
                        else if (!ApplyDrop(target))
                        {
                            Notice(target.Area == Destination.Ground ? "No reachable ground to drop onto." :
                                "The item could not be moved. It stayed in its original place.");
                        }
                        _nextVicinityScan = 0f;
                    }
                }
                CancelDrag();
                if (_pointed != null) { Enter(_pointed); }
            }

            private bool ApplyDrop(DropTarget target)
            {
                var drag = _drag;
                var payload = drag.Stored ?? (drag.Slot >= 0 ? ReadEquipment(_player, drag.Slot) : GroundEntry(drag.Ground));
                if (target.Area == Destination.Backpack)
                {
                    if (drag.Stored != null)
                    {
                        return Backpack.TryReorder(payload, target.X, target.Y, drag.Shape.Rotated);
                    }
                    else if (!Backpack.TryAddAt(payload, target.X, target.Y, drag.Shape.Rotated)) { return false; }
                }
                else if (target.Area == Destination.Equipment)
                {
                    return EquipLoot(_player, payload, drag.Ground, target.Slot, drag.Slot);
                }
                else if (!DropFromInventory(_player, payload)) { return false; }

                if (drag.Stored != null) { Backpack.Entries.Remove(drag.Stored); }
                if (drag.Ground != null) { drag.Ground.Consume(); }
                if (drag.Slot >= 0) { RemoveEquipmentItem(_player, drag.Slot); }
                return true;
            }

            private void Click(TileView tile, PointerEventData data)
            {
                if (_drag != null || !Application.isFocused || HudLayers.Foreground != HudScreen.Inventory ||
                    !CanAct(_player) || !TileIsLive(tile)) { return; }
                if (data.button != PointerEventData.InputButton.Left) { return; }
                object item = (object)tile.Ground ?? (object)tile.Weapon ?? tile.Supply ?? tile.Stored;
                float now = Time.unscaledTime;
                if (!ReferenceEquals(_lastClickItem, item) || now - _lastClickAt > 0.3f)
                {
                    _lastClickItem = item;
                    _lastClickAt = now;
                    return;
                }
                _lastClickItem = null;
                if (tile.Ground != null)
                {
                    if (!InVicinity(_player, tile.Ground)) { Notice("That item is no longer within reach."); }
                    else if (!StoreGroundItem(tile.Ground)) { Notice("No room in the backpack."); }
                    _nextVicinityScan = 0f;
                }
                else if (tile.Slot >= 0)
                {
                    if (!StowEquipped(_player, tile.Slot)) { Notice("No room in the backpack."); }
                }
                else if (tile.Stored != null && !EquipLoot(_player, tile.Stored))
                {
                    Notice("Cannot equip this item now.");
                }
            }

            private void Notice(string text)
            {
                _notice = text;
                _noticeUntil = Time.unscaledTime + 2.8f;
            }

            private void UpdateTooltip(Vector2 screen)
            {
                if (_hover == null) { return; }
                if (!TileIsLive(_hover)) { ClearHover(); return; }
                float age = Time.unscaledTime - _hoverSince;
                if (age < 0.12f) { return; }
                var definition = _hover.Footprint.Item;
                var entry = _hover.Footprint.Weapon;
                _tooltipName.text = definition != null ? definition.Name : NameOf(entry);
                if (definition != null)
                {
                    _tooltipDetail.text = definition.Category;
                    _tooltipAction.text = "";
                }
                else
                {
                    var ammo = _hover.Stored != null ? _hover.Stored.Ammo : _hover.Ground != null ? _hover.Ground.Ammo : null;
                    var saved = ammo != null && ammo.Parts.Length > 0
                        ? ammo.Parts[0] : new Ammunition.Snapshot { Loaded = -1, Spare = -1 };
                    int loaded = _hover.Weapon != null ? _hover.Weapon.ammo : saved.Loaded;
                    int spare = _hover.Weapon != null ? _hover.Weapon.spareAmmo : saved.Spare;
                    var pack = _hover.Weapon != null ? Ammunition.GetPack(_hover.Weapon) : saved.Pack;
                    _tooltipDetail.text = EquipmentKind(entry.slot) + (loaded >= 0 && spare >= 0 ?
                        "   /   " + loaded + " loaded   ·   " + spare + " spare" : "") +
                        (pack != null ? "   ·   " + pack.Ready + "/" + (pack.Count - 1) + " spare mags loaded" : "");
                    _tooltipAction.text = "";
                }
                string useHint = definition != null && definition.OnUse != null ?
                    " / " + AheadsInput.Label(AheadsInput.Action.UseItem) + " to use" : "";
                if (_hover.Ground != null) { _tooltipAction.text = "Double-click to stow"; }
                else if (_hover.Slot >= 0)
                {
                    _tooltipAction.text = "Double-click to stow" + useHint;
                }
                else
                {
                    _tooltipAction.text = "Double-click to equip" + useHint;
                }

                Rect safe = Overlay.Safe;
                Vector2 pointer = Overlay.Pointer(screen);
                float width = Mathf.Min(325f, safe.width - 16f);
                float lineWidth = width - 28f;
                _tooltip.gameObject.SetActive(true);
                SetTooltipWidth(_tooltipName.rectTransform, lineWidth);
                SetTooltipWidth(_tooltipDetail.rectTransform, lineWidth);
                float nameHeight = Mathf.Ceil(_tooltipName.preferredHeight) + 3f;
                float detailHeight = Mathf.Ceil(_tooltipDetail.preferredHeight) + 3f;
                float actionHeight = string.IsNullOrEmpty(_tooltipAction.text) ? 0f : 23f;
                float available = safe.height - 45f - actionHeight;
                detailHeight = Mathf.Min(detailHeight, available * 0.45f);
                nameHeight = Mathf.Min(nameHeight, available - detailHeight);
                float height = 31f + nameHeight + detailHeight + actionHeight;
                float x = pointer.x + 20f;
                if (x + width > safe.xMax - 6f) { x = pointer.x - width - 16f; }
                float y = pointer.y + 17f;
                if (y + height > safe.yMax - 6f) { y = pointer.y - height - 12f; }
                TacticalOverlay.Place(_tooltip, new Rect(Mathf.Clamp(x, safe.xMin + 6f, safe.xMax - width - 6f),
                    Mathf.Clamp(y, safe.yMin + 6f, safe.yMax - height - 6f), width, height));
                TacticalOverlay.Place(_tooltipName.rectTransform, new Rect(14f, 12f, lineWidth, nameHeight));
                TacticalOverlay.Place(_tooltipDetail.rectTransform, new Rect(14f, 16f + nameHeight, lineWidth, detailHeight));
                TacticalOverlay.Place(_tooltipAction.rectTransform, new Rect(14f, 20f + nameHeight + detailHeight, lineWidth, actionHeight));
                TacticalOverlay.Place(_tooltipAccent.rectTransform, new Rect(0f, 0f, 2f, height));
                _tooltipFade.alpha = Mathf.Clamp01((age - 0.12f) * 12f);
            }

            private static void SetTooltipWidth(RectTransform rect, float width)
            {
                if (rect.sizeDelta.x != width) { rect.sizeDelta = new Vector2(width, rect.sizeDelta.y); }
            }

            private static string EquipmentKind(WeaponManager.WeaponSlot slot)
            {
                if (slot == WeaponManager.WeaponSlot.Primary) { return "Primary"; }
                if (slot == WeaponManager.WeaponSlot.Secondary) { return "Sidearm"; }
                return slot == WeaponManager.WeaponSlot.LargeGear ? "Large gear" : "Gear";
            }
        }
    }
}
