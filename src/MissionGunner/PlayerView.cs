using System;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// The camera the local player is looking through, or null.
    ///
    /// The game's own accessor cannot be called bare. <c>LocalPlayer.GetCurrentCameraIncludeSpectator</c>
    /// ends at <c>FpsActorController.GetActiveCamera</c>, which does
    ///
    ///     if (this.tpCamera.enabled) return this.tpCamera;
    ///
    /// with no null check. During a level transition the controller object is still alive while its
    /// camera children have already been destroyed, so <c>tpCamera</c> is a destroyed object and that
    /// line throws a <see cref="NullReferenceException"/>. It threw 602 times in one session here.
    ///
    /// That exception was the reason the visor appeared to switch itself off: it was raised inside
    /// <c>Visor.Refresh</c>, so the marker lists were never filled, and it aborted the rest of
    /// <c>HudRunner.Update</c> and <c>HudRunner.OnGUI</c> with it - the compass, the squad overlay and
    /// the suppression overlay all stopped drawing too.
    ///
    /// Every caller in this mod goes through here instead, so a camera that is not ready is a frame
    /// with no overlay rather than an exception that takes the whole HUD down.
    /// </summary>
    internal static class PlayerView
    {
        internal static Camera Current()
        {
            // A destroyed controller compares equal to null through Unity's operator overload, which
            // is the common case once a level has been left.
            if (LocalPlayer.controller == null)
            {
                return null;
            }

            try
            {
                return LocalPlayer.GetCurrentCameraIncludeSpectator();
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>The actual picture-in-picture optic, not the unmagnified camera around it.</summary>
        internal static Camera Scope()
        {
            var player = LocalPlayer.actor;
            var fps = LocalPlayer.controller;
            if (player == null || player.dead || fps == null || !player.IsAiming() ||
                player.activeWeapon == null || Current() != fps.fpCamera) { return null; }
            var weapon = player.activeWeapon.GetActiveSubWeapon();
            var camera = weapon != null ? weapon.renderTextureCamera : null;
            return camera != null && camera.isActiveAndEnabled && camera.targetTexture != null ? camera : null;
        }

        /// <summary>Whether the player is watching rather than playing (no team chosen).</summary>
        internal static bool Spectating()
        {
            var game = GameManager.instance;
            if (game == null)
            {
                return true;
            }

            var parameters = game.gameModeParameters;
            return parameters != null && parameters.playerTeam == -1;
        }
    }
}
