using System;
using System.Collections;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Fusion;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.Networking;
using UnityEngine.UI;

namespace WildWoodsSmoothNet
{
    // Which mod version the others have. A client puts its version into the input next to the position,
    // the host writes its own into the room's properties. Neither is read by the game or by older versions of the mod.
    internal static class Versions
    {
        internal const string Page = "github.com/Leden4ik/WildWoodsSmoothNet";
        private const string LatestUrl = "https://api.github.com/repos/Leden4ik/WildWoodsSmoothNet/releases/latest";
        private const string RoomKey = "SmoothNet";

        internal static readonly Version Own = new Version(
            ((BepInEx.BepInPlugin)Attribute.GetCustomAttribute(typeof(Plugin), typeof(BepInEx.BepInPlugin))).Version.ToString());
        internal static readonly float OwnNumber = Own.Major * 10000 + Own.Minor * 100 + Own.Build;

        // The newer version on GitHub, null when there is none or it is not known
        internal static string Newer;

        private static float nextCheck;
        private static bool broken;

        internal static string FromNumber(int n) => n <= 0 ? null : n / 10000 + "." + n / 100 % 100 + "." + n % 100;

        internal static void Update()
        {
            if (broken || Time.unscaledTime < nextCheck) return;
            nextCheck = Time.unscaledTime + 5f;
            try
            {
                NetworkRunner runner = Diag.FindRunner();
                if (runner == null || !runner.IsServer || runner.IsSinglePlayer) return;
                SessionInfo info = runner.SessionInfo;
                if (info == null || !info.IsValid || info.Properties == null || string.IsNullOrEmpty(info.Name)) return;
                string value = RoomValue(info.Name);
                bool there = info.Properties.TryGetValue(RoomKey, out SessionProperty now);
                if (there && now.IsString && (string)now == value) return;
                // Photon changes properties of a room that is there already, but doesn't add new ones
                if (!there && !SteamRoom.Is(runner)) return;
                info.UpdateCustomProperties(new Dictionary<string, SessionProperty> { [RoomKey] = value });
            }
            catch (Exception e)
            {
                broken = true;
                Plugin.Log.LogWarning("The mod version is not shown to others: " + e.Message);
            }
        }

        // With the room name: the game may carry properties of an old room over to a new one
        private static string RoomValue(string room) => Own + "@" + room;

        // Fusion refuses to make a room with more than 10 properties or 500 bytes of them, the game itself needs 7
        internal static void AddTo(StartGameArgs args)
        {
            Dictionary<string, SessionProperty> all = args.SessionProperties;
            if (args.GameMode != GameMode.Host || all == null || string.IsNullOrEmpty(args.SessionName)) return;
            all.Remove(RoomKey);
            string value = RoomValue(args.SessionName);
            int size = 2 * (RoomKey.Length + value.Length) + 8;
            foreach (var kv in all) size += 2 * kv.Key.Length + 8 + (kv.Value.IsString ? 2 * ((string)kv.Value).Length : 0);
            if (all.Count < 10 && size < 450) all[RoomKey] = value;
        }

        internal static string OfHost(NetworkRunner runner)
        {
            SessionInfo info = runner.SessionInfo;
            if (info?.Properties == null || !info.Properties.TryGetValue(RoomKey, out SessionProperty p) || !p.IsString) return null;
            string value = p;
            int at = value.IndexOf('@');
            return at > 0 && value.Substring(at + 1) == info.Name && Version.TryParse(value.Substring(0, at), out Version v) ? v.ToString() : null;
        }

        // For the overlay: the version, and ours if it is another one
        internal static string Text(string version, string unknown)
        {
            if (version == null) return Lang.T(unknown);
            return version == Own.ToString() ? version : version + Lang.F("modDiffers", Own);
        }

        internal static string NewerLine => Newer == null ? "" : Lang.F("newVersion", Newer, Page);

        // Without the address, where a click opens the page anyway
        internal static string NewerShort => Newer == null ? "" : "Smooth Net. " + Lang.F("newVersion", Newer, "").TrimEnd(' ', ':', '\uFF1A', '\u00A0');

        internal static void OpenPage() => Application.OpenURL("https://" + Page + "/releases/latest");

        internal static IEnumerator Check()
        {
            using (UnityWebRequest r = UnityWebRequest.Get(LatestUrl))
            {
                r.timeout = 10;
                r.SetRequestHeader("User-Agent", "WildWoodsSmoothNet");
                r.SetRequestHeader("Accept", "application/vnd.github+json");
                yield return r.SendWebRequest();
                if (r.result != UnityWebRequest.Result.Success)
                {
                    Plugin.Log.LogInfo("New version check: " + (r.responseCode == 404 ? "no releases" : "no answer, " + r.error));
                    yield break;
                }
                Match m = Regex.Match(r.downloadHandler.text, "\"tag_name\"\\s*:\\s*\"v?(\\d+\\.\\d+\\.\\d+)\"");
                if (!m.Success || !Version.TryParse(m.Groups[1].Value, out Version latest))
                {
                    Plugin.Log.LogInfo("New version check: the answer is not clear");
                    yield break;
                }
                if (latest > Own) Newer = latest.ToString();
                Plugin.Log.LogInfo("New version check: " + (Newer == null ? "none, the latest is " + latest : latest + " is out, " + Page));
            }
        }
    }

