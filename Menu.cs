using System;
using HarmonyLib;
using OctofoxGames.Core.Utils.UI;
using TMPro;
using UnityEngine;
using UnityEngine.Localization.Components;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace WildWoodsSmoothNet
{
    // Our switches in the game's own settings, tab Network (main menu and the pause menu of an online game).
    // They are copies of the toggle the game already has there, so look, sounds and gamepad control are the game's.
    internal static class Menu
    {
        private const string Prefix = "SmoothNet ";
        private const string TemplateKey = "IsRoomNameHidden";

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
                Plugin.Log.LogError("No switches in the settings: " + e);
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
                            AddTo(t.gameObject);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("No switches in the settings: " + e);
            }
        }

        private static void AddTo(GameObject template)
        {
            Transform content = template.transform.parent;
            foreach (Transform child in content)
            {
                if (child.name.StartsWith(Prefix)) return;
            }
            Add(template, content, "setOverlay", () => Plugin.OverlayShow.Value, v => Plugin.OverlayShow.Value = v);
            if (!SteamLink.Broken)
            {
                Add(template, content, "setSteam", () => Plugin.SteamUse.Value, v => Plugin.SteamUse.Value = v);
            }
            if (Plugin.ItemsReady)
            {
                Add(template, content, "setItems", () => Plugin.PredictPickup.Value || Plugin.PredictThrow.Value, v =>
                {
                    Plugin.PredictPickup.Value = v;
                    Plugin.PredictThrow.Value = v;
                });
            }
            Add(template, content, "setSmooth", () => Plugin.SmoothEnabled.Value, v =>
            {
                Plugin.SmoothEnabled.Value = v;
                Plugin.SendPosition.Value = v;
                Plugin.AcceptPosition.Value = v;
                Plugin.StopOnMissingInput.Value = v;
            });
            if (!FairHits.Broken || !FairDodge.Broken)
            {
                Add(template, content, "setHits", () => Plugin.FairHits.Value || Plugin.FairDodge.Value, v =>
                {
                    Plugin.FairHits.Value = v;
                    Plugin.FairDodge.Value = v;
                });
            }
            Plugin.Log.LogInfo("Switches added to the Network settings, scene " + template.scene.name);
        }

        private static void Add(GameObject template, Transform content, string key, Func<bool> get, Action<bool> set)
        {
            // Copied under a disabled parent: the copy must not wake up before the game's own saving is off it
            var holder = new GameObject("SmoothNetHolder");
            holder.SetActive(false);
            try
            {
                GameObject copy = UnityEngine.Object.Instantiate(template, holder.transform, false);
                copy.name = Prefix + key;
                UnityEngine.Object.DestroyImmediate(copy.GetComponent<UIPlayerPrefSaveToggle>());
                var text = copy.GetComponentInChildren<TMP_Text>(true);
                foreach (var l in copy.GetComponentsInChildren<LocalizeStringEvent>(true))
                {
                    UnityEngine.Object.DestroyImmediate(l);
                }
                copy.AddComponent<ModSwitch>().Setup(copy.GetComponent<Toggle>(), text, key, get, set);
                copy.SetActive(true);
                copy.transform.SetParent(content, false);
            }
            finally
            {
                UnityEngine.Object.Destroy(holder);
            }
        }
    }

    internal sealed class ModSwitch : MonoBehaviour
    {
        private Toggle toggle;
        private TMP_Text label;
        private string key;
        private Func<bool> get;
        private string shownLanguage;

        internal void Setup(Toggle toggle, TMP_Text label, string key, Func<bool> get, Action<bool> set)
        {
            this.toggle = toggle;
            this.label = label;
            this.key = key;
            this.get = get;
            toggle.onValueChanged.AddListener(v => set(v));
            Refresh();
        }

        private void OnEnable()
        {
            if (toggle != null) Refresh();
        }

        // The value can change from the hot key and the language from the neighbour tab
        private void Update()
        {
            if (toggle != null) Refresh();
        }

        private void Refresh()
        {
            if (toggle.isOn != get()) toggle.SetIsOnWithoutNotify(get());
            string lang = Lang.Code;
            if (lang != shownLanguage && label != null)
            {
                shownLanguage = lang;
                label.text = Lang.T(key);
            }
        }
    }
}
