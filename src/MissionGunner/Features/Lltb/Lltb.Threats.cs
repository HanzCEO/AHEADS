using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// The squad's picture of the enemy, and what of it is worth saying on the radio.
    ///
    /// Squadmates do not report what they see; they report what the squad does not know yet. Every
    /// sighting and every burst of incoming fire updates a list of known threats: an enemy group or
    /// vehicle with its last known position, or, for a shooter only heard so far, just a direction.
    /// A report goes out only when it adds information:
    ///   * a threat nobody has reported, or fire from a direction no known threat explains;
    ///   * a shooter known only by direction is seen: now the squad knows what and how far;
    ///   * a known infantry threat turns out to be a vehicle;
    ///   * a known threat comes within <see cref="CloseThreat"/>;
    ///   * a known threat has moved <see cref="MovedBearing"/> around the squad, as on a flank.
    /// Fire from about the direction of a known threat (<see cref="SameDirection"/>) is the same
    /// fight and is never reported again. A threat not seen or heard from for
    /// <see cref="ThreatMemory"/> seconds is forgotten, and reported afresh if it comes back.
    ///
    /// One report goes out per <see cref="RadioGap"/>; others wait, most important first, and a
    /// report that waited <see cref="ReportShelfLife"/> seconds is dropped as old news.
    ///
    /// A report is what the reporter sees, from where it stands, like a real soldier on the radio. Only
    /// squadmates within <see cref="ReporterRange"/> of the player report at all: a squadmate driving
    /// away in a vehicle or fighting on the far side of the map sees things the player can do nothing
    /// about. A threat has "moved" only when it really moved, not because the reporter drove past it.
    /// </summary>
    internal static partial class Lltb
    {
        internal static Mutators.Setting<float> ThreatMemory;

        private const float SameDirection = 30f;
        private const float SamePlace = 40f;
        private const float CloseThreat = 50f;
        private const float MovedBearing = 45f;
        private const float UnlocatedRange = 100f;
        private const float ReportShelfLife = 6f;
        private const float ReporterRange = 80f;

        // Most important first: what a squadmate would cut in with.
        private enum News
        {
            None,
            Moved,
            TakingFire,
            Contact,
            Vehicle,
            Close
        }

        private sealed class Threat
        {
            internal string Key;          // the enemy group or vehicle; null while only heard
            internal Vector3 Position;    // last known; for an unlocated shooter, a point along the fire
            internal bool Located;
            internal bool Vehicle;
            internal bool Aircraft;
            internal Actor Sample;        // a member, to describe the threat when it is reported
            internal float Seen;          // last seen or heard from

            internal bool Reported;
            internal float ReportedBearing;
            internal Vector3 ReportedPosition;
            internal bool ReportedClose;

            internal News Pending;
            internal float PendingSince;
            internal AiActorController Reporter;
        }

        private static readonly List<Threat> Threats = new List<Threat>();
        private static float _lastReport = -999f;

        /// <summary>
        /// One contact as the visor needs it: where the squad last had it, whether that is a place or
        /// only a direction, and how long ago. A threat heard but never seen has no position worth
        /// marking, so <see cref="Located"/> is what the visor filters on.
        /// </summary>
        internal struct KnownContact
        {
            internal Vector3 Position;
            internal bool Located;
            internal bool Vehicle;
            internal float Seen;
        }

        /// <summary>Copies the squad's picture of the enemy out, for feature 12's visor.</summary>
        internal static void CollectContacts(List<KnownContact> into)
        {
            into.Clear();
            for (int i = 0; i < Threats.Count; i++)
            {
                var threat = Threats[i];
                into.Add(new KnownContact
                {
                    Position = threat.Position,
                    Located = threat.Located,
                    Vehicle = threat.Vehicle,
                    Seen = threat.Seen
                });
            }
        }

        // A callout is one of several wordings of the same report, so a long firefight does not say
        // the same sentence over and over. Placeholders: the target, the bearing, the range.
        //
        // The wordings of one report are not the same sentence with a different verb in front. An
        // ear hears the shape of a sentence, not its opening word, so the shapes differ too: the
        // target leads in most, the direction and range lead in some, and the alert is a word of
        // its own or left out. What never moves is the information - a target, a direction and a
        // range, each said once, in a form that can be written down as it is heard.
        private static readonly PhraseSet FireReport = new PhraseSet(
            "Taking fire, {0}!",
            "Incoming, {0}!",
            "Under fire, {0}!",
            "Shots, {0}!",
            "Taking rounds, {0}!",
            "We're taking fire {0}!",
            "Incoming fire, {0}!",
            "Rounds inbound, {0}!",
            "Contact, taking fire {0}!",
            "Fire coming in {0}!",
            "We're under fire {0}!",
            "Taking fire {0}, we're pinned!");

        private static readonly PhraseSet CloseReport = new PhraseSet(
            "{0} close, {1}, {2}!",
            "Close! {0} {1}, {2}!",
            "{0} {1}, {2}, danger close!",
            "They're on us, {0} {1}, {2}!",
            "Close contact, {0} {1}, {2}!",
            "{0} right on top of us, {1}, {2}!",
            "Too close, {0} {1}, {2}!",
            "{0} {1}, {2}! Danger close!",
            "Danger close! {0} {1}, {2}!",
            "Up close, {0} {1}, {2}!",
            "{0} {1}, {2}, they're in our lap!",
            "{0} on us, {1}, {2}!");

        private static readonly PhraseSet MovedReport = new PhraseSet(
            "{0} moving, now {1}, {2}!",
            "{0} shifting, {1}, {2}!",
            "{0} repositioning, now {1}, {2}!",
            "{0} crossing {1}, {2}!",
            "They're moving, {0} now {1}, {2}!",
            "{0} on the move, {1}, {2}!",
            "{0} moving {1}, {2}!",
            "{0} displaced, now {1}, {2}!",
            "Update, {0} moving, {1}, {2}!",
            "{0} moving again, {1}, {2}!",
            "Movement, {0} {1}, {2}!",
            "{0} sliding {1}, {2}!",
            "Moving! {0} now {1}, {2}!");

        private static readonly PhraseSet ContactReport = new PhraseSet(
            "{0} {1}, {2}!",
            "Contact! {0} {1}, {2}!",
            "Contact, {0}, {1}, {2}!",
            "Eyes on {0}, {1}, {2}!",
            "Got {0} {1}, {2}!",
            "We've got {0} {1}, {2}!",
            "Target, {0} {1}, {2}!",
            "{0} {1}, {2}, moving to engage!",
            "Positive ID, {0} {1}, {2}!",
            "Movement, {0} {1}, {2}!",
            "{0} in the open, {1}, {2}!",
            "Tango, {0} {1}, {2}!",
            "{0} {1}, {2}, engaging!",
            "See them, {0} {1}, {2}!");

        private static readonly PhraseSet VehicleReport = new PhraseSet(
            "{0} {1}, {2}!",
            "Armour! {0} {1}, {2}!",
            "Watch that {0}, {1}, {2}!",
            "Got eyes on {0}, {1}, {2}!",
            "Watch out, {0} {1}, {2}!",
            "Vehicle! {0} {1}, {2}!",
            "{0} {1}, {2}, we're on it!",
            "{0} {1}, {2}, big one!",
            "Contact, {0}, {1}, {2}!",
            "{0} on the move, {1}, {2}!",
            "{0} in the open, {1}, {2}!",
            "Track that {0}, {1}, {2}!",
            "Eyes on armour, {0} {1}, {2}!",
            "{0} {1}, {2}! Watch it!");

        private static readonly PhraseSet AirThreatReport = new PhraseSet(
            "Hostile air attack, {0}, {1}, {2}! Get to cover!",
            "{0} attacking our area, {1}, {2}! Take cover!",
            "Air threat, {0}, {1}, {2}! Find cover!",
            "Air attack! {0} {1}, {2}! Get down!",
            "{0} overhead, {1}, {2}! Take cover!",
            "Aircraft! {0} {1}, {2}! Find cover!",
            "{0} running in on us, {1}, {2}! Get to cover!",
            "Air up, {0} {1}, {2}! Get under cover!",
            "{0} {1}, {2}! Incoming air!",
            "Incoming air, {0}, {1}, {2}! Get down!",
            "{0} attacking, {1}, {2}! Everybody down!",
            "Everyone down, {0} {1}, {2}!");

        private static readonly PhraseSet ObservationReport = new PhraseSet(
            "Eyes on {0}, {1}, {2}. Stay low, hold fire.",
            "{0}, {1}, {2}. Keep concealed.",
            "Observed {0}, {1}, {2}. Stay quiet.",
            "Have {0} {1}, {2}. No fire.",
            "{0} {1}, {2}. Eyes only.",
            "Watching {0}, {1}, {2}. Hold fire.",
            "{0} in sight, {1}, {2}. Stay down.",
            "Got {0} {1}, {2}. We're not engaged.",
            "{0} {1}, {2}. Stay low, let them come.",
            "Visual on {0}, {1}, {2}. Keep your heads down.");

        /// <summary>A squadmate sees <paramref name="target"/>, or was hit by it.</summary>
        private static void ObserveContact(AiActorController observer, Actor target)
        {
            if (observer == null || observer.actor == null || target == null || target.dead ||
                !CanReport(observer) || !CalloutContext.Relevant(observer, target))
            {
                return;
            }

            float now = Time.time;
            Vector3 from = observer.actor.Position();
            Vector3 at = target.Position();
            string key = GroupKey(target);
            bool vehicle = target.IsSeated() && target.seat != null && target.seat.vehicle != null;
            bool aircraft = CalloutContext.IsAircraft(target);
            float distance = aircraft ? (at - from).magnitude : Flat(at - from).magnitude;

            // A bomber above infantry is not the same contact as the infantry underneath it.
            Threat threat = FindByKey(key) ?? (aircraft ? null : FindLocatedNear(at) ?? FindUnlocatedToward(from, at));
            if (threat == null)
            {
                if (!vehicle && distance > CalloutRange.Value)
                {
                    return; // too far away to matter to a fire team
                }

                threat = new Threat();
                Threats.Add(threat);
                Flag(threat, distance <= CloseThreat ? News.Close : vehicle ? News.Vehicle : News.Contact, observer);
            }
            else if (!threat.Reported && threat.Pending == News.None)
            {
                Flag(threat, vehicle ? News.Vehicle : News.Contact, observer); // still unreported
            }
            else if (!threat.Located)
            {
                Flag(threat, vehicle ? News.Vehicle : News.Contact, observer); // heard, now seen
            }
            else if (vehicle && !threat.Vehicle)
            {
                Flag(threat, News.Vehicle, observer);
            }
            else if (threat.Reported)
            {
                if (!aircraft && distance <= CloseThreat && !threat.ReportedClose)
                {
                    Flag(threat, News.Close, observer);
                }
                else if (!aircraft && Flat(at - threat.ReportedPosition).magnitude >= SamePlace &&
                         Mathf.Abs(Mathf.DeltaAngle(threat.ReportedBearing, Compass.BearingOf(from, at))) >= MovedBearing)
                {
                    // Both: it really moved, and round the squad. Driving past a threat changes its
                    // bearing without it going anywhere.
                    Flag(threat, News.Moved, observer);
                }
            }

            threat.Key = key;
            threat.Position = at;
            threat.Located = true;
            threat.Vehicle |= vehicle;
            threat.Aircraft = aircraft;
            threat.Sample = target;
            threat.Seen = now;
        }

        /// <summary>A squadmate is taking fire from <paramref name="direction"/> (world space).</summary>
        private static void ObserveFire(AiActorController observer, Vector3 direction)
        {
            if (observer == null || observer.actor == null || !CanReport(observer))
            {
                return;
            }

            direction = Flat(direction);
            if (direction.sqrMagnitude < 0.0001f)
            {
                return;
            }

            Vector3 from = observer.actor.Position();
            Vector3 toward = from + direction.normalized * UnlocatedRange;

            Threat known = FindToward(from, direction);
            if (known != null)
            {
                known.Seen = Time.time; // the same fight
                if (!known.Reported && known.Pending == News.None)
                {
                    Flag(known, known.Located ? News.Contact : News.TakingFire, observer); // still unreported
                }

                return;
            }

            var threat = new Threat { Position = toward, Seen = Time.time };
            Threats.Add(threat);
            Flag(threat, News.TakingFire, observer);
        }

        private static void Flag(Threat threat, News news, AiActorController reporter)
        {
            if (news > threat.Pending)
            {
                threat.Pending = news;
                threat.PendingSince = Time.time;
                threat.Reporter = reporter;
            }
        }

        /// <summary>Forgets stale threats and puts the most important pending report on the radio.</summary>
        private static void ReportThreats()
        {
            float now = Time.time;
            Threat next = null;
            for (int i = Threats.Count - 1; i >= 0; i--)
            {
                var threat = Threats[i];
                if (now - threat.Seen > ThreatMemory.Value)
                {
                    Threats.RemoveAt(i);
                    continue;
                }

                if (threat.Pending == News.None)
                {
                    continue;
                }

                if (now - threat.PendingSince > ReportShelfLife || !CanReport(threat.Reporter) ||
                    (threat.Located && (threat.Sample == null ||
                     !CalloutContext.Relevant(threat.Reporter, threat.Sample))))
                {
                    threat.Pending = News.None; // old news, or nobody near the player to say it
                    continue;
                }

                if (next == null || threat.Pending > next.Pending)
                {
                    next = threat;
                }
            }

            if (next == null || now - _lastReport < RadioGap.Value)
            {
                return;
            }

            Report(next);
        }

        private static void Report(Threat threat)
        {
            var speaker = threat.Reporter;
            Vector3 from = speaker.actor.Position();
            float observedBearing = Compass.BearingOf(from, threat.Position);
            var squad = PlayerSquad();
            Vector3 center = SquadCalloutOrigin(squad, from);
            // Incoming fire without a known shooter has a direction, but its stored point is an estimate.
            float bearing = threat.Located ? Compass.BearingOf(center, threat.Position) : observedBearing;
            string direction = UnityEngine.Random.Range(0, 3) == 0
                ? BearingWords(bearing) : SquadDirectionWords(squad, center, bearing);
            string what = threat.Sample != null ? DescribeTarget(threat.Sample) : "Enemy";
            string range = FormatDistance(threat.Aircraft
                ? (threat.Position - center).magnitude : Flat(threat.Position - center).magnitude);

            // Spoken like a soldier would say it, one of several wordings: "Enemy squad of 4,
            // bearing 280, 100 meters!"
            string message;
            bool observing = !threat.Aircraft && CalloutContext.ObservingOnly(speaker, threat.Sample);
            if (threat.Aircraft)
            {
                message = CalloutContext.IsAircraft(speaker.actor)
                    ? ContactReport.Format(what, direction, range)
                    : AirThreatReport.Format(what, direction, range);
            }
            else if (observing)
            {
                message = ObservationReport.Format(what, direction, range);
            }
            else switch (threat.Pending)
            {
                case News.TakingFire:
                    message = FireReport.Format(direction);
                    break;
                case News.Close:
                    message = CloseReport.Format(what, direction, range);
                    threat.ReportedClose = true;
                    break;
                case News.Moved:
                    message = MovedReport.Format(what, direction, range);
                    break;
                case News.Vehicle:
                    message = VehicleReport.Format(what, direction, range);
                    break;
                default:
                    message = ContactReport.Format(what, direction, range);
                    break;
            }

            if (threat.Located && (threat.Position - from).magnitude <= CloseThreat)
            {
                threat.ReportedClose = true; // already close when first called
            }

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo("lltb report " + threat.Pending + " [" + (threat.Key ?? "unlocated") +
                                                "] " + SpeakerTag(speaker) + ": " + message);
            }

            var radioContact = new RadioLocalization.Contact
            {
                Target = what, Direction = direction, Range = range, UnseenFire = threat.Pending == News.TakingFire,
                Observing = observing, AirAttack = threat.Aircraft && !CalloutContext.IsAircraft(speaker.actor)
            };
            threat.Reported = true;
            threat.ReportedBearing = observedBearing;
            threat.ReportedPosition = threat.Position;
            threat.Pending = News.None;
            _lastReport = Time.time;
            PushChat(speaker.actor, message, !observing && StressedVoice, contact: radioContact);
        }

        /// <summary>A living squadmate close enough to the player that what it reports is the player's fight.</summary>
        private static bool CanReport(AiActorController reporter)
        {
            var player = LocalPlayer.actor;
            if (reporter == null || reporter.actor == null || reporter.actor.dead || player == null)
            {
                return false;
            }

            // A dead player is only listening, and the radio carries however far the team has moved
            // on from where they fell.
            if (player.dead)
            {
                return true;
            }

            return Flat(reporter.actor.Position() - player.Position()).magnitude <= ReporterRange;
        }

        private static Threat FindByKey(string key)
        {
            for (int i = 0; i < Threats.Count; i++)
            {
                if (Threats[i].Key == key)
                {
                    return Threats[i];
                }
            }

            return null;
        }

        /// <summary>A located threat close to <paramref name="at"/>: two groups side by side are one threat to a fire team.</summary>
        private static Threat FindLocatedNear(Vector3 at)
        {
            for (int i = 0; i < Threats.Count; i++)
            {
                if (Threats[i].Located && !Threats[i].Aircraft && Flat(Threats[i].Position - at).magnitude <= SamePlace)
                {
                    return Threats[i];
                }
            }

            return null;
        }

        /// <summary>A shooter heard but not seen yet, in the direction of <paramref name="at"/>.</summary>
        private static Threat FindUnlocatedToward(Vector3 from, Vector3 at)
        {
            Vector3 direction = Flat(at - from);
            for (int i = 0; i < Threats.Count; i++)
            {
                if (!Threats[i].Located && Vector3.Angle(Flat(Threats[i].Position - from), direction) <= SameDirection)
                {
                    return Threats[i];
                }
            }

            return null;
        }

        /// <summary>Any known threat, seen or heard, in about <paramref name="direction"/> from <paramref name="from"/>.</summary>
        private static Threat FindToward(Vector3 from, Vector3 direction)
        {
            for (int i = 0; i < Threats.Count; i++)
            {
                if (!Threats[i].Aircraft && Vector3.Angle(Flat(Threats[i].Position - from), direction) <= SameDirection)
                {
                    return Threats[i];
                }
            }

            return null;
        }

        private static Vector3 Flat(Vector3 v)
        {
            v.y = 0f;
            return v;
        }

        private static void ResetThreats()
        {
            Threats.Clear();
            _lastReport = -999f;
        }
    }
}
