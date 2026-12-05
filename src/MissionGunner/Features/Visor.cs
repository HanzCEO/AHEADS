using System.Collections.Generic;
using System.Globalization;
using BepInEx.Configuration;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>Harp Visor: scope-native markers and team contact cues.</summary>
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

        private const int MaxPings = 4;
        private const float PingRing = 14f;

        private static readonly List<Actor> Spotted = new List<Actor>();
        private static readonly List<Actor> Team = new List<Actor>();
        private static readonly HashSet<int> Shared = new HashSet<int>();
        private static readonly Dictionary<int, float> FirstSeen = new Dictionary<int, float>();
        private static readonly List<int> Stale = new List<int>();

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
            if (!On || player == null || player.dead || player.team < 0 || player.team > 1 || PlayerView.Spectating())
            {
                Spotted.Clear();
                Team.Clear();
                Shared.Clear();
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
            if (Time.time < _nextRefresh || SquadMap.MapOpen) { return; }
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
                bool shared = SquadPerception.HasFreshBotContact(player.team, actor);
                Vector3 at = actor.CenterPosition();
                float reach = shared ? Mathf.Max(range, SquadRange.Value) : range;
                if ((at - eye).sqrMagnitude > reach * reach || !InView(camera, at) ||
                    !actor.CanBeSeen(true) || !SightRules.Visible(player, actor, eye)) { continue; }
                Spotted.Add(actor);
                if (shared) { Shared.Add(actor.actorIndex); }
                SquadPerception.Observe(player, actor);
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

        private static void DrawPings(Camera camera, Actor player, float scale, bool scoped)
        {
            Vector3 origin = player.Position();
            float now = Time.time;
            int drawn = 0;
            SquadPerception.Contact edgeContact = null;
            float edgeDistance = SquadPerception.NearbyRangeSquared;
            foreach (var contact in SquadPerception.Contacts(player.team))
            {
                if (!contact.FreshFor(player.team, now) || now - contact.BotSeen >= SquadPerception.ContactSeconds ||
                    Spotted.Contains(contact.Target)) { continue; }

                float distance = (contact.Position - origin).sqrMagnitude;
                if (distance > SquadPerception.NearbyRangeSquared) { continue; }

                Vector3 view = camera.WorldToViewportPoint(contact.Position);
                if (!scoped && view.z > 0f && view.x > 0.03f && view.x < 0.97f &&
                    view.y > 0.03f && view.y < 0.97f)
                {
                    if (drawn < MaxPings)
                    {
                        DrawPing(contact, new Vector2(view.x * Screen.width, (1f - view.y) * Screen.height),
                            Mathf.Sqrt(distance), now, scale);
                        drawn++;
                    }
                }
                else if (distance <= edgeDistance)
                {
                    edgeContact = contact;
                    edgeDistance = distance;
                }
            }

            if (edgeContact == null) { return; }

            // Behind the camera, use its local bearing so the cue stays on the correct side.
            Vector3 local = camera.transform.InverseTransformPoint(edgeContact.Position);
            var direction = new Vector2(local.x, -local.y);
            if (direction.sqrMagnitude < 0.0001f) { direction = Vector2.down; }
            var halfSize = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
            float inset = 32f * scale;
            var edge = new Vector2(Mathf.Max(1f, halfSize.x - inset), Mathf.Max(1f, halfSize.y - inset));
            float stretch = Mathf.Max(Mathf.Abs(direction.x) / edge.x, Mathf.Abs(direction.y) / edge.y);
            DrawPing(edgeContact, halfSize + direction / stretch, Mathf.Sqrt(edgeDistance), now, scale);
        }

        private static void DrawPing(SquadPerception.Contact contact, Vector2 at, float range, float now, float scale)
        {
            float fade = 1f - (now - contact.BotSeen) / SquadPerception.ContactSeconds;
            var colour = HudStyle.TeamColor(contact.Target.team);
            colour.a = fade * 0.9f;
            float radius = Mathf.Lerp(PingRing * 0.4f, PingRing, fade) * scale;
            DrawRing(at.x, at.y, radius, 2f * scale, colour);

            float labelWidth = 52f * scale;
            float gap = radius + 4f * scale;
            float labelX = at.x + gap;
            if (labelX + labelWidth > Screen.width) { labelX = at.x - gap - labelWidth; }
            colour.a = fade * 0.75f;
            HudStyle.Text(new Rect(labelX, at.y - 7f * scale, labelWidth, 14f * scale),
                Mathf.RoundToInt(range).ToString(CultureInfo.InvariantCulture) + "m", _tagStyle, colour, 0f);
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
            if (Event.current.type != EventType.Repaint || !On || PlayerView.Spectating() ||
                IngameUI.instance == null || SquadMap.MapOpen) { return; }
            var player = LocalPlayer.actor;
            var camera = PlayerView.Current();
            if (player == null || player.dead || player.team < 0 || player.team > 1 || camera == null) { return; }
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

            bool scoped = PlayerView.Scope() != null;
            DrawPings(camera, player, scale, scoped);
            if (scoped) { return; }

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
