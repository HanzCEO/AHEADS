using System;
using System.Collections.Generic;
using System.Globalization;
using BepInEx.Configuration;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Feature 12: the Harp Visor.
    ///
    /// A combat visor, not a piece of equipment: while the mutator is ticked it is simply worn, with
    /// nothing to pick up and no slot to occupy. It does two things for the player.
    ///
    ///   * Spotting. Every enemy the player can actually see, inside <see cref="SpottingRange"/>, is
    ///     bracketed on screen with its range. The bracket is sized from the actor's projected
    ///     height, so it hugs a man at 10 m and is a small tick at 300 m, and it fades in rather than
    ///     popping. Line of sight is the game's own ray test, so nothing is marked through a wall.
    ///   * Coordination. The rest of the fire team is marked with its name and range, and a
    ///     squadmate off the edge of the screen gets a tick on the edge pointing its way. Contacts
    ///     the squad knows about but the player cannot see - feature 7's threat picture - are marked
    ///     where they were last seen, dimmed by how stale they are.
    ///
    /// Thermal vision (feature 12's second half, see Visor.Thermal.cs) replaces the view with a heat
    /// picture on a key. It is a real thermal image of the frame, not a tint: the camera's output is
    /// copied down to a small buffer, mapped through a heat palette on the CPU, and blitted back in
    /// its place, so the game's own HUD and this visor still draw on top of it.
    /// </summary>
    internal static partial class Visor
    {
        internal static ConfigEntry<bool> Enabled;

        /// <summary>Enabled, and the "AHEADS: Harp Visor" mutator is ticked for this match.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.HarpVisor); }
        }

        internal static ConfigEntry<KeyboardShortcut> ThermalKey;
        internal static ConfigEntry<int> ThermalWidth;
        internal static ConfigEntry<float> SpottingRange;
        internal static ConfigEntry<float> SquadRange;
        internal static ConfigEntry<bool> Diagnostic;

        // Settings on the mutator itself, where they are worth changing match to match.
        internal const string MarkerSizeId = "markerSize";
        internal const string ThermalGainId = "thermalGain";
        internal const string SpottingRangeId = "spottingRange";

        internal const float DefaultMarkerSize = 1f;
        internal const float DefaultThermalGain = 1f;
        internal const float DefaultSpottingRange = 350f;

        private const float FadeSeconds = 0.22f;
        private const float RefreshSeconds = 0.1f;
        private const float ContactFadeSeconds = 20f;
        private const float DuplicateContactRange = 25f;
        private const float ContactRange = 800f;
        private const int MaxSpotted = 24;

        // What the visor is drawn in: a cold optic blue, not one of the team colours, so its own
        // furniture never reads as a contact.
        private static readonly Color VisorColor = new Color(0.56f, 0.85f, 1f, 1f);
        private static readonly Color ContactColor = new Color(1f, 0.72f, 0.26f, 1f);

        private static readonly List<Actor> Spotted = new List<Actor>();
        private static readonly List<Actor> Team = new List<Actor>();
        private static readonly List<Lltb.KnownContact> Contacts = new List<Lltb.KnownContact>();
        private static readonly Dictionary<int, float> FirstSeen = new Dictionary<int, float>();

        private static float _nextRefresh;
        private static float _markerSize = DefaultMarkerSize;

        private static GUIStyle _tagStyle;
        private static GUIStyle _nameStyle;
        private static GUIStyle _chromeStyle;
        private static float _styleScale = -1f;

        internal static float MarkerSize
        {
            get { return Mutators.Range(Mutators.Feature.HarpVisor, MarkerSizeId, DefaultMarkerSize); }
        }

        internal static float ThermalGain
        {
            get { return Mutators.Range(Mutators.Feature.HarpVisor, ThermalGainId, DefaultThermalGain); }
        }

        private static float SpotRange
        {
            get { return Mutators.Range(Mutators.Feature.HarpVisor, SpottingRangeId, DefaultSpottingRange); }
        }

        internal static void Reset()
        {
            Spotted.Clear();
            Team.Clear();
            Contacts.Clear();
            FirstSeen.Clear();
            _nextRefresh = 0f;
            ResetThermal();
        }

        /// <summary>Every frame, from <see cref="HudRunner.Update"/>.</summary>
        internal static void Tick()
        {
            if (!On || GameManager.instance == null)
            {
                Spotted.Clear();
                Team.Clear();
                Contacts.Clear();
                TickThermal();
                return;
            }

            ReadKey();

            if (Time.time >= _nextRefresh)
            {
                _nextRefresh = Time.time + RefreshSeconds;
                Refresh();
            }

            TickThermal();
        }

        private static void ReadKey()
        {
            if (GameManager.IsSpectating() || LocalPlayer.controller == null)
            {
                return;
            }

            // The loadout screen is the player picking weapons, not fighting; a key pressed there
            // belongs to the game.
            if (LoadoutUi.instance != null && LoadoutUi.IsOpen())
            {
                return;
            }

            if (ThermalKey.Value.IsDown())
            {
                ToggleThermal();
            }
        }

        /// <summary>
        /// Rebuilds the three lists the overlay draws from. The ray tests that decide what the player
        /// can actually see are the expensive part, so they run at <see cref="RefreshSeconds"/>, not
        /// every frame; the drawing re-projects the same actors every frame, so nothing lags.
        /// </summary>
        private static void Refresh()
        {
            Spotted.Clear();
            Team.Clear();
            Contacts.Clear();
            ClearHotSpots();
            FirstSeenCleanup();

            var player = LocalPlayer.actor;
            var camera = LocalPlayer.GetCurrentCameraIncludeSpectator();
            if (player == null || player.dead || camera == null || ActorManager.instance == null ||
                ActorManager.instance.actors == null)
            {
                return;
            }

            Vector3 eye = camera.transform.position;
            float squadRange = SquadRange.Value;

            // The fire team, not every friendly on the map: this is the squad's picture, and marking
            // twenty friendlies would bury the two that matter.
            var squad = LocalPlayer.squad;
            if (squad != null && squadRange > 0f)
            {
                var members = squad.members;
                for (int i = 0; i < members.Count; i++)
                {
                    var member = members[i];
                    var actor = member != null ? member.actor : null;
                    if (actor == null || actor.dead || actor == player)
                    {
                        continue;
                    }

                    if (Vector3.Distance(eye, actor.Position()) <= squadRange)
                    {
                        Team.Add(actor);
                    }
                }
            }

            var actors = ActorManager.instance.actors;
            float spotRange = SpotRange;

            for (int i = 0; i < actors.Count; i++)
            {
                var actor = actors[i];
                if (actor == null || actor.dead || actor.team == player.team || spotRange <= 0f)
                {
                    continue;
                }

                Vector3 at = actor.CenterPosition();
                if (Vector3.Distance(eye, at) > spotRange)
                {
                    continue;
                }

                // The game's own line test, so a target in a building or behind a hill is not marked.
                if (!ActorManager.CanSeeRayTest(player, actor, eye, at))
                {
                    continue;
                }

                Spotted.Add(actor);
                if (!FirstSeen.ContainsKey(actor.actorIndex))
                {
                    FirstSeen[actor.actorIndex] = Time.time;
                }
            }

            // Nearest first, and only the nearest few: a big battle can put thirty men inside the
            // spotting range, and drawing all of them buries the ones the player is fighting.
            if (Spotted.Count > MaxSpotted)
            {
                Spotted.Sort((a, b) =>
                    Vector3.Distance(eye, a.CenterPosition()).CompareTo(
                        Vector3.Distance(eye, b.CenterPosition())));
                Spotted.RemoveRange(MaxSpotted, Spotted.Count - MaxSpotted);
            }

            // Feature 7's picture of the enemy: what the squad knows but the player may not see.
            if (Lltb.On)
            {
                Lltb.CollectContacts(Contacts);
            }

            // Thermal only needs to know where the bodies are while it is actually running.
            if (ThermalOn)
            {
                CollectHotSpots(camera);
            }
        }

        private static void FirstSeenCleanup()
        {
            if (FirstSeen.Count == 0)
            {
                return;
            }

            var keep = new List<int>(Spotted.Count);
            for (int i = 0; i < Spotted.Count; i++)
            {
                keep.Add(Spotted[i].actorIndex);
            }

            var stale = new List<int>();
            foreach (var pair in FirstSeen)
            {
                if (!keep.Contains(pair.Key) && Time.time - pair.Value > 2f)
                {
                    stale.Add(pair.Key);
                }
            }

            for (int i = 0; i < stale.Count; i++)
            {
                FirstSeen.Remove(stale[i]);
            }
        }

        // ------------------------------------------------------------------ drawing

        /// <summary>Draws the visor. Called from <see cref="HudRunner"/>'s OnGUI.</summary>
        internal static void Draw()
        {
            if (!On)
            {
                return;
            }

            // GameManager.instance is null in the main menu, and gameModeParameters is null until a
            // level starts; IsSpectating dereferences it, so guard both.
            if (GameManager.instance == null || GameManager.GameParameters() == null ||
                GameManager.IsSpectating())
            {
                return;
            }

            if (IngameUI.instance == null || !IngameUI.IsVisible())
            {
                return;
            }

            var player = LocalPlayer.actor;
            var camera = LocalPlayer.GetCurrentCameraIncludeSpectator();
            if (player == null || player.dead || camera == null)
            {
                return;
            }

            float scale = Mathf.Clamp(Screen.height / 1080f, 0.75f, 2f);
            EnsureStyles(scale);

            _markerSize = Mathf.Max(MarkerSize, 0.1f);

            // The weapon first: thermal has to cover it too, and it is composited as an image rather
            // than blitted, so it lands here rather than in the camera pass.
            DrawGun();

            DrawChrome(scale);
            DrawSpotted(camera, scale);
            DrawTeam(camera, player, scale);
            DrawContacts(camera, scale);
        }

        private static void DrawChrome(float scale)
        {
            float inset = 26f * scale;
            float arm = 44f * scale;
            float thickness = 2f * scale;
            var colour = VisorColor;
            colour.a = 0.34f;

            var corners = new[]
            {
                new Vector2(inset, inset),
                new Vector2(Screen.width - inset, inset),
                new Vector2(inset, Screen.height - inset),
                new Vector2(Screen.width - inset, Screen.height - inset)
            };

            var previous = GUI.color;
            GUI.color = colour;
            for (int i = 0; i < corners.Length; i++)
            {
                float x = corners[i].x;
                float y = corners[i].y;
                float dx = i % 2 == 0 ? 1f : -1f;
                float dy = i < 2 ? 1f : -1f;

                float left = dx > 0f ? x : x - arm;
                float top = dy > 0f ? y : y - thickness;
                float side = dx > 0f ? x : x - thickness;
                float tall = dy > 0f ? y : y - arm;

                GUI.DrawTexture(new Rect(left, top, arm, thickness), Texture2D.whiteTexture);
                GUI.DrawTexture(new Rect(side, tall, thickness, arm), Texture2D.whiteTexture);
            }

            GUI.color = previous;

            // Top right, clear of the compass in the middle and the squad bar bottom left.
            string status = ThermalOn ? "HARP VISOR - THERMAL" : "HARP VISOR";
            HudStyle.Text(new Rect(Screen.width - 300f * scale, 76f * scale, 276f * scale, 22f * scale),
                          status, _chromeStyle,
                          ThermalOn ? VisorColor : new Color(1f, 1f, 1f, 0.72f),
                          HudStyle.Outline(scale));
        }

        private static void DrawSpotted(Camera camera, float scale)
        {
            Vector3 eye = camera.transform.position;

            for (int i = 0; i < Spotted.Count; i++)
            {
                var actor = Spotted[i];
                if (actor == null || actor.dead)
                {
                    continue;
                }

                Vector3 at = actor.CenterPosition();
                Vector3 point = camera.WorldToScreenPoint(at);
                if (point.z <= 0.01f)
                {
                    continue;
                }

                float distance = Vector3.Distance(eye, at);
                float half = HalfSize(camera, distance, scale);
                var centre = new Vector2(point.x, Screen.height - point.y);

                if (centre.x < -half || centre.x > Screen.width + half ||
                    centre.y < -half || centre.y > Screen.height + half)
                {
                    continue;
                }

                var colour = HudStyle.TeamColor(actor.team);
                colour.a = Fade(actor);
                if (colour.a <= 0.01f)
                {
                    continue;
                }

                Bracket(centre, half, 2f * scale, colour, HudStyle.Outline(scale));
                HudStyle.Text(
                    new Rect(centre.x - 60f * scale, centre.y + half + 2f * scale, 120f * scale,
                             16f * scale),
                    Metres(distance), _tagStyle, colour, HudStyle.Outline(scale));
            }
        }

        private static void DrawTeam(Camera camera, Actor player, float scale)
        {
            Vector3 eye = camera.transform.position;

            for (int i = 0; i < Team.Count; i++)
            {
                var actor = Team[i];
                if (actor == null || actor.dead || actor == player)
                {
                    continue;
                }

                Vector3 at = actor.CenterPosition() + Vector3.up * 0.4f;
                float distance = Vector3.Distance(eye, at);
                string label = NameOf(actor) + "  " + Metres(distance);
                var colour = HudStyle.TeamColor(actor.team);
                colour.a = 0.92f;

                Vector3 point = camera.WorldToScreenPoint(at);
                if (point.z > 0.01f)
                {
                    var centre = new Vector2(point.x, Screen.height - point.y);
                    if (centre.x >= 0f && centre.x <= Screen.width &&
                        centre.y >= 0f && centre.y <= Screen.height)
                    {
                        Diamond(centre, 4f * scale, colour, HudStyle.Outline(scale));
                        HudStyle.Text(new Rect(centre.x - 90f * scale, centre.y + 7f * scale,
                                               180f * scale, 16f * scale),
                                      label, _nameStyle, colour, HudStyle.Outline(scale));
                        continue;
                    }
                }

                Edge(camera, at, label, colour, scale);
            }
        }

        private static void DrawContacts(Camera camera, float scale)
        {
            if (Contacts.Count == 0)
            {
                return;
            }

            Vector3 eye = camera.transform.position;
            float now = Time.time;

            for (int i = 0; i < Contacts.Count; i++)
            {
                var contact = Contacts[i];
                if (!contact.Located)
                {
                    continue; // heard, not placed: nothing to put on the screen
                }

                Vector3 at = contact.Position + Vector3.up * 0.9f;
                float distance = Vector3.Distance(eye, at);
                if (distance > ContactRange || Covered(at))
                {
                    continue;
                }

                float age = Mathf.Clamp01(1f - (now - contact.Seen) / ContactFadeSeconds);
                if (age <= 0.02f)
                {
                    continue;
                }

                Vector3 point = camera.WorldToScreenPoint(at);
                if (point.z <= 0.01f)
                {
                    continue;
                }

                var centre = new Vector2(point.x, Screen.height - point.y);
                if (centre.x < 0f || centre.x > Screen.width || centre.y < 0f ||
                    centre.y > Screen.height)
                {
                    continue;
                }

                var colour = ContactColor;
                colour.a = age * 0.85f;
                float half = HalfSize(camera, distance, scale) * 1.25f;

                Dashed(centre, half, 1.5f * scale, colour, HudStyle.Outline(scale));
                HudStyle.Text(new Rect(centre.x - 70f * scale, centre.y + half + 2f * scale,
                                       140f * scale, 16f * scale),
                              "LAST " + Metres(distance), _tagStyle, colour,
                              HudStyle.Outline(scale));
            }
        }

        /// <summary>Whether a contact is already covered by an enemy the player can see.</summary>
        private static bool Covered(Vector3 at)
        {
            for (int i = 0; i < Spotted.Count; i++)
            {
                var actor = Spotted[i];
                if (actor != null && !actor.dead &&
                    Vector3.Distance(actor.CenterPosition(), at) <= DuplicateContactRange)
                {
                    return true;
                }
            }

            return false;
        }

        // ------------------------------------------------------------------ primitives

        /// <summary>Half the bracket's side: a standing actor's projected height, clamped.</summary>
        private static float HalfSize(Camera camera, float distance, float scale)
        {
            float perMetre = Screen.height /
                             (2f * Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad) *
                              Mathf.Max(distance, 1f));
            float half = 0.9f * perMetre * _markerSize;
            return Mathf.Clamp(half, 11f * scale, 240f * scale);
        }

        /// <summary>Four corner ticks, the way a target designator marks a man.</summary>
        private static void Bracket(Vector2 centre, float half, float thickness, Color colour, float outline)
        {
            float arm = Mathf.Max(half * 0.55f, 4f);
            float x0 = centre.x - half;
            float x1 = centre.x + half;
            float y0 = centre.y - half;
            float y1 = centre.y + half;

            HudStyle.Bar(new Rect(x0, y0, arm, thickness), colour, outline);
            HudStyle.Bar(new Rect(x0, y0, thickness, arm), colour, outline);

            HudStyle.Bar(new Rect(x1 - arm, y0, arm, thickness), colour, outline);
            HudStyle.Bar(new Rect(x1 - thickness, y0, thickness, arm), colour, outline);

            HudStyle.Bar(new Rect(x0, y1 - thickness, arm, thickness), colour, outline);
            HudStyle.Bar(new Rect(x0, y1 - arm, thickness, arm), colour, outline);

            HudStyle.Bar(new Rect(x1 - arm, y1 - thickness, arm, thickness), colour, outline);
            HudStyle.Bar(new Rect(x1 - thickness, y1 - arm, thickness, arm), colour, outline);
        }

        /// <summary>A last-known contact, drawn as broken corner ticks so it reads as stale.</summary>
        private static void Dashed(Vector2 centre, float half, float thickness, Color colour, float outline)
        {
            float arm = Mathf.Max(half * 0.45f, 3f);
            float gap = arm * 0.45f;
            float x0 = centre.x - half;
            float x1 = centre.x + half;
            float y0 = centre.y - half;
            float y1 = centre.y + half;

            for (int side = 0; side < 4; side++)
            {
                bool right = side == 1 || side == 3;
                bool bottom = side >= 2;
                float x = right ? x1 - arm : x0;
                float y = bottom ? y1 - thickness : y0;
                HudStyle.Bar(new Rect(x, y, arm - gap, thickness), colour, outline);

                float vx = right ? x1 - thickness : x0;
                float vy = bottom ? y1 - arm : y0;
                HudStyle.Bar(new Rect(vx, vy, thickness, arm - gap), colour, outline);
            }
        }

        private static void Diamond(Vector2 centre, float half, Color colour, float outline)
        {
            HudStyle.Bar(new Rect(centre.x - half, centre.y - 1f, half * 2f, 2f), colour, outline);
            HudStyle.Bar(new Rect(centre.x - 1f, centre.y - half, 2f, half * 2f), colour, outline);
        }

        /// <summary>
        /// A tick on the screen edge in the direction of something off screen, with its label pulled
        /// back inside the frame.
        /// </summary>
        private static void Edge(Camera camera, Vector3 world, string label, Color colour, float scale)
        {
            Vector3 local = camera.transform.InverseTransformPoint(world);
            var direction = new Vector2(local.x, local.y);
            if (local.z < 0f)
            {
                direction = -direction; // behind the camera projects to the wrong side
            }

            if (direction.sqrMagnitude < 0.0001f)
            {
                direction = Vector2.up;
            }

            direction.Normalize();

            float margin = 40f * scale;
            float halfWidth = Screen.width * 0.5f - margin;
            float halfHeight = Screen.height * 0.5f - margin;
            float reach = Mathf.Min(
                halfWidth / Mathf.Max(Mathf.Abs(direction.x), 0.0001f),
                halfHeight / Mathf.Max(Mathf.Abs(direction.y), 0.0001f));

            var at = new Vector2(Screen.width * 0.5f + direction.x * reach,
                                 Screen.height * 0.5f - direction.y * reach);

            HudStyle.Bar(new Rect(at.x - 5f * scale, at.y - 1.5f * scale, 10f * scale, 3f * scale),
                         colour, HudStyle.Outline(scale));

            // Push the label toward the middle of the screen so it stays on it.
            float textWidth = 150f * scale;
            float x = Mathf.Clamp(at.x - textWidth * 0.5f, 4f, Screen.width - textWidth - 4f);
            float y = direction.y > 0f ? at.y + 4f * scale : at.y - 20f * scale;
            HudStyle.Text(new Rect(x, y, textWidth, 16f * scale), label, _nameStyle, colour,
                          HudStyle.Outline(scale));
        }

        // ------------------------------------------------------------------ small helpers

        private static float Fade(Actor actor)
        {
            float since;
            if (!FirstSeen.TryGetValue(actor.actorIndex, out since))
            {
                return 0f;
            }

            return Mathf.Clamp01((Time.time - since) / FadeSeconds);
        }

        private static string NameOf(Actor actor)
        {
            return string.IsNullOrEmpty(actor.name) ? "Squadmate" : actor.name;
        }

        private static string Metres(float distance)
        {
            if (distance < 1000f)
            {
                return Mathf.RoundToInt(distance).ToString(CultureInfo.InvariantCulture) + "m";
            }

            return (distance / 1000f).ToString("0.0", CultureInfo.InvariantCulture) + "km";
        }

        private static void EnsureStyles(float scale)
        {
            if (Mathf.Abs(scale - _styleScale) < 0.01f && HudStyle.IsCurrent(_tagStyle))
            {
                return;
            }

            _styleScale = scale;
            _tagStyle = HudStyle.Label(15f * scale, TextAnchor.UpperCenter);
            _nameStyle = HudStyle.Label(15f * scale, TextAnchor.UpperLeft);
            _chromeStyle = HudStyle.Label(15f * scale, TextAnchor.MiddleRight);
        }
    }
}
