using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace MissionGunner
{
    /// <summary>
    /// The bag the player packs before spawning.
    ///
    /// Ravenfield's loadout screen fills five weapon slots and nothing else. Anything a soldier
    /// carries besides a weapon had no way to be chosen at all. This is the missing half. A Bags
    /// button under the native loadout opens the bag screen, the player spends points on supplies.
    /// The kit is issued into the backpack on every spawn.
    ///
    /// Everything in it is an item in the same 6x6 grid the in-match backpack uses, which packs the
    /// bag the way it is later looted. A dressing is one cell. A magazine is one cell too, because a
    /// spare magazine is something a soldier carries, not a round count handed to the weapon. Using
    /// it fills the weapon that takes it, and the magazine HUD takes over from there.
    ///
    /// The kit lives for the match, not the level. It survives a respawn and is cleared by the same
    /// reset that clears the ground. The points are a mutator setting. The size of a bag is
    /// therefore a match decision like the rest.
    /// </summary>
    internal static partial class LoadoutKit
    {
        internal const string PointsId = "kitPoints";
        internal const int DefaultPoints = 10;
        internal const int ItemCost = 1;
        internal const int MagazineCost = 2;

        /// <summary>One row of the supplies list.</summary>
        internal struct CatalogItem
        {
            internal string Name;
            internal string Detail;
            internal Sprite Icon;
            internal int Cost;
            internal int Count;
            internal InventoryItemDefinition Item;
        }

        private static readonly InventoryGrid Grid = new InventoryGrid();
        private static KitView _view;
        private static GameObject _button;
        private static bool _warned;
        private static int _closedFrame = -1;
        private static bool _panelHidden;

        internal static IList<InventoryEntry> Items { get { return Grid.Entries; } }

        /// <summary>
        /// Bumped whenever the packed kit changes. The editor redraws on a new number instead of
        /// comparing every item it draws, so a change made here is never missed on screen.
        /// </summary>
        internal static int Version { get; private set; }

        internal static int Budget
        {
            get
            {
                return Mathf.Clamp(Mathf.RoundToInt(Mutators.Range(Mutators.Feature.Inventory, PointsId, DefaultPoints)),
                    ItemCost, 999);
            }
        }

        internal static int Spent
        {
            get
            {
                int total = 0;
                foreach (var entry in Grid.Entries) { total += Cost(entry.Item); }
                return total;
            }
        }

        internal static int Remaining { get { return Mathf.Max(0, Budget - Spent); } }

        /// <summary>
        /// What one copy of an item costs. A magazine is a whole spare magazine and costs more than a
        /// dressing. It also takes a cell in the grid, like anything else, which is what a bag of
        /// magazines is.
        /// </summary>
        internal static int Cost(InventoryItemDefinition item)
        {
            return Magazines.IsMagazine(item) ? MagazineCost : ItemCost;
        }

        // ------------------------------------------------------------------ what the player can pick

        /// <summary>Every supply the current loadout can be packed with, in reading order.</summary>
        internal static List<CatalogItem> Catalog()
        {
            var rows = new List<CatalogItem>(6);
            rows.Add(new CatalogItem
            {
                Name = "Field dressing",
                Detail = "Stops bleeding and treats a wound",
                Icon = Inventory.IconFor(Inventory.FieldDressing, null),
                Cost = ItemCost,
                Count = CountItem(Inventory.FieldDressing),
                Item = Inventory.FieldDressing
            });

            var ui = LoadoutUi.instance;
            if (ui == null || ui.loadout == null) { return rows; }
            AddMagazineRow(rows, "Primary", ui.loadout.primary);
            AddMagazineRow(rows, "Sidearm", ui.loadout.secondary);
            AddMagazineRow(rows, "Gear 1", ui.loadout.gear1);
            AddMagazineRow(rows, "Gear 2", ui.loadout.gear2);
            AddMagazineRow(rows, "Gear 3", ui.loadout.gear3);
            return rows;
        }

        private static void AddMagazineRow(List<CatalogItem> rows, string slot, WeaponManager.WeaponEntry entry)
        {
            if (entry == null || !Magazines.Supports(entry)) { return; }
            var definition = Magazines.Definition(entry);
            if (definition == null) { return; }
            // Two gear slots can hold the same entry. Two identical rows would be one choice.
            foreach (var row in rows)
            {
                if (row.Item == definition) { return; }
            }
            rows.Add(new CatalogItem
            {
                Name = string.IsNullOrEmpty(entry.name) ? "Magazine" : entry.name,
                Detail = slot + " magazine, " + Magazines.Capacity(entry) + " rounds",
                Icon = definition.Icon,
                Cost = MagazineCost,
                Count = CountItem(definition),
                Item = definition
            });
        }

        internal static int CountItem(InventoryItemDefinition item)
        {
            int total = 0;
            foreach (var entry in Grid.Entries)
            {
                if (entry.Item == item) { total++; }
            }
            return total;
        }

        /// <summary>The first packed copy of a definition, or null when the bag has none.</summary>
        internal static InventoryEntry FindItem(InventoryItemDefinition item)
        {
            foreach (var entry in Grid.Entries)
            {
                if (entry.Item == item) { return entry; }
            }
            return null;
        }

        /// <summary>Adds one item when the grid and the points allow it.</summary>
        internal static bool AddItem(InventoryItemDefinition item)
        {
            if (item == null || Remaining < Cost(item)) { return false; }
            if (!Grid.TryAdd(new InventoryEntry { Item = item })) { return false; }
            Version++;
            return true;
        }

        internal static bool RemoveItem(InventoryEntry entry)
        {
            if (entry == null || !Grid.Entries.Remove(entry)) { return false; }
            Version++;
            return true;
        }

        // ------------------------------------------------------------------ issuing the kit

        /// <summary>
        /// Puts the packed bag on a freshly spawned player. Called from the game's own
        /// <c>Actor.SpawnAt</c> postfix. That runs after the loadout weapons exist and before the
        /// first frame of the spawn.
        ///
        /// Every packed thing is a backpack item, magazines included. A magazine in the bag is a
        /// magazine the soldier is carrying, not a round count added to the weapon, and using it
        /// fills the weapon that takes it.
        ///
        /// The bag is merged rather than emptied first. On a respawn after death the game has
        /// already dropped the old bag on the body, which leaves nothing to keep, but a spawn that
        /// did not follow a death - a takeover, a scripted respawn - must not eat loot.
        /// </summary>
        internal static void Apply(Actor player)
        {
            if (!Inventory.On || player == null || player.dead || player != LocalPlayer.actor) { return; }

            foreach (var stored in Grid.Entries)
            {
                // A copy, because the entry carries the grid position the in-match bag moves it to.
                var entry = new InventoryEntry { Item = stored.Item, Weapon = stored.Weapon, Ammo = stored.Ammo };
                if (Inventory.StoreKitEntry(entry)) { continue; }
                MissionGunnerPlugin.Log.LogInfo("loadout kit: the bag has no room for " + NameOf(entry));
            }
        }

        private static string NameOf(InventoryEntry entry)
        {
            var definition = entry.Definition;
            return definition != null ? definition.Name : "an item";
        }

        // ------------------------------------------------------------------ the player's supply slots

        /// <summary>
        /// The vanilla medipack and ammo box are taken out of the player's kit. Both are area
        /// supplies with their own economy. A medipack heals everyone within six metres every three
        /// seconds. Both are replaced here by things the player packs and carries. Bots keep theirs,
        /// which leaves the AI resupplying itself the way the game intends.
        /// </summary>
        internal static bool Hides(WeaponManager.WeaponEntry entry)
        {
            if (!Inventory.On || entry == null) { return false; }
            return entry.type == WeaponManager.WeaponEntry.LoadoutType.ResupplyHealth ||
                entry.type == WeaponManager.WeaponEntry.LoadoutType.ResupplyAmmo;
        }

        /// <summary>Clears a saved medipack or ammo box out of the loadout the game just loaded.</summary>
        internal static void HideSupplySlots(LoadoutUi ui)
        {
            if (ui == null || ui.loadout == null || !Inventory.On) { return; }
            var loadout = ui.loadout;
            if (Hides(loadout.primary)) { loadout.primary = null; }
            if (Hides(loadout.secondary)) { loadout.secondary = null; }
            if (Hides(loadout.gear1)) { loadout.gear1 = null; }
            if (Hides(loadout.gear2)) { loadout.gear2 = null; }
            if (Hides(loadout.gear3)) { loadout.gear3 = null; }
        }

        // ------------------------------------------------------------------ the button and the editor

        /// <summary>Adds the Bags button under the native loadout, once per loadout screen.</summary>
        internal static void Attach(LoadoutUi ui)
        {
            if (ui == null || _button != null) { return; }
            var template = ui.tacticsButton != null ? ui.tacticsButton : ui.deployButton;
            if (ui.loadoutContainer == null || template == null)
            {
                if (!_warned)
                {
                    _warned = true;
                    MissionGunnerPlugin.Log.LogWarning(
                        "loadout kit: the native loadout panel was not found, so there is no Bags button.");
                }
                return;
            }

            var clone = Object.Instantiate(template.gameObject, ui.loadoutContainer, false);
            clone.name = "MissionGunner.BagsButton";
            var rect = (RectTransform)clone.transform;
            // Directly under the gear row, the same width as the first gear slot.
            rect.anchorMin = new Vector2(0f, -0.115f);
            rect.anchorMax = new Vector2(0.3134f, -0.02f);
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;

            var button = clone.GetComponent<Button>();
            // The native buttons draw no background of their own. The panel behind them does. A
            // clone placed under the gear row gets its own, in the same dark well the menus use.
            var backing = TacticalOverlay.Block(rect, "Backing", new Color32(12, 18, 21, 210), true);
            TacticalOverlay.Stretch(backing.rectTransform);
            backing.transform.SetAsFirstSibling();
            if (button != null)
            {
                // The native listeners belong to the Tactics tab, not to this button.
                button.onClick = new Button.ButtonClickedEvent();
                button.onClick.AddListener(OpenEditor);
                button.targetGraphic = backing;
                var colors = button.colors;
                colors.highlightedColor = new Color(1.6f, 1.45f, 1.2f, 1f);
                colors.colorMultiplier = 1f;
                button.colors = colors;
            }

            var label = clone.GetComponentInChildren<Text>(true);
            if (label != null) { label.text = "Bags"; }
            _button = clone;
        }

        /// <summary>
        /// Whether the bag screen is up. A built screen that has been put away does not count, or the
        /// close would be undone by the next frame and the loadout panel would never come back.
        /// </summary>
        internal static bool EditorOpen
        {
            get { return _view != null && _view.Shown; }
        }

        /// <summary>
        /// True on the frame the editor was closed. The game's own pause menu listens for the same
        /// key, and the loadout screen does not shield it, so the frame of the close has to count as
        /// ours as well as the frames the editor is up.
        /// </summary>
        internal static bool ClosedThisFrame
        {
            get { return _closedFrame == Time.frameCount; }
        }

        /// <summary>
        /// Shows or puts away the native loadout panel. The bag editor is a screen of its own, so
        /// the panel behind it goes away while it is up. This is the same call the game makes when
        /// it shows its own weapon picker, and the canvas itself stays up, which keeps the loadout
        /// screen open and the deploy button live.
        /// </summary>
        private static void SetNativePanel(bool visible)
        {
            var ui = LoadoutUi.instance;
            if (ui == null || ui.loadoutContainer == null) { return; }
            if (ui.loadoutContainer.gameObject.activeSelf == visible) { _panelHidden = !visible; return; }
            try
            {
                ui.SetLoadoutVisible(visible);
                _panelHidden = !visible;
            }
            catch (System.Exception e)
            {
                MissionGunnerPlugin.Log.LogWarning("loadout kit: the loadout panel did not switch: " + e.Message);
            }
        }

        /// <summary>Whether the game's own weapon picker is up, which hides the loadout panel too.</summary>
        private static bool PickerOpen(LoadoutUi ui)
        {
            return (ui.primaryWeaponSelection != null && ui.primaryWeaponSelection.gameObject.activeSelf) ||
                (ui.secondaryWeaponSelection != null && ui.secondaryWeaponSelection.gameObject.activeSelf) ||
                (ui.gearWeaponSelection != null && ui.gearWeaponSelection.gameObject.activeSelf);
        }

        internal static void OpenEditor()
        {
            if (!Inventory.On) { return; }
            if (_view == null || !_view.Alive) { _view = new KitView(); }
            SetNativePanel(false);
            _view.Show();
        }

        internal static void CloseEditor()
        {
            if (_view != null) { _view.Hide(); }
            _closedFrame = Time.frameCount;
            SetNativePanel(true);
        }

        /// <summary>Polled with the rest of the overlays, from <see cref="HudRunner"/>'s Update.</summary>
        internal static void Tick()
        {
            var ui = LoadoutUi.instance;
            bool loadoutOpen = ui != null && LoadoutUi.IsOpen();
            if (_button != null) { _button.SetActive(loadoutOpen && Inventory.On); }

            if (_view != null && !_view.Alive) { _view = null; }
            if (_view == null || !_view.Shown)
            {
                // The panel is only ever away because of the bag or the game's weapon picker. If it
                // is away and neither is up, put it back rather than leave a loadout screen with no
                // loadout on it.
                if (_panelHidden && loadoutOpen && Inventory.On && ui != null && !PickerOpen(ui))
                {
                    SetNativePanel(true);
                }
                return;
            }

            if (!loadoutOpen || !Inventory.On)
            {
                CloseEditor();
                return;
            }
            // The game brings the panel back whenever it refreshes the screen. It goes away again
            // while the bag is up, which is the point of the editor being a screen of its own.
            SetNativePanel(false);
            if (Application.isFocused && AheadsInput.Pressed(AheadsInput.Action.Dismiss))
            {
                CloseEditor();
                return;
            }
            _view.Tick();
        }

        /// <summary>A new match, or the feature switched off. The bag is empty and the editor is shut.</summary>
        internal static void Reset()
        {
            if (Grid.Entries.Count > 0) { Version++; }
            Grid.Entries.Clear();
            if (_view != null) { _view.Destroy(); }
            _view = null;
            _warned = false;
            _panelHidden = false;
            SetNativePanel(true);
        }
    }
}
