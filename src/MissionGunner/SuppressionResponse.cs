using UnityEngine;

namespace MissionGunner
{
    internal struct SuppressionResponse
    {
        private const float RecoveryDelay = 0.22f;
        private float _recoverAt;

        internal float Startle { get; private set; }
        internal float Pressure { get; private set; }

        internal static float Proximity(float distance, float radius)
        {
            if (radius <= 0f) { return 0f; }
            float closeness = Mathf.Clamp01(1f - distance / radius);
            return closeness * (1.42f - 0.42f * closeness);
        }

        // How much a fully suppressed bot's shot cone widens, as a multiple of the weapon's own
        // spread. Light fire only unsettles it; sustained fire makes its return fire useless.
        private const float ShakenSpreadGain = 2.5f;

        /// <summary>
        /// The spread multiplier for a bot that is keeping its head down, 1 when it is not.
        ///
        /// Suppression has to cost the suppressed something, or blind fire is just noise: the
        /// rounds cracking into his cover have to make his own fire worse. The cone widens with
        /// the square of the pressure, so one round past his ear is a flinch and a burst on his
        /// position is a man firing blind over his cover.
        /// </summary>
        internal static float ShakenSpread(float pressure)
        {
            pressure = Mathf.Clamp01(pressure);
            return 1f + ShakenSpreadGain * pressure * pressure;
        }

        // Only the strongest current pulse takes over the direction of the vignette.
        internal bool RegisterMiss(float strength, float now)
        {
            if (strength <= 0f) { return false; }
            strength = Mathf.Clamp01(strength);
            Pressure += (1f - Pressure) * (0.74f * strength);
            _recoverAt = Mathf.Max(_recoverAt, now + RecoveryDelay * strength);

            if (strength < Startle) { return false; }
            Startle = strength;
            return true;
        }

        internal void Advance(float now, float dt)
        {
            Startle = Mathf.MoveTowards(Startle, 0f, dt * (0.9f + 1.8f * Startle));
            float recoveryStep = Mathf.Clamp(now - _recoverAt, 0f, dt);
            Pressure = Mathf.MoveTowards(Pressure, 0f, recoveryStep * (0.13f + 0.42f * Pressure));
        }
    }
}
