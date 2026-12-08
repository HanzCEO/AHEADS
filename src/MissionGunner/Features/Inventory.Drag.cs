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
                internal bool Valid;
                internal InventoryStack Merge;
            }

            private sealed class Drag
            {
                internal TileView Tile;
                internal InventoryStack Stored;
                internal InventoryItem Ground;
                internal Weapon Weapon;
                internal int Slot;
                internal InventoryStack Shape;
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
                    else if (Input.GetKeyDown(KeyCode.R) &&
                        (_drag.Shape.Width != _drag.Shape.Height || (_drag.Shape.Item != null && _drag.Shape.Item.IsIrregular)))
                    {
                        _drag.Shape.Rotated = !_drag.Shape.Rotated;
                        Vector2 grip = _drag.Grip;
                        _drag.Grip = _drag.Shape.Rotated ? new Vector2(1f - grip.y, grip.x) : new Vector2(grip.y, 1f - grip.x);
                    }
                    MoveDrag(pointer);
                }
                else { UpdateTooltip(pointer); }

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
                if (tile.Stored != null) { return Backpack.Stacks.Contains(tile.Stored); }
                if (tile.Slot >= 0) { return tile.Weapon != null && WeaponAt(_player, tile.Slot) == tile.Weapon; }
                return tile.Ground != null && tile.Ground.Pickable();
            }

            private bool DragIsLive()
            {
                if (_player == null || _player != LocalPlayer.actor) { return false; }
                if (_drag.Stored != null) { return Backpack.Stacks.Contains(_drag.Stored); }
                if (_drag.Slot >= 0) { return _drag.Weapon != null && WeaponAt(_player, _drag.Slot) == _drag.Weapon; }
                return _drag.Ground != null && _drag.Ground.Pickable();
            }

            private void BeginDrag(TileView tile, PointerEventData data)
            {
                if (_drag != null || !TileIsLive(tile)) { return; }
                Vector2 local;
                if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(tile.Root, data.pressPosition,
                    data.pressEventCamera, out local)) { return; }
                Rect bounds = tile.Root.rect;
                ClearHover();
                _drag = new Drag
                {
                    Tile = tile, Stored = tile.Stored, Ground = tile.Ground, Weapon = tile.Weapon, Slot = tile.Slot,
                    Shape = new InventoryStack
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
                    Vector2 hit = (pointer - grid.position) / _layout.Cell;
                    Vector2 origin = (GhostRect(pointer).position - grid.position) / _layout.Cell;
                    target.Area = Destination.Backpack;
                    target.X = Mathf.FloorToInt(origin.x + 0.5f);
                    target.Y = Mathf.FloorToInt(origin.y + 0.5f);
                    var other = Backpack.At(Mathf.FloorToInt(hit.x), Mathf.FloorToInt(hit.y));
                    if (shape.Item != null && other != null && other != _drag.Stored && other.Item == shape.Item &&
                        other.Quantity < other.Item.MaxStack)
                    {
                        target.Merge = other;
                        target.Valid = true;
                        return target;
                    }
                    target.Valid = Backpack.CanPlace(_drag.Stored ?? shape, target.X, target.Y, shape.Rotated);
                }
                else if (_layout.Equipped.Contains(pointer))
                {
                    target.Area = Destination.Equipment;
                    target.Slot = -1;
                    for (int i = 0; i < _slots.Length; i++)
                    {
                        if (i == 4 && _largeGear) { continue; }
                        Rect slot = InventoryLayout.Offset(_layout.EquipmentSlot(i, _largeGear), _layout.Equipped.position);
                        if (!slot.Contains(pointer)) { continue; }
                        target.Slot = i;
                        target.Valid = _drag.Slot >= 0 ? CanMoveEquipped(_player, _drag.Weapon, _drag.Slot, i) :
                            FitsEquipmentSlot(_player, shape.Weapon, i);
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
                    case Destination.Backpack: return !target.Valid ? "This footprint does not fit here." :
                        target.Merge != null ? "Release to combine stacks" : "Release to place in backpack";
                    case Destination.Equipment:
                        if (!target.Valid) { return "Choose a compatible equipment slot."; }
                        if (_drag.Slot < 0 && WeaponAt(_player, target.Slot) != null)
                        {
                            return _drag.Ground != null ? "Release to equip. Replaced gear goes to your backpack if it fits." :
                                "Release to equip. Replaced gear drops nearby.";
                        }
                        return "Release to equip";
                    case Destination.Ground: return target.Valid ? "Release to drop at your feet" : "Drag loot to your backpack or equipment";
                    default: return "Drag over a destination     /     R  Rotate";
                }
            }

            private void Preview(DropTarget target)
            {
                int visible = 0;
                Color color = target.Valid ? TacticalOverlay.Valid : TacticalOverlay.Invalid;
                color.a = target.Valid ? 0.35f : 0.4f;
                if (target.Area == Destination.Backpack)
                {
                    var shape = target.Merge ?? _drag.Shape;
                    int x = target.Merge != null ? shape.X : target.X;
                    int y = target.Merge != null ? shape.Y : target.Y;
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
                    bool large = _largeGear || (target.Valid && _drag.Shape.Weapon.slot == WeaponManager.WeaponSlot.LargeGear);
                    Mark(ref visible, InventoryLayout.Offset(_layout.EquipmentSlot(target.Slot, large),
                        _layout.Equipped.position), color);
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
                var target = ResolveDrop(Overlay.Pointer(position));
                if (target.Area != Destination.None)
                {
                    if (!Application.isFocused || HudLayers.Foreground != HudScreen.Inventory ||
                        !CanAct(_player) || !DragIsLive() ||
                        (_drag.Ground != null && !InVicinity(_player, _drag.Ground)))
                    {
                        Notice("That item is no longer within reach.");
                    }
                    else if (!target.Valid) { Notice(DropHint(target)); }
                    else if (!ApplyDrop(target))
                    {
                        Notice(target.Area == Destination.Ground ? "No reachable ground to drop onto." :
                            "The item could not be moved.");
                    }
                    _nextVicinityScan = 0f;
                }
                CancelDrag();
                if (_pointed != null) { Enter(_pointed); }
            }

            private bool ApplyDrop(DropTarget target)
            {
                var drag = _drag;
                if (target.Area == Destination.Equipment && drag.Slot >= 0)
                {
                    return MoveEquipped(_player, drag.Weapon, drag.Slot, target.Slot);
                }
                var payload = drag.Stored ?? (drag.Slot >= 0 ? new InventoryStack
                    { Weapon = drag.Weapon.weaponEntry, Ammo = Ammo.Read(drag.Weapon) } : GroundStack(drag.Ground));
                if (target.Area == Destination.Backpack)
                {
                    if (target.Merge != null)
                    {
                        int count = Mathf.Min(payload.Quantity, target.Merge.Item.MaxStack - target.Merge.Quantity);
                        if (count <= 0) { return false; }
                        target.Merge.Quantity += count;
                        if (drag.Ground != null) { drag.Ground.Quantity -= count; }
                        if ((payload.Quantity -= count) > 0) { return true; }
                    }
                    else if (drag.Stored != null)
                    {
                        return Backpack.TryPlace(payload, target.X, target.Y, drag.Shape.Rotated);
                    }
                    else if (!Backpack.TryAddAt(payload, target.X, target.Y, drag.Shape.Rotated)) { return false; }
                }
                else if (target.Area == Destination.Equipment)
                {
                    return EquipLoot(_player, payload, drag.Ground, target.Slot);
                }
                else if (!DropFromInventory(_player, payload)) { return false; }

                if (drag.Stored != null) { Backpack.Stacks.Remove(drag.Stored); }
                if (drag.Ground != null) { drag.Ground.Consume(); }
                if (drag.Slot >= 0) { RemoveEquipped(_player, drag.Slot, drag.Weapon); }
                return true;
            }

            private void Click(TileView tile, PointerEventData data)
            {
                if (_drag != null || !Application.isFocused || HudLayers.Foreground != HudScreen.Inventory ||
                    !CanAct(_player) || !TileIsLive(tile)) { return; }
                if (data.button == PointerEventData.InputButton.Right)
                {
                    if (tile.Stored != null && tile.Stored.Item != null && tile.Stored.Item.OnUse != null &&
                        !UseBackpackItem(_player, tile.Stored)) { Notice("Cannot use this item now."); }
                    return;
                }
                if (data.button != PointerEventData.InputButton.Left || data.clickCount != 2) { return; }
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
                else if (tile.Stored != null && tile.Stored.Weapon != null &&
                    !UseBackpackItem(_player, tile.Stored)) { Notice("Cannot equip this item now."); }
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
                    int qty = _hover.Stored != null ? _hover.Stored.Quantity : _hover.Ground.Quantity;
                    _tooltipDetail.text = definition.Category + "   /   Stack of " + qty;
                    _tooltipAction.text = _hover.Stored != null && definition.OnUse != null ? "Right-click to use" : "";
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
                if (_hover.Ground != null) { _tooltipAction.text = "Double-click to take"; }
                else if (_hover.Slot >= 0) { _tooltipAction.text = "Double-click to stow"; }
                else if (entry != null) { _tooltipAction.text = "Drag to an equipment slot"; }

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
