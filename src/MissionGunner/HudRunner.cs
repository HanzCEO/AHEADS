using System;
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

        private void Update()
        {
            Tactics.Tick();
            Lltb.Tick();
            Platoon.Tick();
            EarPro.Tick();
            Lltb.SyncVoice();
            Lltb.UpdateVoice();
        }

        private void OnGUI()
        {
            Compass.Draw();
            Lltb.Draw();
        }
    }
}
