using UnityEngine;

namespace MissionGunner
{
    internal static partial class Inventory
    {
        private const int PanelWidth = 1056;
        private const int PanelHeight = 550;
        private const int Cell = 68;
        private static readonly Color Ink = new Color32(14, 20, 21, 194);
        private static readonly Color Header = new Color32(33, 41, 40, 235);
        private static readonly Color Tile = new Color32(27, 34, 34, 211);
        private static readonly Color Stroke = new Color32(102, 109, 103, 140);
        private static readonly Color Amber = HudStyle.EquipmentAccent;
        private static readonly Color Paper = new Color32(238, 238, 228, 255);
        private static readonly Color Quiet = new Color32(181, 185, 170, 255);

        private static InventoryStack _selectedStack;
        private static InventoryItem _selectedGround;
        private static int _selectedSlot = -1;
        private static string _backpackNotice;
        private static Vector2 _vicinityScroll;
        private static GUIStyle _panelTitle;
        private static GUIStyle _panelLabel;
        private static GUIStyle _panelSmall;

        private static void DrawBackpack(Actor player)
        {
            if (_selectedStack != null && !Backpack.Stacks.Contains(_selectedStack)) { _selectedStack = null; }
            if (Time.unscaledTime >= _nextVicinityScan)
            {
                ScanVicinity(player);
                _nextVicinityScan = Time.unscaledTime + 0.2f;
            }
            if (!HudStyle.IsCurrent(_panelLabel))
            {
                _panelTitle = HudStyle.Label(20f, TextAnchor.MiddleLeft);
                _panelTitle.fontStyle = FontStyle.Bold;
                _panelLabel = HudStyle.Label(15f, TextAnchor.MiddleLeft);
                _panelLabel.clipping = TextClipping.Clip;
                _panelSmall = HudStyle.Label(12f, TextAnchor.MiddleLeft);
                _panelSmall.clipping = TextClipping.Clip;
            }

            var matrix = GUI.matrix;
            var color = GUI.color;
            try
            {
                FillRect(new Rect(0, 0, Screen.width, Screen.height), new Color32(11, 15, 15, 119));
                float scale = Mathf.Min(1.35f, Mathf.Min(Screen.width / 1110f, Screen.height / 610f));
                var offset = new Vector3((Screen.width - PanelWidth * scale) * 0.5f,
                    (Screen.height - PanelHeight * scale) * 0.5f, 0f);
                GUI.matrix = matrix * Matrix4x4.TRS(offset, Quaternion.identity, new Vector3(scale, scale, 1));

                Text(new Rect(0, 0, 330, 32), "Inventory", _panelTitle, Paper);
                if (ActionButton(new Rect(955, 0, 101, 32), "Close  /  " + KeyLabels[BackpackKeyIndex]))
                {
                    CloseBackpack();
                    return;
                }

                DrawVicinity();
                DrawGrid();
                DrawEquipped(player);
                DrawSelection(player);
            }
            finally
            {
                GUI.color = color;
                GUI.matrix = matrix;
            }
        }

        private static void Panel(Rect rect, string title, string detail = null)
        {
            FillRect(rect, Ink);
            FillRect(new Rect(rect.x, rect.y, rect.width, 34), Header);
            FillRect(new Rect(rect.x, rect.y + 33, rect.width, 1), Stroke);
            Text(new Rect(rect.x + 12, rect.y, rect.width - 22, 33), title, _panelLabel, Paper);
            if (detail != null) { Text(new Rect(rect.xMax - 72, rect.y, 65, 33), detail, _panelSmall, Quiet); }
        }

        private static void DrawVicinity()
        {
            Panel(new Rect(0, 44, 266, 460), "Vicinity", Vicinity.Count.ToString() + " nearby");
            if (Vicinity.Count == 0)
            {
                Text(new Rect(12, 86, 239, 32), "No reachable loot nearby", _panelLabel, Quiet);
                return;
            }

            _vicinityScroll = GUI.BeginScrollView(new Rect(9, 84, 249, 411), _vicinityScroll,
                new Rect(0, 0, 229, Vicinity.Count * 57));
            try
            {
                for (int i = 0; i < Vicinity.Count; i++)
                {
                    var item = Vicinity[i];
                    if (item == null || !item.Pickable()) { continue; }
                    float y = i * 57;
                    var rect = new Rect(0, y, 227, 53);
                    TileBorder(rect, item == _selectedGround);
                    ItemIcon(new Rect(6, y + 4, 60, 45), IconOf(item.Definition, item.Entry), item.Definition);
                    Text(new Rect(72, y + 3, 149, 23), ItemName(item.Definition, item.Entry), _panelLabel, Paper);
                    Text(new Rect(72, y + 27, 149, 18), ItemDetail(item.Definition, item.Entry, item.Ammo, item.Quantity),
                        _panelSmall, Quiet);
                    if (GUI.Button(rect, GUIContent.none, GUIStyle.none)) { Select(null, item, -1); }
                }
            }
            finally { GUI.EndScrollView(); }
        }