    [HarmonyPatch(typeof(NetworkRunner), "StartGame")]
    internal static class RoomVersionPatch
    {
        [HarmonyPriority(Priority.First)]
        private static void Prefix(StartGameArgs args)
        {
            try { Versions.AddTo(args); }
            catch (Exception e) { Plugin.Log.LogWarning("The mod version is not shown to others: " + e.Message); }
        }
    }

    // The line in the settings, seen only when there is something newer. A click opens the page
    internal sealed class NewVersionLine : MonoBehaviour
    {
        private TMP_Text label;
        private LayoutElement place;
        private string shown;

        internal void Setup(TMP_Text label, LayoutElement place)
        {
            this.label = label;
            this.place = place;
            label.raycastTarget = true;
            var button = label.gameObject.AddComponent<Button>();
            button.targetGraphic = label;
            button.navigation = new Navigation { mode = Navigation.Mode.None };
            button.onClick.AddListener(Versions.OpenPage);
            Update();
        }

        private void Update()
        {
            if (label == null) return;
            string now = Versions.NewerLine;
            if (now == shown) return;
            shown = now;
            label.text = now;
            label.enabled = now != "";
            place.ignoreLayout = now == "";
        }
    }

    // The same in the connection window, inside its text
    internal sealed class NewVersionLink : MonoBehaviour, IPointerClickHandler
    {
        internal TMP_Text Label;

        public void OnPointerClick(PointerEventData e)
        {
            if (Label != null && TMP_TextUtilities.FindIntersectingLink(Label, e.position, e.pressEventCamera) >= 0) Versions.OpenPage();
        }
    }

    // The same at the bottom of the main menu, for those who never open the settings.
    // On a canvas of its own: the menu's screen may be smaller than the window or covered by something
    internal static class MenuNews
    {
        // The yellow of the exclamation mark on the game's own news card, the blue of the buttons is easy to miss
        private static readonly Color idle = new Color(1f, 0.78f, 0.15f);
        private static GameObject canvas;
        private static TMP_Text label;
        private static string shown;
        private static bool broken;

        internal static void Update()
        {
            if (broken || Versions.Newer == null) return;
            try
            {
                Transform menu = AskWindow.Active != null ? null : ConnectionAsk.RootMenu();
                if (menu != null && canvas == null) Build(menu);
                if (canvas == null) return;
                bool visible = menu != null && !ConnectionAsk.AnyPopup();
                if (canvas.activeSelf != visible) canvas.SetActive(visible);
                if (!visible) return;
                string now = Versions.NewerShort;
                if (now != shown) label.text = shown = now;
                // The game's menu takes clicks only inside its own screen, so the click is looked for here
                Mouse mouse = Mouse.current;
                Vector2 local = default;
                bool over = mouse != null && Application.isFocused
                    && RectTransformUtility.ScreenPointToLocalPointInRectangle(label.rectTransform, mouse.position.ReadValue(), null, out local)
                    && label.textBounds.Contains(new Vector3(local.x, local.y, label.textBounds.center.z));
                label.color = over ? Color.white : idle;
                if (over && mouse.leftButton.wasPressedThisFrame) Versions.OpenPage();
            }
            catch (Exception e)
            {
                broken = true;
                Plugin.Log.LogWarning("No new version line in the main menu: " + e);
            }
        }

        private static void Build(Transform menu)
        {
            TMP_Text sample = menu.GetComponentInChildren<TMP_Text>(true);
            if (sample == null) return;
            canvas = new GameObject("SmoothNet news", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
            UnityEngine.Object.DontDestroyOnLoad(canvas);
            var c = canvas.GetComponent<Canvas>();
            c.renderMode = RenderMode.ScreenSpaceOverlay;
            c.sortingOrder = 30000;
            var scaler = canvas.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 1f;
            var line = new GameObject("text", typeof(RectTransform));
            line.transform.SetParent(canvas.transform, false);
            label = line.AddComponent<TextMeshProUGUI>();
            label.font = sample.font;
            label.color = idle;
            label.fontSize = 34f;
            label.alignment = TextAlignmentOptions.MidlineRight;
            label.textWrappingMode = TextWrappingModes.NoWrap;
            label.raycastTarget = false;
            RectTransform rect = label.rectTransform;
            rect.anchorMin = rect.anchorMax = new Vector2(1f, 0f);
            rect.pivot = new Vector2(1f, 0.5f);
            rect.sizeDelta = new Vector2(1000f, 60f);
            // The middle of the dark strip at the bottom, across from the button hints
            rect.anchoredPosition = new Vector2(-40f, 52f);
            Plugin.Log.LogInfo("New version line added to the main menu, screen " + Screen.width + "x" + Screen.height + ", font " + (label.font == null ? "none" : label.font.name));
        }
    }
}
