using System;
using System.Collections.Generic;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Feature 7, the half of the squad radio that is about the squad.
    ///
    /// Lltb.Threats reports the enemy. A real fire team spends about as much traffic on itself, and
    /// that traffic is what makes a squad read as people rather than as a contact-reporting service:
    ///
    ///   * <b>Man down.</b> A member that was on its feet and is not any more is called in by the
    ///     senior man still standing. A dead bot drops out of the squad's own member list, so a
    ///     casualty is detected as a member that has gone since the last pass, and its name is kept
    ///     for exactly that purpose.
    ///   * <b>Reloading.</b> A squadmate that starts a reload says so, which is what a fire team is
    ///     for: the man next to him knows there is a gap in the fire coming from that side.
    ///   * <b>Winchester.</b> A squadmate whose weapon has no rounds left and no spare says so, once,
    ///     and then not again for a while. It is the one piece of friendly status the game already
    ///     knows and never uses.
    ///   * <b>All present.</b> When the contact has been quiet for a while and the squad has just
    ///     been in one, the leader gives the headcount a soldier gives.
    ///
    /// Medical traffic - a casualty calling for a medic, the man sent back answering, and the same
    /// man saying he is up - goes out on this queue too, and is the only friendly traffic allowed to
    /// jump it. See Lltb.Medical.cs.
    ///
    /// Friendly traffic never cuts in: it waits behind anything the enemy is doing, gives way to a
    /// waiting contact report, and is dropped as stale rather than said late. A net that interrupts
    /// a contact call with "I'm out of ammo" is worse than one that says nothing.
    /// </summary>
    internal static partial class Lltb
    {
        private const float StatusGap = 3f;          // between two friendly lines
        private const float UrgentGap = 1.2f;        // between a casualty call and the line before it
        private const float StatusShelfLife = 5f;    // a friendly line older than this is not worth saying
        private const float AllPresentQuiet = 12f;   // this long without contact, and the squad is whole
        private const float DryCooldown = 90f;       // one "dry" per bot per this long
        private const float ReloadCooldown = 20f;    // one "reloading" per bot per this long

        private sealed class StatusLine
        {
            internal AiActorController Speaker;
            internal string Text;
            internal bool Stressed;
            internal bool Urgent;
            internal float At;
        }

        private static readonly List<StatusLine> Status = new List<StatusLine>();
        private static readonly Dictionary<int, string> SquadNames = new Dictionary<int, string>();
        private static readonly HashSet<int> TrackedMembers = new HashSet<int>();
        private static readonly HashSet<int> AliveNow = new HashSet<int>();
        private static readonly Dictionary<int, float> LastDry = new Dictionary<int, float>();
        private static readonly Dictionary<int, bool> WasReloading = new Dictionary<int, bool>();
        private static readonly Dictionary<int, float> LastReloading = new Dictionary<int, float>();
        private static readonly List<int> ScratchIndices = new List<int>();

        private static Squad _statusSquad;
        private static float _lastStatus;
        private static float _quietSince;
        private static bool _wasInContact;

        // Several ways of saying each line, so a long match does not repeat one sentence.
        private static readonly PhraseSet ManDown = new PhraseSet(
            "{0} is down!",
            "Man down, {0} is hit!",
            "We've lost {0}!",
            "{0} is down and not moving!",
            "{0} is hit!",
            "Man down! {0} is hit!",
            "{0}'s down, I've got him!",
            "We've got a man down, {0}!",
            "{0} took one, he's down!",
            "Man down! {0} is on the ground!",
            "{0} is hit and down!",
            "We're a man down, {0} is hit!");

        private static readonly PhraseSet AllPresentLine = new PhraseSet(
            "All present!",
            "Everybody's up. All present!",
            "Squad's whole, all present!",
            "All present, nobody missing!",
            "Everybody's up!",
            "All accounted for!",
            "We're all here, all present!",
            "Squad's all here!",
            "All present and up!",
            "Everybody's on their feet!",
            "Nobody missing, all present!");

        private static readonly PhraseSet DryLine = new PhraseSet(
            "I'm dry!",
            "Winchester, no ammo!",
            "I'm out! No rounds left!",
            "I'm black on ammo!",
            "Dry! I need a mag!",
            "No rounds, I'm dry!",
            "I'm empty, need ammo!",
            "Out of ammo here!",
            "I'm out, get me a mag!",
            "Dry here, I've got nothing!",
            "No mags left, I'm dry!");

        private static readonly PhraseSet ReloadingLine = new PhraseSet(
            "Reloading!",
            "Reloading, cover me!",
            "Changing mags!",
            "Reloading, back up!",
            "Reloading! Give me a second!",
            "Mags! I'm reloading!",
            "Changing pouches, reloading!",
            "Reloading, keep them off me!",
            "Reloading! Two seconds!",
            "On the reload, cover me!",
            "Mags changing!",
            "Reloading, hold them off!");

        /// <summary>Polled with the rest of the radio, from <see cref="Tick"/>.</summary>
        private static void TickStatus()
        {
            var player = LocalPlayer.actor;
            var fps = LocalPlayer.controller;
            var squad = fps != null ? fps.playerSquad : null;

            if (player == null || squad == null || squad.aiMembers == null)
            {
                ResetStatus();
                return;
            }

            TrackStatusSquad(squad);
            float now = Time.time;
            var reporter = Reporter(squad);

            AliveNow.Clear();
            ScratchIndices.Clear();

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai == null || ai.actor == null)
                {
                    continue;
                }

                int index = ai.actor.actorIndex;
                TrackStatusMember(ai.actor);
                if (ai.actor.dead)
                {
                    continue;
                }
                AliveNow.Add(index);

                // Winchester: nothing loaded and nothing spare.
                var weapon = ai.actor.activeWeapon;
                if (weapon != null && !weapon.IsMeleeWeapon() && !weapon.HasAnyAmmo())
                {
                    float last;
                    if (!LastDry.TryGetValue(index, out last) || now - last >= DryCooldown)
                    {
                        LastDry[index] = now;
                        Enqueue(ai, DryLine.Pick(), true);
                    }
                }

                // Reloading: the start of a reload, not every frame of one. The weapon's own
                // `reloading` flag is the only signal the game gives, so the edge is tracked here.
                if (weapon != null)
                {
                    bool reloading = weapon.reloading;
                    bool was;
                    WasReloading.TryGetValue(index, out was);
                    WasReloading[index] = reloading;

                    if (reloading && !was)
                    {
                        float last;
                        if (!LastReloading.TryGetValue(index, out last) || now - last >= ReloadCooldown)
                        {
                            LastReloading[index] = now;
                            Enqueue(ai, ReloadingLine.Pick(), true);
                        }
                    }
                }
            }

            // A casualty: a member the squad had last pass and does not have now. The game drops a
            // dead bot from the squad's own list, so this is the only place the loss is visible.
            foreach (var pair in SquadNames)
            {
                if (!AliveNow.Contains(pair.Key))
                {
                    ScratchIndices.Add(pair.Key);
                }
            }

            for (int i = 0; i < ScratchIndices.Count; i++)
            {
                int index = ScratchIndices[i];
                string name = SquadNames[index];
                SquadNames.Remove(index);

                Enqueue(reporter, ManDown.Format(name), true);

                if (Diagnostic.Value)
                {
                    MissionGunnerPlugin.Log.LogInfo("lltb status: " + name + " is down");
                }
            }

            // All present: the fight is over and nobody is missing.
            bool contact = squad.IsTakingFire() || CalloutContext.HasRelevantContact(squad);
            if (contact)
            {
                _wasInContact = true;
                _quietSince = now;
            }
            else if (_wasInContact && now - _quietSince >= AllPresentQuiet)
            {
                _wasInContact = false;
                Enqueue(reporter, SquadHeadcount(squad), false);
            }

            DeliverStatus(now);
        }

        // A member can be dropped between radio polls. Capture it while it is still on the roster.
        internal static void BeforeStatusMemberDropped(Squad squad, ActorController member)
        {
            var ai = member as AiActorController;
            if (!On || ai == null || ai.actor == null || squad == null || squad != PlayerSquad() ||
                !squad.aiMembers.Contains(ai)) { return; }
            TrackStatusSquad(squad);
            TrackStatusMember(ai.actor);
        }

        private static void TrackStatusSquad(Squad squad)
        {
            if (_statusSquad == squad) { return; }
            ResetStatus();
            _statusSquad = squad;
        }

        private static void TrackStatusMember(Actor actor)
        {
            if (TrackedMembers.Add(actor.actorIndex) || !actor.dead)
            {
                SquadNames[actor.actorIndex] = DisplayName(actor);
            }
        }

        private static string SquadHeadcount(Squad squad, int startingStrength = 0)
        {
            bool tracked = squad == _statusSquad;
            int killed = tracked ? TrackedMembers.Count : 0;
            int living = 0;
            int wounded = 0;
            if (squad != null && squad.members != null)
            {
                foreach (var member in squad.members)
                {
                    var actor = member != null ? member.actor : null;
                    if (actor == null || actor.dead) { continue; }
                    living++;
                    if (tracked && TrackedMembers.Contains(actor.actorIndex)) { killed--; }
                    if (actor.health < actor.maxHealth) { wounded++; }
                }
            }
            killed = Mathf.Max(killed, startingStrength - living);
            if (killed == 0 && wounded == 0) { return AllPresentLine.Pick(); }
            return "Squad status: " + killed + " KIA, " + wounded + " wounded.";
        }

        /// <param name="urgent">
        /// A man calling for a medic. His line goes to the front of the queue and is not held back by
        /// <see cref="StatusGap"/>: the rest of the friendly traffic can wait, a casualty cannot.
        /// </param>
        private static void Enqueue(AiActorController speaker, string text, bool stressed, bool urgent = false)
        {
            if (speaker == null || speaker.actor == null || string.IsNullOrEmpty(text))
            {
                return;
            }

            // One line of each kind at a time: a squad that loses two men at once says "man down"
            // once, not twice in a row.
            for (int i = 0; i < Status.Count; i++)
            {
                if (Status[i].Text == text)
                {
                    return;
                }
            }

            if (Status.Count >= 4)
            {
                if (!urgent)
                {
                    return;
                }

                // The casualty outranks whatever friendly traffic is queued behind him.
                Status.RemoveAt(Status.Count - 1);
            }

            var line = new StatusLine
            {
                Speaker = speaker,
                Text = text,
                Stressed = stressed,
                Urgent = urgent,
                At = Time.time
            };

            if (!urgent)
            {
                Status.Add(line);
                return;
            }

            // Behind any other casualty already waiting, ahead of everything else.
            int at = 0;
            while (at < Status.Count && Status[at].Urgent)
            {
                at++;
            }
            Status.Insert(at, line);
        }

        private static void DeliverStatus(float now)
        {
            if (Status.Count == 0 || ThreatReportWaiting())
            {
                return;
            }

            // A casualty call is the one friendly line that does not wait its turn on the net. It
            // still keeps a beat from the line before it, so the answer to it is not talked over.
            float gap = Status[0].Urgent ? UrgentGap : StatusGap;
            if (now - _lastStatus < gap)
            {
                return;
            }

            while (Status.Count > 0)
            {
                var line = Status[0];
                Status.RemoveAt(0);

                if (now - line.At > StatusShelfLife || line.Speaker == null || line.Speaker.actor == null)
                {
                    continue;
                }

                _lastStatus = now;
                PushChat(line.Speaker.actor, line.Text, line.Stressed);
                return;
            }
        }

        /// <summary>
        /// Whether a contact report is waiting to be said. Friendly traffic does not cut in front of
        /// the enemy: a squad that says "I'm dry" while a callout is queued has its priorities wrong.
        /// </summary>
        private static bool ThreatReportWaiting()
        {
            for (int i = 0; i < Threats.Count; i++)
            {
                if (Threats[i].Pending != News.None)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>The senior man still standing, who speaks for the squad.</summary>
        private static AiActorController Reporter(Squad squad)
        {
            if (squad == null)
            {
                return null;
            }

            var leader = squad.Leader() as AiActorController;
            if (leader != null && leader.actor != null && !leader.actor.dead)
            {
                return leader;
            }

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai != null && ai.actor != null && !ai.actor.dead)
                {
                    return ai;
                }
            }

            return null;
        }

        private static string DisplayName(Actor actor)
        {
            return actor != null && !string.IsNullOrEmpty(actor.name) ? actor.name : "A man";
        }

        private static void ResetStatus()
        {
            _statusSquad = null;
            Status.Clear();
            SquadNames.Clear();
            TrackedMembers.Clear();
            AliveNow.Clear();
            LastDry.Clear();
            WasReloading.Clear();
            LastReloading.Clear();
            ScratchIndices.Clear();
            ResetMedical();
            _lastStatus = 0f;
            _quietSince = 0f;
            _wasInContact = false;
        }
    }
}
