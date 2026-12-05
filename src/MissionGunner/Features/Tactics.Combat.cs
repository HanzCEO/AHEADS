using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// The fighting half of squad tactics: how a bot picks cover, where a support weapon goes,
    /// and what a squad does about an enemy it knows is there but nobody is shooting at.
    ///
    ///   * Better cover. Vanilla picks the closest vacant cover point in one grid cell; distance
    ///     is the only measure, so a bot under fire runs three metres to a fence post while a
    ///     waist-high wall with a firing view sits ten metres further on. The mod's selector
    ///     scores every point within reach: it must cover against the *current* threat direction,
    ///     then coverage wins, then distance, and a point the firer can also see the enemy from
    ///     beats one that only hides. A bot already in cover re-evaluates when the threat moves:
    ///     vanilla never re-checks, which is how a squad ends up hiding from an enemy that
    ///     walked round its flank.
    ///   * Support positions. The automatic rifleman is the squad's base of fire, and vanilla
    ///     treats him like any other rifleman: he takes the same closest-point cover, which is
    ///     usually a hiding spot with no view, and the squad's heaviest weapon stops firing. The
    ///     support now seeks a firing position instead: cover that protects against the contact
    ///     AND can see it, so the gun fights from behind something rather than from inside it.
    ///   * Suppressive fire. A squad that knows where the enemy is - a located contact - and has
    ///     nobody shooting (nobody has spotted it, or it has ducked back behind cover) keeps the
    ///     ground around that position dangerous: one member fires real rounds at the contact's
    ///     known position in short bursts. Real ammunition, real trajectories, real noise - the
    ///     beaten zone the feature-11 half of this mod already models, made on purpose.
    ///
    /// Everything here is decided from what the squad actually knows (the <see cref="Tactics"/>
    /// intel pass) and shot with real rounds through the game's own weapon code, so suppression
    /// costs ammunition, makes noise and can be heard by anyone the game's audio already tells.
    /// </summary>
    internal static partial class Tactics
    {
        internal static Mutators.Setting<bool> BetterCover;
        internal static Mutators.Setting<bool> SupportPositions;
        internal static Mutators.Setting<bool> SuppressFire;

        // Cover search. 25 m is a little past vanilla's MAX_COVER_DISTANCE so a bot under fire
        // will jog a few extra metres for a genuinely better position, but never leave its fight.
        private const float CoverReach = 25f;
        private const float SupportReach = 40f;   // a support weapon repositions further to get its view
        private const int CoverShortlist = 6;      // CanSee is a physics ray: only the best few are tested

        // Support positions: how often one bot may be re-positioned, and how far behind the
        // leader is too far to be thinking about firing positions at all (vanilla's own rule).
        private const float SupportMoveGap = 12f;
        private const float SupportLagLimit = 30f;

        // Suppressive fire: burst and pause lengths, and the ranges inside which it is done.
        private const float SuppressMinRange = 25f;    // closer than this the squad just fights
        private const float SuppressFresh = 1.5f;      // the contact must have been seen this recently
        private const float SuppressFirstIn = 0.8f;    // after being picked, first burst comes this soon
        private const float SuppressBurstMin = 0.4f;
        private const float SuppressBurstMax = 0.9f;
        private const float SuppressGapMin = 1.8f;
        private const float SuppressGapMax = 3.5f;
        private const float SuppressTurnDot = 0.55f;   // the body must be roughly on target
        private const float SuppressFriendlyClear = 2.5f;

        /// <summary>One squad's designated suppressor, and where its current burst is going.</summary>
        private sealed class SuppressState
        {
            internal int ActorIndex = -1;
            internal float Next;
            internal float Until;
            internal Vector3 At;
        }

        private static readonly Dictionary<Squad, SuppressState> Suppressors =
            new Dictionary<Squad, SuppressState>();

        private static readonly Dictionary<int, float> SupportMoves = new Dictionary<int, float>();

        private static FieldInfo _coverField;
        private static FieldInfo _tempCoverAction;

        internal static void ResetCombat()
        {
            Suppressors.Clear();
            SupportMoves.Clear();
        }

        // ------------------------------------------------------------------ cover

        /// <summary>
        /// Called when the better-cover switch is on and the shared guards pass: cover against
        /// the current threat, chosen for quality rather than distance. Returns false when the
        /// mod's rule found nothing for this bot, so the caller can fall back to the vanilla
        /// search - the mod's rule must never leave a bot standing in the open that vanilla's
        /// own closest-vacant search would have saved.
        /// </summary>
        private static bool EngageCover(Squad squad, AiActorController ai, Intel intel)
        {
            var actor = ai.actor;
            Vector3 threat = ThreatOf(squad, ai, intel);
            if (threat == actor.Position())
            {
                return false; // no threat direction known at all
            }

            // Already moving to a chosen point: let it arrive.
            if (ai.IsMovingToCover())
            {
                return true;
            }

            var current = CurrentCover(ai);
            if (current != null && current.CoversPoint(threat))
            {
                // This one still works. Fighting cover that can also see the threat is the best
                // there is; hiding cover is kept only while nothing better is on offer - the
                // squad's cover timer decides when it gets up anyway.
                return true;
            }

            var point = PickCover(actor, threat, CoverReach, false);
            if (point == null || point == current)
            {
                return false; // nothing better than where it already is
            }

            if (!ai.EnterCover(point))
            {
                return false;
            }

            StartTemporaryCover(ai);
            return true;
        }

        /// <summary>Where the danger is, from the bot's own target, the squad's intel, or the fire.</summary>
        private static Vector3 ThreatOf(Squad squad, AiActorController ai, Intel intel)
        {
            if (ai.HasSpottedTarget() && ai.target != null)
            {
                return ai.target.CenterPosition();
            }

            if (intel.Located && Time.time - intel.Seen <= ContactFresh * 2f)
            {
                return intel.Contact;
            }

            if (ai.IsTakingFire())
            {
                Vector3 direction = ai.takingFireDirection;
                direction.y = 0f;
                if (direction.sqrMagnitude > 0.0001f)
                {
                    return ai.actor.Position() + direction.normalized * UnlocatedRange;
                }
            }

            return ai.actor.Position();
        }

        /// <summary>
        /// The best cover point within <paramref name="reach"/> of the actor against
        /// <paramref name="threat"/>: it must cover that direction, then coverage wins, then a
        /// firing view (<c>CanSee</c>) wins, then distance. With <paramref name="mustSee"/> the
        /// view is required, not a bonus - that is a firing position, not a hiding one.
        /// </summary>
        private static CoverPoint PickCover(Actor actor, Vector3 threat, float reach, bool mustSee)
        {
            var manager = CoverManager.instance;
            var points = manager != null ? manager.coverPoints : null;
            if (points == null || points.Length == 0)
            {
                return null;
            }

            Vector3 feet = actor.Position();

            // The shortlist, kept in score order by insertion. CanSee is a physics ray per
            // point and a map has thousands of them; the cheap filters run on every point, the
            // ray runs on six. Scores go negative with distance, so the floor is -infinity, not
            // zero: a distant good point must still beat a near fence post.
            int[] shortlist = new int[CoverShortlist];
            float[] scores = new float[CoverShortlist];
            for (int s = 0; s < CoverShortlist; s++)
            {
                shortlist[s] = -1;
                scores[s] = float.MinValue;
            }

            for (int i = 0; i < points.Length; i++)
            {
                var point = points[i];
                if (point == null || !point.CanBeUsed())
                {
                    continue;
                }

                float distance = Vector3.Distance(point.position, feet);
                if (distance > reach)
                {
                    continue;
                }

                if (!point.CoversDirection(threat - point.position))
                {
                    continue;
                }

                // Coverage is a byte out of 255 (worth up to about 15) and distance is the
                // tie-breaker (about a point per three metres): a wall that actually stops
                // bullets beats a short jog, and only within the same quality does nearer win.
                float score = point.coverage * 0.06f - distance * 0.33f;
                if (score <= scores[CoverShortlist - 1])
                {
                    continue;
                }

                for (int s = 0; s < CoverShortlist; s++)
                {
                    if (score > scores[s])
                    {
                        for (int move = CoverShortlist - 1; move > s; move--)
                        {
                            shortlist[move] = shortlist[move - 1];
                            scores[move] = scores[move - 1];
                        }

                        shortlist[s] = i;
                        scores[s] = score;
                        break;
                    }
                }
            }

            // First choice: the best-scoring point that can also see the threat. Without one,
            // the best score overall is hiding cover, which still beats standing in the open.
            CoverPoint best = null;
            for (int s = 0; s < CoverShortlist; s++)
            {
                if (shortlist[s] < 0)
                {
                    break; // shortlist exhausted: nothing else was in reach
                }

                var point = points[shortlist[s]];
                if (best == null)
                {
                    best = point;
                }

                if (point.CanSee(threat))
                {
                    return point;
                }
            }

            return mustSee ? null : best;
        }

        private static CoverPoint CurrentCover(AiActorController ai)
        {
            if (!ai.HasCover())
            {
                return null;
            }

            if (_coverField == null)
            {
                _coverField = AccessTools.Field(typeof(AiActorController), "cover");
            }

            return _coverField != null ? _coverField.GetValue(ai) as CoverPoint : null;
        }

        /// <summary>
        /// Marks the cover as temporary the way the game's own search does, so the vanilla timer
        /// (<c>AllowTakeTemporaryCover</c>: 16 s in, 12 s cooldown) still decides when the squad
        /// gets up and moves on.
        /// </summary>
        private static void StartTemporaryCover(AiActorController ai)
        {
            if (_tempCoverAction == null)
            {
                _tempCoverAction = AccessTools.Field(typeof(AiActorController), "getInTemporaryCoverAction");
            }

            if (_tempCoverAction == null)
            {
                return;
            }

            // TimedAction is a struct: the value has to be taken out, started, and written back,
            // or Start would run on a boxed copy and the field would never know.
            var action = (TimedAction)_tempCoverAction.GetValue(ai);
            action.Start();
            _tempCoverAction.SetValue(ai, action);
        }

        // ------------------------------------------------------------------ support positions

        /// <summary>
        /// The squad's automatic rifleman fights from a firing position: cover that both protects
        /// against the contact and can see it. Other members keep the behaviour vanilla and the
        /// better-cover rule give them.
        /// </summary>
        private static void PositionSupport(Squad squad, Intel intel, AiActorController ai, float now)
        {
            var actor = ai.actor;
            var weapon = actor.activeWeapon;
            if (weapon == null || !IsSupportWeapon(weapon))
            {
                return;
            }

            if (actor.IsSeated() || actor.fallenOver || actor.IsSwimming() || actor.IsOnLadder() ||
                actor.parachuteDeployed)
            {
                return;
            }

            // A lagging support gunner catches up first: vanilla's own rule for combat movement.
            var leader = squad.Leader();
            if (!ai.isSquadLeader && leader != null && leader.actor != null &&
                Vector3.Distance(actor.Position(), leader.actor.Position()) > SupportLagLimit)
            {
                return;
            }

            if (ai.IsMovingToCover() || ai.IsFollowingScriptedPath() || ai.isCompletingPlayerMoveOrder ||
                ai.IsEnteringVehicle() || Lltb.Drilling(ai))
            {
                return;
            }

            // Already set up where it can work: leave it alone.
            var current = CurrentCover(ai);
            if (current != null && current.CoversPoint(intel.Contact) && current.CanSee(intel.Contact))
            {
                return;
            }

            // One reposition per gun per gap, so a moving contact does not march the gun around
            // the field.
            int key = actor.actorIndex;
            float last;
            if (SupportMoves.TryGetValue(key, out last) && now - last < SupportMoveGap)
            {
                return;
            }

            var point = PickCover(actor, intel.Contact, SupportReach, true);
            if (point == null || point == current)
            {
                return;
            }

            if (ai.EnterCover(point))
            {
                SupportMoves[key] = now;
                StartTemporaryCover(ai);

                if (Diagnostic.Value && _loggedSupport++ < 10)
                {
                    MissionGunnerPlugin.Log.LogInfo(
                        "tactics: support weapon (actor " + key + ") set up in a firing position " +
                        Mathf.RoundToInt(Vector3.Distance(actor.Position(), point.position)) + " m away");
                }
            }
        }

        private static int _loggedSupport;

        // ------------------------------------------------------------------ suppressive fire

        /// <summary>
        /// Chooses the squad's one suppressor for this pass: a member with a working weapon that
        /// is not already busy, preferring the support weapon, otherwise the nearest man to the
        /// contact.
        /// </summary>
        private static void PickSuppressor(Squad squad, Intel intel, float now)
        {
            var state = GetSuppressor(squad);
            if (state.ActorIndex >= 0 && ValidSuppressor(squad, intel, state.ActorIndex, now))
            {
                return;
            }

            state.ActorIndex = -1;
            if (intel.Target == null || intel.Target.dead || !intel.Located ||
                now - intel.Seen > ContactFresh)
            {
                return;
            }

            int best = -1;
            bool bestIsSupport = false;
            float bestDistance = float.MaxValue;

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                bool support;
                if (!CanSuppress(squad, intel, ai, out support))
                {
                    continue;
                }

                // The support weapon is the suppressor by trade; otherwise the man with the
                // shortest carry to the fight keeps the ground hot.
                float distance = Vector3.Distance(ai.actor.Position(), intel.Contact);
                if (best < 0 || (support && !bestIsSupport) ||
                    (support == bestIsSupport && distance < bestDistance))
                {
                    best = ai.actor.actorIndex;
                    bestIsSupport = support;
                    bestDistance = distance;
                }
            }

            if (best >= 0)
            {
                state.ActorIndex = best;
                state.Next = now + UnityEngine.Random.Range(0.1f, SuppressFirstIn);
                state.Until = 0f;
            }
        }

        private static bool ValidSuppressor(Squad squad, Intel intel, int actorIndex, float now)
        {
            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai != null && ai.actor != null && ai.actor.actorIndex == actorIndex)
                {
                    bool support;
                    return CanSuppress(squad, intel, ai, out support);
                }
            }

            return false;
        }

        /// <summary>Whether this member may be the squad's suppressor right now.</summary>
        private static bool CanSuppress(Squad squad, Intel intel, AiActorController ai, out bool support)
        {
            support = false;
            if (ai == null)
            {
                return false;
            }

            var actor = ai.actor;
            if (actor == null || actor.dead)
            {
                return false;
            }

            // Busy with the vanilla fight: it already has a target of its own, or it is the one
            // being shot at and should be in cover, not standing up firing.
            if (ai.HasSpottedTarget() || ai.IsTakingFire())
            {
                return false;
            }

            if (actor.IsSeated() || actor.fallenOver || actor.IsSwimming() || actor.IsOnLadder() ||
                actor.parachuteDeployed)
            {
                return false;
            }

            if (ai.IsFollowingScriptedPath() || ai.isCompletingPlayerMoveOrder || ai.IsEnteringVehicle() ||
                ai.IsMovingToCover() || Lltb.Drilling(ai))
            {
                return false;
            }

            // The suppressor stands: firing on the move is the vanilla fight's job, and a burst
            // from a walking bot whose look target is fighting its path is a spray at nothing.
            if (ai.HasPath())
            {
                return false;
            }

            if (!ai.IsAlert())
            {
                return false; // no picture of the fight: it would be firing on a rumour
            }

            // A bot the feature-11 half has put down keeps its head down.
            if (Suppression.On && Suppression.BotSuppressed(ai))
            {
                return false;
            }

            var weapon = actor.activeWeapon;
            if (weapon == null || !actor.HasUnholsteredWeapon() || weapon.IsMeleeWeapon() ||
                weapon.reloading || !weapon.HasAnyAmmo())
            {
                return false;
            }

            var configuration = weapon.configuration;
            if (configuration == null)
            {
                return false;
            }

            float distance = Vector3.Distance(actor.Position(), intel.Contact);
            if (distance < SuppressMinRange || distance > configuration.effectiveRange)
            {
                return false;
            }

            // The squad's own engagement rules still decide whether this enemy may be shot at.
            if (intel.Target == null || intel.Target.dead || !squad.MayEngageTarget(intel.Target))
            {
                return false;
            }

            support = IsSupportWeapon(weapon);
            return true;
        }

        /// <summary>The fire cycle for the squad's designated suppressor.</summary>
        private static void SuppressingFire(Squad squad, Intel intel, AiActorController ai, float now)
        {
            var state = GetSuppressor(squad);
            if (state.ActorIndex != ai.actor.actorIndex)
            {
                return; // this pass belongs to somebody else
            }

            bool support;
            if (!CanSuppress(squad, intel, ai, out support))
            {
                state.ActorIndex = -1;
                return;
            }

            // Contact gone stale: nothing to suppress, stand down until it is seen or heard again.
            if (now - intel.Seen > SuppressFresh)
            {
                return;
            }

            if (now < state.Until)
            {
                FireBurstRound(ai, squad, state);
                return;
            }

            if (now < state.Next)
            {
                return;
            }

            // A burst at the contact's known position, walked a little so the beaten zone is a
            // patch of ground rather than one man's footprints.
            Vector3 jitter = new Vector3(
                UnityEngine.Random.Range(-2.5f, 2.5f), UnityEngine.Random.Range(-0.5f, 1.5f),
                UnityEngine.Random.Range(-2.5f, 2.5f));
            state.At = intel.Contact + jitter;
            state.Until = now + UnityEngine.Random.Range(SuppressBurstMin, SuppressBurstMax);
            state.Next = state.Until + UnityEngine.Random.Range(SuppressGapMin, SuppressGapMax);

            if (Diagnostic.Value && _loggedBursts++ < 10)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "tactics: actor " + ai.actor.actorIndex + " suppresses the contact at " +
                    Mathf.RoundToInt(Vector3.Distance(ai.actor.Position(), intel.Contact)) + " m");
            }

            FireBurstRound(ai, squad, state);
        }

        private static int _loggedBursts;

        /// <summary>
        /// One round of a burst, through the game's own weapon code: real ammunition, real sound,
        /// real trajectory, real heat. The body has to be roughly on target first - a burst fired
        /// sideways from a bot that is still turning would look like a jam.
        /// </summary>
        private static void FireBurstRound(AiActorController ai, Squad squad, SuppressState state)
        {
            var actor = ai.actor;
            var weapon = actor.activeWeapon;
            if (weapon == null || weapon.reloading || !actor.HasUnholsteredWeapon() || !weapon.HasAnyAmmo())
            {
                state.Until = 0f;
                return;
            }

            Vector3 muzzle = actor.WeaponMuzzlePosition();
            Vector3 delta = state.At - muzzle;
            if (delta.sqrMagnitude < 1f)
            {
                return;
            }

            Vector3 direction = delta.normalized;

            // Turn first, shoot when the body agrees. The look is held for the whole burst so
            // the vanilla look-around does not swing the muzzle away mid-burst.
            ai.LookAt(state.At);
            ai.DisableAutoLookAround(1f);
            if (Vector3.Dot(ai.FacingDirection().normalized, direction) < SuppressTurnDot)
            {
                return;
            }

            if (!ClearOfFriendlies(squad, muzzle, state.At))
            {
                state.Until = 0f;
                return;
            }

            weapon.Fire(direction, false, false);
        }

        /// <summary>
        /// Nobody on our own side within a couple of metres of the firing line. The whole segment
        /// is checked, not just the muzzle's forward ray: a burst that a squadmate walks across
        /// is the one thing suppressive fire must never do.
        /// </summary>
        private static bool ClearOfFriendlies(Squad squad, Vector3 from, Vector3 to)
        {
            for (int i = 0; i < squad.members.Count; i++)
            {
                var member = squad.members[i];
                var actor = member != null ? member.actor : null;
                if (actor == null || actor.dead)
                {
                    continue;
                }

                Vector3 closest = SMath.LineSegmentVsPointClosest(from, to, actor.CenterPosition());
                if ((closest - actor.CenterPosition()).sqrMagnitude <
                    SuppressFriendlyClear * SuppressFriendlyClear)
                {
                    return false;
                }
            }

            return true;
        }

        private static SuppressState GetSuppressor(Squad squad)
        {
            SuppressState state;
            if (!Suppressors.TryGetValue(squad, out state))
            {
                if (Suppressors.Count > 256)
                {
                    var gone = new List<Squad>();
                    foreach (var pair in Suppressors)
                    {
                        if (pair.Key == null || pair.Key.disbanded)
                        {
                            gone.Add(pair.Key);
                        }
                    }

                    for (int i = 0; i < gone.Count; i++)
                    {
                        Suppressors.Remove(gone[i]);
                    }
                }

                state = new SuppressState();
                Suppressors[squad] = state;
            }

            return state;
        }

        /// <summary>
        /// Whether a weapon is the squad's support weapon: tagged SUPPORT by its content, or an
        /// automatic with a belt or a big pouch - the same rule the fire team's role detection
        /// uses, readable off any bot on either team.
        /// </summary>
        private static bool IsSupportWeapon(Weapon weapon)
        {
            var entry = weapon != null ? weapon.weaponEntry : null;
            if (entry != null && entry.tags != null)
            {
                for (int i = 0; i < entry.tags.Length; i++)
                {
                    if (string.Equals(entry.tags[i], "SUPPORT", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            var configuration = weapon != null ? weapon.configuration : null;
            return configuration != null && configuration.auto &&
                (configuration.ammo >= 45 || configuration.spareAmmo >= 200);
        }
    }
}
