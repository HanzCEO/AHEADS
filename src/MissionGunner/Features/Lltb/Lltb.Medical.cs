using System.Collections.Generic;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// The medical half of the squad net: the man on the ground calling for a medic, the man going
    /// back for him answering, and the same man saying he is up again.
    ///
    /// <see cref="Injuries"/> decides when a man goes down and who is sent to him, but it has no
    /// voice of its own. The calls are made from here so they go out on the same net as the rest of
    /// the squad traffic: the same chat box, the same voices, the same queue behind the contact
    /// reports.
    ///
    /// A casualty call is urgent. The queue normally spaces friendly lines out so the net stays
    /// readable, but a man bleeding on the ground is the one thing on it that cannot wait its turn:
    /// his line jumps the queue and goes out on the next pass. It still gives way to a contact
    /// report, because the squad has to shoot back before it can pick anybody up.
    ///
    /// Only the player's own fire team speaks here. A downed bot from another squad is another
    /// squad's problem and its voice is not on this net.
    /// </summary>
    internal static partial class Lltb
    {
        private const float ComingGap = 8f;         // between two "I'm coming" for the same casualty
        private const float TreatedGap = 15f;       // between two "I'm up" for the same casualty
        private const float PlayerDownRange = 45f;  // a squadmate this close answers for the player

        private static readonly Dictionary<int, float> LastComing = new Dictionary<int, float>();
        private static readonly Dictionary<int, float> LastTreated = new Dictionary<int, float>();

        // The casualty himself, shouting for the one man who can help.
        private static readonly PhraseSet MedicCall = new PhraseSet(
            "Medic! I'm hit!",
            "I'm hit! I need a medic!",
            "Medic! I'm bleeding out!",
            "I'm down! Get a medic!",
            "Somebody get a medic, I'm hit!",
            "Medic! I'm hit bad!",
            "I need a medic over here!",
            "I'm hit! Medic, over here!");

        // The man going back for him.
        private static readonly PhraseSet MedicComing = new PhraseSet(
            "{0}, I'm coming! Hold on!",
            "Hang on {0}, I'm coming to you!",
            "I've got you {0}, hold on!",
            "{0}, stay with me! I'm coming!",
            "Coming to you {0}, hold on!",
            "{0}, I'm on my way! Keep your head down!");

        // A squadmate answers for the player, who has no line of his own.
        private static readonly PhraseSet PlayerDown = new PhraseSet(
            "{0} is down! I'm coming to you!",
            "{0} is hit! Hang on, I'm coming!",
            "{0} is down! Hold on!",
            "{0} is down! Get him up!",
            "{0}'s hit! Somebody get him!");

        // Back on his feet.
        private static readonly PhraseSet PatchedUp = new PhraseSet(
            "Patched up! I'm good!",
            "I'm up! Back in the fight!",
            "That's me fixed. Moving!",
            "I'm patched! Back in it!",
            "Good as new! Thanks!",
            "Treated and up! Moving!");

        /// <summary>A man went down and is still alive. Called by <see cref="Injuries"/>.</summary>
        internal static void CasualtyDown(Actor casualty)
        {
            if (!On || casualty == null || casualty.dead) { return; }

            if (casualty == LocalPlayer.actor)
            {
                // The player has a voice, but a soldier who is down is not narrating his own
                // casualty. The nearest man who can still walk answers for the squad.
                var mate = SquadmateNear(casualty);
                if (mate == null || !Ready(LastComing, casualty, ComingGap)) { return; }
                Enqueue(mate, PlayerDown.Format(DisplayName(casualty)), true, true);
                return;
            }

            var bot = Bot(casualty);
            if (bot == null || !IsSquadNet(casualty)) { return; }
            Enqueue(bot, MedicCall.Pick(), true, true);
        }

        /// <summary>A bot has been sent back for a casualty. Called by <see cref="Injuries"/>.</summary>
        internal static void MedicAssigned(Actor patient, Actor rescuer)
        {
            if (!On || patient == null || patient.dead || rescuer == null || rescuer.dead) { return; }
            var bot = Bot(rescuer);
            if (bot == null || !IsSquadNet(rescuer) || !Ready(LastComing, patient, ComingGap)) { return; }
            Enqueue(bot, MedicComing.Format(DisplayName(patient)), true, true);
        }

        /// <summary>A casualty has been treated and is on his feet again. Called by <see cref="Injuries"/>.</summary>
        internal static void CasualtyTreated(Actor casualty)
        {
            if (!On || casualty == null || casualty.dead) { return; }
            var bot = Bot(casualty);
            if (bot == null || !IsSquadNet(casualty) || !Ready(LastTreated, casualty, TreatedGap)) { return; }
            Enqueue(bot, PatchedUp.Pick(), false);
        }

        /// <summary>
        /// One line per casualty per window. The rescue path can hand the same casualty to a second
        /// man when the first is shot, and a medipack treats everyone in its radius on one tick;
        /// neither should turn into the same sentence said twice.
        /// </summary>
        private static bool Ready(Dictionary<int, float> last, Actor patient, float gap)
        {
            float at;
            if (last.TryGetValue(patient.actorIndex, out at) && Time.time - at < gap) { return false; }
            last[patient.actorIndex] = Time.time;
            return true;
        }

        private static AiActorController Bot(Actor actor)
        {
            return actor != null ? actor.controller as AiActorController : null;
        }

        /// <summary>The nearest living squadmate on its feet, who can be heard answering.</summary>
        private static AiActorController SquadmateNear(Actor at)
        {
            var squad = PlayerSquad();
            if (squad == null || squad.aiMembers == null) { return null; }

            AiActorController best = null;
            float nearest = PlayerDownRange * PlayerDownRange;
            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai == null || ai.actor == null || ai.actor.dead || ai.actor.fallenOver) { continue; }
                float range = (ai.actor.Position() - at.Position()).sqrMagnitude;
                if (range >= nearest) { continue; }
                nearest = range;
                best = ai;
            }

            return best;
        }

        private static void ResetMedical()
        {
            LastComing.Clear();
            LastTreated.Clear();
        }
    }
}
