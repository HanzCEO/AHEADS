using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace MissionGunner
{
    internal static class Injuries
    {
        internal const string HandId = "dominantHand";
        internal const string BotHandsId = "botHands";
        internal const string MedicalId = "medicalTreatment";
        internal const string RescueId = "aiRescue";
        internal const string VarietyId = "damageVariation";
        internal const string DownChanceId = "knockdownChance";
        internal const string ShellShockId = "shellShock";

        /// <summary>Chance that one damaging hit puts an actor on the ground with health to spare.</summary>
        internal const float DefaultDownChance = 0.08f;
        private const Mutators.Feature Feature = Mutators.Feature.Injuries;
        private const int Cover = 32769 | (1 << 12);
        private const float AidReach = 2.6f;
        private const float ClotFraction = 0.7f;
        private const float DragDelay = 0.4f;
        private const float BleedoutSeconds = 55f;
        private const float RescueCall = 7f;
        private const float RescueLost = 12f;
        private const float RescueReach = 1.9f;
        private const float RefugeRadius = 1.2f;
        private const float DragSeconds = 4f;

        private enum Region { Core, Head, LeftArm, RightArm, LeftLeg, RightLeg }

        private static readonly HumanBodyBones[,] Limbs =
        {
            { HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm, HumanBodyBones.LeftHand },
            { HumanBodyBones.RightUpperArm, HumanBodyBones.RightLowerArm, HumanBodyBones.RightHand },
            { HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg, HumanBodyBones.LeftFoot },
            { HumanBodyBones.RightUpperLeg, HumanBodyBones.RightLowerLeg, HumanBodyBones.RightFoot }
        };

        private sealed class Wounds
        {
            internal bool LeftHanded;
            internal int Lost;
            internal float Bleeding;
            internal float DownUntil;
            internal float StunnedUntil;
            internal Actor Attacker;
            internal Weapon Source;
            internal AiActorController Rescuer;
            internal Vector3 Refuge;
            internal float RescueEnds;
            internal float DragEnds;
            internal readonly Dictionary<Transform, Vector3> BoneScales = new Dictionary<Transform, Vector3>();
        }

        private struct Hit
        {
            internal bool Valid;
            internal bool Limb;
            internal bool Grazed;
            internal bool Knockdown;
            internal Region Region;
            internal float InjuryDamage;
            internal float BeforeHealth;
            internal bool Shock;
        }

        private static readonly Dictionary<Actor, Wounds> Records = new Dictionary<Actor, Wounds>();
        private static readonly Dictionary<AiActorController, Actor> Rescues = new Dictionary<AiActorController, Actor>();
        private static readonly List<Actor> Patients = new List<Actor>();
        private static Actor _held;
        private static float _holdStarted;
        private static float _nextCare;
        private static float _careAt;
        private static GUIStyle _label;

        internal static bool On { get { return Mutators.Active(Feature); } }
        private static bool ShellShock
        {
            get { return Suppression.On && Mutators.Bool(Mutators.Feature.Suppression, ShellShockId, false); }
        }
        private static bool RequireMedical { get { return Mutators.Bool(Feature, MedicalId, true); } }

        private static Wounds Record(Actor actor)
        {
            Wounds wounds;
            if (Records.TryGetValue(actor, out wounds)) { return wounds; }
            int hand = Mutators.Dropdown(Feature, HandId, 0);
            wounds = new Wounds
            {
                LeftHanded = actor.aiControlled ? Mutators.Bool(Feature, BotHandsId, true) && Random.value < 0.15f :
                    hand == 1 || (hand == 2 && Random.value < 0.5f)
            };
            Records.Add(actor, wounds);
            return wounds;
        }

        internal static bool LeftHanded(Actor actor)
        {
            return On && actor != null && !actor.dead && Record(actor).LeftHanded;
        }

        internal static bool IsDowned(Actor actor)
        {
            Wounds wounds;
            return actor != null && !actor.dead && Records.TryGetValue(actor, out wounds) &&
                ((On && wounds.DownUntil > 0f) || (ShellShock && wounds.StunnedUntil > Time.time));
        }

        internal static float RecoilScale(Actor actor)
        {
            Wounds wounds;
            if (!On || actor == null || !Records.TryGetValue(actor, out wounds)) { return 1f; }
            int offHand = wounds.LeftHanded ? 2 : 1;
            return (wounds.Lost & offHand) != 0 ? 1.8f : 1f;
        }

        internal static float MoveScale(Actor actor)
        {
            Wounds wounds;
            if (!On || actor == null || !Records.TryGetValue(actor, out wounds)) { return 1f; }
            int legs = wounds.Lost & 12;
            return legs == 12 ? 0.25f : legs != 0 ? 0.55f : 1f;
        }

        internal static bool HasWound(Actor actor)
        {
            Wounds wounds;
            return On && actor != null && Records.TryGetValue(actor, out wounds) &&
                (wounds.DownUntil > 0f || wounds.Bleeding > 0f);
        }

        internal static bool Treat(Actor actor)
        {
            if (!HasWound(actor) || actor.dead) { return false; }
            var wounds = Records[actor];
            wounds.Bleeding = 0f;
            wounds.DownUntil = 0f;
            wounds.StunnedUntil = 0f;
            StopRescue(wounds);
            actor.SetHealth(Mathf.Max(actor.health, actor.maxHealth * 0.3f));
            Lltb.CasualtyTreated(actor);
            return true;
        }

        internal static void Forget(Actor actor)
        {
            Wounds wounds;
            if (!Records.TryGetValue(actor, out wounds)) { return; }
            RestoreLimbs(wounds);
            StopRescue(wounds);
            Records.Remove(actor);
        }

        internal static void Reset()
        {
            foreach (var wounds in Records.Values) { RestoreLimbs(wounds); }
            Records.Clear();
            Rescues.Clear();
            Patients.Clear();
            _held = null;
            _nextCare = 0f;
            _careAt = 0f;
        }

        private static void RestoreLimbs(Wounds wounds)
        {
            foreach (var bone in wounds.BoneScales)
            {
                if (bone.Key != null) { bone.Key.localScale = bone.Value; }
            }
            wounds.BoneScales.Clear();
        }

        private static Transform Bone(Actor actor, HumanBodyBones part, bool ragdoll)
        {
            if (actor.ragdoll == null) { return null; }
            try
            {
                return ragdoll ? actor.ragdoll.HumanBoneTransformRagdoll(part) :
                    actor.ragdoll.HumanBoneTransformAnimated(part);
            }
            catch (KeyNotFoundException) { return null; }
        }

        private static float DistanceTo(Vector3 point, Transform start, Transform end)
        {
            if (start == null) { return float.PositiveInfinity; }
            Vector3 offset = point - start.position;
            Vector3 segment = end != null ? end.position - start.position : Vector3.zero;
            float length = segment.sqrMagnitude;
            if (length > 0.001f) { offset -= segment * Mathf.Clamp01(Vector3.Dot(offset, segment) / length); }
            return offset.sqrMagnitude;
        }

        private static Region HitRegion(Actor actor, Vector3 point, out bool edge)
        {
            edge = false;
            if (actor.ragdoll == null) { return Region.Core; }
            bool ragdoll = actor.ragdoll.IsRagdoll();
            var head = Bone(actor, HumanBodyBones.Head, ragdoll);
            var spine = Bone(actor, HumanBodyBones.Spine, ragdoll);
            var hips = Bone(actor, HumanBodyBones.Hips, ragdoll);
            var chest = Bone(actor, HumanBodyBones.Chest, ragdoll) ?? spine;
            float nearest = Mathf.Min(DistanceTo(point, hips, chest), DistanceTo(point, chest, head)) * 0.75f;
            Region region = Region.Core;
            float headDistance = DistanceTo(point, head, null);
            if (headDistance < 0.035f && headDistance < DistanceTo(point, chest, null)) { return Region.Head; }

            for (int i = 0; i < Limbs.GetLength(0); i++)
            {
                var middle = Bone(actor, Limbs[i, 1], ragdoll);
                float distance = Mathf.Min(DistanceTo(point, Bone(actor, Limbs[i, 0], ragdoll), middle),
                    DistanceTo(point, middle, Bone(actor, Limbs[i, 2], ragdoll)));
                if (distance >= nearest) { continue; }
                nearest = distance;
                region = Region.LeftArm + i;
            }
            edge = region >= Region.LeftArm && nearest > 0.0196f;
            return region;
        }

        private static void LoseLimb(Actor actor, Wounds wounds, Region region)
        {
            int limb = region - Region.LeftArm;
            int bit = 1 << limb;
            if ((wounds.Lost & bit) != 0) { return; }
            wounds.Lost |= bit;
            // Collapse the lower limb on both poses. Keep its rig and native ragdoll joint intact.
            for (int pose = 0; pose < 2; pose++)
            {
                var bone = Bone(actor, Limbs[limb, 1], pose != 0);
                if (bone == null || wounds.BoneScales.ContainsKey(bone)) { continue; }
                wounds.BoneScales.Add(bone, bone.localScale);
                bone.localScale *= 0.08f;
            }
        }

        private static void Down(Actor actor, Wounds wounds, float until, bool shock)
        {
            if (shock) { wounds.StunnedUntil = Mathf.Max(wounds.StunnedUntil, until); }
            else { wounds.DownUntil = until; }
            if (!actor.fallenOver) { actor.FallOver(); }
            // A man who is merely shell shocked is not calling for a medic: he cannot put a
            // sentence together. A casualty can.
            if (!shock) { Lltb.CasualtyDown(actor); }
        }

        internal static void Tick()
        {
            if (!On && !ShellShock)
            {
                if (Records.Count != 0) { Reset(); }
                return;
            }
            if (GameManager.instance == null || GameManager.IsPaused() || GameManager.gameplayIsFrozen) { return; }

            if (On) { TickAidInput(); }
            float now = Time.time;
            if (now < _nextCare) { return; }
            float elapsed = _careAt > 0f ? Mathf.Clamp(now - _careAt, 0f, 0.5f) : 0.2f;
            _careAt = now;
            _nextCare = now + 0.2f;
            Patients.Clear();
            Patients.AddRange(Records.Keys);
            foreach (var actor in Patients)
            {
                if (actor == null || actor.isDeactivated) { Forget(actor); continue; }
                var wounds = Records[actor];
                if (actor.dead) { StopRescue(wounds); continue; }
                if (!On) { continue; }

                if (wounds.Bleeding > 0f)
                {
                    if (!RequireMedical && actor.health >= actor.maxHealth * ClotFraction) { wounds.Bleeding = 0f; }
                    else if (!actor.isInvulnerable)
                    {
                        float loss = wounds.Bleeding * elapsed;
                        // A casualty on the ground has until DownUntil to be reached. Bleeding takes
                        // them down to one point and holds them there, because the timer, not the
                        // loss of blood, is what ends a downed actor. Without this a rifle burst
                        // left a few points of health and the 55 second window never happened.
                        if (wounds.DownUntil > 0f)
                        {
                            float next = actor.health - loss;
                            if (next > 1f) { actor.SetHealth(next); }
                            else { actor.SetHealth(Mathf.Min(actor.health, 1f)); }
                        }
                        else if (actor.health > loss) { actor.SetHealth(actor.health - loss); }
                        else { BleedOut(actor, wounds); }
                    }
                }
                if (actor.dead || wounds.DownUntil <= 0f) { continue; }
                if (now >= wounds.DownUntil && !actor.isInvulnerable) { BleedOut(actor, wounds); }
                else if (Mutators.Bool(Feature, RescueId, true)) { FindRescuer(actor, wounds, now); }
            }
        }

        private static void BleedOut(Actor actor, Wounds wounds)
        {
            var damage = new DamageInfo(DamageInfo.DamageSourceType.Unknown, wounds.Attacker, wounds.Source)
            {
                healthDamage = Mathf.Max(1f, actor.health + 1f),
                isPiercing = true,
                point = actor.CenterPosition()
            };
            // Let the native death path run with the original attacker's credit.
            actor.Kill(damage);
            wounds.DownUntil = 0f;
            wounds.Bleeding = 0f;
            StopRescue(wounds);
        }

        private static void TickAidInput()
        {
            var player = LocalPlayer.actor;
            if (player == null || player.dead || player.fallenOver || player.IsSeated() || player.IsOnLadder() ||
                !Application.isFocused || !HudLayers.GameplayInputAvailable)
            {
                _held = null;
                return;
            }
            if (AheadsInput.Pressed(AheadsInput.Action.Aid)) { _held = AimedCasualty(player); _holdStarted = Time.time; }
            if (_held == null || (!CanDrag(_held) && !HasWound(_held)) ||
                Vector3.Distance(player.Position(), _held.Position()) > AidReach + 0.7f)
            {
                _held = null;
                return;
            }
            bool dragging = Time.time - _holdStarted >= DragDelay;
            if (!AheadsInput.Held(AheadsInput.Action.Aid))
            {
                if (!dragging && _held.team == player.team && HasWound(_held) &&
                    (!RequireMedical || Inventory.SpendDressing() || SpendMedipack(player)))
                {
                    Treat(_held);
                }
                _held = null;
            }
            else if (dragging)
            {
                Pull(_held, player.Position() - player.transform.forward.ToGround() * 1.05f);
            }
        }

        private static Actor AimedCasualty(Actor player)
        {
            var camera = PlayerView.Current();
            if (camera == null || ActorManager.instance == null || ActorManager.instance.actors == null) { return null; }
            Vector3 origin = camera.transform.position;
            Vector3 forward = camera.transform.forward;
            Actor target = null;
            float best = 0.78f;
            foreach (var actor in ActorManager.instance.actors)
            {
                if (actor == player || (!CanDrag(actor) && (actor == null || actor.team != player.team || !HasWound(actor))) ||
                    (actor.Position() - player.Position()).sqrMagnitude > AidReach * AidReach) { continue; }
                Vector3 point = actor.CenterPosition();
                float aim = Vector3.Dot((point - origin).normalized, forward);
                if (aim <= best || !Reachable(origin, actor)) { continue; }
                target = actor;
                best = aim;
            }
            return target;
        }

        private static bool CanDrag(Actor actor)
        {
            return actor != null && !actor.isDeactivated && !actor.IsSeated() && actor.ragdoll != null &&
                (actor.dead || actor.fallenOver) && actor.ragdoll.IsRagdoll();
        }

        private static void Pull(Actor actor, Vector3 destination)
        {
            if (!CanDrag(actor)) { return; }
            var body = actor.ragdoll.MainRigidbody();
            if (body == null || body.isKinematic) { return; }
            Vector3 direction = (destination - body.position).ToGround();
            if (direction.sqrMagnitude < 0.2f) { return; }
            // Lifted off the ground the body is lying on: a ragdoll settles into the terrain, and a
            // linecast from inside it is blocked at zero distance.
            Vector3 from = body.position + Vector3.up * 0.15f;
            if (Physics.Linecast(from, from + Vector3.ClampMagnitude(direction, 0.8f),
                    Cover, QueryTriggerInteraction.Ignore)) { return; }
            Vector3 velocity = Vector3.ClampMagnitude(direction * 3f, 3.5f);
            body.velocity = new Vector3(velocity.x, body.velocity.y, velocity.z);
        }

        private static Weapon MedicalWeapon(Actor actor)
        {
            if (actor.weapons == null) { return null; }
            foreach (var weapon in actor.weapons)
            {
                if (weapon != null && weapon.weaponEntry != null &&
                    weapon.weaponEntry.type == WeaponManager.WeaponEntry.LoadoutType.ResupplyHealth &&
                    (weapon.HasLoadedAmmo() || weapon.HasSpareAmmo())) { return weapon; }
            }
            return null;
        }

        private static bool SpendMedipack(Actor actor)
        {
            var weapon = MedicalWeapon(actor);
            if (weapon == null) { return false; }
            if (!weapon.HasLoadedAmmo()) { weapon.InstantlyReload(); }
            if (!weapon.HasLoadedAmmo()) { return false; }
            if (weapon.ammo > 0) { weapon.ammo--; }
            weapon.OnAmmoChanged();
            Inventory.OnWeaponUsed(weapon);
            return true;
        }

        /// <summary>
        /// Whether one actor can see a casualty lying on the ground. A body settles a few
        /// centimetres into the terrain, so a plain linecast to its spine clips the ground on the
        /// last centimetres and reports the casualty as unreachable - which is why nobody came.
        /// Probe the chest instead, and read a hit in the final quarter metre as the ground the
        /// body is lying on rather than as an obstacle between the two.
        /// </summary>
        private static bool Reachable(Vector3 from, Actor body)
        {
            Vector3 point = body.CenterPosition() + Vector3.up * 0.35f;
            RaycastHit hit;
            if (!Physics.Linecast(from, point, out hit, Cover, QueryTriggerInteraction.Ignore)) { return true; }
            return (point - from).magnitude - hit.distance < 0.3f;
        }

        /// <summary>
        /// Whether a bot has anything to treat a casualty with. Without this check a bot with no
        /// medipack walked all the way over, found nothing in its hands and gave up.
        /// </summary>
        private static bool CanAid(Actor actor)
        {
            return !RequireMedical || MedicalWeapon(actor) != null || BotKit.HasDressing(actor);
        }

        /// <summary>
        /// Spends what a bot carries to treat a casualty: a medipack charge first, then one of the
        /// dressings from its own kit. With supplies not required it treats with what it has.
        /// </summary>
        private static bool SpendAid(Actor actor)
        {
            if (SpendMedipack(actor)) { return true; }
            if (BotKit.TakeDressing(actor)) { return true; }
            return !RequireMedical;
        }

        /// <summary>
        /// Whether the bot already on its way is still worth waiting for. A rescuer that was shot,
        /// knocked down or pulled out of the area hands the casualty back at once so another bot
        /// can take over, instead of the casualty waiting out a window nobody is coming for.
        /// </summary>
        private static bool StillComing(Wounds wounds, Actor patient, float now)
        {
            var bot = wounds.Rescuer;
            if (bot == null || bot.actor == null || bot.actor.dead || bot.actor.fallenOver ||
                IsDowned(bot.actor) || BotDirector.Committed(bot)) { return false; }
            float range = (bot.actor.Position() - patient.Position()).sqrMagnitude;
            if (now < wounds.RescueEnds) { return range <= RescueLost * RescueLost; }
            // Past the window the bot keeps the job only while it is actually working on the
            // casualty: walking to it and dragging it take longer than the assignment itself.
            return range <= RescueReach * RescueReach && wounds.DragEnds > 0f && now < wounds.DragEnds + 2f;
        }

        private static void FindRescuer(Actor patient, Wounds wounds, float now)
        {
            if (wounds.Rescuer != null && StillComing(wounds, patient, now)) { return; }

            // Only an assignment that ran out of its own window waits before the next attempt. A
            // rescuer that was lost hands the job straight on.
            bool expired = wounds.RescueEnds > 0f && now >= wounds.RescueEnds;
            StopRescue(wounds);
            if (!CanDrag(patient) || patient.immersedInWater) { return; }
            if (expired && now - wounds.RescueEnds < 3f) { return; }

            Vector3 at = patient.Position();
            AiActorController best = null;
            float nearest = RescueCall * RescueCall;
            foreach (var actor in ActorManager.AliveActorsInRange(at, RescueCall))
            {
                var bot = actor.controller as AiActorController;
                if (bot == null || actor.team != patient.team || actor.fallenOver || actor.IsSeated() ||
                    actor.IsOnLadder() || actor.immersedInWater || Rescues.ContainsKey(bot) ||
                    BotDirector.Committed(bot) || !CanAid(actor)) { continue; }
                float range = (actor.Position() - at).sqrMagnitude;
                if (range >= nearest || !Reachable(actor.CenterPosition(), patient)) { continue; }
                nearest = range;
                best = bot;
            }
            if (best == null) { return; }

            Vector3 away = wounds.Attacker != null && !wounds.Attacker.dead ?
                (at - wounds.Attacker.Position()).ToGround().normalized : -patient.transform.forward.ToGround().normalized;
            if (away.sqrMagnitude < 0.1f) { away = -best.actor.transform.forward.ToGround().normalized; }
            wounds.Refuge = at;
            bool route = false;
            for (int i = 0; i < 3; i++)
            {
                Vector3 direction = Quaternion.Euler(0f, i == 1 ? -55f : i == 2 ? 55f : 0f, 0f) * away;
                Vector3 point = at + direction * 4.5f;
                RaycastHit ground;
                if (!Physics.Raycast(point + Vector3.up * 1.2f, Vector3.down, out ground, 2.8f, Cover) ||
                    Physics.Linecast(at + Vector3.up * 0.5f, ground.point + Vector3.up * 0.5f,
                        Cover, QueryTriggerInteraction.Ignore)) { continue; }
                if (!route) { wounds.Refuge = ground.point; route = true; }
                if (wounds.Attacker == null ||
                    Physics.Linecast(wounds.Attacker.CenterPosition(), ground.point + Vector3.up * 0.45f,
                        Cover, QueryTriggerInteraction.Ignore))
                {
                    wounds.Refuge = ground.point;
                    break;
                }
            }
            wounds.Rescuer = best;
            wounds.RescueEnds = now + 9f;
            Rescues[best] = patient;
            Lltb.MedicAssigned(patient, best.actor);
        }

        private static void StopRescue(Wounds wounds)
        {
            if (!ReferenceEquals(wounds.Rescuer, null)) { Rescues.Remove(wounds.Rescuer); }
            wounds.Rescuer = null;
            wounds.DragEnds = 0f;
        }

        internal static bool RescueVelocity(AiActorController bot, Vector3 original, out Vector3 velocity)
        {
            velocity = original;
            Actor patient;
            Wounds wounds;
            if (!On || !Mutators.Bool(Feature, RescueId, true) || bot == null || bot.actor == null ||
                !Rescues.TryGetValue(bot, out patient) || !Records.TryGetValue(patient, out wounds)) { return false; }
            if (bot.actor.dead || IsDowned(bot.actor) || !CanDrag(patient) || patient.dead || !HasWound(patient))
            {
                StopRescue(wounds);
                return false;
            }

            float now = Time.time;
            Vector3 at = bot.actor.Position();
            Vector3 delta = (patient.Position() - at).ToGround();
            if (delta.sqrMagnitude > RescueReach * RescueReach)
            {
                velocity = Vector3.ClampMagnitude(delta * 2f, 2f);
                velocity.y = original.y;
                return true;
            }

            // In reach of the casualty. Drag it toward cover first, but only for a few seconds:
            // the aid itself is what matters, and a body caught on geometry must not keep the
            // rescuer walking away from it.
            if (wounds.DragEnds <= 0f) { wounds.DragEnds = now + DragSeconds; }
            Vector3 refuge = (wounds.Refuge - at).ToGround();
            bool home = (patient.Position() - wounds.Refuge).ToGround().sqrMagnitude < RefugeRadius * RefugeRadius;
            if (!home && now < wounds.DragEnds)
            {
                Pull(patient, at - refuge.normalized * 1.15f);
                if (refuge.sqrMagnitude > RefugeRadius * RefugeRadius)
                {
                    velocity = Vector3.ClampMagnitude(refuge * 2f, 2f);
                    velocity.y = original.y;
                    return true;
                }
            }

            if (SpendAid(bot.actor)) { Treat(patient); }
            else { StopRescue(wounds); }
            return false;
        }

        internal static bool MovingToRescue(AiActorController bot)
        {
            return bot != null && On && Rescues.ContainsKey(bot) && bot.actor != null &&
                !bot.actor.dead && bot.actor.Velocity().ToGround().sqrMagnitude > 0.1f;
        }

        internal static void Draw()
        {
            if (Event.current.type != EventType.Repaint) { return; }
            var player = LocalPlayer.actor;
            Wounds wounds;
            if (player == null || player.dead || !Records.TryGetValue(player, out wounds)) { return; }
            string message;
            if (IsDowned(player)) { message = wounds.DownUntil > 0f ? "DOWNED  ·  WAITING FOR AID" : "SHELL SHOCK"; }
            else if (On && wounds.Bleeding > 0f) { message = "BLEEDING"; }
            else { return; }
            if (_label == null || !HudStyle.IsCurrent(_label))
            {
                _label = HudStyle.Label(16f, TextAnchor.MiddleCenter);
                _label.normal.textColor = new Color(1f, 0.70f, 0.65f);
            }
            GUI.Label(new Rect(Screen.width * 0.5f - 180f, Screen.height * 0.65f, 360f, 34f), message, _label);
        }

        private static bool Projectile(DamageInfo info)
        {
            return info.type == DamageInfo.DamageSourceType.Projectile;
        }

        [HarmonyPatch(typeof(Actor), "Damage")]
        private static class InjuryDamagePatch
        {
            private static void Prefix(Actor __instance, ref DamageInfo info, out Hit __state)
            {
                __state = new Hit();
                if (__instance.dead || __instance.isInvulnerable || info.isScripted ||
                    __instance.IsSeated() && __instance.seat.enclosed && !info.isPiercing) { return; }
                __state.BeforeHealth = __instance.health;
                __state.Shock = ShellShock && info.isSplashDamage &&
                    (info.type == DamageInfo.DamageSourceType.Explosion || info.type == DamageInfo.DamageSourceType.StickyExplosive)
                    && info.balanceDamage > 36f;
                if (__state.Shock)
                {
                    info.balanceDamage = Mathf.Max(0f, info.balanceDamage) * 1.2f;
                }
                if (!On || !Projectile(info) || info.healthDamage <= 0f) { return; }

                __state.Valid = true;
                bool edge;
                __state.Region = HitRegion(__instance, info.point, out edge);
                __state.Limb = __state.Region >= Region.LeftArm;
                float spread = Mutators.Range(Feature, VarietyId, 0.12f);
                float damage = info.healthDamage * (spread > 0f ? Random.Range(1f - spread, 1f + spread) : 1f);
                __state.InjuryDamage = damage;
                __state.Grazed = __state.Limb && (edge || damage < 24f) && !info.isCriticalHit;
                if (__state.Limb)
                {
                    damage *= __state.Grazed ? 0.32f : 0.75f;
                }
                // Any solid hit can put an actor down while they still have health left. This is
                // what makes a casualty something to reach rather than a death that already
                // happened. A graze is a scratch and never knocks anyone over.
                __state.Knockdown = !__state.Grazed &&
                    Random.value < Mutators.Range(Feature, DownChanceId, DefaultDownChance);
                // A casualty already on the ground is not held back: a second hit finishes them,
                // which is what makes a downed man a decision rather than a sponge. Only the first
                // hit is capped, so it leaves them alive with a window to be reached. Without the
                // downed check a limb hit on a casualty with a few points left was clamped to zero
                // and every following limb hit did nothing at all.
                if (!IsDowned(__instance) &&
                    (__state.Limb || (__state.Region == Region.Core && !info.isCriticalHit &&
                     __instance.health > 1f)))
                {
                    damage = Mathf.Min(damage, Mathf.Max(0f, __instance.health - 1f));
                }
                info.healthDamage = damage;
            }

            private static void Postfix(Actor __instance, DamageInfo info, Hit __state, bool __result)
            {
                if (!__result || __instance.dead || (!__state.Valid && !__state.Shock)) { return; }
                var wounds = Record(__instance);
                if (__state.Shock && info.balanceDamage >= 105f)
                {
                    Down(__instance, wounds, Time.time + Mathf.Clamp(info.balanceDamage / 55f, 1.5f, 7f), true);
                }
                if (!__state.Valid || __state.BeforeHealth - __instance.health <= 0.01f && __instance.health > 1.01f)
                {
                    return;
                }
                wounds.Attacker = info.sourceActor;
                wounds.Source = info.sourceWeapon;
                if (__state.Limb && !__state.Grazed && __state.InjuryDamage >= 58f)
                {
                    LoseLimb(__instance, wounds, __state.Region);
                }
                float rate = __state.Grazed ? 0.14f : Mathf.Clamp(__state.InjuryDamage * 0.053f, 0.25f, 4.5f);
                if (__instance.health <= 1.01f) { rate = Mathf.Min(rate, 0.25f); }
                wounds.Bleeding = Mathf.Min(7f, Mathf.Max(wounds.Bleeding, rate) + rate * 0.15f);
                if (wounds.DownUntil > 0f) { return; }

                if (__instance.health <= 1.01f)
                {
                    // Give allies time to reach a new casualty. Further wounds shorten that window.
                    __instance.SetHealth(Mathf.Max(__instance.health, __instance.maxHealth * 0.08f));
                    Down(__instance, wounds, Time.time + BleedoutSeconds, false);
                }
                else if (__state.Knockdown)
                {
                    // Down on a solid hit, health untouched. The casualty lies there until treated
                    // or until the window runs out.
                    Down(__instance, wounds, Time.time + BleedoutSeconds, false);
                }
            }
        }

        [HarmonyPatch(typeof(Actor), "GetUp")]
        private static class GetUpPatch
        {
            private static bool Prefix(Actor __instance) { return !IsDowned(__instance); }
        }

        [HarmonyPatch(typeof(Actor), "ApplyRecoil")]
        private static class InjuryRecoilPatch
        {
            private static void Prefix(Actor __instance, ref Vector3 impulse) { impulse *= RecoilScale(__instance); }
        }

        [HarmonyPatch(typeof(FpsActorController), "Update")]
        private static class PlayerLimpPatch
        {
            private static void Prefix(FpsActorController __instance, out float __state)
            {
                var actor = __instance.actor;
                __state = MoveScale(actor);
                if (__state < 1f) { actor.speedMultiplier *= __state; }
            }

            private static void Finalizer(FpsActorController __instance, float __state)
            {
                if (__state > 0f && __state < 1f && __instance.actor != null)
                {
                    __instance.actor.speedMultiplier /= __state;
                }
            }
        }

        [HarmonyPatch(typeof(Actor), "SpawnWeapon")]
        private static class MedicalChargePatch
        {
            private static void Postfix(Weapon __result)
            {
                if (!On || __result == null || __result.weaponEntry == null || __result.configuration == null ||
                    __result.weaponEntry.type != WeaponManager.WeaponEntry.LoadoutType.ResupplyHealth ||
                    __result.configuration.ammo <= 0 || __result.HasInfiniteSpareAmmo()) { return; }
                int loaded = Mathf.Min(4, __result.configuration.ammo);
                Ammunition.Restore(__result, new Ammunition.Snapshot { Loaded = loaded, Spare = 4 - loaded });
            }
        }

        [HarmonyPatch(typeof(Projectile), "StartTravelling")]
        private static class MedicalLifetimePatch
        {
            private static void Postfix(Projectile __instance, ref float ___expireTime)
            {
                if (On && __instance is Medipack) { ___expireTime = Mathf.Min(___expireTime, Time.time + 15f); }
            }
        }

        [HarmonyPatch(typeof(Medipack), "Resupply")]
        private static class MedicalTreatmentPatch
        {
            private static void Postfix(Medipack __instance)
            {
                if (!On) { return; }
                foreach (var actor in ActorManager.AliveActorsInRange(__instance.transform.position, 6f))
                {
                    if (__instance.killCredit == null || actor.team == __instance.killCredit.team) { Treat(actor); }
                }
            }
        }
    }
}
