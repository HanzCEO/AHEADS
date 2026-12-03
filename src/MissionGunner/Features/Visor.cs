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
            if (!On || player == null || player.dead || PlayerView.Spectating())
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

        internal static void Draw()
        {
            if (!On || PlayerView.Spectating() || IngameUI.instance == null || PlayerView.Scope() != null) { return; }
            var player = LocalPlayer.actor;
            var camera = PlayerView.Current();
            if (player == null || player.dead || camera == null) { return; }
            float scale = Mathf.Clamp(Screen.height / 1080f, 0.75f, 2f);
            if (_styleScale != scale || !HudStyle.IsCurrent(_tagStyle))
            {
                _styleScale = scale;
                _tagStyle = HudStyle.Label(12f * scale, TextAnchor.UpperLeft);
            }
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
                var colour = HudStyle.TeamColor(actor.team);
                colour.a = 0.6f;
                HudStyle.Bar(new Rect(x - 2f * scale, y, 4f * scale, scale), colour, 0f);
                HudStyle.Text(new Rect(x + 5f * scale, y - 6f * scale, 150f * scale, 14f * scale), actor.name, _tagStyle, colour, 0f);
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
