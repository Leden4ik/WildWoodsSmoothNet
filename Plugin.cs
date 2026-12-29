using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using Fusion;
using Fusion.KCC;
using HarmonyLib;
using OctofoxGames.Core.CharacterController;
using OctofoxGames.Core.Interaction;
using OctofoxGames.WildWoods.Actor;
using OctofoxGames.WildWoods.Actor.Character;
using OctofoxGames.WildWoods.Actor.Movement;
using OctofoxGames.WildWoods.Scenes.Game;
using UnityEngine;

namespace WildWoodsSmoothNet
{
    internal enum Connection
    {
        Usual,
        SteamTraffic,
        SteamOnly
    }

    [BepInPlugin("wildwoods.smoothnet", "Wild Woods Smooth Net", "0.15.0")]
    public class Plugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log;

        internal static ConfigEntry<bool> SmoothEnabled;
        internal static ConfigEntry<bool> FixReplay;
        internal static ConfigEntry<float> SmoothRate;
        internal static ConfigEntry<float> SnapDistance;
        internal static ConfigEntry<bool> SendPosition;
        internal static ConfigEntry<bool> AcceptPosition;
        internal static ConfigEntry<float> AcceptDistance;
        internal static ConfigEntry<bool> StopOnMissingInput;
        internal static ConfigEntry<float> StopAfterSeconds;
        internal static ConfigEntry<bool> DiagEnabled;
        internal static ConfigEntry<float> DiagInterval;
        internal static ConfigEntry<bool> StunReplace;
        internal static ConfigEntry<string> StunServerList;
        internal static ConfigEntry<bool> OverlayShow;
        internal static ConfigEntry<string> OverlayKey;
        internal static ConfigEntry<string> OverlayLanguage;
        internal static ConfigEntry<bool> PredictPickup;
        internal static ConfigEntry<bool> PredictThrow;
        internal static ConfigEntry<bool> PredictStorage;
        internal static ConfigEntry<bool> FairHits;
        internal static ConfigEntry<bool> FairDodge;
        internal static ConfigEntry<float> DodgeMaxSeconds;
        internal static ConfigEntry<Connection> SteamMode;
        internal static ConfigEntry<bool> ShowRoomList;
        internal static ConfigEntry<bool> AskOnStart;
        internal static ConfigEntry<bool> FreeStuckEnemies;
        internal static ConfigEntry<bool> BloodrageChallenge;
        internal static ConfigEntry<bool> CheckUpdates;

        // Values the patched KCC code reads
        internal static bool ItemsReady;
        internal static bool RoomBroken;
        internal static float CurRate = 20f;
        internal static float CurSnapSqr = 4f;

