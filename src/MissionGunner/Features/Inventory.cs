using System.Collections;
using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Feature 16: the inventory system, first cut.
    ///
    /// There is no inventory. Ravenfield gives a soldier five slots - primary, secondary and three
    /// gear slots - and that is already the model; what it does not have is a way to put something
    /// down or pick something up. Once a match starts, the kit you spawned with is the kit you die
    /// with, and every weapon on the battlefield disappears with the man carrying it. This feature
    /// adds the two halves of that:
    ///
    ///   * <b>Drop.</b> One key puts the thing in your hands on the ground, with the ammunition it
    ///     has left in it, and frees the slot. Near a vehicle the key is left alone, because it is the
    ///     game's own use key and near a vehicle it means "get in".
    ///   * <b>Pick up.</b> Aiming at a weapon on the ground and pressing the same key puts it in the
    ///     slot that weapon belongs in, and whatever was already in that slot goes down in its place
    ///     with its own ammunition. A primary picked up while holding a pistol does not go into the
    ///     pistol slot - it goes into the primary slot, which is the slot the game's own cycling and
    ///     HUD read from. It works on gear and equipment as well as on weapons.
    ///   * <b>Bots leave their kit behind.</b> A bot that dies drops everything it was carrying, at
    ///     the spot it fell. That is where a battlefield's worth of usable weapons comes from, and it
    ///     is the reason the other two halves matter.
    ///
    /// The key and how long the kit stays on the ground are on the mutator's settings button; the
    /// config file keeps only the master switch, like every other feature.
    ///
    /// <b>How the items are made.</b> A mod cannot ship a prefab, so the game's own weapon prefab is
    /// instantiated and stripped down the way the game's blueprint pickups do it (<c>WeaponPickup</c>:
    /// <c>CullFpsObjects</c>, then keep the third-person transform), which throws away the animator,
    /// the first-person parts and every script on it. The item's model is built only once the player
    /// is close enough to see it, so a squad that dies across the map does not cost a hundred weapon
    /// prefabs in the frame they died.
    /// </summary>
    internal static class Inventory
    {
        internal static ConfigEntry<bool> Enabled;

        /// <summary>Enabled, and the "AHEADS: Inventory System" mutator is ticked for this match.</summary>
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
        private const float PickupRange = 3.2f;         // how far the crosshair can reach a weapon
        private const float DropDistance = 0.7f;        // in front of the player
        internal const float ItemHeight = 0.05f;
        private const float VehicleBlock = 9f;          // inside this of a vehicle the key is the vehicle's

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

        private static int _logged;

        /// <summary>Polled with the rest of the overlays, from <see cref="HudRunner"/>'s Update.</summary>
        internal static void Tick()
        {
            if (!On)
            {
                if (Items.Count > 0)
                {
                    Clear();
                }

                return;
            }

            Prune();

            var player = LocalPlayer.actor;
            if (player == null || player.dead || GameManager.instance == null || GameManager.IsPaused() ||
                GameManager.gameplayIsFrozen || PlayerView.Spectating())
            {
                return;
            }

            var controller = LocalPlayer.controller;
            if (controller == null || !controller.inputEnabled)
            {
                return;
            }

            if (!Key.IsDown())
            {
                return;
            }

            Use(player);
        }

        private static void Use(Actor player)
        {
            // Strapped in, the hands are on the vehicle. The key belongs to the vehicle anyway.
            if (player.IsSeated())
            {
                return;
            }

            var camera = PlayerView.Current();
            var target = camera != null ? Aimed(camera) : null;

            if (target != null)
            {
                PickUp(player, target);
                return;
            }

            Drop(player);
        }

        // ------------------------------------------------------------------ drop

        private static void Drop(Actor player)
        {
            // Near a vehicle the key is the game's own use key: it means "get in", not "put the rifle
            // down". This is the one respect in which the key is not ours.
            if (NearVehicle(player))
            {
                return;
            }

            int slot = Mathf.Clamp(player.activeWeaponSlot, 0, player.weapons.Length - 1);
            var weapon = player.weapons[slot];
            if (weapon == null || weapon.weaponEntry == null)
            {
                return;
            }

            var entry = weapon.weaponEntry;
            int loaded = weapon.ammo;
            int spare = weapon.spareAmmo;

            var camera = PlayerView.Current();
            Vector3 forward = camera != null ? camera.transform.forward : player.transform.forward;
            forward.y = 0f;
            if (forward.sqrMagnitude < 0.01f)
            {
                forward = player.transform.forward;
            }

            forward.Normalize();
            Vector3 point = player.Position() + forward * DropDistance;

            Spawn(entry, Ground(point, player), loaded, spare);

            player.DropWeapon(slot);

            // DropWeapon destroys the object but leaves it in the slot: the array still holds a
            // destroyed weapon until something overwrites it, and a switch in the same frame would
            // try to unholster it. The slot is emptied here, by hand.
            player.weapons[slot] = null;
            player.SwitchToFirstAvailableWeapon();

            Log("dropped " + NameOf(entry) + " in slot " + slot);
        }

        // ------------------------------------------------------------------ pick up

        /// <summary>
        /// Which of the five slots a weapon belongs in, whatever the player is holding now.
        ///
        /// A pickup is not "replace what is in my hands". That model put a rifle in the pistol slot
        /// whenever the player happened to be holding the pistol, left the primary slot empty and
        /// unreachable (the game skips a slot with no weapon when the player cycles), and could not
        /// put a weapon back into the slot a previous weapon had been dropped from. The slot a weapon
        /// belongs in is a property of the weapon, and the game's own loadout screen agrees:
        /// <c>WeaponSlot.Primary</c> is 0, <c>Secondary</c> is 1, large gear is 3, and a small piece
        /// of gear takes gear slot 2 (or gear slot 4 when 2 is already taken).
        /// </summary>
        private static int NaturalSlot(Actor player, WeaponManager.WeaponEntry entry)
        {
            switch (entry.slot)
            {
                case WeaponManager.WeaponSlot.Primary:
                    return 0;

                case WeaponManager.WeaponSlot.Secondary:
                    return 1;

                case WeaponManager.WeaponSlot.LargeGear:
                    return 3;

                default:
                    // Small gear: the first free of the two small-gear slots, or gear 2 as a swap.
                    if (player.weapons.Length < 5)
                    {
                        return 2;
                    }

                    if (player.weapons[2] == null)
                    {
                        return 2;
                    }

                    if (player.weapons[4] == null)
                    {
                        return 4;
                    }

                    return 2;
            }
        }

        private static void PickUp(Actor player, InventoryItem item)
        {
            var entry = item.Entry;
            if (entry == null || entry.prefab == null)
            {
                return;
            }

            int slot = Mathf.Clamp(NaturalSlot(player, entry), 0, player.weapons.Length - 1);

            // What was in that slot goes down with the ammunition it has left. Read before the swap:
            // EquipNewWeaponEntry destroys it.
            var held = player.weapons[slot];
            WeaponManager.WeaponEntry replaced = null;
            int replacedLoaded = 0;
            int replacedSpare = 0;

            if (held != null && held.weaponEntry != null)
            {
                replaced = held.weaponEntry;
                replacedLoaded = held.ammo;
                replacedSpare = held.spareAmmo;
            }

            Vector3 at = item.transform.position;
            int loaded = item.Loaded;
            int spare = item.Spare;

            // Equip before consuming the item. A prefab the game cannot spawn leaves the item on the
            // ground rather than eating it.
            var weapon = player.EquipNewWeaponEntry(entry, slot, true);
            if (weapon == null)
            {
                Log("could not equip " + NameOf(entry) + " into slot " + slot);
                return;
            }

            item.Consume();

            // EquipNewWeaponEntry unholsters the new weapon but does not move activeWeaponSlot, so
            // the game's cycling, the HUD's active slot and the weapon in the hands disagree. That
            // disagreement is the "switching is tricky, and the game refuses" bug. It is only synced
            // when the weapon really is in the hands: in water or on a ladder the game refuses to
            // unholster, and a slot index pointing at a holstered weapon would be just as wrong.
            if (player.activeWeapon == weapon)
            {
                player.activeWeaponSlot = slot;
            }

            // The ammunition the weapon on the ground had, not a fresh loadout: a rifle off a corpse
            // is exactly as loaded as the man who dropped it. The configuration asset is shared by
            // every copy of the weapon in the match, so only the instance's own counters are set.
            if (weapon.configuration != null && weapon.configuration.ammo > 0)
            {
                weapon.ammo = Mathf.Clamp(loaded, 0, weapon.configuration.ammo);
                weapon.spareAmmo = Mathf.Max(0, spare);
                weapon.OnAmmoChanged();
            }

            if (replaced != null)
            {
                // Slightly to the side, so the two are not lying in the same spot.
                Vector3 aside = new Vector3(Random.value - 0.5f, 0f, Random.value - 0.5f).normalized * 0.5f;
                Spawn(replaced, Ground(at + aside, player), replacedLoaded, replacedSpare);
            }

            Log("picked up " + NameOf(entry) + " into slot " + slot);
        }

        /// <summary>The item under the crosshair, or null. The ray starts just clear of the player's own body.</summary>
        private static InventoryItem Aimed(Camera camera)
        {
            // OnGUI runs more than once a frame, and this is asked from both the prompt and the key.
            if (_aimFrame == Time.frameCount && _aimItem != null && _aimItem.Pickable())
            {
                return _aimItem;
            }

            var transform = camera.transform;
            RaycastHit hit;
            if (!Physics.Raycast(transform.position + transform.forward * 0.4f, transform.forward, out hit,
                    PickupRange, ~0, QueryTriggerInteraction.Collide))
            {
                return null;
            }

            var item = hit.collider.GetComponentInParent<InventoryItem>();
            if (item == null || !item.Pickable())
            {
                return null;
            }

            _aimFrame = Time.frameCount;
            _aimItem = item;
            return item;
        }

        // ------------------------------------------------------------------ the items themselves

        internal sealed class Dropped
        {
            internal WeaponManager.WeaponEntry Entry;
            internal int Loaded;
            internal int Spare;
        }

        /// <summary>A dead bot's kit, read in the prefix of <c>Actor.Die</c> (see <see cref="Patches"/>).</summary>
        internal sealed class DeathDrop
        {
            internal readonly List<Dropped> Weapons = new List<Dropped>();
        }

        /// <summary>
        /// Reads what a bot is carrying. This has to happen before the game's own death routine: it
        /// calls <c>DropWeapon</c> on all five slots, which destroys the weapon objects, so a postfix
        /// would find nothing but destroyed components.
        /// </summary>
        internal static DeathDrop CaptureDeath(Actor actor)
        {
            if (!On || actor == null || !actor.aiControlled || actor.weapons == null)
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

                drop.Weapons.Add(new Dropped
                {
                    Entry = weapon.weaponEntry,
                    Loaded = weapon.ammo,
                    Spare = weapon.spareAmmo
                });
            }

            return drop.Weapons.Count > 0 ? drop : null;
        }

        /// <summary>Lays a dead bot's kit on the ground, after the game has finished killing it.</summary>
        internal static void SpawnDeathDrop(Actor actor, DeathDrop drop)
        {
            if (drop == null || actor == null || !On)
            {
                return;
            }

            Vector3 at = Ground(actor.Position(), actor);

            for (int i = 0; i < drop.Weapons.Count; i++)
            {
                float angle = i * 1.7f;
                var offset = new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle)) * (0.4f + 0.12f * i);
                var weapon = drop.Weapons[i];
                Spawn(weapon.Entry, Ground(at + offset, actor), weapon.Loaded, weapon.Spare);
            }
        }

        private static void Spawn(WeaponManager.WeaponEntry entry, Vector3 point, int loaded, int spare)
        {
            if (entry == null || entry.prefab == null)
            {
                return;
            }

            Prune();

            try
            {
                var go = new GameObject("AHEADS item " + NameOf(entry));
                go.SetActive(false);

                var body = go.AddComponent<Rigidbody>();
                body.isKinematic = true;
                body.useGravity = false;

                // A trigger: the item must be findable by the crosshair's ray every frame without
                // being something a bot, a round or a walking player can bump into.
                var box = go.AddComponent<BoxCollider>();
                box.isTrigger = true;
                box.size = new Vector3(0.65f, 0.5f, 0.65f);
                box.center = new Vector3(0f, 0.2f, 0f);

                var item = go.AddComponent<InventoryItem>();
                item.Setup(entry, loaded, spare);

                go.transform.position = point + Vector3.up * ItemHeight;
                go.transform.rotation = Quaternion.Euler(0f, Random.Range(0f, 360f), 0f);
                go.SetActive(true);

                Items.Add(item);
            }
            catch (System.Exception e)
            {
                MissionGunnerPlugin.Log.LogWarning("inventory: could not drop a " + NameOf(entry) + ": " + e.Message);
            }

            while (Items.Count > MaxItems)
            {
                var oldest = Items[0];
                Items.RemoveAt(0);
                if (oldest != null)
                {
                    Object.Destroy(oldest.gameObject);
                }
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
            Clear();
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
            if (!On)
            {
                return;
            }

            var player = LocalPlayer.actor;
            if (player == null || player.dead || player.IsSeated() || PlayerView.Spectating())
            {
                return;
            }

            if (GameManager.instance == null || GameManager.IsPaused())
            {
                return;
            }

            var camera = PlayerView.Current();
            if (camera == null)
            {
                return;
            }

            var item = Aimed(camera);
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

            HudStyle.Text(new Rect(0f, Screen.height * 0.5f + 42f * scale, Screen.width, 22f * scale),
                          KeyLabel + "   PICK UP   " + NameOf(item.Entry).ToUpperInvariant(),
                          _prompt, new Color(1f, 1f, 1f, 0.9f), HudStyle.Outline(scale));
        }

        // ------------------------------------------------------------------ small helpers

        /// <summary>
        /// The ground under a point, or the actor's own feet where there is none.
        ///
        /// This used to be a single ray from 1.5 m above the point, and the first thing it hit was
        /// often the actor standing there: a dead bot's own ragdoll is right at its <c>Position()</c>,
        /// so the ray came back from the top of the corpse and its rifle was laid out at chest height.
        /// Actors are now skipped entirely - a weapon rests on the ground, not on a body - and the ray
        /// starts high enough to find that ground over uneven terrain.
        /// </summary>
        private static Vector3 Ground(Vector3 point, Actor ignore)
        {
            var hits = Physics.RaycastAll(point + Vector3.up * 3f, Vector3.down, 6f, ~0,
                                          QueryTriggerInteraction.Ignore);

            float best = float.MaxValue;
            Vector3 ground = point;
            bool found = false;

            for (int i = 0; i < hits.Length; i++)
            {
                var hit = hits[i];
                if (hit.collider == null || hit.distance >= best)
                {
                    continue;
                }

                if (ignore != null && hit.collider.transform.IsChildOf(ignore.transform))
                {
                    continue;
                }

                if (hit.collider.GetComponentInParent<Actor>() != null)
                {
                    continue;
                }

                best = hit.distance;
                ground = hit.point;
                found = true;
            }

            if (found)
            {
                return ground;
            }

            // Nothing below within six metres: the actor's own feet are the best ground there is,
            // which is far better than leaving the item hanging where the ray started.
            return ignore != null ? new Vector3(point.x, ignore.Position().y, point.z) : point;
        }

        /// <summary>
        /// Whether there is a vehicle within reach of the key. This is the whole reason the drop half
        /// is gated: the default key is the game's own use key, and near a vehicle that key means
        /// "get in". Someone running for the driver's seat must not lose their rifle on the way.
        /// </summary>
        private static bool NearVehicle(Actor player)
        {
            var vehicles = Object.FindObjectsOfType<Vehicle>();
            if (vehicles == null)
            {
                return false;
            }

            Vector3 at = player.Position();
            float limit = VehicleBlock * VehicleBlock;

            for (int i = 0; i < vehicles.Length; i++)
            {
                var vehicle = vehicles[i];
                if (vehicle == null)
                {
                    continue;
                }

                Vector3 closest = vehicle.transform.position;
                var collider = vehicle.GetComponentInChildren<Collider>();
                if (collider != null)
                {
                    closest = collider.bounds.ClosestPoint(at);
                }

                if ((closest - at).sqrMagnitude <= limit)
                {
                    return true;
                }
            }

            return false;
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
        internal int Loaded;
        internal int Spare;

        private float _born;
        private float _life;
        private float _lifeCheckedAt;
        private bool _building;
        private bool _built;
        private bool _consumed;

        internal void Setup(WeaponManager.WeaponEntry entry, int loaded, int spare)
        {
            Entry = entry;
            Loaded = loaded;
            Spare = spare;
            _born = Time.time;
            _life = Inventory.ItemSeconds;
            _lifeCheckedAt = Time.time + 0.5f;
        }

        internal bool Pickable()
        {
            return !_consumed && Entry != null;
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

            // Read twice a second rather than every frame: the setting is a mutator lookup, and a
            // field covered in kit would otherwise ask for it a hundred times a frame. Reading it at
            // all, rather than caching it at spawn, is what makes a change apply to what is already
            // on the ground.
            if (Time.time >= _lifeCheckedAt)
            {
                _lifeCheckedAt = Time.time + 0.5f;
                _life = Inventory.ItemSeconds;
            }

            if (Time.time - _born >= _life)
            {
                Consume();
                return;
            }

            if (_built || _building || Entry == null)
            {
                return;
            }

            var player = LocalPlayer.actor;
            if (player == null || player.dead)
            {
                return;
            }

            if ((transform.position - player.Position()).sqrMagnitude >
                Inventory.ModelRange * Inventory.ModelRange)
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

            // Lay it down. The item's own yaw is the only thing that varies, so two rifles side by
            // side are not lying the same way round, and nothing turns after this.
            try
            {
                model.transform.localRotation = Flat(ModelSize(model, transform));
            }
            catch (System.Exception)
            {
            }

            // Sit it on the ground, whatever its pivot happens to be: the lowest point of everything
            // it draws goes to the item's own height.
            try
            {
                var renderers = model.GetComponentsInChildren<Renderer>(true);
                if (renderers.Length > 0)
                {
                    Bounds bounds = renderers[0].bounds;
                    for (int i = 1; i < renderers.Length; i++)
                    {
                        bounds.Encapsulate(renderers[i].bounds);
                    }

                    float lowest = bounds.min.y - transform.position.y;
                    if (lowest > -3f && lowest < 3f)
                    {
                        model.transform.position -= Vector3.up * lowest;
                    }
                }
            }
            catch (System.Exception)
            {
            }

            _built = true;
            _building = false;

            // One last look at the ground. The spawn point was found before the model existed, and a
            // drop beside a ledge or on a slope can still leave the item a little off; this puts the
            // root on the ground no matter where it started.
            Settle();
        }

        /// <summary>Puts the item's root on the ground beneath it. Only ever moves it down.</summary>
        private void Settle()
        {
            var hits = Physics.RaycastAll(transform.position + Vector3.up * 0.3f, Vector3.down, 3f, ~0,
                                          QueryTriggerInteraction.Ignore);

            var own = GetComponentsInChildren<Collider>(true);

            float best = float.MaxValue;
            float ground = 0f;
            bool found = false;

            for (int i = 0; i < hits.Length; i++)
            {
                var hit = hits[i];
                if (hit.collider == null || hit.distance >= best)
                {
                    continue;
                }

                bool mine = false;
                for (int j = 0; j < own.Length; j++)
                {
                    if (own[j] == hit.collider)
                    {
                        mine = true;
                        break;
                    }
                }

                if (mine || hit.collider.GetComponentInParent<Actor>() != null ||
                    hit.collider.GetComponentInParent<InventoryItem>() != null)
                {
                    continue;
                }

                best = hit.distance;
                ground = hit.point.y;
                found = true;
            }

            if (!found)
            {
                return;
            }

            float drop = transform.position.y - (ground + Inventory.ItemHeight);
            if (drop > 0.001f && drop < 2.5f)
            {
                transform.position -= Vector3.up * drop;
            }
        }

        /// <summary>
        /// Lays the model on the ground: the thinnest axis vertical, which puts the longest one
        /// horizontal by construction.
        ///
        /// A weapon prefab is built to be held, and there is no convention for which way its axes
        /// point - some are barrel-along-Z, some are rotated by <c>thirdPersonRotation</c>. A fixed
        /// tilt therefore stands some weapons on end, which is what a rifle leaning vertically out of
        /// the ground is. The model is measured instead: whichever local axis is shortest is the
        /// thickness of the thing and is turned to vertical. A rotation keeps perpendicular axes
        /// perpendicular, so the longest axis is then horizontal without being asked, and it does not
        /// matter which local axis the barrel happens to be on.
        /// </summary>
        private static Quaternion Flat(Vector3 size)
        {
            return Quaternion.FromToRotation(Axis(Thinnest(size)), Vector3.up);
        }

        /// <summary>
        /// The model's size along its own axes, measured while it is still unrotated.
        ///
        /// <c>Renderer.bounds</c> is the only bounds this Unity version gives, and it is world-axis
        /// aligned, so the item is squared up for the measurement and put back. Nothing draws in
        /// between, so it costs one frame's worth of nothing.
        /// </summary>
        private static Vector3 ModelSize(GameObject model, Transform item)
        {
            Quaternion saved = item.rotation;
            item.rotation = Quaternion.identity;

            try
            {
                var renderers = model.GetComponentsInChildren<Renderer>(true);
                if (renderers.Length == 0)
                {
                    return Vector3.one;
                }

                Bounds bounds = renderers[0].bounds;
                for (int i = 1; i < renderers.Length; i++)
                {
                    bounds.Encapsulate(renderers[i].bounds);
                }

                return bounds.size;
            }
            catch (System.Exception)
            {
                return Vector3.one;
            }
            finally
            {
                item.rotation = saved;
            }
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
