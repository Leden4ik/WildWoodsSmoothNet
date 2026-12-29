using System;
using System.Collections.Generic;
using System.Text;
using HarmonyLib;
using OctofoxGames.WildWoods.Utils.UI;
using UnityEngine;

namespace WildWoodsSmoothNet
{
    // Client: the seconds of a countdown come from the clock of the simulation, and after a jump of the ping Fusion sets that clock back.
    // The same number was then shown and heard twice. A step back by one is held until it is clear that it is real.
    internal static class Countdown
    {
        internal static readonly AccessTools.FieldRef<UITimer, int> Shown = AccessTools.FieldRefAccess<UITimer, int>("currentDuration");
        internal static readonly AccessTools.FieldRef<UITimer, bool> Running = AccessTools.FieldRefAccess<UITimer, bool>("isTimerRunning");

        // The clock goes back by less than a second, a longer step is a new time given by the host
        private const float HoldSeconds = 0.8f;

        private sealed class Track
        {
            public float Changed;
            public int Held;
            public bool Holding;
            public readonly StringBuilder Numbers = new StringBuilder();
        }

        private static readonly Dictionary<UITimer, Track> tracks = new Dictionary<UITimer, Track>();

        internal static bool Allow(UITimer timer, int? duration)
        {
            if (!duration.HasValue || duration.Value <= 0) return true;
            int value = duration.Value, shown = Shown(timer);
            if (!tracks.TryGetValue(timer, out Track t)) tracks[timer] = t = new Track();
            if (value == shown)
            {
                t.Holding = false;
                return true;
            }
            if (Running(timer) && value == shown + 1 && Time.unscaledTime - t.Changed < HoldSeconds)
            {
                if (!t.Holding) t.Held++;
                t.Holding = true;
                return false;
            }
            t.Holding = false;
            t.Changed = Time.unscaledTime;
            if (t.Numbers.Length < 200) t.Numbers.Append(' ').Append(value);
            return true;
        }

        internal static void Stopped(UITimer timer)
        {
            if (!tracks.TryGetValue(timer, out Track t)) return;
            tracks.Remove(timer);
            if (t.Numbers.Length > 0) Plugin.Log.LogInfo("Countdown " + timer.GetType().Name + ":" + t.Numbers + ", steps back held " + t.Held);
        }
    }

    [HarmonyPatch(typeof(UITimer), "OnUpdateTimer")]
    internal static class CountdownPatch
    {
        private static bool Prefix(UITimer __instance, int? durationNullable) => Countdown.Allow(__instance, durationNullable);
    }

    [HarmonyPatch(typeof(UITimer), "OnTimerStopped")]
    internal static class CountdownStopPatch
    {
        private static void Postfix(UITimer __instance) => Countdown.Stopped(__instance);
    }

    [HarmonyPatch(typeof(UITimer), "OnDestroy")]
    internal static class CountdownEndPatch
    {
        private static void Postfix(UITimer __instance) => Countdown.Stopped(__instance);
    }
}
