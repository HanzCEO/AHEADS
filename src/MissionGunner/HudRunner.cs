using System;
using System.Collections;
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

        private void Update()
        {
            Tactics.Tick();
            Lltb.Tick();
            Platoon.Tick();
            EarPro.Tick();
            Suppression.Tick();
            Visor.Tick();
            Lltb.SyncVoice();
            Lltb.UpdateVoice();
        }

        private void OnGUI()
        {
            Visor.Draw();
            Compass.Draw();
            Lltb.Draw();
            Suppression.Draw();
        }
    }
}