        private static void DrawGrid()
        {
            const int left = 289;
            const int top = 86;
            int occupied = 0;
            foreach (var stack in Backpack.Stacks) { occupied += stack.Columns * stack.Rows; }
            Panel(new Rect(280, 44, 426, 460), "Backpack", occupied + " / 36");
            for (int y = 0; y < InventoryGrid.Rows; y++)
            {
                for (int x = 0; x < InventoryGrid.Columns; x++)
                {
                    var rect = new Rect(left + x * Cell, top + y * Cell, Cell - 3, Cell - 3);
                    FillRect(rect, Stroke);
                    FillRect(new Rect(rect.x + 1, rect.y + 1, rect.width - 2, rect.height - 2), new Color32(14, 20, 20, 211));
                }
            }

            // Draw real footprints first so occupied tiles get input before the empty cells beneath them.
            foreach (var stack in Backpack.Stacks)
            {
                var rect = new Rect(left + stack.X * Cell, top + stack.Y * Cell,
                    stack.Columns * Cell - 3, stack.Rows * Cell - 3);
                TileBorder(rect, _selectedStack == stack);
                ItemIcon(new Rect(rect.x + 5, rect.y + 4, rect.width - 10, rect.height - 22),
                    IconOf(stack.Item, stack.Weapon), stack.Item);
                string label = stack.Quantity > 1 ? stack.Quantity + " × " + stack.Item.Name : ItemName(stack.Item, stack.Weapon);
                Text(new Rect(rect.x + 5, rect.yMax - 19, rect.width - 9, 17), label, _panelSmall, Paper);
                if (GUI.Button(rect, GUIContent.none, GUIStyle.none)) { Select(stack, null, -1); }
            }

            if (_selectedStack == null) { return; }
            // Click an empty cell to reposition the selected item. Moves keep their old footprint on failure.
            for (int y = 0; y < InventoryGrid.Rows; y++)
            {
                for (int x = 0; x < InventoryGrid.Columns; x++)
                {
                    if (GUI.Button(new Rect(left + x * Cell, top + y * Cell, Cell - 3, Cell - 3), GUIContent.none, GUIStyle.none))
                    {
                        _backpackNotice = Backpack.TryPlace(_selectedStack, x, y, _selectedStack.Rotated) ? null : "That item does not fit there.";
                    }
                }
            }
        }

        private static readonly string[] EquipmentLabels = { "Primary", "Secondary", "Gear 1", "Gear 2", "Gear 3" };

        private static void DrawEquipped(Actor player)
        {
            Panel(new Rect(720, 44, 336, 460), "Equipped");
            for (int slot = 0; slot < EquipmentLabels.Length; slot++)
            {
                var weapon = WeaponAt(player, slot);
                var entry = weapon != null ? weapon.weaponEntry : null;
                float y = 86 + slot * 82;
                var rect = new Rect(729, y, 318, 76);
                TileBorder(rect, _selectedSlot == slot);
                ItemIcon(new Rect(736, y + 8, 135, 57), IconOf(null, entry), null);
                Text(new Rect(879, y + 7, 155, 21), EquipmentLabels[slot], _panelSmall, Quiet);
                Text(new Rect(879, y + 26, 155, 22), entry != null ? NameOf(entry) : "Empty", _panelLabel, Paper);
                if (weapon != null)
                {
                    Text(new Rect(879, y + 49, 155, 18), AmmoLabel(weapon.ammo, weapon.spareAmmo), _panelSmall, Quiet);
                    if (GUI.Button(rect, GUIContent.none, GUIStyle.none)) { Select(null, null, slot); }
                }
            }
        }

