using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace MissionGunner
{
    internal static class WeaponHandling
    {
        internal const string JamId = "weaponJamChance";
        private const Mutators.Feature Feature = Mutators.Feature.WeaponHandling;
        private const int SolidMask = 32769 | (1 << 12);
        private const float BlindCoverDistance = 0.75f;

        private sealed class ActionState
        {
            internal bool Jammed;
            internal float ClearsAt;
            internal float LastShot;
            internal int Burst;
        }

        private static ConditionalWeakTable<Weapon, ActionState> _actions = new ConditionalWeakTable<Weapon, ActionState>();
        private static Weapon _steadyWeapon;
        private static Weapon _blindWeapon;
        private static float _blindProgress;
        private static int _blindFrame = -1;
        private static Weapon _posed;
        private static Transform _poseParent;
        private static Vector3 _poseOrigin;
        private static Quaternion _poseRotation;
        private static Vector3 _poseScale;
        private static Vector3 _appliedPosition;
        private static Quaternion _appliedRotation;
        private static Vector3 _appliedScale;
        private static Weapon _mirrored;
        private static Camera[] _opticCameras;
        private static Vector3[] _opticScales;
        private static Vector3[] _opticApplied;
        private static float _swayScale = 1f;
        private static int _swayFrame = -1;
        private static GUIStyle _label;

        private static bool On { get { return Mutators.Active(Feature); } }
        private static ActionState NewAction(Weapon weapon) { return new ActionState(); }

        private static Weapon ActiveSubWeapon(Actor actor)
        {
            return actor != null && actor.activeWeapon != null ? actor.activeWeapon.GetActiveSubWeapon() : null;
        }

        private static bool PersonalWeapon(Weapon weapon)
        {
            return weapon != null && weapon.user != null && !weapon.user.dead && !weapon.user.IsSeated() &&
                weapon.configuration != null && weapon.configuration.projectilePrefab != null &&
                !(weapon is MeleeWeapon) && !(weapon is ThrowableWeapon) && !weapon.IsToggleable() &&
                !weapon.IsMountedWeapon();
        }

        internal static void Reset()
        {
            RestorePose();
            ResetBlindPose();
            _steadyWeapon = null;
            _swayScale = 1f;
            _swayFrame = -1;
            _mirrored = null;
            _opticCameras = null;
            _actions = new ConditionalWeakTable<Weapon, ActionState>();
        }

        internal static void Tick()
        {
            _steadyWeapon = null;
            var player = LocalPlayer.actor;
            var weapon = ActiveSubWeapon(player);
            if (!On || !PersonalWeapon(weapon) || !weapon.unholstered || !CanUse(player) || !player.IsAiming() ||
                !AheadsInput.Held(AheadsInput.Action.SteadyAim) || Blind(weapon)) { return; }
            if (!Mutators.Active(Mutators.Feature.Stamina) || Stamina.Spend(player, Time.deltaTime * 0.085f))
            {
                _steadyWeapon = weapon;
            }
        }

        private static bool CanUse(Actor actor)
        {
            return !actor.dead && !actor.fallenOver && !actor.IsSeated() && !actor.IsOnLadder() &&
                !actor.immersedInWater && Application.isFocused && HudLayers.GameplayInputAvailable;
        }

        private static bool Blind(Weapon weapon)
        {
            if (!On || !PersonalWeapon(weapon)) { return false; }
            var actor = weapon.user;
            if (actor.fallenOver || actor.IsOnLadder() || actor.immersedInWater) { return false; }
            if (!actor.aiControlled)
            {
                return actor == LocalPlayer.actor && weapon == ActiveSubWeapon(actor) &&
                    CanPose(actor.activeWeapon, weapon, LocalPlayer.controller) && AheadsInput.Held(AheadsInput.Action.BlindFire);
            }
            if (actor.stance == Actor.Stance.Stand) { return false; }
            Vector3 forward = actor.controller.FacingDirection().ToGround().normalized;
            Vector3 at = actor.CenterPosition();
            return Physics.Linecast(at, at + forward * 0.85f, SolidMask, QueryTriggerInteraction.Ignore) &&
                !Physics.Linecast(at + Vector3.up * 0.55f, at + Vector3.up * 0.55f + forward * 0.85f,
                    SolidMask, QueryTriggerInteraction.Ignore);
        }

        private static bool Braced(Weapon weapon)
        {
            if (!PersonalWeapon(weapon) || !weapon.user.IsAiming()) { return false; }
            var muzzle = weapon.CurrentMuzzle();
            if (muzzle == null) { return false; }
            Vector3 point = muzzle.position + muzzle.forward.ToGround().normalized * 0.18f + Vector3.up * 0.14f;
            RaycastHit hit;
            return Physics.Raycast(point, Vector3.down, out hit, 0.38f, SolidMask,
                QueryTriggerInteraction.Ignore) && hit.normal.y > 0.5f;
        }

        private static bool CheckJam(ActionState state)
        {
            if (state.Jammed && state.ClearsAt > 0f && Time.time >= state.ClearsAt)
            {
                state.Jammed = false;
                state.ClearsAt = 0f;
                state.Burst = 0;
            }
            return state.Jammed;
        }

        internal static bool HasJam(Weapon weapon)
        {
            ActionState state;
            return weapon != null && On && _actions.TryGetValue(weapon, out state) && CheckJam(state);
        }

        internal static void RestoreJam(Weapon weapon, bool jammed)
        {
            if (!jammed || !On || weapon == null) { return; }
            var state = _actions.GetValue(weapon, NewAction);
            state.Jammed = true;
            state.ClearsAt = weapon.user != null && weapon.user.aiControlled ? Time.time + 2f : 0f;
        }

        internal static void UpdatePose()
        {
            RestorePose();
            var player = LocalPlayer.actor;
            var weapon = player != null && !player.dead && !player.fallenOver && !player.IsSeated() ?
                player.activeWeapon : null;
            var active = ActiveSubWeapon(player);
            var fps = LocalPlayer.controller;
            bool handling = CanPose(weapon, active, fps);
            if (!handling) { ResetBlindPose(); }
            if (weapon == null) { return; }

            bool mirror = Injuries.LeftHanded(player);
            if (!mirror && !handling) { return; }

            var transform = weapon.transform;
            _posed = weapon;
            _poseParent = transform.parent;
            _poseOrigin = transform.localPosition;
            _poseRotation = transform.localRotation;
            _poseScale = transform.localScale;

            Vector3 position = _poseOrigin;
            Quaternion rotation = _poseRotation;
            if (handling)
            {
                var camera = fps.fpCamera;
                var view = camera.transform;
                bool raising = AheadsInput.Held(AheadsInput.Action.BlindFire);
                float raised = UpdateBlindPose(active, raising);
                if (raised > 0f)
                {
                    Vector3 lift = (view.up * 0.18f + view.right * (mirror ? 0.06f : -0.06f)) * raised;
                    position += _poseParent != null ? _poseParent.InverseTransformVector(lift) : lift;
                }

                Quaternion sway = Sway(player, active, !raising && raised <= 0f && player.IsAiming(), camera.fieldOfView);
                Quaternion worldSway = view.rotation * sway * Quaternion.Inverse(view.rotation);
                Quaternion parentRotation = _poseParent != null ? _poseParent.rotation : Quaternion.identity;
                rotation = Quaternion.Inverse(parentRotation) * worldSway * parentRotation * rotation;

                // Pivot at the eye so both sights move together, independent of the weapon model's origin.
                Vector3 worldPosition = _poseParent != null ? _poseParent.TransformPoint(position) : position;
                Vector3 eyeOffset = worldPosition - view.position;
                Vector3 shift = worldSway * eyeOffset - eyeOffset;
                position += _poseParent != null ? _poseParent.InverseTransformVector(shift) : shift;
            }
            transform.localPosition = _appliedPosition = position;
            transform.localRotation = rotation;
            _appliedRotation = transform.localRotation;
            transform.localScale = _appliedScale = new Vector3(mirror ? -_poseScale.x : _poseScale.x, _poseScale.y, _poseScale.z);
            if (mirror) { MirrorOptic(weapon); }
        }

        /// <summary>
        /// The left-handed pose is a negative scale on the weapon root, and a camera under a
        /// negative-determinant transform renders its picture left to right flipped. That is
        /// exactly what the player aims with: the optic is a child camera drawing into its own
        /// render texture, so a mirrored model showed a mirrored world through the glass.
        ///
        /// Negating the camera's own X scale puts the determinant back to positive, so the optic
        /// renders upright while still sitting where the mirrored model put it. The lens is a
        /// radially mapped disc, so mirroring the mesh does not mirror the picture it samples.
        /// </summary>
        private static void MirrorOptic(Weapon weapon)
        {
            if (_opticCameras == null || _mirrored != weapon)
            {
                _mirrored = weapon;
                _opticCameras = weapon.GetComponentsInChildren<Camera>(true);
                _opticScales = new Vector3[_opticCameras.Length];
                _opticApplied = new Vector3[_opticCameras.Length];
            }
            for (int i = 0; i < _opticCameras.Length; i++)
            {
                var camera = _opticCameras[i];
                if (camera == null) { continue; }
                var transform = camera.transform;
                _opticScales[i] = transform.localScale;
                _opticApplied[i] = new Vector3(-_opticScales[i].x, _opticScales[i].y, _opticScales[i].z);
                transform.localScale = _opticApplied[i];
            }
        }

        private static void RestoreOptic()
        {
            if (_opticCameras == null) { return; }
            for (int i = 0; i < _opticCameras.Length; i++)
            {
                var camera = _opticCameras[i];
                if (camera == null) { continue; }
                var transform = camera.transform;
                // Keep any scale the game wrote since the last sample.
                if (transform.localScale == _opticApplied[i]) { transform.localScale = _opticScales[i]; }
            }
        }

        private static bool CanPose(Weapon root, Weapon active, FpsActorController fps)
        {
            return On && root != null && !root.isHidden && PersonalWeapon(active) && active.unholstered &&
                CanUse(active.user) && fps != null && fps.fpCamera != null && fps.fpCamera.enabled &&
                !fps.IsUsingOverrideCamera();
        }

        private static void ResetBlindPose()
        {
            _blindWeapon = null;
            _blindProgress = 0f;
            _blindFrame = -1;
        }

        private static float UpdateBlindPose(Weapon weapon, bool raising)
        {
            if (_blindWeapon != weapon)
            {
                ResetBlindPose();
                _blindWeapon = weapon;
            }
            // Shoot and LateUpdate can sample the pose in the same frame.
            if (_blindFrame != Time.frameCount)
            {
                float duration = raising ? 0.22f : 0.16f;
                _blindProgress = Mathf.MoveTowards(_blindProgress, raising ? 1f : 0f, Time.deltaTime / duration);
                _blindFrame = Time.frameCount;
            }
            return Mathf.SmoothStep(0f, 1f, _blindProgress);
        }

        internal static Vector3 BlindViewModelOffset(FpsActorController fps, Camera camera, Quaternion view)
        {
            var player = LocalPlayer.actor;
            var active = ActiveSubWeapon(player);
            if (_blindProgress <= 0f || active == null || _blindWeapon != active ||
                !CanPose(player.activeWeapon, active, fps)) { return Vector3.zero; }

            Vector3 forward = view * Vector3.forward;
            Vector3 right = view * Vector3.right;
            Vector3 up = view * Vector3.up;
            float lean = Mathf.Clamp(fps.Lean(), -1f, 1f);
            Vector3 retreat = forward * -0.25f;
            Vector3 eye = camera.transform.position + retreat;

            Transform muzzle = active.CurrentMuzzle();
            Vector3 muzzleOffset = (muzzle != null ? muzzle.position : active.transform.position) - eye;
            float halfHeight = Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad);
            float depth = Mathf.Max(0f, Vector3.Dot(forward, muzzleOffset));
            // Target 20% from the top of the view in every lean state.
            Vector3 raisedOffset = retreat + up * (Vector3.Dot(up, muzzleOffset) - 0.6f * halfHeight * depth);
            Vector3 centered = right * Vector3.Dot(right, muzzleOffset);
            float blend = Mathf.SmoothStep(0f, 1f, _blindProgress);
            if (lean == 0f) { return (raisedOffset + centered) * blend; }

            // Ravenfield's smoothed lean is positive to the right, regardless of handedness.
            Vector3 outward = lean < 0f ? -right : right;
            float halfWidth = halfHeight * camera.aspect;
            float muzzleX = Vector3.Dot(outward, muzzleOffset);
            float shift = muzzleX - depth * (0.4f * halfWidth);
            var arms = active.arms != null ? active.arms : player.activeWeapon.arms;
            if (arms != null && arms.enabled && arms.gameObject.activeInHierarchy)
            {
                // Prefer keeping the arms out of the center, but don't push the muzzle offscreen.
                Vector3 edge = outward - forward * (0.28f * halfWidth);
                Bounds bounds = arms.localBounds;
                Matrix4x4 localToWorld = arms.localToWorldMatrix;
                Vector3 localEdge = localToWorld.transpose.MultiplyVector(edge);
                Vector3 axisLengths = new Vector3(Mathf.Abs(localEdge.x), Mathf.Abs(localEdge.y), Mathf.Abs(localEdge.z));
                Vector3 center = localToWorld.MultiplyPoint3x4(bounds.center);
                float insideEdge = Vector3.Dot(edge, center - eye) - Vector3.Dot(axisLengths, bounds.extents);
                shift = Mathf.Max(muzzleX - depth * (0.85f * halfWidth), Mathf.Min(shift, insideEdge));
            }
            return (raisedOffset + Vector3.Lerp(centered, outward * shift, Mathf.Abs(lean))) * blend;
        }

        private static bool BlindMuzzleBlocked(Weapon weapon, FpsActorController fps)
        {
            var muzzle = weapon.CurrentMuzzle();
            if (muzzle == null) { return false; }

            Vector3 origin = PlayerMuzzlePosition(fps, muzzle.position);
            Vector3 direction = muzzle.forward;
            var parent = fps.WeaponParent();
            // Ravenfield traces from behind the muzzle first, so nearby cover can intercept a
            // shot even when the muzzle itself has reached the far side of a wall.
            float initialTravel = parent != null ? Mathf.Max(0f, Vector3.Dot(origin - parent.position, direction)) : 0f;
            Vector3 start = origin - direction * initialTravel;
            return Physics.Raycast(start, direction, initialTravel + BlindCoverDistance, SolidMask,
                QueryTriggerInteraction.Ignore);
        }

        private static Vector3 PlayerMuzzlePosition(FpsActorController fps, Vector3 muzzlePosition)
        {
            if (fps == null) { return muzzlePosition; }
            Vector3 aligned = ViewControls.BlindMuzzleWorldPosition(fps, muzzlePosition);
            // Keep the correction on the same side of any intervening cover.
            return aligned == muzzlePosition || Physics.Linecast(muzzlePosition, aligned, SolidMask, QueryTriggerInteraction.Ignore)
                ? muzzlePosition : aligned;
        }

        private static Vector3 RaisedAiMuzzlePosition(Weapon weapon, Vector3 muzzlePosition)
        {
            Vector3 raised = muzzlePosition;
            raised.y = Mathf.Max(raised.y, weapon.user.CenterPosition().y + 0.55f);
            return Physics.Linecast(muzzlePosition, raised, SolidMask, QueryTriggerInteraction.Ignore) ? muzzlePosition : raised;
        }

        private static Quaternion Sway(Actor player, Weapon weapon, bool aiming, float verticalFov)
        {
            if (_swayFrame != Time.frameCount)
            {
                float target = aiming && _steadyWeapon == weapon ? 0.16f :
                    aiming && ViewControls.On && Braced(weapon) ? 0.52f : 1f;
                // A shot and the rendered pose can both sample sway in the same frame.
                _swayScale = _swayFrame == Time.frameCount - 1 ?
                    Mathf.MoveTowards(_swayScale, target, Time.deltaTime * 5f) : target;
                _swayFrame = Time.frameCount;
            }

            Vector3 velocity = player.Velocity();
            float movement = Mathf.Clamp01(new Vector2(velocity.x, velocity.z).magnitude / 3f);
            float stance = player.stance == Actor.Stance.Prone ? 0.5f : player.stance == Actor.Stance.Crouch ? 0.75f : 1f;
            float amount = stance * (1f + 0.35f * movement) * _swayScale;
            if (aiming)
            {
                // Narrow fields of view magnify angular movement on screen.
                amount *= Mathf.Min(1f, Mathf.Tan(verticalFov * 0.5f * Mathf.Deg2Rad) / Mathf.Tan(30f * Mathf.Deg2Rad));
            }
            float time = Time.time;
            float pitch = (aiming ? 0.14f : 0.38f) *
                (0.8f * Mathf.Sin(time * 2.5f) + 0.2f * Mathf.Sin(time * 4.7f + 0.6f));
            float yaw = (aiming ? 0.065f : 0.2f) *
                (0.8f * Mathf.Sin(time * 1.8f + 0.9f) + 0.2f * Mathf.Sin(time * 3.9f));
            return Quaternion.Euler(amount * pitch, amount * yaw, 0f);
        }

        private static void RestorePose()
        {
            if (_posed != null && _posed.transform.parent == _poseParent)
            {
                var transform = _posed.transform;
                // Keep any transform channels the game animated since the last sample.
                if (transform.localScale.Equals(_appliedScale)) { transform.localScale = _poseScale; }
                if (transform.localPosition.Equals(_appliedPosition)) { transform.localPosition = _poseOrigin; }
                if (transform.localRotation.Equals(_appliedRotation)) { transform.localRotation = _poseRotation; }
            }
            _posed = null;
            _poseParent = null;
            RestoreOptic();
        }

        internal static void Draw()
        {
            if (!On || Event.current.type != EventType.Repaint) { return; }
            var player = LocalPlayer.actor;
            var weapon = ActiveSubWeapon(player);
            if (!PersonalWeapon(weapon)) { return; }
            string status;
            if (HasJam(weapon))
            {
                status = _actions.GetValue(weapon, NewAction).ClearsAt > 0f ? "CLEARING MALFUNCTION" : "RELOAD TO CLEAR MALFUNCTION";
            }
            else if (Blind(weapon)) { status = BlindMuzzleBlocked(weapon, LocalPlayer.controller) ? "MUZZLE BLOCKED" : "BLIND FIRE"; }
            else if (_steadyWeapon == weapon) { status = "STEADY AIM"; }
            else if (Braced(weapon)) { status = "WEAPON BRACED"; }
            else { return; }
            if (_label == null || !HudStyle.IsCurrent(_label)) { _label = HudStyle.Label(14f, TextAnchor.MiddleCenter); }
            GUI.Label(new Rect(Screen.width * 0.5f - 180f, Screen.height * 0.54f, 360f, 28f), status, _label);
        }

        [HarmonyPatch(typeof(Weapon), "Shoot")]
        private static class ShotPatch
        {
            private static bool Prefix(Weapon __instance)
            {
                if (!On || !PersonalWeapon(__instance)) { return true; }
                // The game reads the muzzle transform during Shoot, before the HUD's LateUpdate.
                if (__instance.user == LocalPlayer.actor && __instance == ActiveSubWeapon(__instance.user)) { UpdatePose(); }
                if (__instance.configuration.ammo < 2) { return true; }
                var state = _actions.GetValue(__instance, NewAction);
                if (CheckJam(state)) { return false; }
                float now = Time.time;
                state.Burst = now - state.LastShot > 1.5f ? 1 : state.Burst + 1;
                state.LastShot = now;
                float chance = Mutators.Range(Feature, JamId, 0.002f);
                float multiplier = state.Burst >= 12 ? 3f : 1f;
                if (__instance.user.feetAreInWater) { multiplier += 1.5f; }
                if (chance <= 0f || Random.value >= chance * multiplier) { return true; }
                state.Jammed = true;
                state.ClearsAt = __instance.user.aiControlled ? now + 1.8f : 0f;
                __instance.StopFire();
                return false;
            }
        }

        [HarmonyPatch(typeof(Weapon), "Reload")]
        private static class ClearJamPatch
        {
            private static bool Prefix(Weapon __instance)
            {
                var active = __instance.GetActiveSubWeapon();
                if (!HasJam(active)) { return true; }
                var state = _actions.GetValue(active, NewAction);
                if (state.ClearsAt <= 0f) { state.ClearsAt = Time.time + 1.1f; }
                return false;
            }
        }

        [HarmonyPatch(typeof(Weapon), "CanFire")]
        private static class JamEligibilityPatch
        {
            private static void Postfix(Weapon __instance, ref bool __result)
            {
                if (__result && HasJam(__instance)) { __result = false; }
            }
        }

        [HarmonyPatch(typeof(Weapon), "GetCurrentSpreadMagnitude")]
        private static class SupportedSpreadPatch
        {
            private static void Postfix(Weapon __instance, ref float __result)
            {
                if (!On || !PersonalWeapon(__instance)) { return; }
                if (Blind(__instance)) { __result = Mathf.Max(0.014f, __result * 2.2f); }
                else if (Braced(__instance)) { __result *= 0.62f; }
                else if (_steadyWeapon == __instance) { __result *= 0.75f; }
            }
        }

        [HarmonyPatch(typeof(Weapon), "SpawnProjectile")]
        private static class BlindMuzzlePatch
        {
            private static void Prefix(Weapon __instance, ref Vector3 muzzlePosition)
            {
                if (__instance == _blindWeapon && _blindProgress > 0f && __instance.user == LocalPlayer.actor)
                {
                    muzzlePosition = PlayerMuzzlePosition(LocalPlayer.controller, muzzlePosition);
                }
                else if (__instance.user != null && __instance.user.aiControlled && Blind(__instance))
                {
                    muzzlePosition = RaisedAiMuzzlePosition(__instance, muzzlePosition);
                }
            }
        }

        [HarmonyPatch(typeof(Weapon), "CanBeAimed")]
        private static class BlindFireAimPatch
        {
            private static void Postfix(Weapon __instance, ref bool __result)
            {
                // Let the normal hip-fire transition restore weapon renderers on scoped weapons.
                var player = __instance.user;
                if (!__result || player == null || player != LocalPlayer.actor) { return; }
                var active = ActiveSubWeapon(player);
                if (CanPose(player.activeWeapon, active, LocalPlayer.controller) &&
                    (AheadsInput.Held(AheadsInput.Action.BlindFire) || (_blindWeapon == active && _blindProgress > 0f)))
                {
                    __result = false;
                }
            }
        }
    }
}
