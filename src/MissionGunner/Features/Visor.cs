using System.Collections.Generic;
using System.Globalization;
using BepInEx.Configuration;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>Harp Visor: current, unobstructed contacts with scope-native, low-clutter markers.</summary>
    internal static class Visor
    {
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<KeyboardShortcut> ToggleKey;
        internal static ConfigEntry<float> SpottingRange;
        internal static ConfigEntry<float> SquadRange;
        internal static ConfigEntry<bool> Diagnostic;
        internal const string MarkerSizeId = "markerSize";
        internal const string SpottingRangeId = "spottingRange";
        internal const float DefaultMarkerSize = 1f;
        internal const float DefaultSpottingRange = 350f;

        internal static bool Available
        {
            get { return Enabled != null && Enabled.Value && Mutators.Active(Mutators.Feature.HarpVisor); }
        }
        internal static bool On { get { return Available && _wearing; } }
        internal static float MarkerSize
        {
            get { return Mutators.Range(Mutators.Feature.HarpVisor, MarkerSizeId, DefaultMarkerSize); }
        }

        private const int MaxSpotted = 12;
        private const float RefreshSeconds = 0.1f;

        // The contact ping: a squadmate's fresh sighting, announced where he saw it. It fades
        // over these seconds, and the ring is this many screen-percent wide at full.
        private const float PingSeconds = 2.5f;
        private const float PingRing = 14f;

        private static readonly List<Actor> Spotted = new List<Actor>();
        private static readonly List<Actor> Team = new List<Actor>();
        private static readonly HashSet<int> Shared = new HashSet<int>();
        private static readonly Dictionary<int, float> FirstSeen = new Dictionary<int, float>();
        private static readonly List<int> Stale = new List<int>();

        /// <summary>
        /// One squadmate's fresh sighting worth pinging: who, where he was seen, when the ping
        /// started. A new sighting of a *different* enemy restarts the ping; the same enemy seen
        /// again only refreshes an existing one.
        /// </summary>
        private sealed class Ping
        {
            internal Actor Target;
            internal Vector3 At;
            internal float Started;
        }

        private static readonly Dictionary<int, Ping> Pings = new Dictionary<int, Ping>();
        private static readonly List<int> StalePings = new List<int>();
        private static bool _wearing = true;
        private static float _nextRefresh;
        private static Camera _lastCamera;
        private static VisorScopeOverlay _scopeOverlay;
        private static GUIStyle _tagStyle;
        private static GUIStyle _squadTagStyle;
        private static float _styleScale = -1f;
        private static int _loggedNoCamera;

        internal static void Reset()
        {
            Spotted.Clear();
            Team.Clear();
            Shared.Clear();
            FirstSeen.Clear();
            Pings.Clear();
            if (_scopeOverlay != null) { Object.Destroy(_scopeOverlay); }
            _scopeOverlay = null;
            _lastCamera = null;
            _wearing = true;
            _nextRefresh = 0f;
            _loggedNoCamera = 0;
        }

        internal static void Tick()
        {
            var player = LocalPlayer.actor;
            var fps = LocalPlayer.controller;
            if (Available && GameManager.instance != null && player != null && !player.dead &&
                fps != null && fps.inputEnabled && !GameManager.IsPaused() && !GameManager.gameplayIsFrozen &&
                !PlayerView.Spectating() && ToggleKey.Value.IsDown())
            {
                _wearing = !_wearing;
                _nextRefresh = 0f;
            }
            if (!On || player == null || player.dead || PlayerView.Spectating())
            {
                Spotted.Clear();
                Team.Clear();
                Shared.Clear();
                Pings.Clear();
                return;
            }

            var scope = PlayerView.Scope();
            var camera = scope != null ? scope : PlayerView.Current();
            if (camera != _lastCamera)
            {
                _lastCamera = camera;
                _nextRefresh = 0f;
            }
            if (scope != null && (_scopeOverlay == null || _scopeOverlay.GetComponent<Camera>() != scope))
            {
                if (_scopeOverlay != null) { Object.Destroy(_scopeOverlay); }
                _scopeOverlay = scope.gameObject.AddComponent<VisorScopeOverlay>();
            }
            if (Time.time < _nextRefresh) { return; }
            _nextRefresh = Time.time + RefreshSeconds;
            Refresh(camera, scope != null);
        }

        private static void Refresh(Camera camera, bool scoped)
        {
            Spotted.Clear();
            Team.Clear();
            Shared.Clear();
            var player = LocalPlayer.actor;
            if (camera == null || player == null || ActorManager.instance == null || ActorManager.instance.actors == null)
            {
                if (Diagnostic.Value && _loggedNoCamera++ < 5)
                {
                    MissionGunnerPlugin.Log.LogInfo("visor: waiting for player camera");
                }
                return;
            }

            Vector3 eye = camera.transform.position;
            float range = Mutators.Range(Mutators.Feature.HarpVisor, SpottingRangeId, DefaultSpottingRange);
            if (player.IsAiming()) { range = PerceptionMath.MagnifiedRange(range, 60f, camera.fieldOfView); }
            var squad = LocalPlayer.squad;
            var actors = ActorManager.instance.actors;
            for (int i = 0; i < actors.Count; i++)
            {
                var actor = actors[i];
                if (actor == null || actor.dead || actor.team == player.team || range <= 0f) { continue; }
                bool shared = SquadPerception.HasFresh(squad, actor);
                Vector3 at = actor.CenterPosition();
                float reach = shared ? Mathf.Max(range, SquadRange.Value) : range;
                if ((at - eye).sqrMagnitude > reach * reach || !InView(camera, at) ||
                    !actor.CanBeSeen(true) || !SightRules.Visible(player, actor, eye)) { continue; }
                Spotted.Add(actor);
                if (shared) { Shared.Add(actor.actorIndex); }
                SquadPerception.Observe(squad, actor);
                if (!FirstSeen.ContainsKey(actor.actorIndex)) { FirstSeen[actor.actorIndex] = Time.time; }
            }

            // Prefer the target nearest the sight line, not the nearest man standing off to one side.
            Spotted.Sort((a, b) => AimScore(camera, a).CompareTo(AimScore(camera, b)));
            if (Spotted.Count > MaxSpotted) { Spotted.RemoveRange(MaxSpotted, Spotted.Count - MaxSpotted); }
            Stale.Clear();
            foreach (var pair in FirstSeen)
            {
                bool present = false;
                for (int i = 0; i < Spotted.Count; i++)
                {
                    if (Spotted[i].actorIndex == pair.Key) { present = true; break; }
                }
                if (!present) { Stale.Add(pair.Key); }
            }
            for (int i = 0; i < Stale.Count; i++) { FirstSeen.Remove(Stale[i]); }

            UpdatePings(squad, camera);

            if (!scoped && squad != null && squad.members != null)
            {
                for (int i = 0; i < squad.members.Count; i++)
                {
                    var member = squad.members[i];
                    var actor = member != null ? member.actor : null;
                    if (actor != null && actor != player && !actor.dead &&
                        (actor.Position() - eye).sqrMagnitude <= SquadRange.Value * SquadRange.Value) { Team.Add(actor); }
                }
            }
        }

        private static float AimScore(Camera camera, Actor actor)
        {
            Vector3 p = camera.WorldToViewportPoint(actor.CenterPosition());
            return (p.x - 0.5f) * (p.x - 0.5f) + (p.y - 0.5f) * (p.y - 0.5f);
        }

        private static bool InView(Camera camera, Vector3 at)
        {
            Vector3 p = camera.WorldToViewportPoint(at);
            return p.z > 0f && p.x >= 0f && p.x <= 1f && p.y >= 0f && p.y <= 1f;
        }

        private static bool Marker(Camera camera, Actor actor, out Vector3 point)
        {
            point = Vector3.zero;
            var player = LocalPlayer.actor;
            if (actor == null || actor.dead || player == null || player.dead ||
                !SightRules.Visible(player, actor, camera.transform.position)) { return false; }
            point = camera.WorldToViewportPoint(Concealment.EyePosition(actor) + Vector3.up * 0.2f);
            return point.z > 0f && point.x > 0.01f && point.x < 0.99f && point.y > 0.01f && point.y < 0.99f;
        }

        private static float Fade(Actor actor)
        {
            float since;
            return FirstSeen.TryGetValue(actor.actorIndex, out since) ? Mathf.Clamp01((Time.time - since) / 0.22f) * 0.65f : 0f;
        }

        /// <summary>
        /// Collects the squad's freshest sighting as a ping. The ping is keyed by the enemy, not
        /// the spotter: two squadmates seeing the same man is one contact, and the one the player
        /// can already see is left to its ordinary marker - a ping on top of a marker is noise.
        /// The ping's position is the squadmate's fixed snapshot, never the hidden actor's live
        /// position, and it is drawn whether or not the player has line of sight: that is the
        /// point of a ping, and it decays on a timer so it cannot become a wall-hack.
        /// </summary>
        private static void UpdatePings(Squad squad, Camera camera)
        {
            // Expire first: dead targets, actor-index reuse (a new life answering to the same
            // index must not inherit the old ping), and old age.
            StalePings.Clear();
            foreach (var pair in Pings)
            {
                var ping = pair.Value;
                if (ping.Target == null || ping.Target.dead || ping.Target.actorIndex != pair.Key ||
                    Time.time - ping.Started > PingSeconds)
                {
                    StalePings.Add(pair.Key);
                }
            }

            for (int i = 0; i < StalePings.Count; i++) { Pings.Remove(StalePings[i]); }

            Actor target;
            Vector3 at;
            float seen;
            if (squad != null && SquadPerception.FreshestSighting(squad, out target, out at, out seen))
            {
                Ping ping;
                if (Pings.TryGetValue(target.actorIndex, out ping))
                {
                    // Seen again: the contact is live, so the ping holds on instead of fading,
                    // and follows the newest snapshot.
                    ping.At = at;
                    ping.Started = Mathf.Max(ping.Started, Time.time - PingSeconds * 0.5f);
                }
                else if (!VisibleToPlayer(camera, target))
                {
                    // The one the player can already see is left to its ordinary marker - a
                    // ping on top of a marker is noise.
                    Pings[target.actorIndex] = new Ping { Target = target, At = at, Started = Time.time };
                }
            }
        }

        /// <summary>Whether the player's own marker already covers this enemy.</summary>
        private static bool VisibleToPlayer(Camera camera, Actor actor)
        {
            for (int i = 0; i < Spotted.Count; i++)
            {
                if (Spotted[i] == actor) { return true; }
            }
            return false;
        }

        /// <summary>
        /// The ping itself: a team-coloured ring shrinking onto the spot, with the range under
        /// it. It is drawn from the sighting snapshot, so a contact that moves does not drag the
        /// ring after him through a wall - the ring marks the ground he was seen on.
        /// </summary>
        private static void DrawPings(Camera camera, float scale)
        {
            foreach (var pair in Pings)
            {
                var ping = pair.Value;
                if (ping.Target == null || ping.Target.dead) { continue; }
                Vector3 view = camera.WorldToViewportPoint(ping.At);
                if (view.z <= 0f || view.x < 0.02f || view.x > 0.98f || view.y < 0.02f || view.y > 0.98f)
                {
                    continue;
                }

                float age = (Time.time - ping.Started) / PingSeconds;
                if (age >= 1f) { continue; }

                float x = view.x * Screen.width;
                float y = (1f - view.y) * Screen.height;
                var colour = HudStyle.TeamColor(ping.Target.team);
                colour.a = (1f - age) * 0.9f;

                // A ring drawn as four arcs of the bar primitive: outer ring shrinking, plus a
                // centre dot for the first moment so the eye goes to the right patch of ground.
                float radius = Mathf.Lerp(PingRing * 0.4f, PingRing, 1f - age) * scale;
                DrawRing(x, y, radius, 2f * scale, colour);
                if (age < 0.3f)
                {
                    colour.a = (0.3f - age) / 0.3f * 0.9f;
                    HudStyle.Bar(new Rect(x - 1.5f * scale, y - 1.5f * scale, 3f * scale, 3f * scale), colour, 0f);
                }

                float range = Vector3.Distance(camera.transform.position, ping.At);
                colour.a = (1f - age) * 0.75f;
                HudStyle.Text(new Rect(x + radius + 4f * scale, y - 7f * scale, 110f * scale, 14f * scale),
                    Mathf.RoundToInt(range).ToString(CultureInfo.InvariantCulture) + "m", _tagStyle, colour, 0f);
            }
        }

        /// <summary>A ring as 24 short radial bars - the one curve IMGUI's bars can fake cheaply.</summary>
        private static void DrawRing(float x, float y, float radius, float thickness, Color colour)
        {
            const int segments = 24;
            float step = 360f / segments;
            for (int i = 0; i < segments; i++)
            {
                float a = Mathf.Deg2Rad * (i * step);
                Vector2 at = new Vector2(x + Mathf.Sin(a) * radius, y + Mathf.Cos(a) * radius);
                HudStyle.Bar(new Rect(at.x - thickness * 0.5f, at.y - thickness * 0.5f, thickness, thickness),
                    colour, 0f);
            }
        }

        internal static void Draw()
        {
            if (!On || PlayerView.Spectating() || IngameUI.instance == null || PlayerView.Scope() != null) { return; }
            var player = LocalPlayer.actor;
            var camera = PlayerView.Current();
            if (player == null || player.dead || camera == null) { return; }
            float scale = Mathf.Clamp(Screen.height / 1080f, 0.75f, 2f);
            if (_styleScale != scale || !HudStyle.IsCurrent(_tagStyle) || !HudStyle.IsCurrent(_squadTagStyle))
            {
                _styleScale = scale;
                _tagStyle = HudStyle.Label(12f * scale, TextAnchor.UpperLeft);

                // A squadmate's tag is white and bold, not team-coloured: the squad is already a
                // band of blue on a HUD whose own friendly marks are blue, and a white tag with a
                // black outline reads against any background the fight can put behind a man.
                _squadTagStyle = HudStyle.Label(12f * scale, TextAnchor.UpperLeft);
                _squadTagStyle.fontStyle = FontStyle.Bold;
            }

            // A squadmate's fresh sighting is the one thing the visor shows that is not the
            // player's own picture, so it is drawn first and loudest.
            DrawPings(camera, scale);

            float half = Mathf.Clamp(4f * MarkerSize, 2f, 7f) * scale;
            for (int i = 0; i < Spotted.Count; i++)
            {
                var actor = Spotted[i];
                Vector3 point;
                if (!Marker(camera, actor, out point)) { continue; }
                float x = point.x * Screen.width;
                float y = (1f - point.y) * Screen.height - 6f * scale;
                float aimDistance = Vector2.Distance(new Vector2(x, y), new Vector2(Screen.width * 0.5f, Screen.height * 0.5f));
                if (player.IsAiming() && aimDistance < 26f * scale) { continue; }
                var colour = HudStyle.TeamColor(actor.team);
                colour.a = Fade(actor);
                HudStyle.Bar(new Rect(x - half, y, half * 2f, scale), colour, 0f);
                if (aimDistance > 35f * scale && aimDistance < 150f * scale)
                {
                    string range = Mathf.RoundToInt(Vector3.Distance(camera.transform.position, actor.CenterPosition())).ToString(CultureInfo.InvariantCulture) + "m";
                    HudStyle.Text(new Rect(x + half + 4f * scale, y - 6f * scale, 85f * scale, 14f * scale),
                        (Shared.Contains(actor.actorIndex) ? "S " : "") + range, _tagStyle, colour, 0f);
                }
            }
            if (player.IsAiming()) { return; } // no friendly names across an optic
            for (int i = 0; i < Team.Count; i++)
            {
                var actor = Team[i];
                Vector3 point;
                if (!Marker(camera, actor, out point)) { continue; }
                float x = point.x * Screen.width, y = (1f - point.y) * Screen.height - 6f * scale;

                // The marker bar is white like the tag: friendliness is the point of the mark,
                // and the enemy markers keep their team colour.
                var mark = new Color(1f, 1f, 1f, 0.7f);
                HudStyle.Bar(new Rect(x - 2f * scale, y, 4f * scale, scale), mark, 0f);

                // A squadmate is known by what he is, not by the codename the game generated for
                // his body: the role the fire team gave him, plus his range when he is far enough
                // away for it to matter. Close up the marker is the bar alone - the men around
                // you do not need labels.
                string label = Lltb.RoleLabel(actor);
                float distance = Vector3.Distance(camera.transform.position, actor.Position());
                if (label == null || distance > 25f)
                {
                    string range = Mathf.RoundToInt(distance)
                        .ToString(CultureInfo.InvariantCulture) + "m";
                    label = label == null ? range : label + " " + range;
                }

                if (label != null)
                {
                    var tag = new Color(1f, 1f, 1f, 0.9f);
                    HudStyle.Text(new Rect(x + 5f * scale, y - 6f * scale, 150f * scale, 14f * scale),
                        label, _squadTagStyle, tag, HudStyle.Outline(scale));
                }
            }
        }

        // Runs on the scope camera itself: the weapon's own lens material/UVs perform the final
        // projection. No guessed FOV, lens size, shader, or screen rectangle, even on modded optics.
        internal static void DrawScope(Camera camera, Material material)
        {
            if (!On || camera == null || camera != PlayerView.Scope() || material == null || PlayerView.Spectating()) { return; }
            var player = LocalPlayer.actor;
            if (player == null || player.dead || !material.SetPass(0)) { return; }
            GL.PushMatrix();
            try
            {
                GL.LoadOrtho();
                GL.Begin(GL.QUADS);
                float pixelX = 1f / Mathf.Max(1, camera.pixelWidth);
                float pixelY = 1f / Mathf.Max(1, camera.pixelHeight);
                float half = Mathf.Clamp(4f * MarkerSize, 2f, 7f) * pixelX;
                for (int i = 0; i < Spotted.Count; i++)
                {
                    var actor = Spotted[i];
                    Vector3 p;
                    if (!Marker(camera, actor, out p)) { continue; }
                    float x = p.x, y = p.y + 6f * pixelY;
                    // Preserve the sight picture around the crosshair; no numbers inside the glass.
                    if (Mathf.Abs(x - 0.5f) < 24f * pixelX && Mathf.Abs(y - 0.5f) < 24f * pixelY) { continue; }
                    var colour = HudStyle.TeamColor(actor.team);
                    colour.a = Fade(actor);
                    GL.Color(colour);
                    GL.Vertex3(x - half, y, 0f);
                    GL.Vertex3(x + half, y, 0f);
                    GL.Vertex3(x + half, y + pixelY, 0f);
                    GL.Vertex3(x - half, y + pixelY, 0f);
                }
                GL.End();
            }
            finally { GL.PopMatrix(); }
        }
    }

    internal sealed class VisorScopeOverlay : MonoBehaviour
    {
        private Material _material;
        private Camera _camera;
        private void Awake()
        {
            _camera = GetComponent<Camera>();
            var shader = Shader.Find("Hidden/Internal-Colored");
            if (shader == null) { return; }
            _material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            _material.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
            _material.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            _material.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
            _material.SetInt("_ZWrite", 0);
            _material.SetInt("_ZTest", (int)UnityEngine.Rendering.CompareFunction.Always);
        }
        private void OnPostRender() { Visor.DrawScope(_camera, _material); }
        private void OnDestroy() { if (_material != null) { Destroy(_material); } }
    }
}
