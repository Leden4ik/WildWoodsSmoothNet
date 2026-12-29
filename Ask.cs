using System;
using System.Linq;
using HarmonyLib;
using OctofoxGames.Core.Input;
using OctofoxGames.Core.Utils;
using OctofoxGames.WildWoods.Scenes.Game;
using OctofoxGames.WildWoods.Scenes.Menu;
using OctofoxGames.WildWoods.Scenes.Menu.UI.Popups;
using OctofoxGames.WildWoods.Utils.NetworkRegion;
using OctofoxGames.WildWoods.Utils.UI.Transitions;
using TinyTools.TinyUI;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.Localization.Components;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace WildWoodsSmoothNet
{
    // Once a launch, in the main menu: which connection to play with. Made of the game's own region window,
    // with the checkbox row of its yes-no window, so it looks and sounds like the game.
    internal static class ConnectionAsk
    {
        private const string RootView = "V_Menu_Root";
        private const float SettleSeconds = 0.15f;

        private static readonly AccessTools.FieldRef<TinyUIController, TinyView> currentView =
            AccessTools.FieldRefAccess<TinyUIController, TinyView>("currentView");

        private static bool done;
        private static float rootSince = -1f;
        private static AskWindow window;

        internal static bool Broken;

        internal static void Update()
        {
            if (done || Broken) return;
            if (!Plugin.AskOnStart.Value || (SteamLink.Broken && Plugin.RoomBroken))
            {
                done = true;
                return;
            }
            try
            {
                if (!OnRootView())
                {
                    if (rootSince >= 0f) Plugin.Log.LogInfo("Connection window: the main menu was left before it could be shown, it waits for the next time");
                    rootSince = -1f;
                    return;
                }
                if (rootSince < 0f) rootSince = Time.unscaledTime;
                if (Time.unscaledTime - rootSince < SettleSeconds) return;
                done = true;
                if (window == null) window = Build();
                window.Open();
            }
            catch (Exception e)
            {
                Broken = true;
                Plugin.Log.LogError("No connection window: " + e);
            }
        }

        // The main menu is on the screen and nothing else is open over it
        private static bool OnRootView()
        {
            if (!TinyUIController.IsValid || !ComponentSingleton<MainMenuInputController>.IsValid) return false;
            if (GameConfig.Instance.LoadingScene.IsLoaded || RootMenu() == null) return false;
            return Popup.SelectRegion != null && Popup.YesNoWithCheckbox != null && !AnyPopup();
        }

        internal static Transform RootMenu()
        {
            if (!TinyUIController.IsValid) return null;
            TinyView view = currentView(TinyUISingleton<TinyUIController>.Instance);
            return view == null || view.Id == null || view.Id.Id != RootView || !view.IsVisible ? null : view.transform;
        }

        internal static bool AnyPopup()
        {
            UIPopup[] all = { Popup.YesNoAdditionalInfos, Popup.YesNoWithCheckbox, Popup.YesNo, Popup.HoldConfirm, Popup.PressButton, Popup.SelectRegion, Popup.Error, Popup.DynamicContent };
            return all.Any(p => p != null && p.IsVisible);
        }

        internal static void SelectInView()
        {
            if (!TinyUIController.IsValid) return;
            TinyView view = currentView(TinyUISingleton<TinyUIController>.Instance);
            if (view != null) view.SelectLastSelectedOrDefault();
        }

        private static AskWindow Build()
        {
            GameObject template = Popup.SelectRegion.gameObject;
            var holder = new GameObject("SmoothNetHolder");
            holder.SetActive(false);
            GameObject copy;
            try
            {
                copy = UnityEngine.Object.Instantiate(template, holder.transform, false);
                copy.name = "SmoothNet connection window";
                // The game's window logic and its place in the game's list of windows stay with the original
                foreach (var p in copy.GetComponentsInChildren<UIPopup>(true)) UnityEngine.Object.DestroyImmediate(p);
                foreach (var e in copy.GetComponentsInChildren<TinyUIElement>(true)) UnityEngine.Object.DestroyImmediate(e);
                foreach (var d in copy.GetComponentsInChildren<UINetworkRegionDropdown>(true)) UnityEngine.Object.DestroyImmediate(d);
                // It turns Back on again when the list closes
                foreach (var b in copy.GetComponentsInChildren<TinyBlockBackWhenDropdownExpanded>(true)) UnityEngine.Object.DestroyImmediate(b);

                var dropdown = copy.GetComponentInChildren<TMP_Dropdown>(true);
                Transform field = dropdown.transform.parent;
                Transform windowBox = field.parent;
                TMP_Text message = copy.GetComponentsInChildren<TMP_Text>(true).First(t => t.transform.parent.name == "Upper Layout Group");
                Button sample = copy.GetComponentsInChildren<Button>(true).First(b => !b.transform.IsChildOf(dropdown.transform));
                foreach (var l in message.GetComponents<LocalizeStringEvent>()) UnityEngine.Object.DestroyImmediate(l);
                message.fontSize = Mathf.Min(message.fontSize, 30f);
                message.fontSizeMax = Mathf.Min(message.fontSizeMax, 30f);

                // The three choices in a row, framed like the window itself. A click picks one, the game's confirm button applies it
                Transform frame = windowBox.Cast<Transform>().First(t => t.name == "background");
                Color accent = sample.GetComponentInChildren<TMP_Text>(true).color;
                if (accent.r > 0.8f && accent.g > 0.8f && accent.b > 0.8f) accent = new Color(0.27f, 0.75f, 1f);
                var list = new GameObject("SmoothNet choices", typeof(RectTransform));
                list.layer = field.gameObject.layer;
                list.transform.SetParent(windowBox, false);
                list.transform.SetSiblingIndex(field.GetSiblingIndex());
                var layout = list.AddComponent<HorizontalLayoutGroup>();
                layout.childAlignment = TextAnchor.MiddleCenter;
                layout.spacing = 40f;
                layout.padding = new RectOffset(20, 20, 20, 20);
                layout.childControlWidth = layout.childControlHeight = true;
                layout.childForceExpandWidth = true;
                layout.childForceExpandHeight = false;
                field.gameObject.SetActive(false);

                var values = new System.Collections.Generic.List<Connection> { Connection.Usual };
                if (!SteamLink.Broken) values.Add(Connection.SteamTraffic);
                if (!Plugin.RoomBroken) values.Add(Connection.SteamOnly);
                var choices = new AskChoice[values.Count];
                for (int n = 0; n < values.Count; n++)
                {
                    GameObject b = UnityEngine.Object.Instantiate(sample.gameObject, list.transform, false);
                    b.name = "SmoothNet " + values[n];
                    TMP_Text text = b.GetComponentInChildren<TMP_Text>(true);
                    foreach (var l in text.GetComponents<LocalizeStringEvent>()) UnityEngine.Object.DestroyImmediate(l);
                    // The game's button is a bare text with a glow from its animator, here it becomes a framed box
                    UnityEngine.Object.DestroyImmediate(b.GetComponent<Animator>());
                    UnityEngine.Object.DestroyImmediate(b.GetComponent<HorizontalLayoutGroup>());
                    UnityEngine.Object.DestroyImmediate(text.GetComponent<LayoutElement>());
                    text.transform.SetParent(b.transform, false);
                    foreach (Transform t in b.transform.Cast<Transform>().ToArray())
                    {
                        if (t != text.transform) UnityEngine.Object.DestroyImmediate(t.gameObject);
                    }
                    GameObject framed = UnityEngine.Object.Instantiate(frame.gameObject, b.transform, false);
                    framed.name = "frame";
                    framed.transform.SetAsFirstSibling();
                    Stretch((RectTransform)framed.transform, 0f);
                    Stretch(text.rectTransform, 18f);
                    text.alignment = TextAlignmentOptions.Center;
                    text.textWrappingMode = TextWrappingModes.Normal;
                    text.enableAutoSizing = true;
                    text.fontSizeMin = 22f;
                    text.fontSizeMax = 32f;
                    string key = AskWindow.Key(values[n]);
                    b.AddComponent<ModLabel>().Setup(text, () => Lang.T(key));
                    var size = b.GetComponent<LayoutElement>() ?? b.AddComponent<LayoutElement>();
                    size.minWidth = size.preferredWidth = -1f;
                    size.flexibleWidth = 1f;
                    size.minHeight = size.preferredHeight = 120f;
                    var image = b.GetComponent<Image>();
                    if (image != null)
                    {
                        image.sprite = null;
                        image.color = Color.clear;
                    }
                    var button = b.GetComponent<Button>();
                    button.onClick = new Button.ButtonClickedEvent();
                    button.transition = Selectable.Transition.None;
                    choices[n] = b.AddComponent<AskChoice>();
                    choices[n].Setup(button, framed, text, accent);
                }

                // The game's own confirm button stays below and applies the choice
                Button confirm = sample;
                confirm.onClick = new Button.ButtonClickedEvent();

                // The checkbox row of the yes-no window
                Toggle check = Popup.YesNoWithCheckbox.GetComponentsInChildren<Toggle>(true)
                    .First(t => t.GetComponentInParent<TMP_Dropdown>(true) == null);
                GameObject row = UnityEngine.Object.Instantiate(check.transform.parent.gameObject, windowBox, false);
                row.name = "SmoothNet hide row";
                row.SetActive(true);
                row.transform.SetSiblingIndex(list.transform.GetSiblingIndex() + 1);
                var toggle = row.GetComponentInChildren<Toggle>(true);
                toggle.onValueChanged = new Toggle.ToggleEvent();
                toggle.SetIsOnWithoutNotify(false);
                TMP_Text hideText = toggle.GetComponentInChildren<TMP_Text>(true);
                foreach (var l in hideText.GetComponents<LocalizeStringEvent>()) UnityEngine.Object.DestroyImmediate(l);
                toggle.gameObject.AddComponent<ModLabel>().Setup(hideText, () => Lang.T("askHide"));

                // Left and right through the choices, down to the checkbox and the confirm button
                for (int n = 0; n < choices.Length; n++)
                {
                    Link(choices[n].Button, null, toggle, n > 0 ? choices[n - 1].Button : null, n + 1 < choices.Length ? choices[n + 1].Button : null);
                }
                Link(toggle, choices[0].Button, confirm, null, null);
                Link(confirm, toggle, null, null, null);

                // Room for a longer text and the buttons
                var box = (RectTransform)windowBox.parent;
                box.sizeDelta += new Vector2(360f, 330f);

                var rect = (RectTransform)copy.transform;
                rect.offsetMin = rect.offsetMax = Vector2.zero;
                var canvas = copy.GetComponent<Canvas>();
                if (canvas != null) canvas.enabled = true;

                var ask = copy.AddComponent<AskWindow>();
                ask.Setup(values.ToArray(), choices, confirm, toggle, message, box, copy.GetComponentInChildren<TinyScaleTransition>(true));
                copy.SetActive(false);
                copy.transform.SetParent(template.transform.parent, false);
                return ask;
            }
            finally
            {
                UnityEngine.Object.Destroy(holder);
            }
        }

        private static void Link(Selectable s, Selectable up, Selectable down, Selectable left, Selectable right)
        {
            s.navigation = new Navigation { mode = Navigation.Mode.Explicit, selectOnUp = up, selectOnDown = down, selectOnLeft = left, selectOnRight = right };
        }

        private static void Stretch(RectTransform r, float inset)
        {
            r.anchorMin = Vector2.zero;
            r.anchorMax = Vector2.one;
            r.pivot = new Vector2(0.5f, 0.5f);
            r.offsetMin = new Vector2(inset, inset);
            r.offsetMax = new Vector2(-inset, -inset);
        }
    }

    internal sealed class AskWindow : MonoBehaviour, IDeviceChangedHandler
    {
        private Connection[] values;
        private AskChoice[] choices;
        private Button confirm;
        private Toggle hide;
        private TMP_Text message;
        private TinyScaleTransition appear;
        private RectTransform box;
        private bool grown;
        private string shown;
        private int picked;
        private bool? backWas;
        private float pickedAt;

        // On the screen now, the game's menu under it must not take the selection back
        internal static AskWindow Active;

        internal bool Has(GameObject o) => o != null && o.activeInHierarchy && o.transform.IsChildOf(transform);

        internal void SelectPicked()
        {
            GameObject target = choices[picked].gameObject;
            InputManager.ForEachConnectedDevice(d =>
            {
                if (!d.MultiplayerEventSystem.alreadySelecting && !Has(d.MultiplayerEventSystem.currentSelectedGameObject)) d.MultiplayerEventSystem.SetSelectedGameObject(target);
            });
            Focus(target);
        }

        private static void Focus(GameObject target)
        {
            EventSystem system = TinyUISingleton<TinyUIController>.Instance.EventSystem;
            if (system != null && !system.alreadySelecting) system.SetSelectedGameObject(target);
        }

        internal static string Key(Connection c) => c == Connection.SteamOnly ? "conSteamOnly" : c == Connection.SteamTraffic ? "conSteam" : "conUsual";

        internal void Setup(Connection[] values, AskChoice[] choices, Button confirm, Toggle hide, TMP_Text message, RectTransform box, TinyScaleTransition appear)
        {
            this.box = box;
            message.raycastTarget = true;
            message.gameObject.AddComponent<NewVersionLink>().Label = message;
            this.values = values;
            this.choices = choices;
            this.confirm = confirm;
            this.hide = hide;
            this.message = message;
            this.appear = appear;
            for (int i = 0; i < choices.Length; i++)
            {
                int n = i;
                choices[i].Button.onClick.AddListener(() =>
                {
                    picked = n;
                    pickedAt = Time.unscaledTime;
                    LinkUp();
                    // With a gamepad or the keyboard the next press confirms, the mouse goes there by itself
                    var mouse = Mouse.current;
                    if (mouse == null || !mouse.leftButton.wasReleasedThisFrame) next = confirm.gameObject;
                });
            }
            confirm.onClick.AddListener(Apply);
        }

        private GameObject next;

        // Up from the checkbox goes to the picked box
        private void LinkUp()
        {
            Navigation up = hide.navigation;
            up.selectOnUp = choices[picked].Button;
            hide.navigation = up;
        }

        private int Current => Mathf.Max(0, Array.IndexOf(values, Plugin.SteamMode.Value));

        internal void Open()
        {
            transform.SetAsLastSibling();
            hide.SetIsOnWithoutNotify(false);
            picked = Current;
            LinkUp();
            shown = null;
            next = null;
            Active = this;
            gameObject.SetActive(true);
            if (appear != null)
            {
                appear.transform.localScale = Vector3.one;
                try { appear.Show(); }
                catch (Exception) { appear.transform.localScale = Vector3.one; }
            }
            var ui = TinyUISingleton<TinyUIController>.Instance;
            backWas = ui.IsBackEnabled;
            ui.SetIsBackButtonEnabled(false);
            InputManager.BlockNavigationInput();
            ComponentSingleton<InputManager>.Instance.IsCombinedSelectionActive = true;
            InputManager.AddDeviceListener(this);
            GameObject first = choices[picked].gameObject;
            InputManager.ForEachConnectedDevice(d =>
            {
                d.MultiplayerEventSystem.playerRoot = gameObject;
                d.MultiplayerEventSystem.SetSelectedGameObject(first);
            });
            if (ui.EventSystem != null) ui.EventSystem.SetSelectedGameObject(first);
            Plugin.Log.LogInfo("Connection window shown, now " + Plugin.SteamMode.Value);
        }

        private void Apply()
        {
            // Not with the same press that has picked the box
            if (!gameObject.activeSelf || Time.unscaledTime - pickedAt < 0.15f) return;
            Plugin.SteamMode.Value = values[picked];
            Close(true);
        }

        private void Close(bool applied)
        {
            if (!gameObject.activeSelf) return;
            if (hide.isOn) Plugin.AskOnStart.Value = false;
            Active = null;
            gameObject.SetActive(false);
            InputManager.RemoveDeviceListener(this);
            InputManager.BlockNavigationInput();
            if (TinyUIController.IsValid && backWas.HasValue) TinyUISingleton<TinyUIController>.Instance.SetIsBackButtonEnabled(backWas.Value);
            backWas = null;
            InputManager.RefreshNavigationRootForAllConnectedDevices();
            ConnectionAsk.SelectInView();
            Plugin.Log.LogInfo((applied ? "Connection chosen: " : "Connection window closed, kept ") + Plugin.SteamMode.Value
                + (hide.isOn ? ", the window is off from now on" : ""));
        }

        private void OnDisable()
        {
            if (Active == this) Active = null;
            if (!GlobalVars.isQuitting) InputManager.RemoveDeviceListener(this);
        }

        // The picked box is lit, the one under the pointer or the gamepad is a bit bigger; the text tells about the picked one
        private void Update()
        {
            if (next != null)
            {
                GameObject target = next;
                next = null;
                InputManager.ForEachConnectedDevice(d => d.MultiplayerEventSystem.SetSelectedGameObject(target));
                Focus(target);
            }
            GameObject focus = null;
            InputManager.ForEachConnectedDevice(d =>
            {
                if (focus == null) focus = d.MultiplayerEventSystem.currentSelectedGameObject;
            });
            for (int i = 0; i < choices.Length; i++) choices[i].Show(i == picked, choices[i].gameObject == focus);
            string now = Lang.Code + picked + Plugin.SteamMode.Value + Versions.Newer;
            if (now == shown) return;
            shown = now;
            string key = Key(values[picked]);
            message.text = Lang.F("askTitle", Lang.T(Key(Plugin.SteamMode.Value))) + " " + Lang.T("askHint") + "\n\n<b>" + Lang.T(key) + "</b>\n"
                + Lang.F(key + "Info", Lang.T("conSteam"));
            if (Versions.Newer == null) return;
            message.text += "\n\n<size=80%><link=\"new\"><u>" + Versions.NewerShort + "</u></link></size>";
            if (grown) return;
            grown = true;
            box.sizeDelta += new Vector2(0f, 70f);
        }

        public void OnDeviceConnected(PlayerDevice device)
        {
            device.OnButtonPressed -= OnButtonPressed;
            device.OnButtonPressed += OnButtonPressed;
        }

        public void OnDeviceDisconnected(PlayerDevice device)
        {
            device.OnButtonPressed -= OnButtonPressed;
        }

        public void OnDeviceOverride(byte oldInputId, PlayerDevice device) => OnDeviceConnected(device);

        // Back closes the window and keeps the connection as it was
        public void OnButtonPressed(PlayerDevice device, InputAction action)
        {
            if (!ComponentSingleton<MainMenuInputController>.IsValid) return;
            if (ComponentSingleton<MainMenuInputController>.Instance.MenuCancelButton.IsTriggeredBy(action)) Close(false);
        }
    }

    // Every frame the game checks that the selection is inside its own menu and returns it there.
    // While our window is open, the menu to check is our window
    [HarmonyPatch(typeof(TinyUIController), "ValidateSelection")]
    internal static class AskSelectionPatch
    {
        private static bool Prefix(GameObject go, ref bool __result)
        {
            if (AskWindow.Active == null) return true;
            __result = AskWindow.Active.Has(go);
            return false;
        }
    }

    [HarmonyPatch(typeof(TinyUIController), "HandleMissingSelection")]
    internal static class AskReselectPatch
    {
        private static bool Prefix()
        {
            if (AskWindow.Active == null) return true;
            AskWindow.Active.SelectPicked();
            return false;
        }
    }

    // One of the three boxes: the window's own fill and border, lit when picked
    internal sealed class AskChoice : MonoBehaviour
    {
        internal Button Button;
        private TMP_Text text;
        private Image fill, border;
        private Color fillColor, borderColor, accent;
        private int state = -1;

        internal void Setup(Button button, GameObject frame, TMP_Text text, Color accent)
        {
            Button = button;
            this.text = text;
            this.accent = accent;
            foreach (var image in frame.GetComponentsInChildren<Image>(true))
            {
                if (image.name == "border") border = image;
                else if (fill == null) fill = image;
            }
            if (fill != null) fillColor = fill.color;
            if (border != null) borderColor = border.color;
        }

        internal void Show(bool picked, bool focused)
        {
            int now = (picked ? 1 : 0) + (focused ? 2 : 0);
            if (now == state) return;
            state = now;
            if (fill != null) fill.color = picked ? Color.Lerp(fillColor, accent, 0.35f) : fillColor;
            if (border != null) border.color = picked || focused ? accent : borderColor;
            text.color = picked ? Color.white : accent;
            transform.localScale = focused ? new Vector3(1.06f, 1.06f, 1f) : Vector3.one;
        }
    }
}
