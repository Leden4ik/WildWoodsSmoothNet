using System;
using System.Collections.Generic;
using Fusion;
using HarmonyLib;
using OctofoxGames.WildWoods.Scenes.Menu.UI.Popups;
using OctofoxGames.WildWoods.Scenes.Menu.UI.SessionBrowser;
using TMPro;
using UnityEngine;
using UnityEngine.Localization.Components;

namespace WildWoodsSmoothNet
{
    // Photon's servers that did not answer. Where a room lives is known only after trying to join it,
    // so the room itself is marked for sure, the others of its region only as doubtful.
    internal static class DeadServers
    {
        // The network could have been set up differently since
        private const float RememberSeconds = 1800f;
        private const float NoticeSeconds = 30f;

        private static readonly Dictionary<string, float> rooms = new Dictionary<string, float>();
        private static readonly Dictionary<string, float> regions = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        private static string address;
        private static float since;

        // The address of the server the last join has stuck at
        internal static string Notice => address != null && Time.unscaledTime - since < NoticeSeconds ? address : null;

        internal static void Started() => address = null;

        // stage: "GameServer 1.2.3.4:27002"
        internal static void Failed(string room, string region, string stage)
        {
            int space = stage == null ? -1 : stage.IndexOf(' ');
            if (space < 0 || !stage.Substring(0, space).EndsWith("Server")) return;
            address = stage.Substring(space + 1);
            int port = address.LastIndexOf(':');
            if (port > 0) address = address.Substring(0, port);
            since = Time.unscaledTime;
            if (!stage.StartsWith("GameServer")) return;
            if (!string.IsNullOrEmpty(room)) rooms[room] = since;
            if (!string.IsNullOrEmpty(region)) regions[region] = since;
        }

        internal static void Joined(string room, string region)
        {
            if (!string.IsNullOrEmpty(room)) rooms.Remove(room);
            if (!string.IsNullOrEmpty(region)) regions.Remove(region);
        }

        private static bool Fresh(Dictionary<string, float> from, string key)
        {
            return !string.IsNullOrEmpty(key) && from.TryGetValue(key, out float at) && Time.unscaledTime - at < RememberSeconds;
        }

        internal static bool Dead(string room) => Fresh(rooms, room);

        internal static string Mark(string room, string region)
        {
            if (Dead(room)) return "<color=#E58A6B>" + Lang.T("roomDead") + "</color>";
            return Fresh(regions, region) ? "<color=#D9C28A>" + Lang.T("roomRisk") + "</color>" : null;
        }
    }

    // Apart from the rest: the room list needs that one even when these are gone after a game update
    internal static class DeadServersUi
    {
        internal static readonly AccessTools.FieldRef<UISessionBrowserEntry, TMP_Text> Line = AccessTools.FieldRefAccess<UISessionBrowserEntry, TMP_Text>("infoText");
        internal static readonly AccessTools.FieldRef<UIPopup, LocalizeStringEvent> PopupText = AccessTools.FieldRefAccess<UIPopup, LocalizeStringEvent>("localizeStringEvent");
    }

    [HarmonyPatch(typeof(UISessionBrowserEntry), "UpdateDisplay")]
    internal static class DeadRoomPatch
    {
        private static void Postfix(UISessionBrowserEntry __instance)
        {
            string mark = DeadServers.Mark(__instance.Data.Name, __instance.Data.Region);
            if (mark == null) return;
            TMP_Text text = DeadServersUi.Line(__instance);
            if (text == null) return;
            if (!text.enableAutoSizing)
            {
                // The line is made for the name only, let it shrink instead of being cut
                text.fontSizeMax = text.fontSize;
                text.fontSizeMin = text.fontSize * 0.55f;
                text.enableAutoSizing = true;
            }
            text.text += "  " + mark;
        }
    }

    [HarmonyPatch(typeof(PopupError), nameof(PopupError.Open), typeof(ShutdownReason), typeof(Action))]
    internal static class DeadServerPopupPatch
    {
        private static void Prefix(PopupError __instance, out bool __state) => __state = __instance.IsVisible;

        private static void Postfix(PopupError __instance, ShutdownReason reason, bool __state)
        {
            if (__state) return;
            var note = __instance.GetComponent<DeadServerNote>();
            if (note == null) note = __instance.gameObject.AddComponent<DeadServerNote>();
            note.Begin(__instance, reason == ShutdownReason.PhotonCloudTimeout);
        }
    }

    // Puts our text in place of the general one. The game may fill its own in a bit later, so it is kept while the window is open
    internal sealed class DeadServerNote : MonoBehaviour
    {
        private PopupError popup;
        private TMP_Text text;
        private bool mine, changed, sizing, wasVisible;
        private float sizeMin, sizeMax, size, until;

        internal void Begin(PopupError popup, bool timeout)
        {
            Restore();
            this.popup = popup;
            LocalizeStringEvent source = DeadServersUi.PopupText(popup);
            text = source == null ? null : source.GetComponent<TMP_Text>();
            if (text == null) text = popup.GetComponentInChildren<TMP_Text>(true);
            mine = timeout && text != null;
            wasVisible = false;
            until = Time.unscaledTime + 3f;
        }

        private void LateUpdate()
        {
            if (!mine) return;
            if (popup.IsVisible) wasVisible = true;
            else if (wasVisible || Time.unscaledTime > until)
            {
                mine = false;
                Restore();
                return;
            }
            string address = DeadServers.Notice;
            if (!changed)
            {
                if (address == null) return;
                changed = true;
                sizing = text.enableAutoSizing;
                sizeMin = text.fontSizeMin;
                sizeMax = text.fontSizeMax;
                size = text.fontSize;
                if (!sizing) text.fontSizeMax = size;
                text.fontSizeMin = size * 0.5f;
                text.enableAutoSizing = true;
                shown = Lang.F("joinDead", address);
            }
            if (text.text != shown) text.text = shown;
        }

        private string shown;

        private void Restore()
        {
            if (!changed || text == null) return;
            changed = false;
            text.enableAutoSizing = sizing;
            text.fontSizeMin = sizeMin;
            text.fontSizeMax = sizeMax;
            if (!sizing) text.fontSize = size;
        }
    }
}