        private void Awake()
        {
            Log = Logger;
            SmoothEnabled = Config.Bind("Smoothing", "Enabled", true,
                "Fade the host's corrections of your own character more smoothly (for the one who is not the host)");
            SmoothRate = Config.Bind("Smoothing", "Rate", 8f,
                "How fast a correction fades, per second. The game uses 20, lower is smoother but slower");
            SnapDistance = Config.Bind("Smoothing", "SnapDistance", 4f,
                "Mismatch in meters above which the character is moved at once, without smoothing. The game uses 2");
            FixReplay = Config.Bind("Smoothing", "FixReplay", true,
                "Client: jumps and abilities that the host has not confirmed yet are predicted properly instead of turning into a run. Works with any host");
            SendPosition = Config.Bind("Position", "Send", true,
                "The client sends its own position to the host along with the input");
            AcceptPosition = Config.Bind("Position", "Accept", true,
                "The host accepts the client's position when it is plausible (for the host)");
            AcceptDistance = Config.Bind("Position", "MaxDistance", 4f,
                "How far in meters the client's position may be from the host's to be accepted");
            StopOnMissingInput = Config.Bind("MissingInput", "Stop", true,
                "The host stops a character whose player sends no input for a while instead of walking it on");
            StopAfterSeconds = Config.Bind("MissingInput", "AfterSeconds", 0.15f,
                "Seconds without input before the character is stopped");
            DiagEnabled = Config.Bind("Diagnostics", "Enabled", true,
                "Write ping, connection type and counters to the BepInEx log");
            DiagInterval = Config.Bind("Diagnostics", "IntervalSeconds", 10f, "How often to write, in seconds");
            StunReplace = Config.Bind("P2P", "ReplaceStunServers", true,
                "Replace the Google STUN servers (they don't answer in some countries, so no direct connection is made) with working ones");
            StunServerList = Config.Bind("P2P", "StunServers",
                "stun.cloudflare.com:3478;stun.sipnet.ru:3478;stun.nextcloud.com:3478;global.stun.twilio.com:3478;stun.zadarma.com:3478",
                "STUN servers separated by semicolons, at least two working ones are needed");
            OverlayShow = Config.Bind("Overlay", "Show", true, "Show connection type and ping in the corner of the screen");
            OverlayKey = Config.Bind("Overlay", "ToggleKey", "F9", "Key that hides and shows the overlay");
            OverlayLanguage = Config.Bind("Overlay", "Language", "auto",
                "Overlay language: auto (as in the game settings) or a code: en, ru, uk, de, fr, es, pt, it, pl, cs, hu, tr, ja, ko, zh-Hans, zh-Hant, th, hi");

            PredictPickup = Config.Bind("Items", "PredictPickup", true,
                "Show an item in your hands at once when you pick it up, without waiting for the host (for the one who is not the host)");
            PredictThrow = Config.Bind("Items", "PredictThrow", true,
                "Show your own throw at once, without waiting for the host (for the one who is not the host)");
            PredictStorage = Config.Bind("Items", "PredictStorage", true,
                "Show at once an item you put into a storage, take from it or drop, without waiting for the host (for the one who is not the host)");
            FairHits = Config.Bind("Hits", "FairHits", true,
                "Check the attacks of other players against enemies where those players saw them (for the host, others don't need the mod)");
            FairDodge = Config.Bind("Hits", "FairDodge", true,
                "Hold damage to other players until they have seen the attack, so that a dodge made in time counts (for the host, others don't need the mod)");
            DodgeMaxSeconds = Config.Bind("Hits", "DodgeMaxSeconds", 0.15f,
                "Longest time to hold damage, in seconds, at most 0.3");

            // Before 0.9.0 this was a simple switch
            ConfigEntry<bool> old = Config.Bind("Steam", "Use", false);
            bool oldOn = old.Value;
            Config.Remove(old.Definition);
            SteamMode = Config.Bind("Steam", "Connection", Connection.Usual,
                "Usual: as in the game. SteamTraffic: the room is made in Photon, the game itself goes through Steam; the one who joins turns it on, the host needs the mod too, without an answer from Steam the game connects as usual. SteamOnly: the room you create does without Photon, friends with the mod come by a Steam invitation or by the code");
            if (oldOn) SteamMode.Value = Connection.SteamTraffic;

            ShowRoomList = Config.Bind("Rooms", "ShowList", true,
                "Show the list of open rooms on the join screen. The choice of devices for several players at one computer is hidden then");
            AskOnStart = Config.Bind("Steam", "AskOnStart", true,
                "Ask which connection to use once a launch, in the main menu");
            FreeStuckEnemies = Config.Bind("Enemies", "FreeStuck", true,
                "Move an enemy stuck behind an obstacle to the nearest place with a way to its target (for the host, others don't need the mod)");
            BloodrageChallenge = Config.Bind("Challenges", "Bloodrage", false,
                "Let the Bloodrage challenge appear at the crossroads. It is in the game, but the developers have switched it off (for the host, others don't need the mod)");
            CheckUpdates = Config.Bind("Updates", "Check", true,
                "Once a launch ask GitHub whether there is a newer version and tell about it in the settings, on the Network tab. Nothing is downloaded or sent");

            StunFix.Apply();
            ApplySmoothing();
            SmoothEnabled.SettingChanged += (s, e) => ApplySmoothing();
            SmoothRate.SettingChanged += (s, e) => ApplySmoothing();
            SnapDistance.SettingChanged += (s, e) => ApplySmoothing();

            var h = new Harmony("wildwoods.smoothnet");
            Type[] patches =
            {
                typeof(KccSmoothingPatch), typeof(SendPositionPatch), typeof(InputTickPatch), typeof(AcceptPositionPatch), typeof(InputMissingPatch),
                typeof(UseButtonPatch), typeof(PickPredictPatch), typeof(PickRejectPatch), typeof(PickTargetPatch), typeof(PickSoundPatch),
                typeof(ThrowFinderPatch), typeof(ThrowPredictPatch), typeof(ThrowCurvePatch), typeof(ThrowRenderPatch), typeof(CarryPatch)
            };
            // After a game update a renamed member must only switch the item part off
            try
            {
                System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Items).TypeHandle);
                ItemsReady = true;
            }
            catch (Exception e)
            {
                Log.LogError("Item prediction is off: " + e);
            }
            int ok = 0;
            for (int i = 0; i < patches.Length; i++)
            {
                if (i >= 5 && !ItemsReady) break;
                int done = TryPatch(h, patches[i]);
                ok += done;
                // Item patches work only together
                if (done == 0 && i >= 5) Items.Broken = true;
            }
            Type[] storePatches = { typeof(StorePredictPatch), typeof(StoreRejectPatch), typeof(DropPredictPatch), typeof(JumpDropPatch), typeof(DropSoundPatch) };
            if (ItemsReady && !Items.Broken) ok += PatchGroup(h, typeof(Storing), storePatches, () => Items.StoringBroken = true);
            Type[] replayPatches = { typeof(ReplayCurvePatch), typeof(ReplayCharacterPatch), typeof(ReplayUsePatch), typeof(ReplayReadyPatch), typeof(ReplayBearPatch) };
            ok += PatchGroup(h, typeof(Replay), replayPatches, () => Replay.Broken = true);
            Type[] hitPatches =
            {
                typeof(MeleeScopePatch), typeof(RangeFirePatch), typeof(RangeScopePatch), typeof(SensorCollectPatch), typeof(SensorFilterPatch), typeof(SensorArcPatch), typeof(HitHistoryPatch)
            };
            Type[] dodgePatches = { typeof(DodgeTickPatch), typeof(DamageHoldPatch), typeof(KnockbackHoldPatch) };
            ok += PatchGroup(h, typeof(FairHits), hitPatches, () => WildWoodsSmoothNet.FairHits.Broken = true);
            ok += PatchGroup(h, typeof(FairDodge), dodgePatches, () => WildWoodsSmoothNet.FairDodge.Broken = true);
            Type[] steamPatches = { typeof(SteamSocketPatch), typeof(SteamStartPatch), typeof(SteamConnectPatch), typeof(SteamCloudLostPatch) };
            ok += PatchGroup(h, typeof(SteamHooks), steamPatches, () => SteamLink.Broken = true);
            Type[] roomPatches =
            {
                typeof(RoomButtonPatch), typeof(RoomStartPatch), typeof(RoomSocketPatch), typeof(RoomOpenPatch), typeof(RoomVisiblePatch), typeof(RoomPropertiesPatch)
            };
            ok += PatchGroup(h, typeof(RoomHooks), roomPatches, () => RoomBroken = true);
            if (!RoomBroken)
            {
                RoomHooks.InviteRegionFixed = TryPatch(h, typeof(InviteRegionPatch)) == 1;
                if (RoomHooks.InviteRegionFixed) ok++;
            }
            Type[] listPatches =
            {
                typeof(RoomListSortPatch), typeof(RoomListClickPatch), typeof(JoinStartPatch), typeof(HostStartPatch), typeof(JoinFailedPatch), typeof(JoinReportPatch)
            };
            ok += PatchGroup(h, typeof(RoomList), listPatches, () => RoomList.Broken = true);
            Type[] enemyPatches = { typeof(EnemyTickPatch), typeof(EnemyUnstuckPatch) };
            ok += PatchGroup(h, typeof(StuckEnemies), enemyPatches, () => StuckEnemies.Broken = true);
            Type[] challengePatches = { typeof(BloodrageListPatch), typeof(BloodrageAllowPatch), typeof(BloodrageStartPatch) };
            ok += PatchGroup(h, typeof(Bloodrage), challengePatches, () => Bloodrage.Broken = true);
            ok += TryPatch(h, typeof(HostTwicePatch));
            ok += TryPatch(h, typeof(RoomVersionPatch));
            Type[] askPatches = { typeof(AskSelectionPatch), typeof(AskReselectPatch) };
            ok += PatchGroup(h, typeof(ConnectionAsk), askPatches, () => ConnectionAsk.Broken = true);
            Type[] countdownPatches = { typeof(CountdownPatch), typeof(CountdownStopPatch), typeof(CountdownEndPatch) };
            // Without the fields the patches would throw every frame, so they are not applied at all
            ok += PatchGroup(h, typeof(Countdown), countdownPatches, () => { });
            Type[] deadPatches = { typeof(DeadRoomPatch), typeof(DeadServerPopupPatch) };
            ok += PatchGroup(h, typeof(DeadServersUi), deadPatches, () => { });
            Log.LogInfo($"Loaded, {ok} of {patches.Length + storePatches.Length + replayPatches.Length + hitPatches.Length + dodgePatches.Length + steamPatches.Length + roomPatches.Length + 1 + listPatches.Length + enemyPatches.Length + challengePatches.Length + 2 + askPatches.Length + countdownPatches.Length + deadPatches.Length} patches applied");
            Menu.Init();
            if (!RoomList.Broken) RoomList.Init();
            if (CheckUpdates.Value) StartCoroutine(Versions.Check());
        }

        private static void ApplySmoothing()
        {
            if (SmoothEnabled.Value)
            {
                CurRate = Mathf.Clamp(SmoothRate.Value, 1f, 60f);
                float d = Mathf.Clamp(SnapDistance.Value, 0.5f, 20f);
                CurSnapSqr = d * d;
            }
            else
            {
                CurRate = 20f;
                CurSnapSqr = 4f;
            }
        }

        // Patches that make sense only together: one failure switches the whole part off
        private static int PatchGroup(Harmony h, Type core, Type[] group, Action off)
        {
            try
            {
                System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(core.TypeHandle);
            }
            catch (Exception e)
            {
                Log.LogError(core.Name + " is off: " + e);
                off();
                return 0;
            }
            int ok = 0;
            foreach (Type t in group) ok += TryPatch(h, t);
            if (ok < group.Length) off();
            return ok;
        }

        private static int TryPatch(Harmony h, Type t)
        {
            try
            {
                h.CreateClassProcessor(t).Patch();
                return 1;
            }
            catch (Exception e)
            {
                Log.LogError($"Failed to apply {t.Name}: {e}");
                return 0;
            }
        }

        private void Update()
        {
            Diag.Tick(DiagInterval.Value, DiagEnabled.Value);
            SteamLink.Update();
            SteamRoom.Update();
            ConnectionAsk.Update();
            MenuNews.Update();
            PredictionLead.Update();
            Versions.Update();
            Overlay.Update();
            UpdateItems();
        }

        private static void UpdateItems()
        {
            if (!ItemsReady || Items.Broken) return;
            try { Items.Update(); }
            catch (Exception e) { Items.Guard("update", e); }
            if (Items.StoringBroken) return;
            try { Storing.Update(); }
            catch (Exception e) { Storing.Guard("update", e); }
        }

        private void LateUpdate()
        {
            if (!ItemsReady || Items.Broken || Items.StoringBroken) return;
            try { Storing.LateUpdate(); }
            catch (Exception e) { Storing.Guard("picture", e); }
        }

        private void OnGUI()
        {
            Overlay.Draw();
        }
    }

    // Fusion asks Google STUN servers for our public address before NAT punching.
    // They don't answer from here, so Fusion never knows the address and always falls back to the relay.
    internal static class StunFix
    {
        internal static void Apply()
        {
            if (!Plugin.StunReplace.Value)
            {
                return;
            }
            try
            {
                Type t = typeof(Fusion.Sockets.NetAddress).Assembly.GetType("Fusion.Sockets.Stun.StunServers", true);
                FieldInfo list = AccessTools.Field(t, "DefaultStunServerList");
                FieldInfo cache = AccessTools.Field(t, "_stunServers");
                string[] wanted = Plugin.StunServerList.Value.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < wanted.Length; i++) wanted[i] = wanted[i].Trim();
                if (wanted.Length == 0)
                {
                    return;
                }
                var current = (string[])list.GetValue(null);
                try
                {
                    list.SetValue(null, wanted);
                }
                catch
                {
                    // readonly field refused: overwrite what fits
                    for (int i = 0; i < current.Length; i++) current[i] = wanted[i % wanted.Length];
                }
                cache.SetValue(null, null);
                Plugin.Log.LogInfo("STUN servers: " + string.Join(", ", (string[])list.GetValue(null)));
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Failed to replace STUN servers: " + e);
            }
        }
    }

    // The Photon server the session sits on: NetworkRunner._cloudServices._communicator._client (a LoadBalancingClient)
    internal static class PhotonInfo
    {
        private static FieldInfo cloudServicesField;
        private static FieldInfo communicatorField;
        private static FieldInfo clientField;
        private static PropertyInfo peerProp;
        private static PropertyInfo serverProp;
        private static PropertyInfo regionProp;
        private static bool broken;
        private static string lastServer;
        private static readonly List<KeyValuePair<float, int>> resent = new List<KeyValuePair<float, int>>();

        internal static object GetClient(NetworkRunner runner)
        {
            if (broken || runner == null)
            {
                return null;
            }
            try
            {
                if (cloudServicesField == null)
                {
                    cloudServicesField = AccessTools.Field(typeof(NetworkRunner), "_cloudServices");
                    communicatorField = AccessTools.Field(cloudServicesField.FieldType, "_communicator");
                    clientField = AccessTools.Field(communicatorField.FieldType, "_client");
                }
                object cs = cloudServicesField.GetValue(runner);
                object comm = cs == null ? null : communicatorField.GetValue(cs);
                object client = comm == null ? null : clientField.GetValue(comm);
                if (client != null && peerProp == null)
                {
                    peerProp = AccessTools.Property(client.GetType(), "LoadBalancingPeer");
                    serverProp = AccessTools.Property(client.GetType(), "Server");
                    regionProp = AccessTools.Property(client.GetType(), "CloudRegion");
                }
                return client;
            }
            catch (Exception e)
            {
                broken = true;
                Plugin.Log.LogWarning("Photon client not found: " + e.Message);
                return null;
            }
        }

        // Address as ip:port, the name Photon gave can be a host name
        internal static string Address(ExitGames.Client.Photon.PhotonPeer peer)
        {
            string addr = peer.ServerAddress ?? "";
            string ip = peer.ServerIpAddress;
            int colon = addr.LastIndexOf(':');
            if (!string.IsNullOrEmpty(ip) && ip.Contains(":"))
            {
                return ip;
            }
            if (!string.IsNullOrEmpty(ip) && colon > 0)
            {
                return ip + addr.Substring(colon);
            }
            return string.IsNullOrEmpty(addr) ? ip : addr;
        }

        // For the log: which server, its address and the ping to it
        internal static string Short(NetworkRunner runner)
        {
            object client = GetClient(runner);
            var peer = client == null || peerProp == null ? null : peerProp.GetValue(client) as ExitGames.Client.Photon.PhotonPeer;
            return peer == null ? null : Convert.ToString(serverProp?.GetValue(client)) + " " + Address(peer) + ", ping " + peer.RoundTripTime + " ms";
        }

        internal static string Describe(NetworkRunner runner, float now)
        {
            object client = GetClient(runner);
            var peer = client == null || peerProp == null ? null : peerProp.GetValue(client) as ExitGames.Client.Photon.PhotonPeer;
            if (peer == null)
            {
                return Lang.T("photonUnknown");
            }
            string addr = Address(peer);
            string server = Convert.ToString(serverProp?.GetValue(client));
            string region = Convert.ToString(regionProp?.GetValue(client));
            string key = server + " " + addr;
            if (key != lastServer)
            {
                lastServer = key;
                resent.Clear();
                Plugin.Log.LogInfo("Photon server: " + server + " " + addr + ", region " + region);
            }
            resent.Add(new KeyValuePair<float, int>(now, peer.ResentReliableCommands));
            resent.RemoveAll(x => now - x.Key > Diag.WindowSeconds);
            int resentWindow = resent.Count > 1 ? Math.Max(0, resent[resent.Count - 1].Value - resent[0].Value) : 0;
            string kind = server == "GameServer" ? Lang.T("kindGame") : server == "MasterServer" ? Lang.T("kindMaster") : server;
            return Lang.F("photon", kind, addr, peer.RoundTripTime, peer.RoundTripTimeVariance,
                Diag.WindowSeconds.ToString("F0"), resentWindow);
        }
    }

    internal static class Overlay
    {
        private static string text = "";
        private static float nextRefresh;
        private static GUIStyle style;
        private static GUIStyle shadow;

        // Ping samples for the last window, per player id (-1: our link to the host)
        private static readonly Dictionary<int, List<KeyValuePair<float, double>>> pings = new Dictionary<int, List<KeyValuePair<float, double>>>();
        private static int frames;
        private static float fpsSince;
        private static float fps;

        internal static void Update()
        {
            try
            {
                var kb = UnityEngine.InputSystem.Keyboard.current;
                if (kb != null && Enum.TryParse(Plugin.OverlayKey.Value, true, out UnityEngine.InputSystem.Key key)
                    && kb[key].wasPressedThisFrame)
                {
                    Plugin.OverlayShow.Value = !Plugin.OverlayShow.Value;
                }
            }
            catch
            {
            }
            frames++;
            float now = Time.unscaledTime;
            if (now - fpsSince >= 1f)
            {
                fps = frames / (now - fpsSince);
                frames = 0;
                fpsSince = now;
            }
            if (now >= nextRefresh)
            {
                nextRefresh = now + 0.5f;
                try
                {
                    text = Build(now);
                }
                catch (Exception e)
                {
                    text = "";
                    Plugin.Log.LogWarning("Overlay: " + e.Message);
                }
            }
        }

        private static string PingText(int id, double rtt, float now)
        {
            if (rtt < 0)
            {
                return Lang.T("pingUnknown");
            }
            if (!pings.TryGetValue(id, out var list))
            {
                list = new List<KeyValuePair<float, double>>();
                pings[id] = list;
            }
            list.Add(new KeyValuePair<float, double>(now, rtt));
            list.RemoveAll(x => now - x.Key > Diag.WindowSeconds);
            double min = double.MaxValue, max = 0;
            foreach (var x in list)
            {
                if (x.Value < min) min = x.Value;
                if (x.Value > max) max = x.Value;
            }
            string s = Lang.F("ping", rtt.ToString("F0"));
            if (list.Count > 2 && max - min >= 1)
            {
                s += " (" + min.ToString("F0") + "-" + max.ToString("F0") + ")";
            }
            return s;
        }

        private static string Build(float now)
        {
            NetworkRunner runner = Diag.FindRunner();
            if (runner == null)
            {
                pings.Clear();
                return "";
            }
            string region = null;
            try
            {
                if (runner.SessionInfo != null && runner.SessionInfo.IsValid) region = runner.SessionInfo.Region;
            }
            catch
            {
            }
            float tickRate = runner.DeltaTime > 0f ? 1f / runner.DeltaTime : 0f;
            string common = (SteamRoom.Is(runner) ? Lang.T("roomSteam")
                    : Lang.F("regionNat", string.IsNullOrEmpty(region) ? "?" : region, Diag.NatName(runner)) + "\n" + PhotonInfo.Describe(runner, now))
                + "\n" + Lang.F("tick", tickRate.ToString("F0"), fps.ToString("F0"));
            string window = Diag.WindowSeconds.ToString("F0");
            var sb = new System.Text.StringBuilder();
            if (runner.IsServer)
            {
                sb.Append(Lang.T("host")).Append('\n').Append(common);
                int others = 0;
                foreach (PlayerRef p in runner.ActivePlayers)
                {
                    if (p == runner.LocalPlayer) continue;
                    others++;
                    sb.Append('\n').Append(Lang.F("player", p.PlayerId, Diag.ConnName(runner, p), PingText(p.PlayerId, Diag.Rtt(runner, p), now)));
                    RemoteStats st = Diag.FindStats(p);
                    if (st != null)
                    {
                        sb.Append('\n').Append(Lang.F("modLine", st.HasMod ? Versions.Text(st.ModVersion, "modOld") : Lang.T("no"), window, st.ShownMissing));
                        if (st.ShownStops > 0) sb.Append(Lang.F("stops", st.ShownStops));
                        if (st.HasMod) sb.Append(Lang.F("moved", st.ShownMaxMoved.ToString("F2")));
                    }
                }
                if (others == 0) sb.Append('\n').Append(Lang.T("noPlayers"));
                return sb.ToString();
            }
            sb.Append(Lang.F("linkHost", Diag.ConnName(runner, runner.CurrentConnectionType), PingText(-1, Diag.Rtt(runner, runner.LocalPlayer), now)))
                .Append('\n').Append(Lang.F("hostMod", Versions.Text(Versions.OfHost(runner), "modNone")))
                .Append(SteamLink.Want && SteamLink.Current != null && SteamLink.Current.HostHasNoMod ? "\n" + Lang.T("steamNoMod") : "")
                .Append('\n').Append(common)
                .Append('\n').Append(Lang.F("corrections", window, Diag.ShownCorrections));
            if (Diag.ShownCorrections > 0)
            {
                sb.Append(Lang.F("largest", Diag.ShownMaxError.ToString("F2")));
                if (Diag.ShownBigCorrections > 0) sb.Append(Lang.F("snaps", Diag.ShownBigCorrections));
            }
            return sb.ToString();
        }

        internal static void Draw()
        {
            if (!Plugin.OverlayShow.Value || string.IsNullOrEmpty(text))
            {
                return;
            }
            if (style == null)
            {
                style = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.UpperLeft, wordWrap = false, richText = false };
                shadow = new GUIStyle(style);
                shadow.normal.textColor = new Color(0f, 0f, 0f, 0.8f);
                style.normal.textColor = new Color(1f, 1f, 1f, 0.85f);
            }
            int size = Mathf.Max(11, Mathf.RoundToInt(Screen.height / 70f));
            style.fontSize = shadow.fontSize = size;
            var rect = new Rect(12f, 10f, Screen.width * 0.6f, Screen.height * 0.5f);
            GUI.Label(new Rect(rect.x + 1f, rect.y + 1f, rect.width, rect.height), text, shadow);
            GUI.Label(rect, text, style);
        }
    }

    // Shared access to game internals
    internal static class Game
    {
        // Marker in screenBoundaryNormal: the client put its position into clampedPosition
        internal const float MarkA = -7777.25f;
        internal const float MarkB = 31.5f;

        internal static readonly AccessTools.FieldRef<GameNetworkPlayer, KCC> PlayerKcc =
            AccessTools.FieldRefAccess<GameNetworkPlayer, KCC>("kcc");
        internal static readonly AccessTools.FieldRef<ActorEntity, CustomCharacterController> Controller =
            AccessTools.FieldRefAccess<ActorEntity, CustomCharacterController>("characterController");
        internal static readonly AccessTools.FieldRef<Character, Knockback> CharKnockback =
            AccessTools.FieldRefAccess<Character, Knockback>("knockback");
        internal static readonly AccessTools.FieldRef<Character, Jump> CharJump =
            AccessTools.FieldRefAccess<Character, Jump>("jump");

        internal static readonly Action<GameNetworkPlayer, Vector3> SetMoveDirection =
            AccessTools.MethodDelegate<Action<GameNetworkPlayer, Vector3>>(
                AccessTools.PropertySetter(typeof(GameNetworkPlayer), "MoveDirectionRaw"));
        internal static readonly Action<GameNetworkPlayer, bool> SetHasMovementInput =
            AccessTools.MethodDelegate<Action<GameNetworkPlayer, bool>>(
                AccessTools.PropertySetter(typeof(GameNetworkPlayer), "HasMovementInput"));
        internal static readonly Action<GameNetworkPlayer, Button> SetDownButtons =
            AccessTools.MethodDelegate<Action<GameNetworkPlayer, Button>>(
                AccessTools.PropertySetter(typeof(GameNetworkPlayer), "CurrentDownButtons"));

        internal static bool IsMarked(Vector3 normal)
        {
            return normal.x == MarkA && normal.y == MarkB;
        }

        // A remote player's character, simulated by us as host
        internal static bool IsRemoteOnHost(GameNetworkPlayer p)
        {
            return p != null && p.Object != null && p.Object.IsValid && p.Runner != null && p.Runner.IsServer
                && !p.Object.HasInputAuthority;
        }
    }

    // Client: softer correction of the own character's prediction error.
    // KCC.UpdatePredictionCorrection fades the error with Lerp(.., 20 * dt) and drops it above 2 m (sqr 4).
    [HarmonyPatch(typeof(KCC), "UpdatePredictionCorrection")]
    internal static class KccSmoothingPatch
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var rate = AccessTools.Field(typeof(Plugin), nameof(Plugin.CurRate));
            var snap = AccessTools.Field(typeof(Plugin), nameof(Plugin.CurSnapSqr));
            var errField = AccessTools.Field(typeof(KCC), "_predictionError");
            var record = AccessTools.Method(typeof(Diag), nameof(Diag.RecordRawError));
            var sub = AccessTools.Method(typeof(Vector3), "op_Subtraction");
            int rates = 0, snaps = 0, rec = 0;
            CodeInstruction prev = null;
            foreach (var ci in code)
            {
                if (ci.opcode == OpCodes.Ldc_R4 && ci.operand is float f)
                {
                    if (f == 20f) { ci.opcode = OpCodes.Ldsfld; ci.operand = rate; rates++; }
                    else if (f == 4f) { ci.opcode = OpCodes.Ldsfld; ci.operand = snap; snaps++; }
                }
                // _predictionError = _lastRenderPosition - vector;  record the raw error on the way
                if (ci.opcode == OpCodes.Stfld && Equals(ci.operand, errField) && prev != null
                    && prev.opcode == OpCodes.Call && Equals(prev.operand, sub))
                {
                    yield return new CodeInstruction(OpCodes.Call, record);
                    rec++;
                }
                prev = ci;
                yield return ci;
            }
            if (rates != 2 || snaps != 1 || rec != 1)
            {
                throw new Exception($"KCC changed: rate {rates}, snap {snaps}, rec {rec}");
            }
        }
    }

    // Client: put the predicted position into the input when the screen clamp fields are unused
    [HarmonyPatch(typeof(GameClient), "FillInputData")]
    internal static class SendPositionPatch
    {
        private static void Postfix(GameNetworkPlayer gameNetworkPlayer, ref GameNetworkInputData data)
        {
            if (!Plugin.SendPosition.Value || gameNetworkPlayer == null || gameNetworkPlayer.Runner == null
                || gameNetworkPlayer.Runner.IsServer)
            {
                return;
            }
            byte idx = gameNetworkPlayer.CharacterIndex;
            GameNetworkPlayerInputData v = data[idx];
            if (v.hasScreenClamp)
            {
                return;
            }
            KCC kcc = Game.PlayerKcc(gameNetworkPlayer);
            if (kcc == null || kcc.FixedData == null)
            {
                return;
            }
            Vector3 pos = kcc.FixedData.TargetPosition;
            if (!PositionEcho.MaySend(gameNetworkPlayer, kcc, pos))
            {
                Diag.HeldPositions++;
                return;
            }
            v.clampedPosition = pos;
            v.screenBoundaryNormal = new Vector3(Game.MarkA, Game.MarkB, Versions.OwnNumber);
            data[idx] = v;
        }
    }

    // The host takes our position, we take the host's state, and between the two there is always a delay.
    // One push from the host would go round forever: the host returns to a position we sent before we knew about the push,
    // we return to the state with the push. So after a correction we send no position until the old ones have come back.
    internal static class PositionEcho
    {
        private const float Same = 0.02f;

        private sealed class Sent
        {
            public GameNetworkPlayer Player;
            public int Tick;
            public Vector3 Position;
            public int QuietUntil;
        }

        private static readonly Sent[] all = new Sent[256];

        internal static bool MaySend(GameNetworkPlayer player, KCC kcc, Vector3 pos)
        {
            int tick = player.Runner.Tick.Raw;
            int ahead = PredictionLead.Ticks(player.Runner);
            Sent s = all[player.CharacterIndex];
            if (s == null || s.Player != player) all[player.CharacterIndex] = s = new Sent { Player = player };
            // The input of the previous tick was filled from the end of the tick before it, by now that one may have been simulated again
            KCCData then = s.Tick == tick - 1 ? kcc.GetHistory(tick - 2) : null;
            float moved = then == null ? 0f : (then.TargetPosition - s.Position).magnitude;
            if (moved > Same) Mistakes.Add(player.Character, pos, moved);
            if (then == null || moved > Same) s.QuietUntil = tick + ahead + 2;
            s.Tick = tick;
            s.Position = pos;
            return tick > s.QuietUntil;
        }
    }

    // Fusion takes any address without an IP for a Photon relay and keeps twice the time reserve.
    // Our direct Steam connection has such an address too, but the reserve only makes prediction errors larger there.
    internal static class PredictionLead
    {
        private static readonly float relay = Simulation.RELAY_SLACK;

        internal static void Update()
        {
            float want = SteamRoom.DirectToHost || SteamLink.DirectToHost ? 1f : relay;
            if (Simulation.RELAY_SLACK != want) Simulation.RELAY_SLACK = want;
        }

        // How many ticks our own character is ahead of the last state from the host
        internal static int Ticks(NetworkRunner runner)
        {
            SimulationSnapshot state = runner.Simulation?.LatestServerState;
            return state == null ? 10 : Mathf.Clamp(runner.Tick.Raw - state.Tick.Raw, 1, 60);
        }
    }

    // Host: notice ticks without input from a remote player and stop the character after a while
    [HarmonyPatch(typeof(GameNetworkPlayer), nameof(GameNetworkPlayer.OnFixedUpdateNetwork))]
    internal static class InputTickPatch
    {
        private static void Postfix(GameNetworkPlayer __instance)
        {
            if (!Game.IsRemoteOnHost(__instance) || !__instance.Runner.IsForward)
            {
                return;
            }
            var st = Diag.Remote(__instance);
            if (__instance.GetInput<GameNetworkInputData>(out _))
            {
                st.MissingRun = 0;
                return;
            }
            st.MissingRun++;
            st.MissingTicks++;
            if (!Plugin.StopOnMissingInput.Value)
            {
                return;
            }
            int limit = Mathf.Max(1, Mathf.RoundToInt(Plugin.StopAfterSeconds.Value / Mathf.Max(0.001f, __instance.Runner.DeltaTime)));
            if (st.MissingRun >= limit && __instance.IsMoving)
            {
                Game.SetMoveDirection(__instance, Vector3.zero);
                Game.SetHasMovementInput(__instance, false);
                Game.SetDownButtons(__instance, Button.None);
                st.Stops++;
            }
        }
    }

    // Host: accept the client's own position when nothing host-only is moving the character
    [HarmonyPatch(typeof(GameNetworkPlayer), "PerformMovement")]
    internal static class AcceptPositionPatch
    {
        private static void Postfix(GameNetworkPlayer __instance, GameNetworkInputData input)
        {
            if (!Plugin.AcceptPosition.Value || !Game.IsRemoteOnHost(__instance) || !__instance.Runner.IsForward)
            {
                return;
            }
            byte idx = __instance.CharacterIndex;
            var (hasClamp, pos, normal) = input.GetClampedInfo(idx);
            if (hasClamp || !Game.IsMarked(normal))
            {
                return;
            }
            var st = Diag.Remote(__instance);
            st.HasMod = true;
            if (normal.z > 0f && normal.z < 1000000f) st.ModVersion = Versions.FromNumber((int)normal.z);

            Character ch = __instance.Character;
            KCC kcc = Game.PlayerKcc(__instance);
            if (ch == null || kcc == null)
            {
                return;
            }
            KCCData fd = kcc.FixedData;
            CustomCharacterController cc = Game.Controller(ch);
            Knockback kb = Game.CharKnockback(ch);
            Jump jump = Game.CharJump(ch);
            int tick = __instance.Runner.Tick.Raw;

            // Things the client can't know about in time: knockback, teleports, scripted movement
            bool hostOnly = (kb != null && kb.IsRunning) || fd.HasTeleported || kcc.HasManualUpdate
                || (cc != null && cc.IsControlledDirectly) || !kcc.IsOutOfScreenGraceTickExpired()
                || fd.ExternalImpulse.sqrMagnitude > 0.0001f || fd.ExternalVelocity.sqrMagnitude > 0.0001f;
            if (hostOnly)
            {
                st.LastHostOnlyTick = tick;
                st.RejectHostOnly++;
                return;
            }
            if (!ch.IsAlive || (jump != null && jump.IsRunning))
            {
                st.RejectBusy++;
                return;
            }
            // Until the client has seen the host-only movement its position is stale
            double rtt = __instance.Runner.GetPlayerRtt(__instance.Object.InputAuthority);
            int cooldown = Mathf.Clamp(Mathf.CeilToInt((float)(rtt + 0.1) / Mathf.Max(0.001f, __instance.Runner.DeltaTime)), 5, 120);
            if (tick - st.LastHostOnlyTick < cooldown)
            {
                st.RejectHostOnly++;
                return;
            }
            if (!IsFinite(pos))
            {
                return;
            }
            float d = (pos - fd.TargetPosition).magnitude;
            if (d > Plugin.AcceptDistance.Value)
            {
                st.RejectFar++;
                return;
            }
            st.Accepted++;
            if (d < 0.001f)
            {
                return;
            }
            st.SumMoved += d;
            if (d > st.MaxMoved) st.MaxMoved = d;
            fd.BasePosition = pos;
            fd.DesiredPosition = pos;
            fd.TargetPosition = pos;
            if (kcc.Rigidbody != null) kcc.Rigidbody.position = pos;
            kcc.transform.position = pos;
        }

        private static bool IsFinite(Vector3 v)
        {
            return !float.IsNaN(v.x) && !float.IsNaN(v.y) && !float.IsNaN(v.z)
                && !float.IsInfinity(v.x) && !float.IsInfinity(v.y) && !float.IsInfinity(v.z);
        }
    }

    // Host: Fusion reports missing input here, the game itself does nothing with it
    [HarmonyPatch(typeof(OctofoxGames.WildWoods.Managers.GlobalGameSessionManager), "OnInputMissing")]
    internal static class InputMissingPatch
    {
        private static void Postfix(PlayerRef player)
        {
            Diag.FusionMissing(player);
        }
    }

    internal sealed class RemoteStats
    {
        public string Name;
        public PlayerRef Player;
        public bool HasMod;
        public string ModVersion;
        public int MissingRun;
        public int MissingTicks;
        public int FusionMissing;
        public int Stops;
        public int Accepted;
        public int RejectFar;
        public int RejectHostOnly;
        public int RejectBusy;
        public float SumMoved;
        public float MaxMoved;
        public int LastHostOnlyTick = -100000;
        public int LagSum;
        public int LagCount;
        public int Swings;
        public int SwingsGained;
        public int HitsHeld;
        public int HitsDodged;

        // What the last finished window counted, for the overlay
        public int ShownMissing;
        public int ShownStops;
        public int ShownAccepted;
        public float ShownMaxMoved;

        public void Reset()
        {
            ShownMissing = MissingTicks;
            ShownStops = Stops;
            ShownAccepted = Accepted;
            ShownMaxMoved = MaxMoved;
            MissingTicks = FusionMissing = Stops = Accepted = RejectFar = RejectHostOnly = RejectBusy = 0;
            LagSum = LagCount = Swings = SwingsGained = HitsHeld = HitsDodged = 0;
            SumMoved = MaxMoved = 0f;
        }
    }

    internal static class Diag
    {
        private static readonly Dictionary<GameNetworkPlayer, RemoteStats> remotes = new Dictionary<GameNetworkPlayer, RemoteStats>();
        private static readonly Dictionary<int, int> fusionMissing = new Dictionary<int, int>();
        private static float nextLog;

        // Client side, own character
        private static int corrections;
        private static int bigCorrections;
        private static float maxError;

        // Ticks our own position was not sent because of a correction
        internal static int HeldPositions;

        internal static int ShownCorrections;
        internal static int ShownBigCorrections;
        internal static float ShownMaxError;
        internal static float WindowSeconds = 10f;

        internal static RemoteStats FindStats(PlayerRef p)
        {
            foreach (var kv in remotes)
            {
                if (kv.Value.Player == p && kv.Key != null) return kv.Value;
            }
            return null;
        }

        internal static RemoteStats Remote(GameNetworkPlayer p)
        {
            if (!remotes.TryGetValue(p, out var st))
            {
                st = new RemoteStats { Name = "player " + p.CharacterIndex, Player = p.Object.InputAuthority };
                remotes[p] = st;
            }
            return st;
        }

        internal static void FusionMissing(PlayerRef player)
        {
            fusionMissing.TryGetValue(player.PlayerId, out int n);
            fusionMissing[player.PlayerId] = n + 1;
        }

        internal static Vector3 RecordRawError(Vector3 err)
        {
            float m = err.magnitude;
            if (m > 0.05f)
            {
                corrections++;
                if (m * m >= Plugin.CurSnapSqr) bigCorrections++;
                if (m > maxError) maxError = m;
            }
            return err;
        }

        internal static void Tick(float interval, bool log)
        {
            if (Time.unscaledTime < nextLog)
            {
                return;
            }
            WindowSeconds = Mathf.Max(2f, interval);
            nextLog = Time.unscaledTime + WindowSeconds;
            NetworkRunner runner = FindRunner();
            if (runner == null)
            {
                remotes.Clear();
                return;
            }
            float tickRate = runner.DeltaTime > 0f ? 1f / runner.DeltaTime : 0f;
            if (runner.IsServer)
            {
                var dead = new List<GameNetworkPlayer>();
                foreach (var kv in remotes)
                {
                    if (kv.Key == null || kv.Key.Object == null || !kv.Key.Object.IsValid) { dead.Add(kv.Key); continue; }
                    var st = kv.Value;
                    fusionMissing.TryGetValue(st.Player.PlayerId, out int fm);
                    string conn = ConnName(runner, st.Player, true);
                    double rtt = Rtt(runner, st.Player);
                    if (log) Plugin.Log.LogInfo(string.Format(
                        "[host] {0}: link {1}, ping {2:F0} ms, NAT {13}, ticks without input {3} (Fusion {4}), stops {5}, client has mod {6}, position accepted {7} (shift avg {8:F2} m, max {9:F2} m), rejected: far {10}, knockback/teleport {11}, jump/death {12}, sees the world {14:F1} ticks late, attacks on enemies {15}, of them thanks to the history {16}, hits held {17}, dodged {18}",
                        st.Name, conn, rtt, st.MissingTicks, fm, st.Stops, st.HasMod ? st.ModVersion ?? "yes, before 0.13.0" : "no", st.Accepted,
                        st.Accepted > 0 ? st.SumMoved / st.Accepted : 0f, st.MaxMoved, st.RejectFar, st.RejectHostOnly, st.RejectBusy, NatName(runner, true),
                        st.LagCount > 0 ? (float)st.LagSum / st.LagCount : 0f, st.Swings, st.SwingsGained, st.HitsHeld, st.HitsDodged));
                    st.Reset();
                }
                foreach (var d in dead) remotes.Remove(d);
                fusionMissing.Clear();
            }
            else
            {
                string conn = ConnName(runner, runner.CurrentConnectionType, true);
                double rtt = Rtt(runner, runner.LocalPlayer);
                if (log) Plugin.Log.LogInfo(string.Format(
                    "[client] tick {0:F0} Hz, host's mod {10}, link to host {1}, ping {2:F0} ms, NAT {6}, corrections from host {3}, snapped {4}, largest {5:F2} m, ahead of the host {8} ticks, position held back {9} ticks, {11}, {12}, {7}",
                    tickRate, conn, rtt, corrections, bigCorrections, maxError, NatName(runner, true), !Plugin.ItemsReady || Items.Broken ? "item prediction off" : Items.TakeLog(),
                    PredictionLead.Ticks(runner), HeldPositions, Versions.OfHost(runner) ?? "none or before 0.13.0",
                    Mistakes.TakeLog(), Replay.TakeLog()));
            }
            HeldPositions = 0;
            string steam = log ? SteamRoom.TakeLog() ?? SteamLink.TakeLog() : null;
            if (steam != null) Plugin.Log.LogInfo(steam);
            ShownCorrections = corrections;
            ShownBigCorrections = bigCorrections;
            ShownMaxError = maxError;
            corrections = bigCorrections = 0;
            maxError = 0f;
        }

        internal static NetworkRunner FindRunner()
        {
            try
            {
                foreach (var r in NetworkRunner.Instances)
                {
                    if (r != null && r.IsRunning) return r;
                }
            }
            catch
            {
            }
            return null;
        }

        internal static double Rtt(NetworkRunner runner, PlayerRef p)
        {
            try
            {
                return runner.GetPlayerRtt(p) * 1000.0;
            }
            catch
            {
                return -1;
            }
        }

        internal static string ConnName(NetworkRunner runner, PlayerRef p, bool english = false)
        {
            try
            {
                if (SteamRoom.Is(runner)) return Lang.T("steam", english) + " (" + SteamRoom.Way(runner, p) + ")";
                ConnectionType t = runner.GetPlayerConnectionType(p);
                return ConnName(runner, t, english, t == ConnectionType.Relayed ? runner.GetPlayerActorId(p) ?? -1 : -1);
            }
            catch
            {
                return "?";
            }
        }

        internal static string ConnName(NetworkRunner runner, ConnectionType t, bool english = false, int actor = -1)
        {
            if (SteamRoom.Is(runner)) return Lang.T("steam", english) + " (" + SteamRoom.Way(runner, runner.LocalPlayer) + ")";
            if (t == ConnectionType.Relayed)
            {
                if (runner.IsClient) actor = SteamLink.HostActor;
                if (SteamLink.IsUsed(actor)) return Lang.T("steam", english) + " (" + SteamLink.Way(actor) + ")";
            }
            switch (t)
            {
                case ConnectionType.Direct: return Lang.T("direct", english);
                case ConnectionType.Relayed: return Lang.T("relayed", english);
                default: return Lang.T("none", english);
            }
        }

        internal static string NatName(NetworkRunner runner, bool english = false)
        {
            try
            {
                switch (runner.NATType.ToString())
                {
                    case "FullCone": return Lang.T("natCone", english);
                    case "OpenInternet": return Lang.T("natOpen", english);
                    case "Symmetric": return Lang.T("natSym", english);
                    case "UdpBlocked": return Lang.T("natUdp", english);
                    case "Invalid": return Lang.T("natInvalid", english);
                    default: return runner.NATType.ToString();
                }
            }
            catch
            {
                return "?";
            }
        }
    }
}
