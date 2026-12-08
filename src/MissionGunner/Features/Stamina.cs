using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace MissionGunner
{
    internal static class Stamina
    {
        internal const string ExertionId = "staminaExertion";
        internal const string DisplayId = "staminaDisplay";
        private const Mutators.Feature Feature = Mutators.Feature.Stamina;
        private const float JumpCost = 0.14f;

        private sealed class Reserve
        {
            internal float Amount = 1f;
            internal bool Exhausted;
        }

        private static ConditionalWeakTable<Actor, Reserve> _reserves = new ConditionalWeakTable<Actor, Reserve>();
        private static bool _active;
        private static GUIStyle _label;

        private static bool On { get { return Mutators.Active(Feature); } }

        internal static void Reset()
        {
            _reserves = new ConditionalWeakTable<Actor, Reserve>();
            _active = false;
        }

        internal static void OnSpawn(Actor actor) { _reserves.Remove(actor); }

        private static Reserve NewReserve(Actor actor) { return new Reserve(); }

        internal static float Available(Actor actor)
        {
            Reserve reserve;
            return actor != null && On && _reserves.TryGetValue(actor, out reserve) ? reserve.Amount : 1f;
        }

        internal static bool Spend(Actor actor, float amount)
        {
            if (!On || actor == null || actor.dead) { return false; }
            var reserve = _reserves.GetValue(actor, NewReserve);
            if (reserve.Amount < amount) { return false; }
            if (amount > 0f) { SetAmount(reserve, reserve.Amount - amount); }
            return true;
        }

        private static void SetAmount(Reserve reserve, float amount)
        {
            reserve.Amount = Mathf.Clamp01(amount);
            if (reserve.Amount <= 0.02f) { reserve.Exhausted = true; }
            else if (reserve.Amount >= 0.26f) { reserve.Exhausted = false; }
        }

        internal static void Tick()
        {
            if (!On)
            {
                if (_active) { Reset(); }
                return;
            }
            if (GameManager.instance == null || GameManager.IsPaused() || GameManager.gameplayIsFrozen ||
                ActorManager.instance == null || ActorManager.instance.actors == null) { return; }
            _active = true;
            float dt = Mathf.Min(Time.deltaTime, 0.1f);
            float exertion = Mutators.Range(Feature, ExertionId, 1f);
            foreach (var actor in ActorManager.instance.actors)
            {
                if (actor == null || actor.dead || actor.controller == null) { continue; }
                var reserve = _reserves.GetValue(actor, NewReserve);
                Vector3 velocity = actor.Velocity();
                bool moving = velocity.x * velocity.x + velocity.z * velocity.z > 0.16f;
                float rate = Rate(actor, moving);
                SetAmount(reserve, reserve.Amount + dt * (rate < 0f ? rate * exertion : rate));
            }
        }

        private static float Rate(Actor actor, bool moving)
        {
            const float recovery = 0.025f;
            if (actor.IsSeated() || actor.fallenOver || (!moving && actor.stance == Actor.Stance.Prone))
            {
                return recovery * 8f;
            }
            if (actor.IsSwimming() || actor.IsOnLadder()) { return -0.06f; }
            if (!moving) { return actor.stance == Actor.Stance.Crouch ? -0.005f : recovery * 4f; }
            if (actor.controller.IsSprinting()) { return -0.21f; }
            if (actor.stance == Actor.Stance.Prone) { return -0.07f; }
            return actor.stance == Actor.Stance.Crouch ? -0.05f : -0.025f;
        }

        internal static void Draw()
        {
            if (Event.current.type != EventType.Repaint || !On || !Mutators.Bool(Feature, DisplayId, true)) { return; }
            var player = LocalPlayer.actor;
            float amount = Available(player);
            if (player == null || player.dead || amount >= 0.995f) { return; }
            var layout = MagazineHudLayout.Current(Ammunition.MagazineHudCount(player));
            float scale = layout.Scale;
            int fontSize = Mathf.RoundToInt(14f * scale);
            if (!HudStyle.IsCurrent(_label) || _label.fontSize != fontSize)
            {
                _label = HudStyle.Label(fontSize, TextAnchor.MiddleRight);
            }
            float width = Mathf.Min(124f * scale, Mathf.Max(0f, layout.Right - layout.Left));
            var bar = new Rect(layout.Right - width, layout.Top - 12f * scale, width, 4f * scale);
            Color old = GUI.color;
            GUI.color = new Color(0.06f, 0.08f, 0.08f, 0.85f);
            GUI.DrawTexture(bar, Texture2D.whiteTexture);
            bar.width *= amount;
            GUI.color = new Color(0.68f, 0.79f, 0.54f, 1f);
            GUI.DrawTexture(bar, Texture2D.whiteTexture);
            GUI.color = old;
            GUI.Label(new Rect(bar.x, bar.y - 21f * scale, width, 19f * scale), "STAMINA", _label);
        }

        [HarmonyPatch]
        private static class SprintPatch
        {
            private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(FpsActorController), "IsSprinting");
                yield return AccessTools.Method(typeof(AiActorController), "IsSprinting");
            }

            private static void Postfix(ActorController __instance, ref bool __result)
            {
                Reserve reserve;
                if (__result && __instance.actor != null && On &&
                    _reserves.TryGetValue(__instance.actor, out reserve) && reserve.Exhausted) { __result = false; }
            }
        }

        [HarmonyPatch(typeof(SteelInput), "GetButtonDown")]
        private static class JumpPatch
        {
            private static void Postfix(SteelInput.KeyBinds input, ref bool __result)
            {
                if (__result && input == SteelInput.KeyBinds.Jump && Available(LocalPlayer.actor) < JumpCost)
                {
                    __result = false;
                }
            }
        }

        [HarmonyPatch(typeof(FpsActorController), "OnJump")]
        private static class LandedJumpPatch
        {
            private static void Postfix(FpsActorController __instance) { Spend(__instance.actor, JumpCost); }
        }
    }
}
