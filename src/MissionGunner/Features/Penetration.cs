using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Feature 17: shoot through walls. A rifle round does not stop at a chain-link fence, and it
    /// does not stop at the plasterboard of a bedroom either - it goes through and comes out the
    /// other side, degraded, which is what makes cover "cover" rather than "a wall".
    ///
    /// <b>What stops a round.</b> The game's own model is binary: a projectile hits a collider and
    /// is spent, unless that collider carries the <c>Piercable</c> tag, in which case the vintage
    /// "piercing" path disables it for one raycast, finds what is behind it within five metres,
    /// damages that instead - and then kills the round anyway. So a fence does not save the man
    /// behind it, but it does eat the bullet, and a wall always does.
    ///
    /// Here the round keeps going. The decision is made against two numbers, both of which can be
    /// measured rather than guessed:
    ///
    ///   * <b>How much wall it has to cross.</b> The thickness is measured, not assumed: a ray is
    ///     cast back at the surface from beyond it, restricted to static level geometry, and the
    ///     distance between the two faces is the thickness. A single-sided mesh has no far face and
    ///     is treated as solid, which is the safe way to be wrong.
    ///   * <b>What the surface is.</b> A <c>Piercable</c> collider - the game's own list of fences,
    ///     railings and glass - costs almost nothing. Something whose name says it is flimsy (fence,
    ///     wire, glass, plank, board, door, sheet) costs a third of its measured thickness. Anything
    ///     else is a wall and costs its full thickness.
    ///
    /// Each projectile has a budget in metres of plain wall, derived from its own damage: a rifle is
    /// about 18 cm, which is a plasterboard wall with room to spare and a concrete wall not at all.
    /// Every surface crossed is deducted, and the round comes out the other side with less of its
    /// damage - in proportion to how much of the budget the surface took, so a fence barely touches
    /// it and a wall does not - and slightly slower.
    ///
    /// A <c>Destructible</c> is left alone: a pallet or a fence panel that the game can take down is
    /// meant to be shot to pieces, and vanilla's answer - damage it and spend the round - is the
    /// right one. Once it is down, there is nothing left to stop the next round.
    ///
    /// <b>Rockets do not penetrate.</b> A rocket goes through a fence because a fence is not a
    /// surface its fuze should care about, and detonates on the first wall it meets, which is what
    /// <c>ExplodingProjectile</c> does with anything that is not flimsy.
    ///
    /// <b>Cost.</b> There is no extra raycast per frame. The decision is hung on the projectile's own
    /// line-of-sight test, which the game already performs once per frame per round, and the answer
    /// is turned into "nothing there" - and the round is put down at the far face of the surface
    /// rather than at the end of its step, so next frame it starts from the hole it just made. That
    /// last part is what keeps a wall from being a shield: a man standing a metre behind plasterboard
    /// is still in front of the round when it comes out, instead of being skipped by a five-metre
    /// step. The round is also held short of any body standing in the thickness it is crossing, because
    /// a ray that starts inside a collider does not report it - without that, a man pressed against the
    /// far face of a fence is put behind the round and never shot. The only added work is on the frame
    /// a round actually meets something it can cross: one reverse raycast to measure the surface, one
    /// short forward ray to find a body in it, and a dictionary lookup for its budget.
    /// </summary>
    internal static class Penetration
    {
        internal static ConfigEntry<bool> Enabled;

        /// <summary>Enabled, and the "AHEADS: Shoot Through Walls" mutator is ticked for this match.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.ShootThroughWalls); }
        }

        internal const string PowerId = "penetrationPower";
        internal const string LayersId = "penetrationLayers";
        internal const string KeepId = "penetrationKeep";
        internal const string LogId = "penetrationLog";

        internal const float DefaultPower = 1f;
        internal const float DefaultLayers = 3f;
        internal const float DefaultKeep = 0.55f;

        /// <summary>
        /// The budget of a 5.56-class rifle round, metres of plain wall. Drywall is a few centimetres
        /// and is crossed at any range; a 30 cm concrete wall is not, at any range. A round of twice
        /// the damage gets twice the budget, which is roughly how full-power rifle and sniper rounds
        /// behave against masonry.
        /// </summary>
        private const float RifleBudget = 0.18f;
        private const float RifleDamage = 70f;

        /// <summary>How far past the entry face the reverse ray is cast looking for the exit face.</summary>
        private const float ProbeMetres = 1.2f;

        /// <summary>Whatever is left of the round stops going through: it is barely a round by then.</summary>
        private const float MinimumScale = 0.18f;

        /// <summary>How much slower the round is on the far side of a wall.</summary>
        private const float SpeedKept = 0.9f;

        // Layers 0 and 15: the game's own HIT_MASK_STATIC_LEVEL_GEOMETRY, which is what "level
        // geometry" means to a projectile. Props, vehicles and bodies are deliberately not in it.
        private const int LevelMask = 32769;

        // One buffer for the thickness probe, reused: this runs on the frame a round meets something
        // it can cross, and an allocation per impact is an allocation in the middle of a firefight.
        private static readonly RaycastHit[] Hits = new RaycastHit[16];

        // Same for the body probe that keeps the round from being put down on the far side of a man.
        private static readonly RaycastHit[] Bodies = new RaycastHit[32];

        /// <summary>Per-projectile state, kept only for rounds that have crossed something.</summary>
        private sealed class State
        {
            internal float Budget;
            internal float Scale = 1f;
            internal int Count;
        }

        private static readonly Dictionary<int, State> States = new Dictionary<int, State>();

        // Instance ids of pooled projectiles are reused, so this is bounded in practice; the cap is
        // for the game modes that destroy projectiles instead of pooling them.
        private const int StateCap = 4096;

        private static float Power
        {
            get { return Mathf.Clamp(Mutators.Range(Mutators.Feature.ShootThroughWalls, PowerId, DefaultPower), 0.1f, 3f); }
        }

        private static int MaxLayers
        {
            get { return Mathf.Clamp(Mathf.RoundToInt(Mutators.Range(Mutators.Feature.ShootThroughWalls, LayersId, DefaultLayers)), 1, 8); }
        }

        private static float Keep
        {
            get { return Mathf.Clamp(Mutators.Range(Mutators.Feature.ShootThroughWalls, KeepId, DefaultKeep), 0.1f, 1f); }
        }

        internal static void Reset()
        {
            States.Clear();
        }

        /// <summary>Called from the <c>Projectile.StartTravelling</c> postfix: a fresh round, a fresh budget.</summary>
        internal static void OnStartTravelling(Projectile projectile)
        {
            if (projectile != null)
            {
                States.Remove(projectile.GetInstanceID());
            }
        }

        /// <summary>Called from the <c>Projectile.OnReturnedToPool</c> postfix.</summary>
        internal static void OnReturnedToPool(Projectile projectile)
        {
            if (projectile != null)
            {
                States.Remove(projectile.GetInstanceID());
            }
        }

        /// <summary>The proportion of its damage the round still does, 1 for one that has crossed nothing.</summary>
        internal static float Scale(Projectile projectile)
        {
            if (projectile == null)
            {
                return 1f;
            }

            State state;
            return States.TryGetValue(projectile.GetInstanceID(), out state) ? state.Scale : 1f;
        }

        /// <summary>
        /// Whether the round passes through what it just hit. Called from the postfix of
        /// <c>Projectile.ProjectileRaycast</c>; true means "treat this as nothing there", which is
        /// what stops the round being spent on the surface. <paramref name="distance"/> is the reach
        /// the game asked for - twice the frame's step - so half of it is how far the round was going
        /// to move this frame.
        /// </summary>
        internal static bool Pierces(Projectile projectile, Ray ray, float distance, RaycastHit hit)
        {
            if (!On || projectile == null || projectile.configuration == null)
            {
                return false;
            }

            Collider collider = hit.collider;
            if (collider == null || collider.gameObject == null)
            {
                return false;
            }

            // Bodies and their hitboxes are the game's business: it decides teams, armour and the
            // hit indicator, and this must not get between a round and a man. Vehicles too.
            if (Hitbox.IsHitboxLayer(collider.gameObject.layer))
            {
                return false;
            }

            // An AI firing from cover: for the first metre and a half of flight the game ignores the
            // geometry it is standing behind, and stutters the round past it. That is the right
            // answer already - leave it alone rather than charging the bot for its own cover.
            if (projectile.ignoresInitialGeometry && projectile.travelDistance < 1.5f)
            {
                return false;
            }

            float thickness;
            float cost;
            if (!Cost(projectile, collider, hit, ray.direction, out thickness, out cost))
            {
                return false;
            }

            State state = StateOf(projectile);
            if (state.Count >= MaxLayers || state.Scale <= MinimumScale || cost > state.Budget)
            {
                return false;
            }

            // The game looks two steps ahead but the round only moves one. A wall in the second
            // step is not reached this frame: let the round fly its step untouched and pay for the
            // wall next frame, when it actually gets there. Charging now would charge the same wall
            // again on the next frame - a round through one plasterboard wall arriving with a third
            // of its damage, which is a hit that does nothing.
            float step = distance * 0.5f;
            if (hit.distance > step)
            {
                return true;
            }

            // What the surface takes out of the round is in proportion to what it takes out of the
            // budget: a chain-link fence costs almost nothing and barely touches the round, a wall of
            // its full thickness costs the whole fraction. That is the difference between shooting
            // through a fence and shooting through a house.
            float share = state.Budget > 0.0001f ? Mathf.Clamp01(cost / state.Budget) : 1f;

            // Only something of substance counts as one of the round's walls. A fence panel is not a
            // wall - it is a fragment of one - and a round that has crossed ten of them has crossed
            // no walls at all.
            if (cost >= 0.01f)
            {
                state.Count++;
            }

            state.Budget -= cost;
            state.Scale *= 1f - (1f - Keep) * share;
            projectile.velocity *= 1f - (1f - SpeedKept) * share;

            // A hole in the near face, so a wall reads as shot at rather than untouched. Not for a
            // fence or a pane of glass: the round barely noticed those, and a chain-link panel
            // plastered in bullet holes is worse than no mark at all.
            if (cost >= 0.01f)
            {
                DecalManager.AddDecal(hit.point, hit.normal,
                                      projectile.configuration.impactDecalSize * 0.6f,
                                      DecalManager.DecalType.Impact);
            }

            // Put the round just past the far face, and let the game's own move finish there: Travel
            // adds the frame's step to the position after this returns, so the position is set back
            // by that step. Next frame the round carries on from the hole rather than from the end of
            // a step five metres further on, which is what would otherwise let it fly straight past
            // the man standing behind the wall.
            Vector3 exit = hit.point + ray.direction * (thickness + 0.02f);
            float advance = (exit - ray.origin).magnitude;
            if (advance > step)
            {
                advance = step;
                exit = ray.origin + ray.direction * step;
            }

            // A man can be standing flush against the far face of the surface, or inside a gap in it,
            // and the round is about to be put down on his far side. A ray that starts inside a
            // collider does not report it, so next frame the round would fly through him and he would
            // never be shot. Find the nearest body the game itself would have hit across the distance
            // being skipped, and stop the round just short of it so the game's own raycast resolves
            // the hit on the next frame. Only bodies the round would actually damage count: a
            // squadmate the game would pass through must not stall the round inside the wall.
            Vector3 skipped = exit - hit.point;
            float reach = skipped.magnitude;
            if (reach > 0.004f)
            {
                Vector3 across = skipped / reach;
                int bodies = Physics.RaycastNonAlloc(hit.point + across * 0.002f, across, Bodies, reach,
                                                     Hitbox.ALL_HITBOX_LAYER_MASK, QueryTriggerInteraction.Collide);
                float stop = reach;
                string held = null;
                for (int i = 0; i < bodies; i++)
                {
                    Collider body = Bodies[i].collider;
                    if (body == null) { continue; }

                    var hitbox = body.GetComponent<Hitbox>();
                    float surface = Bodies[i].distance + 0.002f;
                    if (!Hittable(projectile, hitbox, projectile.travelDistance + hit.distance + surface)) { continue; }
                    if (surface - 0.02f >= stop) { continue; }

                    stop = surface - 0.02f;
                    held = body.name;
                }

                if (held != null)
                {
                    // The floor is two millimetres past the entry face: a round put down exactly on
                    // it would hit the same wall again next frame. Two millimetres in is inside the
                    // wall, so its own collider is ignored and the body in front is resolved.
                    float placed = Mathf.Max(0.002f, stop);
                    exit = hit.point + across * placed;
                    advance = hit.distance + placed;
                    if (Mutators.Bool(Mutators.Feature.ShootThroughWalls, LogId, false))
                    {
                        MissionGunnerPlugin.Log.LogInfo("penetration: held short of " + held +
                            " standing in the " + collider.name + " it was crossing");
                    }
                }
            }

            projectile.transform.position = exit - ray.direction * step;
            projectile.travelDistance = Mathf.Max(0f, projectile.travelDistance - (step - advance));

            if (Mutators.Bool(Mutators.Feature.ShootThroughWalls, LogId, false))
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "penetration: " + collider.name + " crossed at " +
                    Mathf.RoundToInt(cost * 1000f) + " mm, round keeps " +
                    Mathf.RoundToInt(state.Scale * 100f) + "% of its damage");
            }

            return true;
        }

        /// <summary>
        /// Whether the game would treat this body as a hit for this round: the same self and team
        /// rules <c>Projectile.CanHitHitbox</c> applies. A body the round would pass through anyway
        /// must not be allowed to stop it short of the far face.
        /// </summary>
        private static bool Hittable(Projectile projectile, Hitbox hitbox, float travel)
        {
            if (hitbox == null || hitbox.parent == projectile.killCredit)
            {
                return false;
            }

            int ownerTeam = projectile.killCredit != null ? projectile.killCredit.team : -1;
            return (!projectile.firedByAI && travel > 2f) || hitbox.team != ownerTeam;
        }

        /// <summary>
        /// What this surface costs to cross - both its measured thickness and what that costs a round
        /// in metres of plain wall. False when the round cannot cross it at all.
        /// </summary>
        private static bool Cost(Projectile projectile, Collider collider, RaycastHit hit,
                                 Vector3 direction, out float thickness, out float cost)
        {
            thickness = 0f;
            cost = 0f;

            // Anything that moves or is a game object in its own right - a vehicle, a crate, a
            // piece of debris - is left to the game's own impact handling: it knocks the thing over,
            // it does not pass through it.
            if (hit.rigidbody != null)
            {
                return false;
            }

            // Ground absorbs. A rifle round into dirt is a puff of dust, not a hole in the floor.
            if (IsTerrain(collider))
            {
                return false;
            }

            bool piercable = collider.CompareTag("Piercable");

            // A destructible is a surface that is meant to be shot to pieces: a wooden pallet, a
            // crate, a fence panel the game can take down. Vanilla's answer - damage it, and spend
            // the round doing so - is the right one, and taking that hit away would make cover
            // indestructible. Once it is destroyed there is nothing left to stop the next round.
            if (!piercable && collider.GetComponent<Destructible>() != null)
            {
                return false;
            }

            int layer = collider.gameObject.layer;
            if (!piercable && layer != 0 && layer != 15)
            {
                return false;
            }

            // What the surface is made of, before its thickness is known: the name is enough, and a
            // single-sided fence panel has no measurable thickness at all.
            bool flimsy = piercable || IsFlimsy(collider);

            bool measured = Thickness(hit.point, direction, collider, out thickness);
            if (!measured)
            {
                // No far face within reach: either a surface far too thick to cross, or a mesh with
                // only one side. Guessing "thin" is how a round ends up flying through a warehouse,
                // so only something already known to be flimsy gets the benefit of the doubt.
                if (!flimsy)
                {
                    return false;
                }

                thickness = 0.04f;
            }

            // The game's own list of things a round goes through: fences, railings, glass, the panels
            // that are not meant to stop anything. It costs a round almost nothing however thick it
            // measures, because what stops a bullet in a fence is the wire, not the panel.
            if (piercable)
            {
                cost = 0.005f;
                return true;
            }

            // A rocket is not a penetrator. A fence is not a surface its fuze should care about, but
            // a wall is: it goes through the first and detonates on the second.
            if (projectile is ExplodingProjectile && !flimsy)
            {
                return false;
            }

            cost = thickness * (flimsy ? 0.35f : 1f);
            return true;
        }

        /// <summary>
        /// How thick the surface is where the round met it: the distance from the entry face to the
        /// far face of the same collider, found by casting back at it from beyond. False when there
        /// is no far face within reach, which is a surface too thick to cross - or a single-sided
        /// mesh, which is treated the same way because guessing "thin" is how a round ends up flying
        /// through a warehouse.
        /// </summary>
        private static bool Thickness(Vector3 point, Vector3 direction, Collider target, out float thickness)
        {
            thickness = 0f;

            // A concave mesh - a whole house baked into one collider - has more than one far face
            // along the ray, and a raycast reports only one hit per collider: the backwards probe
            // below would find the outer face of the far wall, measure the room in between as
            // "wall", and put the round down on the far side of the house, straight past the man
            // standing in the room. For those, look forward from inside instead, with back faces
            // enabled: the first face met from inside is the exit of this wall and no other.
            var mesh = target as MeshCollider;
            if (mesh != null && !mesh.convex)
            {
                bool backfaces = Physics.queriesHitBackfaces;
                Physics.queriesHitBackfaces = true;
                RaycastHit exit;
                bool found;
                try
                {
                    found = target.Raycast(new Ray(point + direction * 0.002f, direction), out exit, ProbeMetres);
                }
                finally
                {
                    Physics.queriesHitBackfaces = backfaces;
                }

                if (!found)
                {
                    return false;
                }

                thickness = exit.distance + 0.002f;
                return thickness > 0.003f;
            }

            Vector3 from = point + direction * ProbeMetres;
            int count = Physics.RaycastNonAlloc(from, -direction, Hits, ProbeMetres, LevelMask);

            // Backwards, the first thing hit is the far face. There may be other geometry between
            // here and there - a second wall, a doorframe - so the far face is the nearest hit that
            // belongs to the collider the round actually met.
            float nearest = float.MaxValue;
            for (int i = 0; i < count; i++)
            {
                if (Hits[i].collider == target && Hits[i].distance < nearest)
                {
                    nearest = Hits[i].distance;
                }
            }

            if (nearest == float.MaxValue)
            {
                return false;
            }

            thickness = Vector3.Distance(point, from + -direction * nearest);
            return thickness > 0.003f;
        }

        /// <summary>
        /// Whether the surface is the kind of thing a round crosses easily: a fence, wire, glass, a
        /// plank, a door, sheet metal. Read off the collider's name and its mesh's, which costs a
        /// string compare and no allocation.
        /// </summary>
        private static bool IsFlimsy(Collider collider)
        {
            if (Contains(collider.gameObject.name, "fence") ||
                Contains(collider.gameObject.name, "wire") ||
                Contains(collider.gameObject.name, "glass") ||
                Contains(collider.gameObject.name, "window") ||
                Contains(collider.gameObject.name, "plank") ||
                Contains(collider.gameObject.name, "board") ||
                Contains(collider.gameObject.name, "wood") ||
                Contains(collider.gameObject.name, "door") ||
                Contains(collider.gameObject.name, "sheet") ||
                Contains(collider.gameObject.name, "grill"))
            {
                return true;
            }

            var mesh = collider as MeshCollider;
            if (mesh != null && mesh.sharedMesh != null)
            {
                string name = mesh.sharedMesh.name;
                return Contains(name, "fence") || Contains(name, "wire") || Contains(name, "glass") ||
                       Contains(name, "plank") || Contains(name, "board") || Contains(name, "sheet");
            }

            return false;
        }

        private static bool IsTerrain(Collider collider)
        {
            // Type name rather than a cast: the terrain physics module is not referenced by the
            // plugin, and this runs on every hit.
            return collider.GetType().Name == "TerrainCollider";
        }

        /// <summary>Case-insensitive substring, without the allocation <c>ToLowerInvariant</c> makes.</summary>
        private static bool Contains(string haystack, string needle)
        {
            if (string.IsNullOrEmpty(haystack) || haystack.Length < needle.Length)
            {
                return false;
            }

            for (int i = 0; i + needle.Length <= haystack.Length; i++)
            {
                int j = 0;
                while (j < needle.Length && Lower(haystack[i + j]) == needle[j])
                {
                    j++;
                }

                if (j == needle.Length)
                {
                    return true;
                }
            }

            return false;
        }

        private static char Lower(char c)
        {
            return c >= 'A' && c <= 'Z' ? (char)(c + 32) : c;
        }

        private static State StateOf(Projectile projectile)
        {
            int id = projectile.GetInstanceID();

            State state;
            if (States.TryGetValue(id, out state))
            {
                return state;
            }

            if (States.Count >= StateCap)
            {
                States.Clear();
            }

            state = new State { Budget = BudgetOf(projectile) };
            States[id] = state;
            return state;
        }

        /// <summary>
        /// The round's budget in metres of plain wall: from its own damage, and reduced by how much
        /// of that damage it has already lost in flight, because a round that has crossed three
        /// hundred metres of air is not the round that left the muzzle. Evaluated the first time the
        /// round meets something, which is the only time it matters, rather than stored for every
        /// projectile in the air.
        /// </summary>
        private static float BudgetOf(Projectile projectile)
        {
            Projectile.Configuration configuration = projectile.configuration;
            float damage = configuration != null ? configuration.damage : 0f;

            float dropoff = 1f;
            if (configuration != null && configuration.damageDropOff != null && configuration.dropoffEnd > 0.01f)
            {
                try
                {
                    dropoff = Mathf.Clamp01(configuration.damageDropOff.Evaluate(projectile.travelDistance / configuration.dropoffEnd));
                }
                catch (System.Exception)
                {
                    dropoff = 1f;
                }
            }

            float metres = RifleBudget * (damage / RifleDamage) * dropoff * Power;
            return Mathf.Clamp(metres, 0.03f, 0.9f);
        }
    }
}
