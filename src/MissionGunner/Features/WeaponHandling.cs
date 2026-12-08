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

        private sealed class ActionState
        {
            internal bool Jammed;
            internal float ClearsAt;
            internal float LastShot;
            internal int Burst;
        }

        private static ConditionalWeakTable<Weapon, ActionState> _actions = new ConditionalWeakTable<Weapon, ActionState>();
        private static Weapon _steadyWeapon;
        private static Weapon _posed;
        private static Transform _poseParent;
        private static Vector3 _poseOrigin;
        private static Quaternion _poseRotation;
        private static Vector3 _poseScale;
        private static Vector3 _appliedPosition;
        private static Quaternion _appliedRotation;
        private static Vector3 _appliedScale;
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
            _steadyWeapon = null;
            _swayScale = 1f;
            _swayFrame = -1;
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
                return weapon.unholstered && actor == LocalPlayer.actor && weapon == ActiveSubWeapon(actor) &&
                    CanUse(actor) && AheadsInput.Held(AheadsInput.Action.BlindFire);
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
            if (weapon == null) { return; }

            var active = ActiveSubWeapon(player);
            var fps = LocalPlayer.controller;
            bool mirror = Injuries.LeftHanded(player);
            bool handling = On && !weapon.isHidden && PersonalWeapon(active) && active.unholstered && CanUse(player) &&
                fps != null && fps.fpCamera != null && fps.fpCamera.enabled && !fps.IsUsingOverrideCamera();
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
                bool raised = Blind(active);
                if (raised)
                {
                    // Lift toward the middle of the view so the raised model stays in frame.
                    Vector3 lift = view.up * 0.18f + view.right * (mirror ? 0.06f : -0.06f);
                    position += _poseParent != null ? _poseParent.InverseTransformVector(lift) : lift;
                }

                Quaternion sway = Sway(player, active, !raised && player.IsAiming(), camera.fieldOfView);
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
                status = _actions.GetValue(weapon, NewAction).ClearsAt > 0f ? "CLEARING MALFUNCTION" : "MALFUNCTION  ·  RELOAD TO CLEAR";
            }
            else if (Blind(weapon)) { status = "BLIND FIRE"; }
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
        private static class RaisedMuzzlePatch
        {
            private static void Prefix(Weapon __instance, ref Vector3 muzzlePosition)
            {
                if (!Blind(__instance)) { return; }
                Vector3 raised = muzzlePosition;
                raised.y = Mathf.Max(raised.y, __instance.user.CenterPosition().y + 0.55f);
                if (!Physics.Linecast(muzzlePosition, raised, SolidMask, QueryTriggerInteraction.Ignore))
                {
                    muzzlePosition = raised;
                }
            }
        }

        [HarmonyPatch(typeof(Weapon), "CanBeAimed")]
        private static class BlindFireAimPatch
        {
            private static void Postfix(Weapon __instance, ref bool __result)
            {
                // Let the normal hip-fire transition restore weapon renderers on scoped weapons.
                if (__result && __instance.user == LocalPlayer.actor && Blind(ActiveSubWeapon(__instance.user)))
                {
                    __result = false;
                }
            }
        }
    }
}
