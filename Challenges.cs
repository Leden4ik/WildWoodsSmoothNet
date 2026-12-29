using System;
using Fusion;
using HarmonyLib;
using OctofoxGames.WildWoods.Challenge.Rabies;
using OctofoxGames.WildWoods.Systems.ChallengeSystem;
using OctofoxGames.WildWoods.Systems.ContentGating;
using OctofoxGames.WildWoods.Systems.ScriptedTutorialSystem;

namespace WildWoodsSmoothNet
{
    // Bloodrage: a finished challenge the game has switched off. Everybody has its texts, effects and numbers,
    // so it is enough that the host lets it into the list the crossroads choose from.
    internal static class Bloodrage
    {
        internal static bool Broken;
        internal static bool Told;

        private static readonly AccessTools.FieldRef<GlobalChallengeManager, ChallengeBehaviour[]> behaviours =
            AccessTools.FieldRefAccess<GlobalChallengeManager, ChallengeBehaviour[]>("behaviours");
        private static readonly AccessTools.FieldRef<ChallengeBehaviour, ChallengeConfig> configOf =
            AccessTools.FieldRefAccess<ChallengeBehaviour, ChallengeConfig>("config");

        internal static ChallengeConfig Find(GlobalChallengeManager manager)
        {
            foreach (ChallengeBehaviour b in behaviours(manager))
            {
                if (b is BloodrageChallengeBehaviour) return configOf(b);
            }
            return null;
        }

        internal static bool Allowed(ChallengeConfig config)
        {
            // The level is that of the best player in the room, at the start of the room nobody is in it yet
            if (Plugin.BloodrageChallenge.Value && !Told)
            {
                Told = true;
                Plugin.Log.LogInfo("Bloodrage challenge: the crossroad asks, bushcraft level " + ((int)ContentGatingService.ActiveTier + 1) + " of " + config.ContentGating.RequiredTierNumber);
            }
            return Plugin.BloodrageChallenge.Value && !GlobalTutorialManager.IsTutorialActive && config.ContentGating.IsConditionMetForActiveRun();
        }
    }

    // It is always put into the host's list, and whether it may be chosen is decided at every crossroad
    [HarmonyPatch(typeof(GlobalChallengeManager), "PopulateChallengeGuids")]
    internal static class BloodrageListPatch
    {
        private static void Postfix(GlobalChallengeManager __instance)
        {
            if (Bloodrage.Broken) return;
            try
            {
                ChallengeConfig config = Bloodrage.Find(__instance);
                if (config == null)
                {
                    Bloodrage.Broken = true;
                    Plugin.Log.LogWarning("Bloodrage challenge: not in this version of the game");
                    return;
                }
                // The game has enabled it by itself, then it is in the list already
                if (config.IsEnabled) return;
                __instance.ReturnChallenge(config);
                Plugin.Log.LogInfo("Bloodrage challenge: " + (Plugin.BloodrageChallenge.Value ? "on" : "off")
                    + ", needs bushcraft level " + config.ContentGating.RequiredTierNumber);
                Bloodrage.Told = false;
            }
            catch (Exception e)
            {
                Bloodrage.Broken = true;
                Plugin.Log.LogError("Bloodrage challenge is off: " + e);
            }
        }
    }

    [HarmonyPatch(typeof(ChallengeConfig), nameof(ChallengeConfig.CanSpawn))]
    internal static class BloodrageAllowPatch
    {
        private static void Postfix(ChallengeConfig __instance, ref bool __result)
        {
            if (__result || Bloodrage.Broken || !(__instance is BloodrageChallengeConfig) || __instance.IsEnabled) return;
            __result = Bloodrage.Allowed(__instance);
        }
    }

    // For the log: whether it was really met, and that it did not break anything
    [HarmonyPatch(typeof(GlobalChallengeManager), nameof(GlobalChallengeManager.ActivateChallenge))]
    internal static class BloodrageStartPatch
    {
        private static void Postfix(GlobalChallengeManager __instance, OctofoxGames.Core.Utils.Guid.Guid guid)
        {
            if (Bloodrage.Broken) return;
            ChallengeConfig config = Bloodrage.Find(__instance);
            if (config != null && config.Guid == guid) Plugin.Log.LogInfo("Bloodrage challenge: started");
        }
    }
}
