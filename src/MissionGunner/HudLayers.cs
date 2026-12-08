using UnityEngine;

namespace MissionGunner
{
    internal enum HudScreen
    {
        Hidden,
        Gameplay,
        AwaitingDeployment,
        CommandPalette,
        Inventory,
        FieldMap,
        ExpandedMap,
        CommanderMap,
        CommanderPopup,
        Loadout,
        NativeMenu
    }

    /// <summary>The foreground screen owns the mod's overlays and menu input.</summary>
    internal static class HudLayers
    {
        internal const int CommandPaletteOrder = 30000;
        internal const int InventoryOrder = 30100;

        internal static HudScreen Foreground
        {
            get
            {
                // Native screens can open later in the frame than our menus. Read live state.
                HudScreen native = NativeScreen;
                if (native != HudScreen.Gameplay) { return native; }
                if (Inventory.BackpackOpen) { return HudScreen.Inventory; }
                if (MissionGunner.FieldMap.Open) { return HudScreen.FieldMap; }
                return Lltb.CommandPaletteOpen ? HudScreen.CommandPalette : HudScreen.Gameplay;
            }
        }

        internal static HudScreen NativeScreen
        {
            get
            {
                var game = GameManager.instance;
                if (game == null || !game.ingame || game.gameModeParameters == null) { return HudScreen.Hidden; }

                if (GameManager.IsPaused() || GameManager.gameOver ||
                    (IngameMenuUi.instance != null && IngameMenuUi.IsOpen()) ||
                    (Options.instance != null && Options.IsOpen()) || ConfigFlagsUi.IsOpen() ||
                    ScoreboardOpen())
                {
                    return HudScreen.NativeMenu;
                }

                var fps = LocalPlayer.controller;
                if (PlayerView.Spectating() || (fps != null && fps.inPhotoMode)) { return HudScreen.Hidden; }
                if (LoadoutUi.instance != null && LoadoutUi.IsOpen()) { return HudScreen.Loadout; }
                if (GameManager.gameplayIsFrozen) { return HudScreen.NativeMenu; }
                if (SquadMap.CommanderMapOpen)
                {
                    var popup = StrategyUi.instance.pointDropdown;
                    return popup != null && popup.activeInHierarchy ? HudScreen.CommanderPopup : HudScreen.CommanderMap;
                }
                if (SquadMap.ExpandedMapVisible) { return HudScreen.ExpandedMap; }
                var actor = LocalPlayer.actor;
                return actor == null || actor.dead ? HudScreen.AwaitingDeployment : HudScreen.Gameplay;
            }
        }

        internal static bool GameplayInputAvailable
        {
            get
            {
                var fps = LocalPlayer.controller;
                return Foreground == HudScreen.Gameplay && fps != null && !fps.unlockCursorRavenscriptOverride;
            }
        }

        private static bool ScoreboardOpen()
        {
            Component panel;
            switch (ScoreboardUi.activeScoreboardType)
            {
                case ScoreboardUIType.Scoreboard: panel = ScoreboardUi.instance; break;
                case ScoreboardUIType.Objectives: panel = ObjectiveUi.instance; break;
                default: return false;
            }

            var canvas = panel != null ? panel.GetComponent<Canvas>() : null;
            return canvas != null && canvas.isActiveAndEnabled;
        }
    }
}
