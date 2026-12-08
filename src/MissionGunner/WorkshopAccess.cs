using System;
using System.Collections.Generic;
using HarmonyLib;
using Steamworks;

namespace MissionGunner
{
    internal static class WorkshopAccess
    {
        internal const ulong ItemId = 3710594867UL;
        private static readonly PublishedFileId_t Item = new PublishedFileId_t(ItemId);

        internal static ulong SubscribedAccount()
        {
            if (!GameManager.IsConnectedToSteam()) { return 0; }
            try
            {
                var user = SteamUser.GetSteamID();
                uint state = SteamUGC.GetItemState(Item);
                return user.IsValid() && (state & (uint)EItemState.k_EItemStateSubscribed) != 0
                    ? user.m_SteamID : 0;
            }
            catch (Exception e)
            {
                MissionGunnerPlugin.Log.LogWarning("Could not verify the AHEADS DE Workshop subscription: " + e.Message);
                return 0;
            }
        }

        // During Steam's download transition, ignore the old gameplay bundle for this exact item.
        [HarmonyPatch(typeof(ModManager), "GetActiveMods")]
        private static class LegacyBundlePatch
        {
            private static void Postfix(ref List<ModInformation> __result)
            {
                if (__result != null)
                {
                    __result = __result.FindAll(mod => mod == null || mod.workshopItemId.m_PublishedFileId != ItemId);
                }
            }
        }
    }
}
