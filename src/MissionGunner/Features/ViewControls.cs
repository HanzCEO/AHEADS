using HarmonyLib;
using UnityEngine;

namespace MissionGunner
{
    internal static class ViewControls
    {
        internal const string HideCombatHudId = "hideCombatHud";
        internal const string HorizonId = "horizonStabilization";
        internal const string CasualtyViewId = "firstPersonCasualty";
        private const Mutators.Feature Feature = Mutators.Feature.ViewControls;

        private static FpsActorController _casualtyView;
        private static Camera _viewCamera;
        private static Quaternion _baseRotation;
        private static Vector3 _basePosition;
        private static Vector2 _look;
        private static bool _readingAxis;
        private static Texture2D _casualtyMask;

        internal static bool On { get { return Mutators.Active(Feature); } }

        internal static void Attach()
        {
            Camera.onPreCull += BeforeCamera;
            Camera.onPostRender += AfterCamera;
        }

        internal static void Detach()
        {
            Camera.onPreCull -= BeforeCamera;
            Camera.onPostRender -= AfterCamera;
            Reset();
        }

        internal static void Reset()
        {
            RestoreCamera();
            _casualtyView = null;
            _look = Vector2.zero;
            if (_casualtyMask != null) { Object.Destroy(_casualtyMask); }
            _casualtyMask = null;
        }

        private static bool Freelook
        {
            get
            {
                var actor = LocalPlayer.actor;
                var fps = LocalPlayer.controller;
                return On && actor != null && fps != null && !actor.dead && !actor.fallenOver && !actor.IsSeated() &&
                    !actor.IsOnLadder() && !actor.IsAiming() && fps.fpCamera != null && fps.fpCamera.enabled &&
                    Application.isFocused && HudLayers.GameplayInputAvailable && AheadsInput.Held(AheadsInput.Action.Freelook);
            }
        }

        private static bool CasualtyView
        {
            get
            {
                return NerveSystem.On && Mutators.Bool(Mutators.Feature.NerveSystem, CasualtyViewId, true) &&
                    Injuries.IsDowned(LocalPlayer.actor);
            }
        }

        internal static void Tick()
        {
            var fps = LocalPlayer.controller;
            if (CasualtyView && fps != null && fps.actor != null && !fps.actor.dead && fps.actor.fallenOver &&
                !fps.IsUsingOverrideCamera())
            {
                if (fps.tpCamera != null && fps.tpCamera.enabled) { fps.FirstPersonCamera(); }
                _casualtyView = fps;
            }
            else if (_casualtyView != null)
            {
                if (_casualtyView.actor != null && !_casualtyView.actor.dead && _casualtyView.actor.fallenOver &&
                    !_casualtyView.IsUsingOverrideCamera()) { _casualtyView.ThirdPersonCamera(); }
                _casualtyView = null;
            }

            if (!Freelook)
            {
                _look = Vector2.MoveTowards(_look, Vector2.zero, 440f * Time.unscaledDeltaTime);
                return;
            }
            _readingAxis = true;
            try
            {
                _look.x = Mathf.Clamp(_look.x - SteelInput.GetAxis(SteelInput.KeyBinds.AimX), -110f, 110f);
                _look.y = Mathf.Clamp(_look.y - SteelInput.GetAxis(SteelInput.KeyBinds.AimY), -55f, 55f);
            }
            finally { _readingAxis = false; }
        }

        private static void BeforeCamera(Camera camera)
        {
            var fps = LocalPlayer.controller;
            if (fps == null || fps.actor == null || fps.actor.dead ||
                (camera != fps.fpCamera && camera != fps.fpViewModelCamera)) { return; }
            RestoreCamera();
            Transform transform = camera.transform;
            if (CasualtyView && fps.actor.fallenOver && fps.actor.ragdoll != null && fps.actor.ragdoll.IsRagdoll())
            {
                Transform head = null;
                try { head = fps.actor.ragdoll.HumanBoneTransformRagdoll(HumanBodyBones.Head); }
                catch (System.Collections.Generic.KeyNotFoundException) { }
                if (head != null)
                {
                    SaveCamera(camera);
                    transform.position = head.position + Vector3.up * 0.12f;
                }
                return;
            }

            if (fps.actor.IsSeated() || fps.actor.IsOnLadder() || fps.actor.fallenOver || fps.IsUsingOverrideCamera()) { return; }
            Quaternion view = ViewRotation(fps, transform.rotation);
            Vector3 offset = camera != fps.fpCamera ? WeaponHandling.BlindViewModelOffset(fps, camera, view) : Vector3.zero;
            if (view.Equals(transform.rotation) && offset == Vector3.zero) { return; }
            SaveCamera(camera);
            transform.SetPositionAndRotation(_basePosition + offset, view);
        }

