namespace MissionGunner
{
    internal enum HudScreen
    {
        Hidden,
        Gameplay,
        AwaitingDeployment,
        CommandPalette,
        Inventory,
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
                if (fps != null && fps.unlockCursorRavenscriptOverride &&
                    !Inventory.BackpackOpen && !Lltb.CommandPaletteOpen)
                {
                    return HudScreen.NativeMenu;
                }

                var actor = LocalPlayer.actor;
                return actor == null || actor.dead ? HudScreen.AwaitingDeployment : HudScreen.Gameplay;
            }
        }

        internal static bool ShowsGameplayHud(HudScreen screen)
        {
            return screen == HudScreen.Gameplay && GameManager.instance.playerUIEnabled;
        }

        private static bool ScoreboardOpen()
        {
            bool active = (ScoreboardUi.activeScoreboardType == ScoreboardUIType.Scoreboard && ScoreboardUi.instance != null) ||
                          (ScoreboardUi.activeScoreboardType == ScoreboardUIType.Objectives && ObjectiveUi.instance != null);
            bool focused;
            return active && ScoreboardUi.GetOpenInput(out focused);
        }
    }
}
