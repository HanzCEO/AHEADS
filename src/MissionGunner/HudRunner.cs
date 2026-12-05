using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>Draws the mod's screen overlays. One persistent object for the whole session.</summary>
    internal sealed class HudRunner : MonoBehaviour
    {
        private static HudRunner _instance;

        internal static void Create()
        {
            if (_instance != null)
            {
                return;
            }

            var go = new GameObject("MissionGunner.Hud");
            UnityEngine.Object.DontDestroyOnLoad(go);
            _instance = go.AddComponent<HudRunner>();
        }

        internal static void Destroy()
        {
            if (_instance == null)
            {
                return;
            }

            UnityEngine.Object.Destroy(_instance.gameObject);
            _instance = null;
        }

        /// <summary>
        /// Runs a coroutine on the persistent HUD object, for work that has to wait for the end of
        /// the frame (<see cref="Suppression.CaptureImprint"/>). False when there is no object to run
        /// it on.
        /// </summary>
        internal static bool RunCoroutine(IEnumerator routine)
        {
            if (_instance == null || routine == null)
            {
                return false;
            }

            _instance.StartCoroutine(routine);
            return true;
        }

        // Cached once: a method group converted at the call site allocates a delegate on every
        // frame, and Update runs sixty times a second.
        private static readonly Action[] Steps =
        {
            SquadPerception.Tick,
            Tactics.Tick,
            Lltb.Tick,
            Platoon.Tick,
            EarPro.Tick,
            Suppression.Tick,
            Visor.Tick,
            NerveSystem.Tick,
            Fx.Tick,
            Inventory.Tick,
            Lltb.SyncVoice,
            Lltb.UpdateVoice
        };

        private static readonly Action[] Draws =
        {
            Visor.Draw,
            Compass.Draw,
            Lltb.Draw,
            Suppression.Draw,
            Fx.Draw,
            Inventory.Draw,
            SquadMap.Draw,
            SquadMap.DrawContacts,
            SquadMap.DrawGuidance
        };

        private static readonly Dictionary<string, bool> Logged = new Dictionary<string, bool>();

        private void Update()
        {
            // Each overlay is guarded on its own. One feature throwing used to take the rest of the
            // frame down with it - a NullReferenceException in the visor stopped the compass and the
            // squad overlay drawing as well, which reads as the whole HUD switching itself off.
            for (int i = 0; i < Steps.Length; i++)
            {
                Guard(Steps[i]);
            }
        }

        private void OnGUI()
        {
            for (int i = 0; i < Draws.Length; i++)
            {
                Guard(Draws[i]);
            }
        }

        /// <summary>
        /// Runs after the camera has moved for the frame, which is what the world-space effects need:
        /// the explosion quads are built facing the camera and must not lag a frame behind it.
        /// </summary>
        private void LateUpdate()
        {
            Guard(Fx.LateUpdate);
            Guard(NerveSystem.LateUpdate);
        }

        /// <summary>
        /// Runs one overlay step, reporting the first failure of each kind and carrying on. A mod
        /// overlay is not worth losing the rest of the HUD over, and the first trace is what
        /// identifies the fault.
        /// </summary>
        private static void Guard(Action step)
        {
            if (step == null)
            {
                return;
            }

            try
            {
                step();
            }
            catch (Exception e)
            {
                string key = step.Method.DeclaringType + "." + step.Method.Name;

                bool logged;
                if (Logged.TryGetValue(key, out logged) && logged)
                {
                    return;
                }

                Logged[key] = true;
                MissionGunnerPlugin.Log.LogError("overlay " + key + " failed: " + e);
            }
        }
    }
}
