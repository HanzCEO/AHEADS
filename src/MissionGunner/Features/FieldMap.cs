using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace MissionGunner
{
    internal static class FieldMap
    {
        internal const string ReplaceId = "replaceStockMap";
        private const Mutators.Feature Feature = Mutators.Feature.FieldMap;
        private static FpsActorController _controller;
        private static bool _previousCursor;
        private static int _closedFrame = -1;
        private static GUIStyle _heading;
        private static GUIStyle _detail;
        private static string _feedback;
        private static float _feedbackUntil;
        internal static bool Open { get { return _controller != null; } }

        internal static bool UsesGameMapKey { get { return Mutators.Bool(Feature, ReplaceId, true); } }

        private static bool Replace
        {
            get
            {
                var player = LocalPlayer.actor;
                return player != null && !player.dead && Mutators.Active(Feature) &&
                    UsesGameMapKey && AheadsInput.IsBound(AheadsInput.Action.FieldMap) && !PlayerView.Spectating();
            }
        }

        internal static Rect MapRect()
        {
            Rect safe = Screen.safeArea;
            float side = Mathf.Min(safe.width - 64f, safe.height - 154f);
            return new Rect(safe.center.x - side * 0.5f, Screen.height - safe.center.y - side * 0.5f,
                side, side);
        }

        internal static bool Cancel()
        {
            if (_closedFrame == Time.frameCount) { return true; }
            if (!Open) { return false; }
            _closedFrame = Time.frameCount;
            Close();
            return true;
        }

        internal static void Close()
        {
            if (_controller != null) { _controller.unlockCursorRavenscriptOverride = _previousCursor; }
            _controller = null;
        }

        internal static void Tick()
        {
            var fps = LocalPlayer.controller;
            var actor = LocalPlayer.actor;
            if (!Mutators.Active(Feature) || fps == null || !fps.inputEnabled || actor == null || actor.dead ||
                Injuries.IsDowned(actor) || HudLayers.NativeScreen != HudScreen.Gameplay ||
                MinimapCamera.instance == null || MinimapCamera.instance.GetTexture() == null ||
                (Open && fps != _controller))
            {
                Close();
                return;
            }

            bool pressed = Application.isFocused && AheadsInput.Pressed(AheadsInput.Action.FieldMap);
            if (Open)
            {
                if (pressed || AheadsInput.Pressed(AheadsInput.Action.Dismiss)) { Cancel(); }
                return;
            }
            if (!pressed || _closedFrame == Time.frameCount || HudLayers.Foreground != HudScreen.Gameplay ||
                fps.IsCursorFree()) { return; }
            _controller = fps;
            _previousCursor = fps.unlockCursorRavenscriptOverride;
            fps.unlockCursorRavenscriptOverride = true;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
            _feedbackUntil = 0f;
        }

        internal static void Draw()
        {
            var minimap = MinimapCamera.instance;
            var player = LocalPlayer.actor;
            if (!Open || minimap == null || player == null) { return; }
            Rect map = MapRect();
            var evt = Event.current;
            bool support = AheadsInput.MatchesEvent(AheadsInput.Action.MapSupport, evt);
            if (map.Contains(evt.mousePosition) && (support || AheadsInput.MatchesEvent(AheadsInput.Action.MapHold, evt)))
            {
                SetMarker(map, evt.mousePosition, support);
                evt.Use();
            }
            if (evt.type != EventType.Repaint) { return; }
            if (_heading == null || !HudStyle.IsCurrent(_heading))
            {
                _heading = HudStyle.Label(20f, TextAnchor.MiddleLeft);
                _detail = HudStyle.Label(14f, TextAnchor.MiddleLeft);
            }

            Color color = GUI.color;
            GUI.color = new Color(0.015f, 0.035f, 0.032f, 0.78f);
            GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), Texture2D.whiteTexture);
            GUI.color = new Color(0.095f, 0.15f, 0.13f, 1f);
            GUI.DrawTexture(new Rect(map.x - 16f, map.y - 50f, map.width + 32f, map.height + 103f), Texture2D.whiteTexture);
            GUI.color = color;
            var texture = minimap.GetTexture();
            if (texture != null) { GUI.DrawTexture(map, texture); }
            var ui = MinimapUi.instance;
            if (ui != null && ui.actorBlipsRTFront != null) { GUI.DrawTexture(map, ui.actorBlipsRTFront); }
            if (ui != null && ui.playerBlipsRT != null) { GUI.DrawTexture(map, ui.playerBlipsRT); }
            DrawObjectives(map, player);

            Vector3 at = player.Position();
            string bearing = Mathf.RoundToInt(Compass.BearingOf(at, at + player.controller.FacingDirection()) % 360f).ToString("000");
            GUI.Label(new Rect(map.x, map.y - 40f, map.width, 25f), "Field map  ·  " + bearing + "°", _heading);
            string hint = Time.unscaledTime < _feedbackUntil ? _feedback : "Left-click to deploy squad  ·  Right-click for support";
            GUI.Label(new Rect(map.x, map.yMax + 10f, map.width, 22f), hint, _detail);
        }

        private static void DrawObjectives(Rect map, Actor player)
        {
            var manager = ActorManager.instance;
            if (manager == null || manager.spawnPoints == null) { return; }
            Color color = GUI.color;
            foreach (var point in manager.spawnPoints)
            {
                if (point == null) { continue; }
                Vector3 p = MinimapCamera.WorldToNormalizedPosition(point.transform.position);
                if (p.x < 0f || p.x > 1f || p.y < 0f || p.y > 1f) { continue; }
                GUI.color = point.owner < 0 ? Color.gray : point.owner == player.team ?
                    new Color(0.55f, 0.87f, 0.74f) : new Color(0.83f, 0.44f, 0.38f);
                GUI.DrawTexture(new Rect(map.x + p.x * map.width - 3f, map.yMax - p.y * map.height - 3f, 6f, 6f),
                    Texture2D.whiteTexture);
            }
            GUI.color = color;
        }

        private static void SetMarker(Rect map, Vector2 pixel, bool support)
        {
            var camera = MinimapCamera.instance.camera;
            if (camera == null) { return; }
            var ray = camera.ViewportPointToRay(new Vector3((pixel.x - map.x) / map.width, (map.yMax - pixel.y) / map.height));
            RaycastHit hit;
            bool hitGround = Physics.Raycast(ray, out hit, 5000f, 32769, QueryTriggerInteraction.Ignore);
            bool assigned = hitGround && (support ? Lltb.AssignMapSupport(hit.point) : Lltb.AssignMapPosition(hit.point));
            _feedback = assigned ? (support ? "Support position marked." : "Squad position marked.") :
                "Choose reachable ground while leading an infantry squad.";
            _feedbackUntil = Time.unscaledTime + 2.8f;
        }

        [HarmonyPatch]
        private static class NativeControlsPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(SteelInput), "GetButton");
                yield return AccessTools.Method(typeof(SteelInput), "GetButtonDown");
                yield return AccessTools.Method(typeof(SteelInput), "GetButtonUp");
            }

            private static void Postfix(SteelInput.KeyBinds input, ref bool __result)
            {
                if (!__result) { return; }
                if ((input == SteelInput.KeyBinds.Map && Replace) ||
                    (input == SteelInput.KeyBinds.Call && Lltb.OverrideVanillaCommand)) { __result = false; }
            }
        }

        [HarmonyPatch(typeof(StrategyUi), "Show")]
        private static class StrategyPatch
        {
            private static bool Prefix() { return !Replace; }
        }
    }
}
