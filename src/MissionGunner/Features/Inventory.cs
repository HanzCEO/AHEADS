using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Feature 16: the inventory system.
    ///
    /// Ravenfield gives a soldier five slots - primary, secondary and three
    /// gear slots - and that is already the model; what it does not have is a way to put something
    /// down or pick something up. Once a match starts, the kit you spawned with is the kit you die
    /// with, and every weapon on the battlefield disappears with the man carrying it. This feature
    /// adds the two halves of that:
    ///
    ///   * <b>Drop.</b> One key puts the thing in your hands on the ground, with the ammunition it
    ///     has left in it, and frees the slot. When the same press is also the game's own use key and
    ///     the game has something to use it on - a seat, a door, a ladder - the game gets the press.
    ///   * <b>Pick up.</b> Aiming at a weapon on the ground and pressing the same key puts it in the
    ///     slot that weapon belongs in, and whatever was already in that slot goes down in its place
    ///     with its own ammunition. A weapon the player already carries is not swapped for its twin:
    ///     its ammunition is taken instead.
    ///   * <b>Bots leave their kit behind.</b> A bot that dies drops everything it was carrying, at
    ///     the spot it fell.
    ///
    /// The backpack and vicinity panel share the same ground items and ammo handling. The keys
    /// and how long the kit stays on the ground are on the mutator's settings button. The
    /// config file keeps only the master switch, like every other feature.
    ///
    /// <b>How the items are made.</b> A mod cannot ship a prefab, so the game's own weapon prefab is
    /// instantiated and stripped down the way the game's blueprint pickups do it (<c>WeaponPickup</c>:
    /// <c>CullFpsObjects</c>, then keep the third-person transform). The item's model is built only
    /// once the player is close enough to see it, so a squad that dies across the map does not cost
    /// a hundred weapon prefabs in the frame they died.
    /// </summary>
    internal static partial class Inventory
    {
        internal static ConfigEntry<bool> Enabled;

        /// <summary>Enabled, and the "AHEADS: Inventory" mutator is ticked for this match.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.Inventory); }
        }

        // Settings on the mutator, where they are worth changing match to match.
        internal const string KeyId = "weaponKey";
        internal const string LifetimeId = "itemLifetime";

        internal const float DefaultLifetime = 90f;

        /// <summary>
        /// The keys the one action can be put on, in the order the settings dropdown lists them.
        ///
        /// The dropdown saves an index, not a name, so this table may only be appended to: inserting
        /// or reordering a key would silently move every saved setup's key to a different one.
        /// </summary>
        internal static readonly string[] KeyLabels =
        {
            "F", "G", "H", "J", "K", "B", "V", "N", "M", "T", "Y", "U", "I", "O", "P", "L",
            "X", "C", "R", "Z", "Q", "E"
        };

        private static readonly KeyCode[] KeyValues =
        {
            KeyCode.F, KeyCode.G, KeyCode.H, KeyCode.J, KeyCode.K, KeyCode.B, KeyCode.V, KeyCode.N,
            KeyCode.M, KeyCode.T, KeyCode.Y, KeyCode.U, KeyCode.I, KeyCode.O, KeyCode.P, KeyCode.L,
            KeyCode.X, KeyCode.C, KeyCode.R, KeyCode.Z, KeyCode.Q, KeyCode.E
        };

        /// <summary>
        /// The keys as BepInEx shortcuts. Unity's own <c>Input</c> class lives in an assembly this mod
        /// does not reference, and <see cref="KeyboardShortcut.IsDown"/> is the same query through the
        /// library the rest of the mod's keys already use. Built once: this is asked every frame.
        /// </summary>
        private static readonly KeyboardShortcut[] KeyShortcuts = BuildShortcuts();

        private static KeyboardShortcut[] BuildShortcuts()
        {
            var shortcuts = new KeyboardShortcut[KeyValues.Length];
            for (int i = 0; i < KeyValues.Length; i++)
            {
                shortcuts[i] = new KeyboardShortcut(KeyValues[i]);
            }

            return shortcuts;
        }

        private static int KeyIndex
        {
            get { return Mathf.Clamp(Mutators.Dropdown(Mutators.Feature.Inventory, KeyId, 0), 0, KeyLabels.Length - 1); }
        }

        /// <summary>The one key: it drops what is in the hands and picks up what is under the crosshair.</summary>
        internal static KeyboardShortcut Key
        {
            get { return KeyShortcuts[KeyIndex]; }
        }

        internal static string KeyLabel
        {
            get { return KeyLabels[KeyIndex]; }
        }

        /// <summary>How long a dropped item stays on the ground before it is cleaned up.</summary>
        internal static float ItemSeconds
        {
            get { return Mutators.Range(Mutators.Feature.Inventory, LifetimeId, DefaultLifetime); }
        }

        // Reach and placement.
        internal const float PickupRange = 3.2f;        // how far the crosshair can reach a weapon
        private const float DropDistance = 0.7f;        // in front of the player
        private const float WallMargin = 0.25f;         // how far short of a wall a drop stops
        private const float GroundAbove = 1.2f;         // how far above its reference a drop may land
        private const float GroundBelow = 500f;         // how far below it the ground is looked for
        private const float LostDepth = 1.0f;           // water deeper than this keeps what falls in

        // Unity's built-in "Ignore Raycast" layer. The game's own hit, ground and use masks all leave
        // it out, so a round, a bot's eyes and the game's own use ray all pass straight through an
        // item; only this feature's crosshair ray asks for it by name.
        internal const int ItemLayer = 2;
        private static readonly RaycastHit[] GroundHits = new RaycastHit[16];

        // The model is built only when the player is this close.
        internal const float ModelRange = 80f;

        // Enough dropped kit for a fight, and not enough to cost a frame to sort.
        private const int MaxItems = 100;

        /// <summary>Every item on the ground, oldest first. Dead references are pruned.</summary>
        private static readonly List<InventoryItem> Items = new List<InventoryItem>();

        private static GUIStyle _prompt;
        private static float _promptScale = -1f;

        private static int _aimFrame = -1;
        private static InventoryItem _aimItem;

        private static int _polledFrame = -1;

        private static int _logged;

        // ------------------------------------------------------------------ the key

        /// <summary>Polled with the rest of the overlays, from <see cref="HudRunner"/>'s Update.</summary>
        internal static void Tick()
        {
            if (!On)
            {
                CloseBackpack();
                Backpack.Stacks.Clear();
                if (Items.Count > 0)
                {
                    Clear();
                }

                return;
            }

            Prune();
            Poll();
        }

        /// <summary>
        /// Reads the key, at most once a frame.
        ///
        /// This is also called from the start of the game's own <c>FpsActorController.UpdateUse</c>
        /// (see <see cref="Patches"/>), and whichever of the two runs first in a frame does the work.
        /// That ordering is the point: when this key is also the game's use key, the decision about
        /// who gets the press has to be made before the game acts on it, or a pickup beside a jeep
        /// also puts the player in the driver's seat.
        /// </summary>
        internal static void Poll()
        {
            if (_polledFrame == Time.frameCount || Enabled == null || !On)
            {
                return;
            }

            _polledFrame = Time.frameCount;

            var player = LocalPlayer.actor;
            TickBackpack();
            if (_backpackController != null || _cancelBackpackFrame == Time.frameCount)
            {
                if (GameUse.PressedThisFrame()) { GameUse.Claim(player); }
                return;
            }
            if (!CanAct(player))
            {
                return;
            }

            if (!Key.IsDown())
            {
                return;
            }

            if (Use(player))
            {
                GameUse.Claim(player);
            }
        }

        /// <summary>Whether the key does anything at all right now: the same test for the key and the prompt.</summary>
        private static bool CanAct(Actor player)
        {
            if (player == null || player.dead || GameManager.instance == null || GameManager.IsPaused() ||
                GameManager.gameplayIsFrozen || PlayerView.Spectating())
            {
                return false;
            }

            var controller = LocalPlayer.controller;
            if (controller == null || !controller.inputEnabled)
            {
                return false;
            }

            // Strapped in, the hands are on the vehicle, and the use key means "get out".
            if (player.IsSeated())
            {
                return false;
            }

            return HandsFree(player);
        }

        /// <summary>
        /// Whether the hands can take a weapon: the game's own <c>CanUnholsterWeapon</c>, which is
        /// private. On a ladder, in water or knocked down, the game will not put anything in the hands,
        /// so a pickup would destroy what is held without handing over the new one, and a drop would
        /// pull the next weapon out on the ladder.
        /// </summary>
        private static bool HandsFree(Actor player)
        {
            return !player.dead && !player.fallenOver && !player.IsOnLadder() && !player.immersedInWater;
        }

        /// <summary>Does what the key means now. True when the press was ours and the game must not also act on it.</summary>
        private static bool Use(Actor player)
        {
            bool gameUse = GameUse.PressedThisFrame();

            var camera = PlayerView.Current();
            var target = camera != null ? Aimed(camera, player) : null;

            // An item under the crosshair wins: the prompt has already said what the key will do.
            if (target != null)
            {
                PickUp(player, target);
                return gameUse;
            }

            // Otherwise the game's own use comes first, when this press is one: the seat, the door or
            // the ladder in front of the player is what they meant.
            if (gameUse && GameUse.HasTarget(player, camera))
            {
                return false;
            }

            return Drop(player, camera) && gameUse;
        }

        // ------------------------------------------------------------------ drop

        private static bool Drop(Actor player, Camera camera)
        {
            int slot = player.activeWeaponSlot;
            if (player.weapons == null || slot < 0 || slot >= player.weapons.Length)
            {
                return false;
            }

            // Only what is really in the hands. The slot index outlives the weapon being drawn - it
            // still points at a rifle that is holstered for a seat, a ladder or a swim - and dropping
            // that would be dropping something the player is not holding.
            var weapon = player.weapons[slot];
            if (weapon == null || weapon.weaponEntry == null || player.activeWeapon != weapon)
            {
                return false;
            }

            var entry = weapon.weaponEntry;
            var ammo = Ammo.Read(weapon);

            Vector3 forward = camera != null ? camera.transform.forward : player.transform.forward;
            forward.y = 0f;
            if (forward.sqrMagnitude < 0.01f)
            {
                forward = player.transform.forward;
                forward.y = 0f;
            }

            forward.Normalize();

            Vector3 feet = player.Position();
            Vector3 point = ShortOfWalls(feet, feet + forward * DropDistance);

            // Holstered first, so the game's own bookkeeping - the animator's "unarmed", aiming, the
            // sub-weapon - is put away the way a switch does it, before the object is destroyed.
            player.HolsterActiveWeapon();
            player.DropWeapon(slot);

            // DropWeapon destroys the object but leaves it in the slot: the array still holds a
            // destroyed weapon until something overwrites it. The slot is emptied here, by hand.
            player.weapons[slot] = null;
            SyncKitFlags(player);
            DrawNext(player);

            Vector3 ground;
            if (!Ground(point, feet.y, player, out ground))
            {
                ground = new Vector3(point.x, feet.y, point.z);
            }

            Spawn(entry, ground, ammo);

            Log("dropped " + NameOf(entry) + " from slot " + slot);
            return true;
        }

        /// <summary>
        /// Draws the first weapon left, in slot order, the way the game's own
        /// <c>SwitchToFirstAvailableWeapon</c> does - except that it skips toggleable gear. A
        /// flashlight is switched on, never held, and the game's version would put one in the hands
        /// of a player who had just dropped their last gun.
        /// </summary>
        private static void DrawNext(Actor player)
        {
            for (int i = 0; i < player.weapons.Length; i++)
            {
                var next = player.weapons[i];
                if (next != null && !next.IsToggleable())
                {
                    player.SwitchWeapon(i);
                    return;
                }
            }
        }

        // ------------------------------------------------------------------ pick up

        /// <summary>Where a pickup goes: the slot it takes, and a slot it pushes something out of.</summary>
        private struct Placement
        {
            internal int Slot;
            internal int Evict;     // a second slot to empty, or -1
        }

        private static bool IsLarge(Weapon weapon)
        {
            return weapon != null && weapon.weaponEntry != null &&
                   weapon.weaponEntry.slot == WeaponManager.WeaponSlot.LargeGear;
        }

        /// <summary>
        /// Which of the five slots a weapon belongs in, whatever the player is holding now.
        ///
        /// The game's loadout screen is the rule: primary is slot 0, secondary slot 1, and the three
        /// gear slots are 2, 3 and 4, where 3 takes small or large gear and a large piece in 3 also
        /// takes up 4 (<c>LoadoutUi.LoadInitialLoadout</c> leaves gear3 empty behind one). So:
        ///
        ///   * large gear goes to 3, and whatever is in 4 makes room - moved to 2 when 2 is free,
        ///     dropped when it is not;
        ///   * small gear goes to the first free one of 2, 3 and 4 (4 only when 3 is not large), and
        ///     when all are full it swaps with the gear in the hands, or with slot 2.
        /// </summary>
        private static Placement Place(Actor player, WeaponManager.WeaponEntry entry, bool toggleable)
        {
            var weapons = player.weapons;
            var placement = new Placement { Slot = 0, Evict = -1 };

            switch (entry.slot)
            {
                case WeaponManager.WeaponSlot.Primary:
                    placement.Slot = 0;
                    return placement;

                case WeaponManager.WeaponSlot.Secondary:
                    placement.Slot = 1;
                    return placement;

                case WeaponManager.WeaponSlot.LargeGear:
                    placement.Slot = 3;
                    if (weapons.Length > 4 && weapons[4] != null)
                    {
                        placement.Evict = 4;
                    }

                    return placement;
            }

            // Small gear.
            bool largeInThree = weapons.Length > 3 && IsLarge(weapons[3]);
            for (int slot = 2; slot < weapons.Length && slot <= 4; slot++)
            {
                if (slot == 4 && largeInThree)
                {
                    break;
                }

                if (weapons[slot] == null)
                {
                    placement.Slot = slot;
                    return placement;
                }
            }

            // All full: the small gear in the hands is the one the player means to change. A
            // toggleable never takes the hands' slot - it would be switched on, not held.
            int active = player.activeWeaponSlot;
            if (!toggleable && active >= 2 && active < weapons.Length && weapons[active] != null &&
                !IsLarge(weapons[active]) && !(active == 4 && largeInThree))
            {
                placement.Slot = active;
                return placement;
            }

            placement.Slot = 2;
            return placement;
        }

        /// <summary>The slot already holding this very weapon, or -1.</summary>
        private static int Carried(Actor player, WeaponManager.WeaponEntry entry)
        {
            for (int i = 0; i < player.weapons.Length; i++)
            {
                var weapon = player.weapons[i];
                if (weapon != null && weapon.weaponEntry == entry)
                {
                    return i;
                }
            }

            return -1;
        }

        /// <summary>
        /// What the key will do to this item: pick it up (0), take its ammunition (1), or nothing,
        /// because the twin the player carries is full or the item is empty (2).
        /// </summary>
        private static int Intent(Actor player, InventoryItem item, out int carriedSlot)
        {
            if (item.Definition != null || player.weapons == null)
            {
                carriedSlot = -1;
                return 0;
            }
            carriedSlot = Carried(player, item.Entry);
            if (carriedSlot < 0 || !Ammo.Refillable(player.weapons[carriedSlot]))
            {
                return 0;
            }

            return Ammo.CanTake(player.weapons[carriedSlot], item.Ammo) ? 1 : 2;
        }

        private static void PickUp(Actor player, InventoryItem item)
        {
            if (item.Definition != null)
            {
                StoreGroundItem(item);
                return;
            }
            var entry = item.Entry;
            if (entry == null || entry.prefab == null || player.weapons == null || player.weapons.Length < 2)
            {
                return;
            }

            // The same weapon the player already carries: swapping one M1 for another gains nothing
            // but the other one's ammunition, so the ammunition is what is taken.
            int carried;
            int intent = Intent(player, item, out carried);
            if (intent == 1)
            {
                int taken = Ammo.Take(player.weapons[carried], item.Ammo);
                if (item.Ammo.IsEmpty())
                {
                    item.Consume();
                }

                Log("took " + taken + " rounds from " + NameOf(entry));
                return;
            }

            if (intent == 2)
            {
                return;
            }

            if (EquipLoot(player, entry, item.Ammo, item.transform.position)) { item.Consume(); }
        }

        private static bool EquipLoot(Actor player, WeaponManager.WeaponEntry entry, Ammo ammo, Vector3 at)
        {
            if (entry == null || entry.prefab == null || player.weapons == null || player.weapons.Length < 2)
            {
                return false;
            }
            bool toggleable = IsToggleable(entry);
            var placement = Place(player, entry, toggleable);
            int slot = Mathf.Clamp(placement.Slot, 0, player.weapons.Length - 1);

            // What was in that slot goes down with the ammunition it has left. Read before the swap:
            // EquipNewWeaponEntry destroys it.
            WeaponManager.WeaponEntry replaced = null;
            Ammo replacedAmmo = null;
            var held = player.weapons[slot];
            if (held != null && held.weaponEntry != null)
            {
                replaced = held.weaponEntry;
                replacedAmmo = Ammo.Read(held);
            }

            // The caller keeps the item if the prefab cannot spawn. A toggleable is never auto-drawn: the game would put a
            // flashlight in the hands as if it were a gun.
            var weapon = player.EquipNewWeaponEntry(entry, slot, !toggleable);
            if (weapon == null)
            {
                Log("could not equip " + NameOf(entry) + " into slot " + slot);
                return false;
            }

            // A large piece of gear takes slot 4 as well. What was there moves to 2 if 2 is free, and
            // goes on the ground if not.
            WeaponManager.WeaponEntry evicted = null;
            Ammo evictedAmmo = null;
            if (placement.Evict >= 0 && placement.Evict < player.weapons.Length && placement.Evict != slot)
            {
                Evict(player, placement.Evict, out evicted, out evictedAmmo);
            }

            // EquipNewWeaponEntry unholsters the new weapon but does not move activeWeaponSlot, so
            // the game's cycling, the HUD's active slot and the weapon in the hands would disagree.
            if (player.activeWeapon == weapon)
            {
                if (weapon.IsToggleable())
                {
                    // It was drawn anyway, because it replaced what was in the hands.
                    player.HolsterActiveWeapon();
                    DrawNext(player);
                }
                else
                {
                    player.activeWeaponSlot = slot;
                }
            }
            else if (player.activeWeapon == null)
            {
                DrawNext(player);
            }

            // The ammunition the weapon on the ground had, not a fresh loadout: a rifle off a corpse
            // is exactly as loaded as the man who dropped it, underbarrel launcher included.
            Ammo.Write(weapon, ammo);
            if (weapon.configuration != null && weapon.configuration.unholsterIsReload && player.activeWeapon == weapon)
            {
                // Drawing this weapon is what loads it; the write above came after the draw.
                weapon.InstantlyReload();
            }

            HudRunner.RunCoroutine(Ammo.WriteAgain(weapon, ammo));

            SyncKitFlags(player);

            if (replaced != null)
            {
                SpawnAside(player, at, replaced, replacedAmmo);
            }

            if (evicted != null)
            {
                SpawnAside(player, at, evicted, evictedAmmo);
            }

            Log("picked up " + NameOf(entry) + " into slot " + slot);
            return true;
        }

        /// <summary>Empties a slot for a large piece of gear: into slot 2 when it is free, onto the ground when not.</summary>
        private static void Evict(Actor player, int from, out WeaponManager.WeaponEntry dropped, out Ammo droppedAmmo)
        {
            dropped = null;
            droppedAmmo = null;

            var weapon = player.weapons[from];
            if (weapon == null)
            {
                return;
            }

            if (player.weapons[2] == null && !IsLarge(weapon))
            {
                player.weapons[2] = weapon;
                player.weapons[from] = null;
                weapon.slot = 2;
                if (player.activeWeaponSlot == from)
                {
                    player.activeWeaponSlot = 2;
                }

                return;
            }

            if (weapon.weaponEntry == null)
            {
                return;
            }

            dropped = weapon.weaponEntry;
            droppedAmmo = Ammo.Read(weapon);
            if (player.activeWeapon == weapon)
            {
                player.HolsterActiveWeapon();
            }

            player.DropWeapon(from);
            player.weapons[from] = null;
        }

        /// <summary>Lays a swapped-out weapon beside the item it was swapped for, not on top of it and not through a wall.</summary>
        private static void SpawnAside(Actor player, Vector3 at, WeaponManager.WeaponEntry entry, Ammo ammo)
        {
            Vector3 aside = new Vector3(Random.value - 0.5f, 0f, Random.value - 0.5f);
            if (aside.sqrMagnitude < 0.001f)
            {
                aside = Vector3.right;
            }

            Vector3 point = ShortOfWalls(at, at + aside.normalized * 0.5f);

            Vector3 ground;
            if (!Ground(point, at.y, player, out ground))
            {
                ground = at;
            }

            Spawn(entry, ground, ammo);
        }

        private static bool IsToggleable(WeaponManager.WeaponEntry entry)
        {
            try
            {
                var weapon = entry.prefab != null ? entry.prefab.GetComponent<Weapon>() : null;
                return weapon != null && weapon.IsToggleable();
            }
            catch (System.Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// The game's "has an ammo bag / medkit / repair tool / smoke" flags and the slots they point
        /// at. The game sets them when a loadout is spawned and never clears them, so a dropped ammo
        /// bag would still be counted, at a slot that now holds something else or nothing at all.
        /// Read afresh from the slots after every change, the way <c>SpawnWeapon</c> sets them.
        /// </summary>
        private static void SyncKitFlags(Actor actor)
        {
            actor.hasAmmoBox = false;
            actor.hasMedipack = false;
            actor.hasRepairTool = false;
            actor.hasSmokeScreen = false;

            for (int i = 0; i < actor.weapons.Length; i++)
            {
                var weapon = actor.weapons[i];
                if (weapon == null || weapon.weaponEntry == null || weapon.IsToggleable())
                {
                    continue;
                }

                switch (weapon.weaponEntry.type)
                {
                    case WeaponManager.WeaponEntry.LoadoutType.ResupplyAmmo:
                        actor.hasAmmoBox = true;
                        actor.ammoBoxSlot = i;
                        break;

                    case WeaponManager.WeaponEntry.LoadoutType.ResupplyHealth:
                        actor.hasMedipack = true;
                        actor.medipackSlot = i;
                        break;

                    case WeaponManager.WeaponEntry.LoadoutType.Repair:
                        actor.hasRepairTool = true;
                        actor.repairToolSlot = i;
                        break;

                    case WeaponManager.WeaponEntry.LoadoutType.SmokeScreen:
                        actor.hasSmokeScreen = true;
                        actor.smokeScreenSlot = i;
                        break;
                }
            }
        }

        /// <summary>
        /// The item under the crosshair, or null.
        ///
        /// Everything along the ray is looked at in order, not just the first thing hit. The first
        /// thing is very often not the item: the player's own body when looking down at their feet, a
        /// corpse lying across the rifle it dropped, or a trigger volume such as a capture zone. Those
        /// are passed over. Solid level geometry is not - a rifle on the other side of a wall stays
        /// there.
        /// </summary>
        private static InventoryItem Aimed(Camera camera, Actor player)
        {
            // OnGUI runs more than once a frame, and this is asked from both the prompt and the key.
            if (_aimFrame == Time.frameCount)
            {
                return _aimItem != null && _aimItem.Pickable() ? _aimItem : null;
            }

            _aimFrame = Time.frameCount;
            _aimItem = null;

            var transform = camera.transform;
            int mask = Projectile.HIT_MASK_NO_FIRST_PERSON_MODEL_COLLISION | (1 << ItemLayer);
            var hits = Physics.RaycastAll(transform.position, transform.forward, PickupRange, mask,
                                          QueryTriggerInteraction.Collide);
            if (hits == null || hits.Length == 0)
            {
                return null;
            }

            System.Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));

            for (int i = 0; i < hits.Length; i++)
            {
                var collider = hits[i].collider;
                if (collider == null)
                {
                    continue;
                }

                var item = collider.GetComponent<InventoryItem>();
                if (item != null)
                {
                    if (item.Pickable())
                    {
                        _aimItem = item;
                        return item;
                    }

                    continue;
                }

                if (collider.isTrigger)
                {
                    continue;
                }

                // The player's own body, and the dead: neither is in the way of a hand reaching down.
                var actor = OwnerOf(collider);
                if (actor != null && (actor == player || actor.dead))
                {
                    continue;
                }

                return null;
            }

            return null;
        }

        private static Actor OwnerOf(Collider collider)
        {
            var hitbox = collider.GetComponent<Hitbox>();
            if (hitbox != null)
            {
                var owner = hitbox.parent as Actor;
                if (owner != null)
                {
                    return owner;
                }
            }

            return collider.GetComponentInParent<Actor>();
        }

        // ------------------------------------------------------------------ the game's own use key

        /// <summary>
        /// The game's use key, read and held back through <c>FpsActorController</c>'s private state.
        ///
        /// The default key is the game's use key, and the game uses it for more than vehicles: it
        /// enters the seat or presses the <c>TriggerUsable</c> the use ray is on, and with neither it
        /// tries to grab a ladder in front of the player. All three are respected; anything else is
        /// ours. When ours, the game's press is consumed exactly the way the game consumes its own,
        /// so the same press cannot also do the game's thing.
        /// </summary>
        private static class GameUse
        {
            private static bool _looked;
            private static FieldInfo _consumed;
            private static FieldInfo _hoverSeat;
            private static FieldInfo _hoverUsable;
            private static MethodInfo _ladderPathClear;

            private static void Look()
            {
                if (_looked)
                {
                    return;
                }

                _looked = true;
                try
                {
                    _consumed = AccessTools.Field(typeof(FpsActorController), "useConsumed");
                    _hoverSeat = AccessTools.Field(typeof(FpsActorController), "useRayHoverSeat");
                    _hoverUsable = AccessTools.Field(typeof(FpsActorController), "useRayHoverUsable");
                    _ladderPathClear = AccessTools.Method(typeof(FpsActorController), "PathToLadderIsClear");
                }
                catch (System.Exception e)
                {
                    MissionGunnerPlugin.Log.LogWarning("inventory: the game's use key could not be read: " + e.Message);
                }
            }

            internal static bool PressedThisFrame()
            {
                try
                {
                    return SteelInput.GetButtonDown(SteelInput.KeyBinds.Use);
                }
                catch (System.Exception)
                {
                    return false;
                }
            }

            private static FpsActorController Controller(Actor player)
            {
                return player != null ? player.controller as FpsActorController : null;
            }

            /// <summary>Whether the game has something to use this press on: a seat, a usable, or a ladder.</summary>
            internal static bool HasTarget(Actor player, Camera camera)
            {
                Look();
                var controller = Controller(player);
                if (controller == null)
                {
                    return false;
                }

                try
                {
                    if (_hoverSeat != null && _hoverSeat.GetValue(controller) as Object != null)
                    {
                        return true;
                    }

                    if (_hoverUsable != null && _hoverUsable.GetValue(controller) as Object != null)
                    {
                        return true;
                    }
                }
                catch (System.Exception)
                {
                }

                return LadderInReach(controller, camera);
            }

            /// <summary>The game's own <c>TryGetOnLadder</c> test, without getting on the ladder.</summary>
            private static bool LadderInReach(FpsActorController controller, Camera camera)
            {
                var manager = ActorManager.instance;
                if (manager == null || manager.ladders == null || camera == null)
                {
                    return false;
                }

                Vector3 position = camera.transform.position;
                Vector3 forward = camera.transform.forward;

                foreach (var ladder in manager.ladders)
                {
                    if (ladder == null)
                    {
                        continue;
                    }

                    Vector3 closest = ladder.GetClosestPositionTo(position);
                    Vector3 toward = closest - position;
                    if (Vector3.Dot(toward, forward) <= 0f || toward.magnitude >= 3f)
                    {
                        continue;
                    }

                    if (_ladderPathClear == null)
                    {
                        return true;
                    }

                    try
                    {
                        if ((bool)_ladderPathClear.Invoke(controller, new object[] { position, closest, ladder }))
                        {
                            return true;
                        }
                    }
                    catch (System.Exception)
                    {
                        return true;
                    }
                }

                return false;
            }

            /// <summary>Marks the game's use press as spent, which it then ignores until the key is let go.</summary>
            internal static void Claim(Actor player)
            {
                Look();
                var controller = Controller(player);
                if (controller == null || _consumed == null)
                {
                    return;
                }

                try
                {
                    _consumed.SetValue(controller, true);
                }
                catch (System.Exception)
                {
                }
            }
        }

        // ------------------------------------------------------------------ ammunition

        /// <summary>
        /// A weapon's ammunition, loaded and spare, for the weapon and every sub-weapon under it - an
        /// underbarrel launcher has its own counters, and they come back full if only the rifle's are
        /// kept.
        ///
        /// Each part is known by its path under the weapon's root, not by its position in the list: a
        /// bot's copy of a weapon has been through <c>CullFpsObjects</c> and can have fewer parts than
        /// the player's fresh copy of the same prefab, and counting would hand the launcher's rounds
        /// to the wrong part.
        /// </summary>
        internal sealed class Ammo
        {
            internal string[] Paths = new string[0];
            internal int[] Loaded = new int[0];
            internal int[] Spare = new int[0];

            private static string PathOf(Transform root, Transform part)
            {
                if (part == root)
                {
                    return "";
                }

                string path = part.name;
                for (var t = part.parent; t != null && t != root; t = t.parent)
                {
                    path = t.name + "/" + path;
                }

                return path;
            }

            /// <summary>The weapon's parts in the order this record lists them; null where it has no such part.</summary>
            private Weapon[] Match(Weapon weapon)
            {
                var found = new Weapon[Paths.Length];
                var parts = weapon.GetComponentsInChildren<Weapon>(true);
                var used = new bool[parts.Length];

                for (int i = 0; i < Paths.Length; i++)
                {
                    for (int j = 0; j < parts.Length; j++)
                    {
                        if (!used[j] && PathOf(weapon.transform, parts[j].transform) == Paths[i])
                        {
                            found[i] = parts[j];
                            used[j] = true;
                            break;
                        }
                    }
                }

                return found;
            }

            internal static Ammo Read(Weapon weapon)
            {
                var ammo = new Ammo();
                try
                {
                    var parts = weapon.GetComponentsInChildren<Weapon>(true);
                    ammo.Paths = new string[parts.Length];
                    ammo.Loaded = new int[parts.Length];
                    ammo.Spare = new int[parts.Length];
                    for (int i = 0; i < parts.Length; i++)
                    {
                        ammo.Paths[i] = PathOf(weapon.transform, parts[i].transform);
                        ammo.Loaded[i] = parts[i].ammo;
                        ammo.Spare[i] = parts[i].spareAmmo;
                    }
                }
                catch (System.Exception)
                {
                    ammo.Paths = new[] { "" };
                    ammo.Loaded = new[] { weapon.ammo };
                    ammo.Spare = new[] { weapon.spareAmmo };
                }

                return ammo;
            }

            internal bool IsEmpty()
            {
                for (int i = 0; i < Loaded.Length; i++)
                {
                    if (Loaded[i] > 0 || Spare[i] > 0)
                    {
                        return false;
                    }
                }

                return true;
            }

            private static bool HasMagazine(Weapon part)
            {
                return part.configuration != null && part.configuration.ammo > 0;
            }

            /// <summary>Spare ammunition that can be topped up: not infinite, not "no resupply".</summary>
            private static bool HasReserve(Weapon part)
            {
                return part.configuration != null && part.configuration.spareAmmo >= 0;
            }

            internal static void Write(Weapon weapon, Ammo ammo)
            {
                if (weapon == null || ammo == null)
                {
                    return;
                }

                try
                {
                    var parts = ammo.Match(weapon);
                    for (int i = 0; i < parts.Length; i++)
                    {
                        if (parts[i] != null)
                        {
                            Set(parts[i], ammo.Loaded[i], ammo.Spare[i]);
                        }
                    }
                }
                catch (System.Exception e)
                {
                    MissionGunnerPlugin.Log.LogWarning("inventory: could not set the ammunition: " + e.Message);
                }
            }

            private static void Set(Weapon part, int loaded, int spare)
            {
                if (!HasMagazine(part))
                {
                    return;
                }

                part.ammo = Mathf.Clamp(loaded, 0, part.configuration.ammo);
                if (part.configuration.spareAmmo != -2)
                {
                    part.spareAmmo = Mathf.Max(0, spare);
                }

                part.OnAmmoChanged();
            }

            /// <summary>
            /// The same write a frame later, for any part that has gone back to a full fresh load in
            /// between. A sub-weapon that was inactive in the prefab runs its <c>Awake</c> - which
            /// fills it - only once it is first switched on, which is after the first write.
            /// </summary>
            internal static IEnumerator WriteAgain(Weapon weapon, Ammo ammo)
            {
                yield return null;

                if (weapon == null || ammo == null)
                {
                    yield break;
                }

                try
                {
                    var parts = ammo.Match(weapon);
                    for (int i = 0; i < parts.Length; i++)
                    {
                        var part = parts[i];
                        if (part == null || !HasMagazine(part) ||
                            (part == weapon && part.configuration.unholsterIsReload))
                        {
                            continue;
                        }

                        bool fresh = part.ammo == part.configuration.ammo && part.spareAmmo == part.configuration.spareAmmo;
                        bool wanted = ammo.Loaded[i] == part.ammo && (ammo.Spare[i] == part.spareAmmo || part.configuration.spareAmmo == -2);
                        if (fresh && !wanted)
                        {
                            Set(part, ammo.Loaded[i], ammo.Spare[i]);
                        }
                    }
                }
                catch (System.Exception)
                {
                }
            }

            internal static bool Refillable(Weapon weapon)
            {
                if (weapon == null)
                {
                    return false;
                }

                try
                {
                    var parts = weapon.GetComponentsInChildren<Weapon>(true);
                    for (int i = 0; i < parts.Length; i++)
                    {
                        if (HasMagazine(parts[i]) && HasReserve(parts[i]))
                        {
                            return true;
                        }
                    }
                }
                catch (System.Exception)
                {
                }

                return false;
            }

            /// <summary>Whether <see cref="Take"/> would move at least one round.</summary>
            internal static bool CanTake(Weapon weapon, Ammo from)
            {
                return Transfer(weapon, from, false) > 0;
            }

            /// <summary>
            /// Tops up the carried weapon's spare ammunition from the item's, loaded rounds included,
            /// up to the weapon's own full reserve - the same cap a resupply has. What does not fit
            /// stays in the item. Returns the rounds moved.
            /// </summary>
            internal static int Take(Weapon weapon, Ammo from)
            {
                return Transfer(weapon, from, true);
            }

            private static int Transfer(Weapon weapon, Ammo from, bool apply)
            {
                if (weapon == null || from == null)
                {
                    return 0;
                }

                int moved = 0;
                try
                {
                    var parts = from.Match(weapon);
                    for (int i = 0; i < parts.Length; i++)
                    {
                        var part = parts[i];
                        if (part == null || !HasMagazine(part) || !HasReserve(part))
                        {
                            continue;
                        }

                        int room = part.configuration.spareAmmo - part.spareAmmo;
                        int available = Mathf.Max(0, from.Spare[i]) + Mathf.Max(0, from.Loaded[i]);
                        int take = Mathf.Min(room, available);
                        if (take <= 0)
                        {
                            continue;
                        }

                        moved += take;
                        if (!apply)
                        {
                            continue;
                        }

                        // Spare first, then the item's loaded magazine.
                        int fromSpare = Mathf.Min(take, Mathf.Max(0, from.Spare[i]));
                        from.Spare[i] -= fromSpare;
                        from.Loaded[i] -= take - fromSpare;

                        part.spareAmmo += take;
                        part.OnAmmoChanged();
                    }
                }
                catch (System.Exception)
                {
                }

                return moved;
            }
        }

        // ------------------------------------------------------------------ the dead

        /// <summary>A dead bot's kit, read in the prefix of <c>Actor.Die</c> (see <see cref="Patches"/>).</summary>
        internal sealed class DeathDrop
        {
            internal readonly List<WeaponManager.WeaponEntry> Entries = new List<WeaponManager.WeaponEntry>();
            internal readonly List<Ammo> Ammo = new List<Ammo>();
            internal bool MedicalLoot;
        }

        /// <summary>
        /// Reads what a bot is carrying. This has to happen before the game's own death routine: it
        /// calls <c>DropWeapon</c> on all five slots, which destroys the weapon objects, so a postfix
        /// would find nothing but destroyed components.
        ///
        /// A silent kill is not a death on the battlefield - it is the game taking a bot out of play
        /// (a team change, a round reset), and it leaves nothing behind. Nor does a second death of
        /// an actor that is already dead.
        /// </summary>
        internal static DeathDrop CaptureDeath(Actor actor, bool silent)
        {
            if (silent || Enabled == null || !On || actor == null || actor.dead || !actor.aiControlled ||
                actor.weapons == null)
            {
                return null;
            }

            var manager = ActorManager.instance;
            if (manager != null && actor == manager.player)
            {
                return null; // the player keeps their kit for the next spawn
            }

            var drop = new DeathDrop();
            for (int i = 0; i < actor.weapons.Length; i++)
            {
                var weapon = actor.weapons[i];
                if (weapon == null || weapon.weaponEntry == null)
                {
                    continue;
                }

                drop.Entries.Add(weapon.weaponEntry);
                drop.Ammo.Add(Ammo.Read(weapon));
            }

            drop.MedicalLoot = Random.value < 0.25f;
            return drop.Entries.Count > 0 || drop.MedicalLoot ? drop : null;
        }

        /// <summary>Lays a dead bot's kit on the ground, after the game has finished killing it.</summary>
        internal static void SpawnDeathDrop(Actor actor, DeathDrop drop)
        {
            if (drop == null || actor == null || !On)
            {
                return;
            }

            Vector3 at = actor.Position();
            if (drop.MedicalLoot) { DropCustom(FieldDressing, 1, at); }

            for (int i = 0; i < drop.Entries.Count; i++)
            {
                float angle = i * 1.7f;
                var offset = new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle)) * (0.4f + 0.12f * i);
                Vector3 point = ShortOfWalls(at, at + offset);

                // A bot killed in the air or over deep water leaves nothing anyone could reach.
                Vector3 ground;
                if (!Ground(point, at.y, actor, out ground))
                {
                    continue;
                }

                Spawn(drop.Entries[i], ground, drop.Ammo[i]);
            }
        }

        // ------------------------------------------------------------------ the items themselves

        private static bool Spawn(WeaponManager.WeaponEntry entry, Vector3 point, Ammo ammo,
                                  InventoryItemDefinition definition = null, int quantity = 1)
        {
            if (definition == null && (entry == null || entry.prefab == null))
            {
                return false;
            }

            Prune();
            string name = definition != null ? definition.Name : NameOf(entry);
            GameObject go = null;

            try
            {
                go = new GameObject("AHEADS item " + name);
                go.SetActive(false);
                go.layer = ItemLayer;

                var body = go.AddComponent<Rigidbody>();
                body.mass = 3f;
                body.drag = 0.5f;
                body.angularDrag = 0.8f;
                body.interpolation = RigidbodyInterpolation.Interpolate;
                body.collisionDetectionMode = CollisionDetectionMode.Continuous;

                // A trigger on a layer nothing but the crosshair asks for: findable by this feature's
                // ray, invisible to rounds, bots, the game's use ray and anyone walking over it.
                var box = go.AddComponent<BoxCollider>();
                box.isTrigger = true;
                box.size = new Vector3(0.65f, 0.5f, 0.65f);

                // Separate solid collider: once the weapon has landed, this one is removed. The
                // crosshair trigger above stays available for pickup without blocking anything.
                var solid = new GameObject("temporary physics");
                solid.layer = ItemLayer;
                solid.transform.SetParent(go.transform, false);
                var collision = solid.AddComponent<BoxCollider>();
                collision.size = new Vector3(0.5f, 0.12f, 0.2f);

                var item = go.AddComponent<InventoryItem>();
                item.Setup(entry, ammo, point, body, collision, box);
                item.Definition = definition;
                item.Quantity = quantity;

                go.transform.position = point + Vector3.up * 0.35f;
                go.transform.rotation = Quaternion.Euler(0f, Random.Range(0f, 360f), 0f);
                go.SetActive(true);
                body.velocity = Vector3.up * 0.7f + Random.insideUnitSphere * 0.4f;
                body.angularVelocity = Random.insideUnitSphere * 4f;

                Items.Add(item);
            }
            catch (System.Exception e)
            {
                if (go != null) { Object.Destroy(go); }
                MissionGunnerPlugin.Log.LogWarning("inventory: could not drop " + name + ": " + e.Message);
                return false;
            }

            while (Items.Count > MaxItems)
            {
                Evict();
            }
            return true;
        }

        /// <summary>
        /// Removes one item to stay under the cap: the one furthest from the player. The cap covers the
        /// whole map, and in a big battle the oldest item is very often the one at the player's feet,
        /// while the newest are across the map where nobody will ever pick them up.
        /// </summary>
        private static void Evict()
        {
            var player = LocalPlayer.actor;
            int victim = 0;

            if (player != null)
            {
                Vector3 at = player.Position();
                float furthest = -1f;
                for (int i = 0; i < Items.Count; i++)
                {
                    if (Items[i] == null)
                    {
                        victim = i;
                        break;
                    }

                    float distance = (Items[i].transform.position - at).sqrMagnitude;
                    if (distance > furthest)
                    {
                        furthest = distance;
                        victim = i;
                    }
                }
            }

            var item = Items[victim];
            Items.RemoveAt(victim);
            if (item != null)
            {
                Object.Destroy(item.gameObject);
            }
        }

        /// <summary>Called by an item that has been picked up or has timed out.</summary>
        internal static void Forget(InventoryItem item)
        {
            Items.Remove(item);
        }

        /// <summary>Every item on the ground goes away: a new level, or the feature switched off.</summary>
        internal static void Reset()
        {
            CloseBackpack();
            Backpack.Stacks.Clear();
            Clear();
            _aimItem = null;
            _aimFrame = -1;
            _polledFrame = -1;
            _cancelBackpackFrame = -1;
        }

        private static void Clear()
        {
            for (int i = 0; i < Items.Count; i++)
            {
                if (Items[i] != null)
                {
                    Object.Destroy(Items[i].gameObject);
                }
            }

            Items.Clear();
        }

        private static void Prune()
        {
            for (int i = Items.Count - 1; i >= 0; i--)
            {
                if (Items[i] == null)
                {
                    Items.RemoveAt(i);
                }
            }
        }

        // ------------------------------------------------------------------ the prompt

        /// <summary>Draws "F PICK UP RIFLE" under the crosshair when there is something to pick up.</summary>
        internal static void Draw()
        {
            if (Enabled == null || !On)
            {
                return;
            }

            // Exactly when the key would work: a prompt for a key that does nothing is worse than none.
            var player = LocalPlayer.actor;
            if (!CanAct(player))
            {
                return;
            }
            if (_backpackController != null)
            {
                DrawBackpack(player);
                return;
            }

            var camera = PlayerView.Current();
            if (camera == null)
            {
                return;
            }

            var item = Aimed(camera, player);
            if (item == null)
            {
                return;
            }

            float scale = Mathf.Clamp(Screen.height / 1080f, 0.75f, 2f);
            if (_prompt == null || Mathf.Abs(scale - _promptScale) > 0.01f || !HudStyle.IsCurrent(_prompt))
            {
                _prompt = HudStyle.Label(15f * scale, TextAnchor.UpperCenter);
                _promptScale = scale;
            }

            int carried;
            int intent = Intent(player, item, out carried);
            string name = (item.Definition != null ? item.Definition.Name : NameOf(item.Entry)).ToUpperInvariant();
            string text;
            Color color = new Color(1f, 1f, 1f, 0.9f);
            if (intent == 1)
            {
                text = KeyLabel + "   TAKE AMMO   " + name;
            }
            else if (intent == 2)
            {
                text = name + "   AMMO FULL";
                color = new Color(1f, 1f, 1f, 0.5f);
            }
            else
            {
                text = KeyLabel + "   PICK UP   " + name;
            }

            HudStyle.Text(new Rect(0f, Screen.height * 0.5f + 42f * scale, Screen.width, 22f * scale),
                          text, _prompt, color, HudStyle.Outline(scale));
        }

        // ------------------------------------------------------------------ small helpers

        /// <summary>The colliders a dropped weapon can come to rest on: the game's own ground mask.</summary>
        internal static int GroundMask
        {
            get { return Actor.PROJECT_TO_GROUND_MASK; }
        }

        /// <summary>Whether a surface hit is something a weapon can lie on. Bodies, vehicles and loose props are not.</summary>
        internal static bool CanRestOn(Collider collider, Actor ignore)
        {
            if (collider == null || collider.isTrigger)
            {
                return false;
            }

            if (ignore != null && collider.transform.IsChildOf(ignore.transform))
            {
                return false;
            }

            if (collider.GetComponentInParent<Actor>() != null || collider.GetComponentInParent<InventoryItem>() != null)
            {
                return false;
            }

            // A truck drives off and a crate gets knocked over; what was lying on them would be left
            // hanging in the air.
            if (collider.GetComponentInParent<Vehicle>() != null)
            {
                return false;
            }

            var body = collider.attachedRigidbody;
            return body == null || body.isKinematic;
        }

        /// <summary>
        /// The ground under a point: the highest surface a weapon can rest on that is no more than
        /// <see cref="GroundAbove"/> over the reference height (the feet of whoever dropped it).
        ///
        /// The reference is what keeps a drop indoors on the floor the player is standing on. A ray
        /// from a fixed height above the point found the ceiling of a low room, or the upper floor,
        /// first, and laid the rifle on the roof. Bodies are skipped - the first thing a ray from above
        /// a dead bot hits is the bot itself - and so are vehicles and loose props. The ray reaches a
        /// long way down, so a bot shot out of a helicopter drops its rifle on the ground under it
        /// rather than leaving it hanging in the sky. Nothing under the point, or deep water on top
        /// of it, is false: there is nowhere for the item to be.
        /// </summary>
        private static bool Ground(Vector3 point, float referenceY, Actor ignore, out Vector3 ground)
        {
            ground = point;

            Vector3 from = new Vector3(point.x, referenceY + GroundAbove, point.z);
            RaycastHit hit;
            if (!FindSupport(from, GroundAbove + GroundBelow, ignore, out hit))
            {
                return false;
            }

            ground = hit.point;
            return !InDeepWater(ground);
        }

        internal static bool FindSupport(Vector3 from, float distance, Actor ignore, out RaycastHit support)
        {
            var hits = GroundHits;
            int count = Physics.RaycastNonAlloc(from, Vector3.down, hits, distance, GroundMask,
                                                QueryTriggerInteraction.Ignore);
            if (count == hits.Length)
            {
                // A full buffer can omit the nearest hit in a cluttered spot.
                hits = Physics.RaycastAll(from, Vector3.down, distance, GroundMask, QueryTriggerInteraction.Ignore);
                count = hits.Length;
            }

            float best = float.MaxValue;
            support = new RaycastHit();
            for (int i = 0; i < count; i++)
            {
                var hit = hits[i];
                if (hit.distance >= best || hit.normal.y < 0.35f || !CanRestOn(hit.collider, ignore))
                {
                    continue;
                }

                best = hit.distance;
                support = hit;
            }

            return best < float.MaxValue;
        }

        internal static bool InDeepWater(Vector3 point)
        {
            try
            {
                float depth;
                return WaterLevel.IsInWater(point + Vector3.up * 0.05f, out depth) && depth > LostDepth;
            }
            catch (System.Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// The point, pulled back toward where it was thrown from if a wall is in the way. Dropping a
        /// rifle while facing a wall used to put it on the far side of the wall, out of reach.
        /// </summary>
        private static Vector3 ShortOfWalls(Vector3 from, Vector3 to)
        {
            Vector3 start = from + Vector3.up * 0.5f;
            Vector3 flat = new Vector3(to.x - from.x, 0f, to.z - from.z);
            float length = flat.magnitude;
            if (length < 0.01f)
            {
                return to;
            }

            Vector3 direction = flat / length;
            var hits = Physics.RaycastAll(start, direction, length + WallMargin, GroundMask,
                                          QueryTriggerInteraction.Ignore);

            // Anything solid that is not a body is in the way, a vehicle's hull included.
            float nearest = float.MaxValue;
            for (int i = 0; i < hits.Length; i++)
            {
                var collider = hits[i].collider;
                if (hits[i].distance >= nearest || collider == null || collider.isTrigger ||
                    collider.GetComponentInParent<Actor>() != null ||
                    collider.GetComponentInParent<InventoryItem>() != null)
                {
                    continue;
                }

                nearest = hits[i].distance;
            }

            if (nearest == float.MaxValue)
            {
                return to;
            }

            float allowed = Mathf.Max(0f, Mathf.Min(length, nearest - WallMargin));
            Vector3 point = from + direction * allowed;
            point.y = to.y;
            return point;
        }

        private static string NameOf(WeaponManager.WeaponEntry entry)
        {
            return entry != null && !string.IsNullOrEmpty(entry.name) ? entry.name : "weapon";
        }

        private static void Log(string message)
        {
            // The first handful, then silence: this fires on every press and a long match would fill
            // the log with it.
            if (_logged >= 10)
            {
                return;
            }

            _logged++;
            MissionGunnerPlugin.Log.LogInfo("inventory: " + message);
        }
    }

    /// <summary>
    /// A weapon or a piece of kit lying on the ground.
    ///
    /// The model is the game's own weapon prefab, stripped the way the game strips its blueprint
    /// pickups: <c>CullFpsObjects</c> throws away the animator, the first-person parts and every
    /// script, leaving the third-person mesh. It is built on approach rather than at spawn, because a
    /// bot's death can leave five of these and a squad's death twenty-five, and instantiating that
    /// many weapon prefabs in one frame is a visible hitch for something the player cannot see yet.
    /// </summary>
    internal sealed class InventoryItem : MonoBehaviour
    {
        internal WeaponManager.WeaponEntry Entry;
        internal Inventory.Ammo Ammo;
        internal InventoryItemDefinition Definition;
        internal int Quantity = 1;

        private float _born;
        private float _life;
        private float _lifeCheckedAt;
        private bool _building;
        private bool _built;
        private bool _consumed;
        private Rigidbody _body;
        private BoxCollider _solid;
        private BoxCollider _pickup;
        private Vector3 _spawnGround;
        private Vector3 _restPoint;
        private Vector3 _restNormal;
        private Vector3 _size;
        private bool _physicsFinished;
        private const float MinimumTumbleSeconds = 0.35f;
        private const float PhysicsSeconds = 3f;
        private const float GroundClearance = 0.012f;

        internal void Setup(WeaponManager.WeaponEntry entry, Inventory.Ammo ammo, Vector3 ground,
                            Rigidbody body, BoxCollider solid, BoxCollider pickup)
        {
            Entry = entry;
            Ammo = ammo ?? new Inventory.Ammo();
            _born = Time.time;
            _life = Inventory.ItemSeconds;
            _lifeCheckedAt = Time.time + 0.5f;
            _spawnGround = ground;
            _body = body;
            _solid = solid;
            _pickup = pickup;
            _size = solid.size;
        }

        internal bool Pickable()
        {
            return !_consumed && (Entry != null || Definition != null);
        }

        /// <summary>Takes the item off the ground: it has been picked up, or it has timed out.</summary>
        internal void Consume()
        {
            _consumed = true;
            Inventory.Forget(this);
            Destroy(gameObject);
        }

        private void Update()
        {
            if (_consumed)
            {
                return;
            }

            float age = Time.time - _born;
            if (!_physicsFinished && (age >= PhysicsSeconds ||
                (age >= MinimumTumbleSeconds && _body.IsSleeping())))
            {
                if (!Settle())
                {
                    Consume();
                    return;
                }
            }

            var player = LocalPlayer.actor;
            bool alive = player != null && !player.dead;
            float distance = alive ? (transform.position - player.Position()).sqrMagnitude : float.MaxValue;

            // Read twice a second rather than every frame: the setting is a mutator lookup, and a
            // field covered in kit would otherwise ask for it a hundred times a frame. Reading it at
            // all, rather than caching it at spawn, is what makes a change apply to what is already
            // on the ground.
            if (Time.time >= _lifeCheckedAt)
            {
                _lifeCheckedAt = Time.time + 0.5f;
                _life = Inventory.ItemSeconds;
            }

            // Its time is up - unless the player is standing over it. Nothing is more frustrating than
            // a rifle vanishing as the hand reaches for it; it goes once they step away.
            float reach = Inventory.PickupRange + 1f;
            if (age >= _life && distance > reach * reach)
            {
                Consume();
                return;
            }

            if (_built || _building || !Pickable() || !alive)
            {
                return;
            }

            if (distance > Inventory.ModelRange * Inventory.ModelRange)
            {
                return;
            }

            _building = true;
            if (!HudRunner.RunCoroutine(Build()))
            {
                _building = false;
            }
        }

        /// <summary>Builds the model. A frame is given up between creating it and showing it so the
        /// stripped components are really gone before anything can run.</summary>
        private IEnumerator Build()
        {
            if (Definition != null)
            {
                var parcel = BoxModel(transform);
                if (parcel != null)
                {
                    parcel.transform.localScale = new Vector3(0.24f, 0.10f, 0.17f);
                    FitModel(parcel);
                }
                _built = true;
                yield break;
            }
            GameObject model = null;

            try
            {
                model = Instantiate(Entry.prefab);
                model.name = "model";
                model.SetActive(false);

                var weapon = model.GetComponent<Weapon>();
                if (weapon != null)
                {
                    // Exactly what the game's own blueprint pickup does: reduce the prefab to its
                    // third-person mesh and destroy everything else on it.
                    weapon.CullFpsObjects();

                    var third = weapon.thirdPersonTransform;
                    if (third != null)
                    {
                        model.transform.localPosition = Vector3.zero;
                        model.transform.localRotation = Quaternion.identity;
                        model.transform.localScale = Vector3.one;

                        third.localPosition = Vector3.zero;
                        third.localEulerAngles = weapon.thirdPersonRotation;
                        float scale = Mathf.Max(0.01f, weapon.thirdPersonScale);
                        third.localScale = new Vector3(scale, scale, scale);
                    }

                    Destroy(weapon);
                }

                // A weapon prefab can carry colliders for its own melee and hit detection. On the
                // ground it must not be a solid object: the item's own trigger is what the crosshair
                // finds, and nothing else should be able to bump into it.
                var colliders = model.GetComponentsInChildren<Collider>(true);
                for (int i = 0; i < colliders.Length; i++)
                {
                    colliders[i].enabled = false;
                }

                // On the ground, a weapon does not float where a hand held it. It is laid flat below,
                // once the model is there to be measured - which way "flat" is depends on how the
                // prefab happens to be built, and guessing it wrong is what stood rifles on end.
                model.transform.SetParent(transform, false);
                model.transform.localPosition = Vector3.zero;
                model.transform.localRotation = Quaternion.identity;
            }
            catch (System.Exception e)
            {
                MissionGunnerPlugin.Log.LogWarning("inventory: could not build the model for " +
                                                   (Entry != null ? Entry.name : "an item") + ": " + e.Message);
                if (model != null)
                {
                    Destroy(model);
                }

                model = null;
            }

            yield return null;

            if (this == null)
            {
                yield break;
            }

            // A prefab with no third-person mesh left after culling still has to look like something:
            // a small box is better than an invisible weapon the player can only find by its prompt.
            if (model == null || !HasRenderer(model))
            {
                if (model != null)
                {
                    Destroy(model);
                }

                model = BoxModel(transform);
            }

            if (model == null)
            {
                _building = false;
                yield break;
            }

            model.SetActive(true);

            FitModel(model);
            _built = true;
            _building = false;
        }

        /// <summary>Centers the third-person mesh on the same axes as the physics and pickup boxes.</summary>
        private void FitModel(GameObject model)
        {
            var renderers = model.GetComponentsInChildren<Renderer>();
            if (renderers.Length == 0)
            {
                return;
            }

            // Renderer bounds are world-aligned. Measure with the model squared up without
            // touching the item's live rigidbody or depending on the angle it landed at.
            Vector3 origin = model.transform.position;
            model.transform.rotation = Quaternion.identity;
            Quaternion flat = Quaternion.FromToRotation(Axis(Thinnest(ModelBounds(renderers).size)), Vector3.up);
            model.transform.rotation = flat;
            Bounds bounds = ModelBounds(renderers);
            model.transform.localRotation = flat;

            Vector3 size = bounds.size;
            if (size.x > 5f || size.y > 5f || size.z > 5f)
            {
                return;
            }

            model.transform.localPosition = origin - bounds.center;
            _size = size;
            _pickup.size = new Vector3(Mathf.Max(0.35f, size.x + 0.15f),
                                       Mathf.Max(0.3f, size.y + 0.2f),
                                       Mathf.Max(0.35f, size.z + 0.15f));
            if (_physicsFinished)
            {
                PlaceOnSupport(true);
            }
            else
            {
                _solid.size = Vector3.Max(size, Vector3.one * 0.04f);
            }
        }

        private static Bounds ModelBounds(Renderer[] renderers)
        {
            Bounds bounds = renderers[0].bounds;
            for (int i = 1; i < renderers.Length; i++)
            {
                bounds.Encapsulate(renderers[i].bounds);
            }

            return bounds;
        }

        private bool Settle()
        {
            // Use the simulated pose even when the rendered rigidbody is interpolated. If the
            // toss carried the item off an edge or onto a vehicle, retry at its original drop point.
            RaycastHit support;
            Vector3 above = Vector3.up * 0.3f;
            if (!Inventory.FindSupport(_body.position + above, 3f, null, out support) &&
                !Inventory.FindSupport(_spawnGround + above, 3f, null, out support))
            {
                return false;
            }

            if (Inventory.InDeepWater(support.point))
            {
                return false;
            }

            _restPoint = support.point;
            _restNormal = support.normal;
            Quaternion rotation = _body.rotation;
            Vector3 side = rotation * Vector3.up;
            if (Vector3.Dot(side, _restNormal) < 0f)
            {
                side = -side;
            }

            // Put the nearest broad face against the slope with the smallest possible turn.
            rotation = Quaternion.FromToRotation(side, _restNormal) * rotation;
            _solid.enabled = false;
            _body.interpolation = RigidbodyInterpolation.None;
            _body.collisionDetectionMode = CollisionDetectionMode.Discrete;
            _body.isKinematic = true;
            Destroy(_solid.gameObject);
            Destroy(_body);
            _physicsFinished = true;

            transform.rotation = rotation;
            PlaceOnSupport(_built);
            return true;
        }

        private void PlaceOnSupport(bool fitSurface)
        {
            // Lift vertically so the center stays over the support ray, even on a slope.
            float height = (_size.y * 0.5f + GroundClearance) / _restNormal.y;
            Vector3 center = _restPoint + Vector3.up * height;
            if (fitSurface)
            {
                // Check both ends of the mesh's long axis for nearby bumps the center ray missed.
                Quaternion rotation = transform.rotation;
                Vector3 bottom = center - _restNormal * (_size.y * 0.5f);
                Vector3 longAxis = _size.x > _size.z ? Vector3.right * _size.x : Vector3.forward * _size.z;
                Vector3 end = rotation * longAxis * 0.5f;
                center += Vector3.up * Mathf.Max(SupportRise(bottom + end), SupportRise(bottom - end));
            }

            transform.position = center;
        }

        private static float SupportRise(Vector3 point)
        {
            const float probeHeight = 0.15f;
            RaycastHit hit;
            return Inventory.FindSupport(point + Vector3.up * probeHeight, probeHeight, null, out hit)
                ? hit.point.y - point.y + GroundClearance
                : 0f;
        }

        private static int Thinnest(Vector3 size)
        {
            if (size.x <= size.y && size.x <= size.z)
            {
                return 0;
            }

            return size.y <= size.z ? 1 : 2;
        }

        private static Vector3 Axis(int index)
        {
            return index == 0 ? Vector3.right : index == 1 ? Vector3.up : Vector3.forward;
        }

        private static bool HasRenderer(GameObject model)
        {
            try
            {
                return model.GetComponentsInChildren<Renderer>(true).Length > 0;
            }
            catch (System.Exception)
            {
                return false;
            }
        }

        /// <summary>The last resort: a plain box, for a prefab the culling leaves nothing of.</summary>
        private static GameObject BoxModel(Transform parent)
        {
            try
            {
                var box = GameObject.CreatePrimitive(PrimitiveType.Cube);
                box.name = "model";

                // CreatePrimitive brings its own collider, which would be a solid object on the ground.
                var collider = box.GetComponent<Collider>();
                if (collider != null)
                {
                    Destroy(collider);
                }

                box.transform.SetParent(parent, false);
                box.transform.localPosition = Vector3.zero;
                box.transform.localRotation = Quaternion.identity;
                box.transform.localScale = new Vector3(0.14f, 0.12f, 0.7f);
                return box;
            }
            catch (System.Exception e)
            {
                MissionGunnerPlugin.Log.LogWarning("inventory: no model for an item: " + e.Message);
                return null;
            }
        }
    }
}
