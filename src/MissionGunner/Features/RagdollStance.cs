using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Feature 5: a crouched or prone actor goes back into that stance after being ragdolled.
    ///
    /// Losing balance ragdolls the actor, and nothing in the get-up path remembers the stance it
    /// fell in:
    ///
    ///   * <c>FpsActorController.StartRagdoll</c> calls <c>crouchInput.Reset()</c> and
    ///     <c>proneInput.Reset()</c>. Crouch is a toggle by default, so the toggle is cleared and
    ///     the player stands up the moment the get-up animation ends.
    ///   * <c>AiActorController.UpdateStance</c> re-derives the wanted stance from scratch every
    ///     frame. A bot that was prone because it had no path and a target in sight stands up as
    ///     soon as the ragdoll disturbs that condition.
    ///
    /// <c>Actor.stance</c> itself survives the ragdoll: <c>Actor.UpdateMovement</c> is the only
    /// place that changes it, and <c>Actor.Update</c> skips that call while <c>fallenOver</c>. So
    /// the stance read when the get-up finishes is the stance the actor fell in, and putting it
    /// back there is enough. The player's toggle is restored as well, or the next UpdateMovement
    /// would ask for Stand again immediately. Bots get the stance pinned for a short window so
    /// their own stance logic cannot undo it on the next frame; after that normal AI behaviour
    /// takes over.
    /// </summary>
    internal static class RagdollStance
    {
        internal static ConfigEntry<bool> Enabled;

        /// <summary>Enabled, and the "Ragdoll Stance" box on the "AHEADS: Bot Mechanics" mutator is ticked.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.RagdollStance); }
        }

        internal static Mutators.Setting<float> HoldSeconds;
        internal static Mutators.Setting<bool> Diagnostic;

        /// <summary>A stance a bot must stay in until a moment in time.</summary>
        private sealed class Hold
        {
            internal Actor.Stance Stance;
            internal float Until;
        }

        /// <summary>Actor index -> stance the bot was restored into, and until when.</summary>
        private static readonly Dictionary<int, Hold> Holds = new Dictionary<int, Hold>();

        private static FieldInfo _crouchInputField;
        private static FieldInfo _proneInputField;
        private static int _restored;

        internal static void Reset()
        {
            Holds.Clear();
            _restored = 0;
        }

        /// <summary>
        /// Runs after the get-up animation has finished and <c>fallenOver</c> has been cleared.
        /// </summary>
        internal static void OnFinishedGettingUp(Actor actor)
        {
            if (!On || actor == null || actor.dead)
            {
                return;
            }

            var stance = actor.stance;

            if (stance != Actor.Stance.Crouch && stance != Actor.Stance.Prone)
            {
                return;
            }

            // The water and parachute paths force a standing stance right after getting up, and a
            // seated actor cannot crouch at all. Do not fight any of them.
            if (actor.immersedInWater || actor.parachuteDeployed || actor.IsSeated())
            {
                return;
            }

            actor.ForceStance(stance);

            // UpdateMovement normally keeps these in sync; set them now so the very first animated
            // frame after the get-up is already in the right stance.
            actor.animator.SetBool(Actor.ANIM_PAR_CROUCHED, stance == Actor.Stance.Crouch);
            actor.animator.SetBool(Actor.ANIM_PAR_PRONE, stance == Actor.Stance.Prone);

            if (actor.aiControlled)
            {
                if (HoldSeconds.Value > 0f)
                {
                    Holds[Key(actor)] = new Hold
                    {
                        Stance = stance,
                        Until = Time.time + HoldSeconds.Value
                    };
                }
            }
            else
            {
                RestoreToggle(actor, stance);
            }

            _restored++;

            if (Diagnostic.Value && _restored <= 20)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "ragdoll stance: actor " + actor.actorIndex + " got up back into " + stance);
            }
        }

        /// <summary>
        /// The stance a bot must be forced into right now, if it is still inside its post-ragdoll
        /// hold window. Returns false when the bot is free to choose its own stance again.
        /// </summary>
        internal static bool TryGetHeldStance(AiActorController bot, out Actor.Stance stance)
        {
            stance = Actor.Stance.Stand;

            if (!On || Holds.Count == 0 || bot == null || bot.actor == null)
            {
                return false;
            }

            int key = Key(bot.actor);

            Hold hold;
            if (!Holds.TryGetValue(key, out hold))
            {
                return false;
            }

            // A bot that died, was knocked over again, or moved into water, a parachute or a seat
            // must not keep the old stance: all of those force standing and the seat speed cap
            // would apply a crouch/prone limit to a vehicle.
            if (Time.time >= hold.Until || bot.actor.dead || bot.actor.fallenOver ||
                bot.actor.IsSeated() || bot.actor.immersedInWater || bot.actor.parachuteDeployed)
            {
                Holds.Remove(key);
                return false;
            }

            stance = hold.Stance;
            return true;
        }

        /// <summary>Drops any hold for this actor slot, which respawns reuse.</summary>
        internal static void OnSpawn(Actor actor)
        {
            if (actor != null)
            {
                Holds.Remove(Key(actor));
            }
        }

        /// <summary>
        /// Puts the player's crouch/prone toggle back. Without this the stance would be restored
        /// for one frame and then UpdateMovement would ask for Stand, because StartRagdoll cleared
        /// the toggle. Hold-mode crouch reads the real key, so the toggle value is ignored there.
        /// </summary>
        private static void RestoreToggle(Actor actor, Actor.Stance stance)
        {
            var fps = actor.controller as FpsActorController;
            if (fps == null)
            {
                return;
            }

            if (stance == Actor.Stance.Crouch)
            {
                SetUseToggle(fps, ref _crouchInputField, "crouchInput");
            }
            else
            {
                SetUseToggle(fps, ref _proneInputField, "proneInput");
            }
        }

        private static void SetUseToggle(FpsActorController fps, ref FieldInfo field, string name)
        {
            if (field == null)
            {
                field = typeof(FpsActorController).GetField(
                    name, BindingFlags.Instance | BindingFlags.NonPublic);
            }

            if (field == null)
            {
                return;
            }

            // PlayerActionInput is a struct, so reflection hands back a boxed copy: change it and
            // write the copy back.
            object boxed = field.GetValue(fps);
            if (!(boxed is PlayerActionInput))
            {
                return;
            }

            var input = (PlayerActionInput)boxed;
            input.useToggle = true;
            field.SetValue(fps, input);
        }

        private static int Key(Actor actor)
        {
            if (actor != null && actor.actorIndex >= 0)
            {
                return actor.actorIndex;
            }

            return actor != null ? actor.GetInstanceID() : 0;
        }
    }
}