        private static Quaternion ViewRotation(FpsActorController fps, Quaternion view)
        {
            float stabilization = !On || fps.actor.IsAiming() ? 0f : Mutators.Range(Feature, HorizonId, 0.65f);
            Vector2 look = On ? _look : Vector2.zero;
            if (stabilization <= 0f && look.sqrMagnitude < 0.001f) { return view; }

            view *= Quaternion.Euler(look.y, look.x, 0f);
            Vector3 forward = view * Vector3.forward;
            if (stabilization > 0f && Mathf.Abs(forward.y) < 0.997f)
            {
                view = Quaternion.Slerp(view, Quaternion.LookRotation(forward, Vector3.up), stabilization);
            }
            return view;
        }

        internal static Vector3 BlindMuzzleWorldPosition(FpsActorController fps, Vector3 muzzlePosition)
        {
            var modelCamera = fps.fpViewModelCamera;
            var worldCamera = fps.fpCamera;
            if (modelCamera == null || !modelCamera.enabled || modelCamera == worldCamera || worldCamera == null)
            {
                return muzzlePosition;
            }

            Transform model = modelCamera.transform;
            Quaternion modelView = ViewRotation(fps, model.rotation);
            Vector3 offset = WeaponHandling.BlindViewModelOffset(fps, modelCamera, modelView);
            if (offset == Vector3.zero) { return muzzlePosition; }

            // Project as if the model camera were in its render pose without moving either camera.
            Vector3 modelPoint = Quaternion.Inverse(modelView) * (muzzlePosition - model.position - offset);
            Vector3 screenPoint = modelCamera.WorldToScreenPoint(model.position + model.rotation * modelPoint);
            if (screenPoint.z <= modelCamera.nearClipPlane) { return muzzlePosition; }

            Transform world = worldCamera.transform;
            Quaternion worldView = ViewRotation(fps, world.rotation);
            // Match the barrel tip on screen at the original world muzzle depth.
            screenPoint.z = Vector3.Dot(muzzlePosition - world.position, worldView * Vector3.forward);
            if (screenPoint.z <= worldCamera.nearClipPlane) { return muzzlePosition; }

            Vector3 worldPoint = worldCamera.ScreenToWorldPoint(screenPoint);
            return world.position + worldView * (Quaternion.Inverse(world.rotation) * (worldPoint - world.position));
        }

        private static void SaveCamera(Camera camera)
        {
            _viewCamera = camera;
            _baseRotation = camera.transform.rotation;
            _basePosition = camera.transform.position;
        }

        private static void AfterCamera(Camera camera)
        {
            if (camera == _viewCamera) { RestoreCamera(); }
        }

        private static void RestoreCamera()
        {
            if (_viewCamera != null)
            {
                _viewCamera.transform.SetPositionAndRotation(_basePosition, _baseRotation);
            }
            _viewCamera = null;
        }

        internal static void DrawDowned()
        {
            if (Event.current.type != EventType.Repaint || !CasualtyView) { return; }
            if (_casualtyMask == null)
            {
                const int size = 48;
                var pixels = new Color32[size * size];
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        float xx = (x + 0.5f) / size * 2f - 1f;
                        float yy = (y + 0.5f) / size * 2f - 1f;
                        float edge = Mathf.Clamp01((xx * xx * 0.7f + yy * yy * 1.4f - 0.15f) / 1.05f);
                        pixels[y * size + x] = new Color32(8, 3, 3, (byte)(55 + edge * 179));
                    }
                }
                _casualtyMask = new Texture2D(size, size, TextureFormat.RGBA32, false)
                    { hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp };
                _casualtyMask.SetPixels32(pixels);
                _casualtyMask.Apply(false, true);
            }
            GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), _casualtyMask);
        }

        [HarmonyPatch(typeof(SteelInput), "GetAxis")]
        private static class FreeAimPatch
        {
            private static void Postfix(SteelInput.KeyBinds input, ref float __result)
            {
                if (!_readingAxis && (input == SteelInput.KeyBinds.AimX || input == SteelInput.KeyBinds.AimY) && Freelook)
                {
                    __result = 0f;
                }
            }
        }

        [HarmonyPatch(typeof(IngameUI), "ElementIsVisible")]
        private static class CombatHudPatch
        {
            private static void Postfix(IngameUI.UIElement element, ref bool __result)
            {
                if (__result && (element == IngameUI.UIElement.DamageDirectionInfo || element == IngameUI.UIElement.KillFeed) &&
                    On && Mutators.Bool(Feature, HideCombatHudId, false))
                {
                    __result = false;
                }
            }
        }
    }
}
