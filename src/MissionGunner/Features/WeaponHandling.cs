using System.Runtime.CompilerServices;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace MissionGunner
{
    internal static class WeaponHandling
    {
        internal const string JamId = "weaponJamChance";
        internal static Mutators.Setting<KeyboardShortcut> BlindKey;
        internal static Mutators.Setting<KeyboardShortcut> SteadyKey;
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
        private static Actor _steadyActor;
        private static Weapon _posed;
        private static Transform _poseParent;
        private static Vector3 _poseOrigin;
        private static Vector3 _poseScale;
        private static GUIStyle _label;

        private static bool On { get { return Mutators.Active(Feature); } }
        private static ActionState NewAction(Weapon weapon) { return new ActionState(); }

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
            _steadyActor = null;
            _actions = new ConditionalWeakTable<Weapon, ActionState>();
        }

        internal static void Tick()
        {
            _steadyActor = null;
            var player = LocalPlayer.actor;
            if (!On || player == null || !CanUse(player) || !player.IsAiming() ||
                !Held(SteadyKey) || !PersonalWeapon(player.activeWeapon)) { return; }
            if (!Mutators.Active(Mutators.Feature.Stamina) || Stamina.Spend(player, Time.deltaTime * 0.085f))
            {
                _steadyActor = player;
            }
        }

        private static bool CanUse(Actor actor)
        {
            return !actor.dead && !actor.fallenOver && !actor.IsSeated() && !actor.IsOnLadder() &&
                !actor.immersedInWater && Application.isFocused && HudLayers.GameplayInputAvailable;
        }

        internal static bool Held(Mutators.Setting<KeyboardShortcut> setting)
        {
            if (setting == null) { return false; }
            var shortcut = setting.Value;
            if (shortcut.MainKey == KeyCode.None || !Input.GetKey(shortcut.MainKey)) { return false; }
            foreach (var modifier in shortcut.Modifiers)
            {
                if (!Input.GetKey(modifier)) { return false; }
            }
            return true;
        }

        private static bool Blind(Weapon weapon)
        {
            if (!On || !PersonalWeapon(weapon)) { return false; }
            var actor = weapon.user;
            if (actor.fallenOver || actor.IsOnLadder() || actor.immersedInWater) { return false; }
            if (!actor.aiControlled)
            {
                return CanUse(actor) && actor.stance != Actor.Stance.Stand && Held(BlindKey);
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
            var player = LocalPlayer.actor;
            var weapon = player != null && !player.dead && !player.fallenOver && !player.IsSeated() ?
                player.activeWeapon : null;
            bool mirror = weapon != null && Injuries.LeftHanded(player);
            bool raised = Blind(weapon);
            if ((!mirror && !raised) || weapon != _posed || (_posed != null && _poseParent != _posed.transform.parent))
            {
                RestorePose();
            }
            if (!mirror && !raised) { return; }
            var transform = weapon.transform;
            if (_posed == null)
            {
                _posed = weapon;
                _poseParent = transform.parent;
                _poseOrigin = transform.localPosition;
                _poseScale = transform.localScale;
            }
            transform.localScale = new Vector3(mirror ? -_poseScale.x : _poseScale.x, _poseScale.y, _poseScale.z);
            transform.localPosition = _poseOrigin + (raised ? Vector3.up * 0.52f : Vector3.zero);
        }

        private static void RestorePose()
        {
            if (_posed != null && _posed.transform.parent == _poseParent)
            {
                _posed.transform.localScale = _poseScale;
                _posed.transform.localPosition = _poseOrigin;
            }
            _posed = null;
            _poseParent = null;
        }

        internal static void Draw()
        {
            if (!On || Event.current.type != EventType.Repaint) { return; }
            var player = LocalPlayer.actor;
            var weapon = player != null && player.activeWeapon != null ? player.activeWeapon.GetActiveSubWeapon() : null;
            if (!PersonalWeapon(weapon)) { return; }
            string status;
            if (HasJam(weapon))
            {
                status = _actions.GetValue(weapon, NewAction).ClearsAt > 0f ? "CLEARING MALFUNCTION" : "MALFUNCTION  ·  RELOAD TO CLEAR";
            }
            else if (Blind(weapon)) { status = "BLIND FIRE"; }
            else if (Braced(weapon)) { status = "WEAPON BRACED"; }
            else if (_steadyActor == player) { status = "STEADY AIM"; }
            else { return; }
            if (_label == null || !HudStyle.IsCurrent(_label)) { _label = HudStyle.Label(14f, TextAnchor.MiddleCenter); }
            GUI.Label(new Rect(Screen.width * 0.5f - 180f, Screen.height * 0.54f, 360f, 28f), status, _label);
        }

        [HarmonyPatch(typeof(Weapon), "Shoot")]
        private static class JamPatch
        {
            private static bool Prefix(Weapon __instance)
            {
                if (!On || !PersonalWeapon(__instance) || __instance.configuration.ammo < 2) { return true; }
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
                else if (_steadyActor == __instance.user) { __result *= 0.75f; }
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

        [HarmonyPatch(typeof(PlayerFpParent), "FixedUpdate")]
        private static class WeaponSwayPatch
        {
            private static void Postfix(PlayerFpParent __instance)
            {
                var player = LocalPlayer.actor;
                if (!On || player == null || player.dead || LocalPlayer.controller == null ||
                    LocalPlayer.controller.fpParent != __instance || !PersonalWeapon(player.activeWeapon)) { return; }
                bool steady = _steadyActor == player;
                bool support = ViewControls.On && Braced(player.activeWeapon);
                if (!steady && !support) { return; }
                float keep = steady ? 0.38f : 0.52f;
                var shoulder = __instance.shoulderParent;
                if (shoulder != null) { shoulder.localRotation = Quaternion.Slerp(Quaternion.identity, shoulder.localRotation, keep); }
            }
        }
    }
}
