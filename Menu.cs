using System;
using System.Collections.Generic;
using HarmonyLib;
using OctofoxGames.Core.Utils.Quality;
using OctofoxGames.Core.Utils.UI;
using OctofoxGames.WildWoods.Scenes.Menu.UI;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.Localization.Components;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace WildWoodsSmoothNet
{
    // Our options in the game's own settings, tab Network (main menu and the pause menu of an online game).
    // They are copies of controls the game already has there, so look, sounds and gamepad control are the game's.
    internal static class Menu
    {
        private const string Prefix = "SmoothNet ";
        private const string TemplateKey = "IsRoomNameHidden";
        private const string Author = "Leden4ik";
        private const float FooterHeight = 110f;

        private static AccessTools.FieldRef<UIPlayerPrefSaveToggle, string> saveKey;

        internal static void Init()
        {
            try
            {
                saveKey = AccessTools.FieldRefAccess<UIPlayerPrefSaveToggle, string>("saveKey");
                SceneManager.sceneLoaded += OnSceneLoaded;
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("No options in the settings: " + e);
            }
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            try
            {
                foreach (GameObject root in scene.GetRootGameObjects())
                {
                    foreach (var t in root.GetComponentsInChildren<UIPlayerPrefSaveToggle>(true))
                    {
                        if (saveKey(t) == TemplateKey && t.transform.parent != null && t.transform.parent.parent != null
                            && t.transform.parent.parent.name == "NetworkContainer")
                        {
                            AddTo(t.gameObject, FindDropdown(scene));
                        }
                    }
                    // The game's codes are 5 characters long, the code of a Steam room is longer
                    foreach (var join in root.GetComponentsInChildren<UIJoinRoomName>(true))
                    {
                        if (Plugin.RoomBroken) continue;
                        var field = Traverse.Create(join).Field("inputField").GetValue<TMP_InputField>()
                            ?? join.GetComponentInChildren<TMP_InputField>(true);
                        if (field == null)
                        {
                            Plugin.Log.LogWarning("No room code field, a Steam room code may not fit");
                        }
                        else if (field.characterLimit > 0 && field.characterLimit < SteamRoom.CodeLength)
                        {
                            Plugin.Log.LogInfo("Room code field: " + field.characterLimit + " characters, now " + SteamRoom.CodeLength);
                            field.characterLimit = SteamRoom.CodeLength;
                        }
                        // The field has a second limit of its own, and it throws the letter q away, our codes may have it
                        if (field != null && field.inputValidator is TextFieldRegexValidator check && check.maxLenght < SteamRoom.CodeLength)
                        {
                            Plugin.Log.LogInfo("Room code check: " + check.maxLenght + " characters of " + check.regex + ", now " + SteamRoom.CodeLength);
                            check.maxLenght = SteamRoom.CodeLength;
                            check.regex = "[^a-z0-9]";
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("No options in the settings: " + e);
            }
        }

        private static GameObject FindDropdown(Scene scene)
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                var d = root.GetComponentInChildren<QualitySettingsDropdown>(true);
                if (d != null && d.GetComponent<TMP_Dropdown>() != null) return d.gameObject;
            }
            return null;
        }

        private static void AddTo(GameObject template, GameObject dropdown)
        {
            Transform content = template.transform.parent;
            foreach (Transform child in content)
            {
                if (child.name.StartsWith(Prefix)) return;
            }
            Part("author", () => AddAuthor(template, content));
            if (Plugin.CheckUpdates.Value) Part("newVersion", () => AddNewVersion(template, content));
            Part("overlay", () => AddSwitch(template, content, "setOverlay", () => Plugin.OverlayShow.Value, v => Plugin.OverlayShow.Value = v));
            if (dropdown != null && !(SteamLink.Broken && Plugin.RoomBroken)) Part("connection", () => AddConnection(dropdown, content));
            if (!ConnectionAsk.Broken && !(SteamLink.Broken && Plugin.RoomBroken)) Part("ask", () => AddSwitch(template, content, "setAsk", () => Plugin.AskOnStart.Value, v => Plugin.AskOnStart.Value = v));
            if (!RoomList.Broken) Part("rooms", () => AddSwitch(template, content, "setRooms", () => Plugin.ShowRoomList.Value, v => Plugin.ShowRoomList.Value = v));
            if (Plugin.ItemsReady)
            {
                Part("items", () => AddSwitch(template, content, "setItems", () => Plugin.PredictPickup.Value || Plugin.PredictThrow.Value, v =>
                {
                    Plugin.PredictPickup.Value = v;
                    Plugin.PredictThrow.Value = v;
                    Plugin.PredictStorage.Value = v;
                }));
            }
            Part("smooth", () => AddSwitch(template, content, "setSmooth", () => Plugin.SmoothEnabled.Value, v =>
            {
                Plugin.SmoothEnabled.Value = v;
                Plugin.SendPosition.Value = v;
                Plugin.AcceptPosition.Value = v;
                Plugin.StopOnMissingInput.Value = v;
            }));
            if (!FairHits.Broken || !FairDodge.Broken)
            {
                Part("hits", () => AddSwitch(template, content, "setHits", () => Plugin.FairHits.Value || Plugin.FairDodge.Value, v =>
                {
                    Plugin.FairHits.Value = v;
                    Plugin.FairDodge.Value = v;
                }));
            }
            if (!StuckEnemies.Broken) Part("stuck", () => AddSwitch(template, content, "setStuck", () => Plugin.FreeStuckEnemies.Value, v => Plugin.FreeStuckEnemies.Value = v));
            if (!Bloodrage.Broken) Part("bloodrage", () => AddSwitch(template, content, "setBlood", () => Plugin.BloodrageChallenge.Value, v => Plugin.BloodrageChallenge.Value = v));
            Part("scroll", () => AddScroll((RectTransform)content, dropdown));
            Plugin.Log.LogInfo("Options added to the Network settings, scene " + template.scene.name);
        }

        internal static void Part(string name, Action add)
        {
            try { add(); }
            catch (Exception e) { Plugin.Log.LogError("Settings, " + name + ": " + e); }
        }

        // Copied under a disabled parent: the copy must not wake up before the game's own saving is off it
        internal static GameObject Copy(GameObject template, Transform parent, string name, Action<GameObject> change)
        {
            var holder = new GameObject("SmoothNetHolder");
            holder.SetActive(false);
            try
            {
                GameObject copy = UnityEngine.Object.Instantiate(template, holder.transform, false);
                copy.name = Prefix + name;
                foreach (var l in copy.GetComponentsInChildren<LocalizeStringEvent>(true)) UnityEngine.Object.DestroyImmediate(l);
                change(copy);
                copy.SetActive(true);
                copy.transform.SetParent(parent, false);
                return copy;
            }
            finally
            {
                UnityEngine.Object.Destroy(holder);
            }
        }

        private static void AddSwitch(GameObject template, Transform content, string key, Func<bool> get, Action<bool> set)
        {
            Copy(template, content, key, copy =>
            {
                UnityEngine.Object.DestroyImmediate(copy.GetComponent<UIPlayerPrefSaveToggle>());
                copy.AddComponent<ModLabel>().Setup(copy.GetComponentInChildren<TMP_Text>(true), () => Lang.T(key));
                copy.AddComponent<ModSwitch>().Setup(copy.GetComponent<Toggle>(), get, set);
            });
        }

        // A line of text above our options: whose they are
        private static void AddAuthor(GameObject template, Transform content)
        {
            var row = new GameObject(Prefix + "author", typeof(RectTransform));
            row.layer = template.layer;
            row.transform.SetParent(content, false);
            ((RectTransform)row.transform).sizeDelta = ((RectTransform)template.transform).sizeDelta;
            var plugin = (BepInEx.BepInPlugin)Attribute.GetCustomAttribute(typeof(Plugin), typeof(BepInEx.BepInPlugin));
            string version = plugin.Version.ToString();
            Copy(template.GetComponentInChildren<TMP_Text>(true).gameObject, row.transform, "text", copy =>
            {
                var rect = (RectTransform)copy.transform;
                rect.anchorMin = Vector2.zero;
                rect.anchorMax = Vector2.one;
                rect.pivot = new Vector2(0.5f, 0.5f);
                rect.offsetMin = rect.offsetMax = Vector2.zero;
                var text = copy.GetComponent<TMP_Text>();
                text.color = Color.white;
                text.alignment = TextAlignmentOptions.MidlineLeft;
                text.textWrappingMode = TextWrappingModes.NoWrap;
                copy.AddComponent<ModLabel>().Setup(text, () => Lang.F("setAuthor", version, Author));
            });
        }

        private static void AddNewVersion(GameObject template, Transform content)
        {
            var row = new GameObject(Prefix + "newVersion", typeof(RectTransform));
            row.layer = template.layer;
            row.transform.SetParent(content, false);
            ((RectTransform)row.transform).sizeDelta = ((RectTransform)template.transform).sizeDelta;
            var place = row.AddComponent<LayoutElement>();
            Copy(template.GetComponentInChildren<TMP_Text>(true).gameObject, row.transform, "text", copy =>
            {
                var rect = (RectTransform)copy.transform;
                rect.anchorMin = Vector2.zero;
                rect.anchorMax = Vector2.one;
                rect.pivot = new Vector2(0.5f, 0.5f);
                rect.offsetMin = rect.offsetMax = Vector2.zero;
                var text = copy.GetComponent<TMP_Text>();
                text.color = Color.white;
                text.alignment = TextAlignmentOptions.MidlineLeft;
                text.fontSizeMax = text.fontSize;
                text.fontSizeMin = 18f;
                text.enableAutoSizing = true;
                text.textWrappingMode = TextWrappingModes.NoWrap;
                row.AddComponent<NewVersionLine>().Setup(text, place);
            });
        }

        private static void AddConnection(GameObject template, Transform content)
        {
            Copy(template, content, "setConnection", copy =>
            {
                UnityEngine.Object.DestroyImmediate(copy.GetComponent<QualitySettingsDropdown>());
                var dropdown = copy.GetComponent<TMP_Dropdown>();
                dropdown.onValueChanged = new TMP_Dropdown.DropdownEvent();
                TMP_Text title = null;
                foreach (var t in copy.GetComponentsInChildren<TMP_Text>(true))
                {
                    if (t != dropdown.captionText && t != dropdown.itemText && t != dropdown.placeholder)
                    {
                        title = t;
                        break;
                    }
                }
                // Our lines are longer than the names of the quality levels
                foreach (TMP_Text t in new[] { dropdown.captionText, dropdown.itemText })
                {
                    t.enabled = true;
                    t.fontSizeMax = t.fontSize;
                    t.fontSizeMin = 18f;
                    t.enableAutoSizing = true;
                    t.textWrappingMode = TextWrappingModes.NoWrap;
                }
                copy.AddComponent<ModLabel>().Setup(title, () => Lang.T("setConnection"));
                copy.AddComponent<ModSelect>().Setup(dropdown);
            });
        }

        // The tab was made for three lines and has no scrolling
        private static void AddScroll(RectTransform content, GameObject dropdown)
        {
            var container = (RectTransform)content.parent;
            var view = new GameObject(Prefix + "view", typeof(RectTransform));
            view.layer = content.gameObject.layer;
            view.SetActive(false);
            var viewport = (RectTransform)view.transform;
            viewport.SetParent(container, false);
            viewport.SetSiblingIndex(content.GetSiblingIndex());
            viewport.anchorMin = Vector2.zero;
            viewport.anchorMax = Vector2.one;
            viewport.pivot = new Vector2(0.5f, 1f);
            viewport.offsetMin = new Vector2(0f, FooterHeight);
            viewport.offsetMax = Vector2.zero;
            view.AddComponent<RectMask2D>();
            // So that the wheel works between the lines too
            view.AddComponent<Image>().color = Color.clear;

            content.SetParent(viewport, false);
            content.anchorMin = new Vector2(0f, 1f);
            content.anchorMax = Vector2.one;
            content.pivot = new Vector2(0.5f, 1f);
            content.anchoredPosition = Vector2.zero;
            content.sizeDelta = Vector2.zero;
            var layout = content.GetComponent<VerticalLayoutGroup>();
            layout.padding = new RectOffset(layout.padding.left, layout.padding.right, 80, 40);
            content.gameObject.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            var scroll = view.AddComponent<ScrollRect>();
            scroll.content = content;
            scroll.viewport = viewport;
            scroll.horizontal = false;
            scroll.vertical = true;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 0f;

            Scrollbar bar = dropdown == null ? null : dropdown.GetComponentInChildren<Scrollbar>(true);
            if (bar != null)
            {
                Copy(bar.gameObject, viewport, "bar", copy =>
                {
                    var rect = (RectTransform)copy.transform;
                    rect.anchorMin = new Vector2(0.5f, 0f);
                    rect.anchorMax = new Vector2(0.5f, 1f);
                    rect.pivot = new Vector2(0.5f, 0.5f);
                    rect.sizeDelta = new Vector2(rect.sizeDelta.x, -80f);
                    rect.anchoredPosition = new Vector2(570f, 0f);
                    var b = copy.GetComponent<Scrollbar>();
                    b.navigation = new Navigation { mode = Navigation.Mode.None };
                    b.onValueChanged = new Scrollbar.ScrollEvent();
                    scroll.verticalScrollbar = b;
                    scroll.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.AutoHide;
                });
            }
            view.AddComponent<ModScroll>().Setup(scroll);
            view.SetActive(true);
        }
    }

    // Keeps a text in the language of the game, the language changes on the neighbour tab
    internal sealed class ModLabel : MonoBehaviour
    {
        private TMP_Text label;
        private Func<string> text;
        private string shownLanguage;

        internal void Setup(TMP_Text label, Func<string> text)
        {
            this.label = label;
            this.text = text;
            Update();
        }

        private void Update()
        {
            if (label == null) return;
            string lang = Lang.Code;
            if (lang == shownLanguage) return;
            shownLanguage = lang;
            label.text = text();
        }
    }

    internal sealed class ModSwitch : MonoBehaviour
    {
        private Toggle toggle;
        private Func<bool> get;
        private bool shown;

        // The game resends the toggle's state when the settings open, and that state may be old,
        // so only a change from what was shown counts
        internal void Setup(Toggle toggle, Func<bool> get, Action<bool> set)
        {
            this.toggle = toggle;
            this.get = get;
            toggle.onValueChanged.AddListener(v =>
            {
                if (v == shown) return;
                shown = v;
                set(v);
            });
            Sync();
        }

        private void OnEnable() => Sync();

        // The value can change from the hot key or the window at startup
        private void Update() => Sync();

        private void Sync()
        {
            if (toggle == null) return;
            shown = get();
            if (toggle.isOn != shown) toggle.SetIsOnWithoutNotify(shown);
        }
    }

    internal sealed class ModSelect : MonoBehaviour
    {
        private readonly List<Connection> values = new List<Connection>();
        private TMP_Dropdown dropdown;
        private string shownLanguage;

        internal void Setup(TMP_Dropdown dropdown)
        {
            this.dropdown = dropdown;
            values.Add(Connection.Usual);
            if (!SteamLink.Broken) values.Add(Connection.SteamTraffic);
            if (!Plugin.RoomBroken) values.Add(Connection.SteamOnly);
            dropdown.onValueChanged.AddListener(i =>
            {
                if (i >= 0 && i < values.Count) Plugin.SteamMode.Value = values[i];
            });
            Update();
        }

        private void Update()
        {
            if (dropdown == null || dropdown.IsExpanded) return;
            string lang = Lang.Code;
            int index = Mathf.Max(0, values.IndexOf(Plugin.SteamMode.Value));
            bool same = lang == shownLanguage;
            if (same && dropdown.value == index) return;
            if (!same)
            {
                shownLanguage = lang;
                dropdown.options.Clear();
                foreach (Connection c in values)
                {
                    string key = c == Connection.Usual ? "conUsual" : c == Connection.SteamTraffic ? "conSteam" : "conSteamOnly";
                    dropdown.options.Add(new TMP_Dropdown.OptionData(Lang.T(key)));
                }
            }
            dropdown.SetValueWithoutNotify(index);
            dropdown.RefreshShownValue();
        }
    }

    // The wheel, and following the selected line for a gamepad or the keyboard
    internal sealed class ModScroll : MonoBehaviour, IScrollHandler, IBeginDragHandler
    {
        private const float WheelStep = 110f;
        private const float Margin = 30f;

        private ScrollRect scroll;
        private GameObject lastSelected;
        private float target;
        private bool moving;

        internal void Setup(ScrollRect scroll)
        {
            this.scroll = scroll;
        }

        private float Range => Mathf.Max(0f, scroll.content.rect.height - scroll.viewport.rect.height);

        private void OnEnable()
        {
            lastSelected = null;
            moving = false;
            if (scroll == null || scroll.content == null) return;
            Vector2 p = scroll.content.anchoredPosition;
            scroll.content.anchoredPosition = new Vector2(p.x, 0f);
        }

        public void OnScroll(PointerEventData e)
        {
            MoveTo((moving ? target : scroll.content.anchoredPosition.y) - Mathf.Clamp(e.scrollDelta.y, -1f, 1f) * WheelStep);
        }

        public void OnBeginDrag(PointerEventData e)
        {
            moving = false;
        }

        private void MoveTo(float y)
        {
            target = Mathf.Clamp(y, 0f, Range);
            moving = true;
            scroll.velocity = Vector2.zero;
        }

        private void Update()
        {
            if (scroll == null || scroll.content == null) return;
            Follow();
            if (!moving) return;
            Vector2 p = scroll.content.anchoredPosition;
            p.y = Mathf.Lerp(p.y, target, 1f - Mathf.Exp(-18f * Time.unscaledDeltaTime));
            if (Mathf.Abs(p.y - target) < 0.5f)
            {
                p.y = target;
                moving = false;
            }
            scroll.content.anchoredPosition = p;
        }

        private void Follow()
        {
            GameObject selected = EventSystem.current == null ? null : EventSystem.current.currentSelectedGameObject;
            if (selected == lastSelected) return;
            lastSelected = selected;
            if (selected == null || selected.transform.parent != scroll.content) return;
            var row = (RectTransform)selected.transform;
            // The mouse selects a line by pointing at it: the list must not run away from under the pointer
            if (Mouse.current != null)
            {
                Canvas canvas = GetComponentInParent<Canvas>();
                Canvas rootCanvas = canvas == null ? null : canvas.rootCanvas;
                Camera cam = rootCanvas == null || rootCanvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : rootCanvas.worldCamera;
                if (RectTransformUtility.RectangleContainsScreenPoint(row, Mouse.current.position.ReadValue(), cam)) return;
            }
            // From the top edge of the list down
            float top = -(row.localPosition.y + row.rect.yMax);
            float bottom = -(row.localPosition.y + row.rect.yMin);
            float shown = moving ? target : scroll.content.anchoredPosition.y;
            float height = scroll.viewport.rect.height;
            // The first line: show the empty space above too
            if (top < 120f) MoveTo(0f);
            else if (top - Margin < shown) MoveTo(top - Margin);
            else if (bottom + Margin > shown + height) MoveTo(bottom + Margin - height);
        }
    }
}