        private static void DrawSelection(Actor player)
        {
            FillRect(new Rect(0, 513, PanelWidth, 37), Header);
            string label = "Select an item to see its actions.";
            if (_selectedGround != null && _selectedGround.Pickable())
            {
                var ground = _selectedGround;
                label = ItemName(ground.Definition, ground.Entry);
                if (ActionButton(new Rect(939, 516, 111, 31), "Take"))
                {
                    if (!InVicinity(player, ground)) { _backpackNotice = "Item is out of reach."; }
                    else if (StoreGroundItem(ground)) { Select(null, null, -1); }
                    _nextVicinityScan = 0f;
                }
            }
            else if (_selectedStack != null)
            {
                var stack = _selectedStack;
                label = ItemName(stack.Item, stack.Weapon) + "   /   Select an empty cell to move";
                if (stack.Width != stack.Height && ActionButton(new Rect(701, 516, 111, 31), "Rotate"))
                {
                    _backpackNotice = Backpack.TryPlace(stack, stack.X, stack.Y, !stack.Rotated) ? null : "No room to rotate.";
                }
                bool usable = stack.Weapon != null || stack.Item.OnUse != null;
                if (usable && ActionButton(new Rect(820, 516, 111, 31), stack.Weapon != null ? "Equip" : "Use"))
                {
                    _backpackNotice = UseBackpackItem(player, stack) ? null : "Cannot use this item now.";
                    if (!Backpack.Stacks.Contains(stack)) { _selectedStack = null; }
                }
                if (Backpack.Stacks.Contains(stack) && ActionButton(new Rect(939, 516, 111, 31), "Drop"))
                {
                    Vector3 at = player.Position();
                    var point = ShortOfWalls(at, at + player.transform.forward.ToGround().normalized * DropDistance);
                    Vector3 ground;
                    if (Ground(point, at.y, player, out ground) && Spawn(stack.Weapon, ground, stack.Ammo, stack.Item, stack.Quantity))
                    {
                        Backpack.Stacks.Remove(stack);
                        Select(null, null, -1);
                        _nextVicinityScan = 0f;
                    }
                    else { _backpackNotice = "No ground to drop onto."; }
                }
            }
            else if (_selectedSlot >= 0)
            {
                var weapon = WeaponAt(player, _selectedSlot);
                label = weapon != null ? NameOf(weapon.weaponEntry) : "Slot is empty.";
                if (weapon != null && ActionButton(new Rect(939, 516, 111, 31), "Stow"))
                {
                    if (StowEquipped(player, _selectedSlot)) { Select(null, null, -1); }
                    else { _backpackNotice = "No room in the backpack."; }
                }
            }
            Text(new Rect(11, 514, 680, 35), _backpackNotice ?? label, _panelLabel, _backpackNotice != null ? Amber : Paper);
        }

        private static void Select(InventoryStack stack, InventoryItem item, int slot)
        {
            _selectedStack = stack;
            _selectedGround = item;
            _selectedSlot = slot;
            _backpackNotice = null;
        }

        private static Weapon WeaponAt(Actor player, int slot)
        {
            return player.weapons != null && slot >= 0 && slot < player.weapons.Length ? player.weapons[slot] : null;
        }

        private static string ItemName(InventoryItemDefinition item, WeaponManager.WeaponEntry entry)
        {
            return item != null ? item.Name : NameOf(entry);
        }

        private static string ItemDetail(InventoryItemDefinition item, WeaponManager.WeaponEntry entry, Ammo ammo, int quantity)
        {
            if (item != null) { return item.Category + "  /  " + quantity; }
            return ammo != null && ammo.Loaded.Length > 0 && ammo.Spare.Length > 0 ?
                AmmoLabel(ammo.Loaded[0], ammo.Spare[0]) : entry.slot.ToString();
        }

        private static string AmmoLabel(int loaded, int spare)
        {
            return loaded >= 0 && spare >= 0 ? loaded + " / " + spare : "";
        }

        private static Sprite IconOf(InventoryItemDefinition item, WeaponManager.WeaponEntry entry)
        {
            return item != null ? item.Icon : entry != null ? entry.uiSprite : null;
        }

        private static void ItemIcon(Rect area, Sprite sprite, InventoryItemDefinition item)
        {
            if (sprite != null)
            {
                // Packed sprites can reject textureRect. Leave their item label available.
                if (sprite.packed && sprite.packingMode == SpritePackingMode.Tight) { return; }
                Rect src = sprite.textureRect;
                var tex = sprite.texture;
                float scale = Mathf.Min(area.width / src.width, area.height / src.height);
                var rect = new Rect(area.center.x - src.width * scale * 0.5f,
                    area.center.y - src.height * scale * 0.5f, src.width * scale, src.height * scale);
                GUI.color = Paper;
                GUI.DrawTextureWithTexCoords(rect, tex, new Rect(src.x / tex.width, src.y / tex.height,
                    src.width / tex.width, src.height / tex.height));
            }
            else if (item != null)
            {
                var at = area.center;
                FillRect(new Rect(at.x - 13, at.y - 10, 26, 20), Stroke);
                FillRect(new Rect(at.x - 12, at.y - 9, 24, 18), Ink);
                FillRect(new Rect(at.x - 5, at.y - 1, 10, 2), Amber);
                if (item == FieldDressing) { FillRect(new Rect(at.x - 1, at.y - 5, 2, 10), Amber); }
            }
        }

        private static bool ActionButton(Rect rect, string label)
        {
            bool hover = rect.Contains(Event.current.mousePosition);
            TileBorder(rect, hover);
            Text(new Rect(rect.x + 10, rect.y, rect.width - 16, rect.height), label, _panelLabel, hover ? Amber : Paper);
            return GUI.Button(rect, GUIContent.none, GUIStyle.none);
        }

        private static void TileBorder(Rect rect, bool selected)
        {
            FillRect(rect, selected ? Amber : Stroke);
            FillRect(new Rect(rect.x + 1, rect.y + 1, rect.width - 2, rect.height - 2), Tile);
        }

        private static void FillRect(Rect rect, Color color)
        {
            GUI.color = color;
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
        }

        private static void Text(Rect rect, string value, GUIStyle style, Color color)
        {
            GUI.color = color;
            GUI.Label(rect, value, style);
        }
    }
}
