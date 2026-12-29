using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Fusion;
using HarmonyLib;
using OctofoxGames.Core.Utils;
using OctofoxGames.Core.Utils.Condition;
using OctofoxGames.WildWoods.Scenes.Game;
using OctofoxGames.WildWoods.Scenes.Menu;
using OctofoxGames.WildWoods.Scenes.Menu.UI.SessionBrowser;
using OctofoxGames.WildWoods.Utils.Network.FusionHelper;
using OctofoxGames.WildWoods.Utils.NetworkRegion;
using TinyTools.TinyUI;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Localization;
using UnityEngine.Localization.Components;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace WildWoodsSmoothNet
{
    // The list of open rooms on the join screen. The game has the whole screen already, but hides it and shows
    // the choice of devices in its place. Quick play and joining by the code stay as they were.
    internal static class RoomList
    {
        internal static bool Broken;

        private static readonly AccessTools.FieldRef<DisableByLocalCondition, bool> validateOnEnable =
            AccessTools.FieldRefAccess<DisableByLocalCondition, bool>("validateOnEnable");
        private static readonly AccessTools.FieldRef<UISessionBrowser, bool> startOnEnable =
            AccessTools.FieldRefAccess<UISessionBrowser, bool>("startBrowserOnEnable");
        private static readonly AccessTools.FieldRef<UISessionBrowser, UISessionBrowserEntry> entryPrefab =
            AccessTools.FieldRefAccess<UISessionBrowser, UISessionBrowserEntry>("entryPrefab");
        private static readonly AccessTools.FieldRef<UISessionBrowserEntry, TMP_Text> infoText =
            AccessTools.FieldRefAccess<UISessionBrowserEntry, TMP_Text>("infoText");

        private static readonly AccessTools.FieldRef<TinyButton, TinyTarget> buttonTarget =
            AccessTools.FieldRefAccess<TinyButton, TinyTarget>("target");
        private static readonly AccessTools.FieldRef<UINetworkRegionDropdown, RegionDropdownItem[]> regionItems =
            AccessTools.FieldRefAccess<UINetworkRegionDropdown, RegionDropdownItem[]>("regionsItems");

        // The line with the region above the list
        private const float RegionHeight = 85f;

        private static GameObject list;
        private static GameObject devices;
        private static GameObject button;

        // The region picked above the list, the one in the game's settings is not touched
        private static string picked, pickedOver;
        private static float busyUntil;

        // Between the start of a join by the code or from the list and its result
        private static bool joining;

        internal static void Init()
        {
            SceneManager.sceneLoaded += OnSceneLoaded;
            Plugin.ShowRoomList.SettingChanged += (s, e) => Apply();
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (Broken) return;
            try
            {
                foreach (GameObject root in scene.GetRootGameObjects())
                {
                    var browser = root.GetComponentInChildren<UISessionBrowser>(true);
                    if (browser != null)
                    {
                        Attach(browser);
                        Menu.Part("room list button", () => AddButton(scene, browser.GetComponentInParent<TinyView>(true)));
                        Menu.Part("room list region", () => AddRegion(scene, list.transform));
                        Apply();
                        return;
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("No room list: " + e);
                list = devices = button = null;
            }
        }

        private static void Attach(UISessionBrowser browser)
        {
            var listGate = browser.GetComponentInParent<DisableByLocalCondition>(true);
            DisableByLocalCondition devicesGate = null;
            foreach (Transform t in listGate.transform.parent)
            {
                var gate = t.GetComponent<DisableByLocalCondition>();
                if (gate != null && gate != listGate && t.name.StartsWith("Device Selection")) devicesGate = gate;
            }
            if (devicesGate == null) throw new MissingMemberException("the choice of devices is not there");
            UISessionBrowserEntry prefab = entryPrefab(browser);
            TMP_Text sample = infoText(prefab);

            // The connection is ours: the game's own has no second try and shows errors after the screen is closed
            startOnEnable(browser) = false;
            prefab.gameObject.AddComponent<RoomSubmit>();
            var view = listGate.gameObject.AddComponent<RoomListView>();
            view.Setup(AddNote(sample, listGate.transform.GetChild(0)));
            validateOnEnable(listGate) = false;
            validateOnEnable(devicesGate) = false;
            list = listGate.gameObject;
            devices = devicesGate.gameObject;
            button = null;
            Plugin.Log.LogInfo("Room list added to the join screen, " + (Plugin.ShowRoomList.Value ? "on" : "off"));
        }

        // A line in the middle of the empty list
        private static TMP_Text AddNote(TMP_Text sample, Transform parent)
        {
            GameObject copy = UnityEngine.Object.Instantiate(sample.gameObject, parent, false);
            copy.name = "SmoothNet note";
            foreach (var l in copy.GetComponentsInChildren<LocalizeStringEvent>(true)) UnityEngine.Object.DestroyImmediate(l);
            var rect = (RectTransform)copy.transform;
            rect.anchorMin = new Vector2(0f, 0.5f);
            rect.anchorMax = new Vector2(1f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = new Vector2(-100f, 120f);
            rect.anchoredPosition = Vector2.zero;
            var text = copy.GetComponent<TMP_Text>();
            text.alignment = TextAlignmentOptions.Center;
            text.raycastTarget = false;
            text.text = "";
            copy.SetActive(true);
            return text;
        }

        private static void Apply()
        {
            if (list == null || devices == null) return;
            bool on = !Broken && Plugin.ShowRoomList.Value;
            list.SetActive(on);
            devices.SetActive(!on);
            if (button != null) button.SetActive(on);
        }

        // Next to quick play: the list is on the screen behind Join, where nobody looks for it
        private static void AddButton(Scene scene, TinyView view)
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                foreach (TinyButton join in root.GetComponentsInChildren<TinyButton>(true))
                {
                    TinyTarget target = buttonTarget(join);
                    if (target == null || target.Target.Id != view.Id.Id) continue;
                    Transform quick = null;
                    foreach (Transform t in join.transform.parent)
                    {
                        if (t.name.EndsWith("- Quick")) quick = t;
                    }
                    if (quick == null) continue;
                    button = Menu.Copy(join.gameObject, join.transform.parent, "rooms", copy =>
                        copy.AddComponent<ModLabel>().Setup(copy.GetComponentInChildren<TMP_Text>(true), () => Lang.T("roomsButton")));
                    button.transform.SetSiblingIndex(quick.GetSiblingIndex() + 1);
                    return;
                }
            }
            throw new MissingMemberException("the button Join is not there");
        }

        // A copy of the region from the settings
        private static void AddRegion(Scene scene, Transform gate)
        {
            UINetworkRegionDropdown template = null;
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                template = root.GetComponentInChildren<UINetworkRegionDropdown>(true);
                if (template != null) break;
            }
            if (template == null) throw new MissingMemberException("the region is not in the settings");
            Transform container = gate.GetChild(0);
            var scroll = (RectTransform)container.GetComponentInChildren<ScrollRect>(true).transform;
            RegionDropdownItem[] items = regionItems(template)
                .Where(i => i.region != Region.auto && (i.region != Region.cn || GameConfig.Instance.isChinaRegionEnabled)).ToArray();
            Menu.Copy(template.gameObject, container, "region", copy =>
            {
                UnityEngine.Object.DestroyImmediate(copy.GetComponent<UINetworkRegionDropdown>());
                var dropdown = copy.GetComponent<TMP_Dropdown>();
                dropdown.onValueChanged = new TMP_Dropdown.DropdownEvent();
                dropdown.captionText.enabled = true;
                TMP_Text title = copy.GetComponentsInChildren<TMP_Text>(true)
                    .First(t => t != dropdown.captionText && t != dropdown.itemText && t != dropdown.placeholder);
                var source = template.GetComponentsInChildren<LocalizeStringEvent>(true).First(l => l.name == title.name);
                copy.AddComponent<RoomRegion>().Setup(dropdown, title, source.StringReference, items);
                var rect = (RectTransform)copy.transform;
                rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 1f);
                rect.pivot = new Vector2(0.5f, 0.5f);
                rect.sizeDelta = new Vector2(850f, 60f);
                rect.anchoredPosition = new Vector2(-4f, -30f);
            });
            scroll.offsetMax -= new Vector2(0f, RegionHeight);
            var fade = gate.Find("GradientTop") as RectTransform;
            if (fade != null) fade.anchoredPosition -= new Vector2(0f, RegionHeight);
        }

        private static string GameRegion
        {
            get
            {
                if (!PlayerSaveHelper.TryGetString(FusionLauncher.RegionNameSaveKey, out string saved) || string.IsNullOrEmpty(saved)) return "";
                return RegionMapper.TryGetUpdatedRegion(saved, out string updated) ? updated : saved;
            }
        }

        // Empty: the game has none yet, Photon takes the nearest
        internal static string CurrentRegion
        {
            get
            {
                string game = GameRegion;
                // Changed in the settings since: that choice is the newer one
                if (picked != null && pickedOver != game) picked = null;
                return picked ?? game;
            }
        }

        internal static void PickRegion(string region)
        {
            picked = region;
            pickedOver = GameRegion;
        }

        // Closed and full rooms only get in the way; the ones with people first
        internal static List<SessionInfo> Sort(List<SessionInfo> all)
        {
            return all.Where(s => s != null && s.IsValid && s.IsOpen && (s.MaxPlayers <= 0 || s.PlayerCount < s.MaxPlayers))
                .OrderBy(s => DeadServers.Dead(s.Name)).ThenByDescending(s => s.PlayerCount).ThenBy(s => s.Name, StringComparer.Ordinal).ToList();
        }

        // A second click while the loading screen is coming up would start a second join
        internal static bool MayJoin(UISessionBrowserEntry entry)
        {
            if (Time.unscaledTime < busyUntil || GameConfig.Instance.LoadingScene.IsLoaded) return false;
            busyUntil = Time.unscaledTime + 2f;
            Plugin.Log.LogInfo("Room list: joining, " + entry.Data.PlayerCount + " of " + entry.Data.MaxPlayers + " players, region " + entry.Data.Region);
            return true;
        }

        internal static void OnLaunch(bool toKnownRoom) => joining = toKnownRoom;

        // After a failed join the game goes on loading without a session for every reason but four
        internal static bool JoinFailed(ShutdownReason reason)
        {
            bool mine = joining;
            joining = false;
            return mine && reason != ShutdownReason.Ok;
        }
    }

    // Which region the list is for. The names come from the game
    internal sealed class RoomRegion : MonoBehaviour
    {
        private TMP_Dropdown dropdown;
        private TMP_Text title;
        private LocalizedString titleText;
        private RegionDropdownItem[] items;
        private string shownLanguage;
        private int shownPings;

        internal void Setup(TMP_Dropdown dropdown, TMP_Text title, LocalizedString titleText, RegionDropdownItem[] items)
        {
            this.dropdown = dropdown;
            this.title = title;
            this.titleText = titleText;
            this.items = items;
            // With the ping the name is longer than the game has counted on
            Shrink(dropdown.captionText);
            Shrink(dropdown.itemText);
            dropdown.onValueChanged.AddListener(i =>
            {
                if (i >= 0 && i < items.Length) RoomList.PickRegion(items[i].GetRegionString());
            });
        }

        private static void Shrink(TMP_Text text)
        {
            if (text == null || text.enableAutoSizing) return;
            text.fontSizeMax = text.fontSize;
            text.fontSizeMin = text.fontSize * 0.6f;
            text.enableAutoSizing = true;
        }

        private void OnDisable() => RegionPing.Stop();

        private void Update()
        {
            // Not while a game is starting, it needs the network for itself
            if (GameConfig.Instance.LoadingScene.IsLoaded) RegionPing.Stop();
            else RegionPing.Update();
            if (dropdown == null || dropdown.IsExpanded) return;
            string lang = Lang.Code;
            string region = RoomList.CurrentRegion;
            int index = Array.FindIndex(items, i => i.GetRegionString().Equals(region, StringComparison.OrdinalIgnoreCase));
            bool same = lang == shownLanguage && shownPings == RegionPing.Version;
            if (same && dropdown.value == index) return;
            if (!same)
            {
                shownLanguage = lang;
                shownPings = RegionPing.Version;
                title.text = titleText.GetLocalizedString();
                dropdown.options.Clear();
                foreach (RegionDropdownItem i in items) dropdown.options.Add(new TMP_Dropdown.OptionData(i.localizedString.GetLocalizedString() + RegionPing.Text(i.GetRegionString())));
            }
            dropdown.SetValueWithoutNotify(index);
            dropdown.RefreshShownValue();
        }
    }

    // Gamepad and keyboard: the line has the method for them, but the game never calls it
    internal sealed class RoomSubmit : MonoBehaviour, ISubmitHandler
    {
        public void OnSubmit(BaseEventData e) => GetComponent<UISessionBrowserEntry>().OnSubmit(e);
    }

    // Lives while the list is on the screen: keeps the connection to the Photon lobby and says what is going on
    internal sealed class RoomListView : MonoBehaviour
    {
        private const float ConnectSeconds = 25f;
        private const float RetrySeconds = 4f;

        private enum State
        {
            Waiting,
            Ready,
            Failed
        }

        private TMP_Text note;
        private State state;
        private NetworkRunner runner;
        private bool connecting;
        private float nextTry, connectUntil;
        private int attempt;
        private bool logged, counted, gameStarted;
        private string asked;

        internal void Setup(TMP_Text note) => this.note = note;

        private void OnEnable()
        {
            state = State.Waiting;
            logged = false;
            nextTry = 0f;
            asked = null;
            gameStarted = false;
            Clear();
        }

        private void OnDisable()
        {
            attempt++;
            try { Drop(); }
            catch (Exception e) { Plugin.Log.LogWarning("Room list, closing: " + e.Message); }
        }

        private void Update()
        {
            try { Step(); }
            catch (Exception e)
            {
                Plugin.Log.LogError("Room list is off: " + e);
                enabled = false;
            }
        }

        private void Step()
        {
            if (!ComponentSingleton<GameStarter>.TryGet(out GameStarter starter)) return;
            // Otherwise the button of the hidden choice of devices would still take players in and out
            if (ComponentSingleton<MainMenuInputController>.IsValid) ComponentSingleton<MainMenuInputController>.Instance.DeviceSelectionEnabled = false;
            ShowNote(starter.SessionBrowserEntries.Count);

            // A game is starting, its session is made by the game
            if (GameConfig.Instance.LoadingScene.IsLoaded)
            {
                gameStarted = true;
                return;
            }
            // The game did not start and took our connection with it: nothing is wrong with Photon
            if (gameStarted)
            {
                gameStarted = false;
                Restart();
            }
            if (asked != null && asked != RoomList.CurrentRegion) Restart();
            if (connecting)
            {
                if (Time.unscaledTime < connectUntil) return;
                Fail("no answer");
            }
            else if (state == State.Ready && (runner == null || runner.IsShutdown))
            {
                Fail("the connection is lost");
            }
            if (state != State.Ready && Time.unscaledTime >= nextTry) Connect(starter);
        }

        // Another region is another connection
        private void Restart()
        {
            attempt++;
            asked = null;
            logged = false;
            state = State.Waiting;
            Drop();
            Clear();
            nextTry = Time.unscaledTime + 0.3f;
        }

        private async void Connect(GameStarter starter)
        {
            int mine = ++attempt;
            FusionLauncher launcher = Singleton<FusionLauncher>.Instance;
            NetworkRunner before = launcher.NetworkRunner;
            if (before != null && before.IsRunning)
            {
                nextTry = Time.unscaledTime + 1f;
                return;
            }
            string region = RoomList.CurrentRegion;
            asked = region;
            counted = false;
            connecting = true;
            connectUntil = Time.unscaledTime + ConnectSeconds;
            string error;
            try
            {
                // The same lobby the game's rooms are made in
                Awaitable<StartGameResult> join = launcher.JoinSessionLobby(starter, SessionLobby.ClientServer, null, region == "" ? null : region);
                NetworkRunner made = launcher.NetworkRunner;
                if (made != before) runner = made;
                StartGameResult result = await join;
                error = result == null || result.Ok ? null : result.ShutdownReason.ToString();
            }
            catch (Exception e)
            {
                error = e.GetType().Name;
            }
            // Closed meanwhile, or gave up waiting
            if (mine != attempt || this == null) return;
            if (error != null)
            {
                Fail(error);
                return;
            }
            connecting = false;
            runner = launcher.NetworkRunner;
            string got = runner == null ? null : runner.LobbyInfo.Region;
            // The connection before this one was still closing and the launcher gave it back
            if (region != "" && !string.IsNullOrEmpty(got) && !got.Equals(region, StringComparison.OrdinalIgnoreCase))
            {
                Fail("got region " + got + " instead of " + region);
                return;
            }
            state = State.Ready;
            Plugin.Log.LogInfo("Room list: connected, region " + (got ?? "?"));
        }

        private void Fail(string why)
        {
            attempt++;
            if (!logged) Plugin.Log.LogWarning("Room list: " + why + ", trying again");
            logged = true;
            state = State.Failed;
            Drop();
            Clear();
            nextTry = Time.unscaledTime + RetrySeconds;
        }

        // Only our own lobby connection, never the session of a game that is starting
        private void Drop()
        {
            connecting = false;
            NetworkRunner r = runner;
            runner = null;
            if (GlobalVars.isQuitting) return;
            FusionLauncher launcher = Singleton<FusionLauncher>.Instance;
            NetworkRunner current = launcher.NetworkRunner;
            if ((r != null && r.IsRunning) || (current != null && current != r)) return;
            // The launcher adds its callbacks only once, the next session needs them anew, also after Fusion has thrown the runner away itself
            if (ComponentSingleton<GameStarter>.TryGet(out GameStarter starter)) launcher.RemoveCallbacks(starter);
            launcher.RemoveCallbacks(launcher);
            if (r == null) return;
            // Until the lobby is joined Fusion counts the runner as shut down and would leave it as it is
            if (r.IsShutdown) Destroy(r.gameObject);
            else r.Shutdown(true, ShutdownReason.Ok, true);
        }

        private static void Clear()
        {
            if (ComponentSingleton<GameStarter>.TryGet(out GameStarter starter)) starter.OnSessionListUpdated(null, new List<SessionInfo>());
        }

        private void ShowNote(int rooms)
        {
            if (rooms > 0 && !counted)
            {
                counted = true;
                Plugin.Log.LogInfo("Room list: " + rooms + " open rooms");
            }
            if (note == null) return;
            string text = rooms > 0 ? "" : Lang.T(state == State.Ready ? "roomsNone" : state == State.Failed ? "roomsFailed" : "roomsWait");
            if (note.text != text) note.text = text;
        }
    }

    [HarmonyPatch(typeof(GameStarter), nameof(GameStarter.OnSessionListUpdated))]
    internal static class RoomListSortPatch
    {
        private static void Prefix(ref List<SessionInfo> sessionList)
        {
            if (sessionList != null) sessionList = RoomList.Sort(sessionList);
        }
    }

    [HarmonyPatch(typeof(UISessionBrowserEntry), "OnButtonClicked")]
    internal static class RoomListClickPatch
    {
        private static bool Prefix(UISessionBrowserEntry __instance) => !__instance.Data.IsValid || RoomList.MayJoin(__instance);
    }

    // Quick play asks for no particular room, there the game's own way stays
    [HarmonyPatch(typeof(FusionLauncher), nameof(FusionLauncher.LaunchAsClient))]
    internal static class JoinStartPatch
    {
        private static void Prefix(string room) => RoomList.OnLaunch(!string.IsNullOrEmpty(room));
    }

    [HarmonyPatch(typeof(FusionLauncher), nameof(FusionLauncher.LaunchAsHost))]
    internal static class HostStartPatch
    {
        private static void Prefix() => RoomList.OnLaunch(false);
    }

    [HarmonyPatch(typeof(GameStarter), nameof(GameStarter.CanNotJoinRoom))]
    internal static class JoinFailedPatch
    {
        private static void Postfix(ShutdownReason reason, ref bool __result)
        {
            if (RoomList.JoinFailed(reason)) __result = true;
        }
    }

    // The game shows only a general message, the log says why a join failed and how far it got
    internal static class JoinReport
    {
        internal static async void Watch(NetworkRunner runner, Task<StartGameResult> task, string room, string region)
        {
            try
            {
                DeadServers.Started();
                float start = Time.realtimeSinceStartup;
                string server = null, stages = "";
                string last = null;
                while (!task.IsCompleted)
                {
                    if (runner != null)
                    {
                        string now = PhotonInfo.Short(runner) ?? server;
                        string stage = runner.IsRunning ? "connecting to the host" : now == null ? null : now.Split(',')[0];
                        server = now;
                        if (stage != null && stage != last)
                        {
                            last = stage;
                            stages += (stages == "" ? "" : "; ") + (Time.realtimeSinceStartup - start).ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " s " + stage;
                        }
                    }
                    await Task.Delay(50);
                }
                string seconds = (Time.realtimeSinceStartup - start).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
                string how = " after " + seconds + " s, " + (server ?? "no server") + " [" + stages + "]";
                bool joined = !task.IsFaulted && !task.IsCanceled && task.Result != null && task.Result.Ok;
                if (joined) DeadServers.Joined(room, region);
                else if (!task.IsFaulted && !task.IsCanceled && task.Result != null && task.Result.ShutdownReason == ShutdownReason.PhotonCloudTimeout) DeadServers.Failed(room, region, last);
                if (task.IsFaulted) Plugin.Log.LogWarning("Join failed: " + task.Exception.GetBaseException().Message + how);
                else if (!task.IsCanceled && task.Result != null && task.Result.Ok) Plugin.Log.LogInfo("Joined" + how);
                else Plugin.Log.LogWarning("Join failed: " + (task.IsCanceled || task.Result == null ? "canceled" : task.Result.ShutdownReason + ", " + task.Result.ErrorMessage) + how);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Join report: " + e.Message);
            }
        }
    }

    [HarmonyPatch(typeof(NetworkRunner), "StartGame")]
    internal static class JoinReportPatch
    {
        private static void Postfix(NetworkRunner __instance, StartGameArgs args, Task<StartGameResult> __result)
        {
            if (args.GameMode == GameMode.Client && __result != null) JoinReport.Watch(__instance, __result, args.SessionName, args.CustomPhotonAppSettings == null ? null : args.CustomPhotonAppSettings.FixedRegion);
        }
    }
}
