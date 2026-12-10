using System;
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
            private sealed class TileView
            {
                internal readonly RectTransform Root;
                internal readonly Image Surface;
                internal InventoryEntry Stored;
                internal InventoryItem Ground;
                internal Weapon Weapon;
                internal InventoryEntry Supply;
                internal int Slot = -1;
                internal InventoryEntry Footprint;
                private readonly bool _input;
                private readonly Image _icon;
                private readonly Text _empty;
                private readonly List<Image> _shape = new List<Image>();
                private InventoryItemDefinition _lastDefinition;
                private WeaponManager.WeaponEntry _lastEntry;
                private bool _irregular;
                private Rect _lastBounds;
                private float _cell;
                private bool _rotated;
                private Color _tone = TacticalOverlay.Tile;
                private float _iconAlpha = 1f;

                internal TileView(BackpackView view, RectTransform parent, string name, bool equipment = false)
                {
                    _input = view != null;
                    Surface = TacticalOverlay.Block(parent, name, TacticalOverlay.Tile, _input);
                    Root = Surface.rectTransform;
                    if (_input)
                    {
                        var input = Surface.gameObject.AddComponent<InventoryTileInput>();
                        input.Enter = () => view.Enter(this);
                        input.Exit = () => view.Exit(this);
                        input.Begin = pointer => view.BeginDrag(this, pointer);
                        input.Move = pointer => view.MoveDrag(pointer.position);
                        input.End = pointer => view.EndDrag(pointer.position);
                        input.Click = pointer => view.Click(this, pointer);
                    }
                    _icon = TacticalOverlay.Block(Root, "Item icon", Color.white);
                    _icon.preserveAspect = true;
                    _icon.useSpriteMesh = true;
                    _icon.rectTransform.pivot = Vector2.one * 0.5f;
                    if (equipment)
                    {
                        _empty = TacticalOverlay.SingleLine(Root, "Empty slot", 13, TacticalOverlay.Muted, TextAnchor.MiddleCenter);
                        _empty.text = name;
                        TacticalOverlay.Stretch(_empty.rectTransform);
                    }
                    Footprint = new InventoryEntry();
                }

                internal bool HasItem { get { return Footprint.Item != null || Footprint.Weapon != null; } }

                internal void SetStored(InventoryEntry entry)
                {
                    Stored = entry;
                    Footprint = entry;
                    SetArt();
                }

                internal void SetGround(InventoryItem item)
                {
                    Ground = item;
                    Footprint.Item = item.Definition;
                    Footprint.Weapon = item.Entry;
                    SetArt();
                }

                internal void SetEquipment(Weapon weapon, InventoryEntry supply, string label)
                {
                    Weapon = weapon;
                    Supply = supply;
                    Footprint.Item = weapon == null && supply != null ? supply.Item : null;
                    Footprint.Weapon = weapon != null ? weapon.weaponEntry : null;
                    _empty.text = label;
                    SetArt();
                }

                internal void SetGhost(InventoryEntry entry)
                {
                    Footprint = entry;
                    SetArt();
                }

                private void SetArt()
                {
                    var definition = Footprint.Item;
                    var entry = Footprint.Weapon;
                    bool hasItem = definition != null || entry != null;
                    _icon.gameObject.SetActive(hasItem);
                    if (_empty != null) { _empty.gameObject.SetActive(!hasItem); }
                    if (_lastDefinition == definition && _lastEntry == entry) { return; }
                    _lastDefinition = definition;
                    _lastEntry = entry;
                    Material material = null;
                    _icon.sprite = hasItem ? GetItemSprite(definition, entry, out material) : null;
                    _icon.material = material;
                    _lastBounds = default(Rect);
                }

                internal void SetBounds(Rect bounds, float cell)
                {
                    bool rotated = Footprint.Rotated;
                    if (_lastBounds == bounds && _cell == cell && _rotated == rotated) { return; }
                    _lastBounds = bounds;
                    _cell = cell;
                    _rotated = rotated;
                    TacticalOverlay.Place(Root, bounds);
                    _irregular = Slot < 0 && Footprint.Irregular;
                    Surface.color = _irregular ? Color.clear : _tone;
                    Surface.raycastTarget = _input && !_irregular;

                    int visible = 0;
                    if (_irregular)
                    {
                        for (int y = 0; y < Footprint.Rows; y++)
                        {
                            for (int x = 0; x < Footprint.Columns; x++)
                            {
                                if (!Footprint.Occupies(x, y, rotated)) { continue; }
                                if (visible == _shape.Count)
                                {
                                    _shape.Add(TacticalOverlay.Block(Root, "Footprint cell", _tone, _input));
                                }
                                var piece = _shape[visible++];
                                piece.gameObject.SetActive(true);
                                TacticalOverlay.Place(piece.rectTransform,
                                    new Rect(x * cell, y * cell, cell - 2f, cell - 2f));
                            }
                        }
                    }
                    for (int i = visible; i < _shape.Count; i++) { _shape[i].gameObject.SetActive(false); }
                    _icon.transform.SetAsLastSibling();
                    var image = _icon.rectTransform;
                    float inset = Mathf.Clamp(cell * 0.115f, 3f, 9f);
                    image.anchoredPosition = new Vector2(bounds.width * 0.5f, -bounds.height * 0.5f);
                    var size = new Vector2(bounds.width - 2f * inset, bounds.height - 2f * inset);
                    // The icon turns with its footprint. Its rect is sized before the local rotation.
                    image.sizeDelta = rotated ? new Vector2(size.y, size.x) : size;
                    image.localRotation = Quaternion.Euler(0f, 0f, rotated ? -90f : 0f);
                }

                internal void SetTone(Color tone, float iconAlpha = 1f)
                {
                    if (_tone == tone && _iconAlpha == iconAlpha) { return; }
                    _tone = tone;
                    _iconAlpha = iconAlpha;
                    Surface.color = _irregular ? Color.clear : tone;
                    foreach (var piece in _shape) { piece.color = tone; }
                    _icon.color = new Color(1f, 1f, 1f, iconAlpha);
                }

                internal void Remove()
                {
                    Root.gameObject.SetActive(false);
                    UnityEngine.Object.Destroy(Root.gameObject);
                }
            }
        }

    internal static Sprite GetItemSprite(InventoryItemDefinition definition, WeaponManager.WeaponEntry entry,
        out Material material)
    {
        material = null;
        if (definition != null && definition.Icon != null) { return definition.Icon; }
        if (entry != null)
        {
            Sprite sprite = entry.uiSprite;
            if (sprite == null && entry.prefab != null)
            {
                var weapon = entry.prefab.GetComponent<Weapon>();
                if (weapon != null) { sprite = weapon.uiSprite; }
            }
            if (sprite != null)
            {
                material = InventoryIcons.WeaponMaterial();
                if (material != null) { return sprite; }
            }
            return InventoryIcons.ForWeapon(entry.slot);
        }
        return InventoryIcons.ForSupply(definition == FieldDressing);
    }

    /// <summary>The icon a menu shows for an item, with no material to apply.</summary>
    internal static Sprite IconFor(InventoryItemDefinition definition, WeaponManager.WeaponEntry entry)
    {
        Material material;
        return GetItemSprite(definition, entry, out material);
    }
    }

    internal sealed class InventoryTileInput : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler,
        IBeginDragHandler, IDragHandler, IEndDragHandler, IPointerClickHandler
    {
        internal Action Enter;
        internal Action Exit;
        internal Action<PointerEventData> Begin;
        internal Action<PointerEventData> Move;
        internal Action<PointerEventData> End;
        internal Action<PointerEventData> Click;

        public void OnPointerEnter(PointerEventData data) { Enter(); }
        public void OnPointerExit(PointerEventData data) { Exit(); }
        public void OnBeginDrag(PointerEventData data) { if (data.button == PointerEventData.InputButton.Left) { Begin(data); } }
        public void OnDrag(PointerEventData data) { if (data.button == PointerEventData.InputButton.Left) { Move(data); } }
        public void OnEndDrag(PointerEventData data) { if (data.button == PointerEventData.InputButton.Left) { End(data); } }
        public void OnPointerClick(PointerEventData data) { Click(data); }
    }
}
