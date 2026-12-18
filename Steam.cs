using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Fusion;
using Fusion.Sockets;
using HarmonyLib;
using Steamworks;

namespace WildWoodsSmoothNet
{
    // Second way to reach the other player: game traffic through Steam, the room itself stays in Photon.
    // Fusion thinks it talks through the Photon relay (address = player's number in the room), and for players who also have
    // the mod those packets go through Steam instead. Everybody else in the same room stays where they were.
    internal sealed class SteamLink : INetSocket
    {
        // A packet type Fusion has for data from outside of a connection, the game drops it. So players without the mod lose nothing.
        private const byte OutsidePacket = 5;
        private const int HelloSize = 16;
        private const uint Magic = 0x31535757; // WWS1
        private const int DataChannel = 731;
        private const int ControlChannel = 732;
        private const int SendUnreliable = 1;       // UnreliableNoNagle
        private const int SendControl = 1 | 32;     // and reopen a broken session
        private const double AliveSeconds = 2.5;
        private const double ForgetSeconds = 30;

        private const byte FlagReply = 1;
        private const byte FlagWant = 2;
        private const byte FlagHear = 4;

        internal sealed class Peer
        {
            public int Actor;
            public ulong Steam;
            public SteamNetworkingIdentity Id;
            public bool TheyWant;
            public bool TheyHear;
            public double LastHeard = -100;
            public double Created;
            public double NextControl;
            public bool WasUsed;
            public string Route = "";
            public double NextRoute;
        }

        private sealed class Greeting
        {
            public double Next;
            public int Left;
        }

        internal static SteamLink Current;
        internal static bool Broken;

        private static readonly Stopwatch clock = Stopwatch.StartNew();
        private static readonly Dictionary<ulong, KeyValuePair<double, SteamNetworkingIdentity>> closing =
            new Dictionary<ulong, KeyValuePair<double, SteamNetworkingIdentity>>();
        private static Callback<SteamNetworkingMessagesSessionRequest_t> onRequest;
        private static bool layoutChecked;

        private readonly INetSocket inner;
        private readonly bool isHost;
        private readonly ulong me;
        private readonly Dictionary<int, Peer> peers = new Dictionary<int, Peer>();
        private readonly Dictionary<ulong, Peer> bySteam = new Dictionary<ulong, Peer>();
        private readonly Dictionary<int, Greeting> greetings = new Dictionary<int, Greeting>();
        private readonly List<int> scratch = new List<int>();
        private readonly IntPtr[] incoming = new IntPtr[32];
        private readonly IntPtr[] control = new IntPtr[16];
        private int incomingCount, incomingNext;
        private NetSocket handle;
        private bool created;
        private double createdAt;
        private bool silenceLogged;

        // Client: we asked for Steam and the host did not answer
        internal bool HostHasNoMod;

        private int sent, received, sendFailed;

        internal static double Now => clock.Elapsed.TotalSeconds;

        internal static bool Want => !Broken && Plugin.SteamMode.Value != Connection.Usual;

        private SteamLink(INetSocket inner, bool isHost, ulong me)
        {
            this.inner = inner;
            this.isHost = isHost;
            this.me = me;
        }

        // Also with the option off: the one who joins decides, the host only has to answer
        internal static INetSocket Wrap(INetSocket inner, NetworkRunner runner)
        {
            if (Broken || inner == null || inner is SteamRoom || (runner.GameMode != GameMode.Host && runner.GameMode != GameMode.Client)
                || !Prepare(out ulong id))
            {
                return inner;
            }
            try
            {
                if (onRequest == null) onRequest = Callback<SteamNetworkingMessagesSessionRequest_t>.Create(OnSessionRequest);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Steam link is not available: " + e.Message);
                return inner;
            }
            Current = new SteamLink(inner, runner.GameMode == GameMode.Host, id);
            return Current;
        }

        internal static bool Prepare(out ulong id)
        {
            id = 0;
            try
            {
                id = SteamUser.GetSteamID().m_SteamID;
                CheckLayout();
                SteamNetworkingUtils.InitRelayNetworkAccess();
                return id != 0;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Steam is not available: " + e.Message);
                return false;
            }
        }

        private static void CheckLayout()
        {
            if (layoutChecked) return;
            Type t = typeof(SteamNetworkingMessage_t);
            if (IntPtr.Size != 8 || (int)Marshal.OffsetOf(t, "m_cbSize") != 8 || (int)Marshal.OffsetOf(t, "m_identityPeer") != 16
                || Marshal.SizeOf(typeof(SteamNetworkingIdentity)) != 136)
            {
                throw new NotSupportedException("Steam message layout has changed");
            }
            layoutChecked = true;
        }

        // ---- INetSocket ----

        public bool SupportsMultiThreading => false;

        public void Initialize(NetConfig config) => inner.Initialize(config);

        public NetSocket Create(NetConfig config)
        {
            handle = inner.Create(config);
            created = true;
            createdAt = Now;
            // The room belongs to player 1. Asking early saves waiting later, if it is somebody else WaitForSteam asks again
            if (!isHost && Want) Greet(1);
            return handle;
        }

        public NetAddress Bind(NetSocket socket, NetConfig config) => inner.Bind(socket, config);

        public bool CanFragment(NetAddress address) => inner.CanFragment(address);

        public bool Poll(NetSocket socket, long timeout) => incomingNext < incomingCount || inner.Poll(socket, timeout);

        public void Destroy(NetSocket socket)
        {
            created = false;
            waiting = null;
            ReleaseIncoming();
            // The goodbye packet is still on its way, close a little later
            foreach (Peer p in peers.Values) CloseLater(p, 2);
            peers.Clear();
            bySteam.Clear();
            greetings.Clear();
            if (Current == this) Current = null;
            inner.Destroy(socket);
        }

        public unsafe int Receive(NetSocket socket, NetAddress* address, byte* buffer, int bufferLength)
        {
            int n = ReceiveSteam(address, buffer, bufferLength);
            if (n > 0) return n;
            while ((n = inner.Receive(socket, address, buffer, bufferLength)) > 0)
            {
                if (!address->IsRelayAddr) return n;
                int actor = address->ActorId;
                if (IsHello(buffer, n))
                {
                    try { OnHello(actor, buffer); }
                    catch (Exception e) { Fail("hello", e); }
                    continue;
                }
                if (isHost && Want && actor > 0 && !peers.ContainsKey(actor)) Greet(actor);
                return n;
            }
            return n;
        }

        public unsafe int Send(NetSocket socket, NetAddress* address, byte* buffer, int bufferLength, bool reliable = false)
        {
            if (Broken || !address->IsRelayAddr || !peers.TryGetValue(address->ActorId, out Peer p))
            {
                return inner.Send(socket, address, buffer, bufferLength, reliable);
            }
            if (Used(p) && SendSteam(p, buffer, bufferLength, DataChannel, SendUnreliable)) return bufferLength;
            int n = inner.Send(socket, address, buffer, bufferLength, reliable);
            // Photon is gone, Steam is all that is left
            return n < 0 && SendSteam(p, buffer, bufferLength, DataChannel, SendUnreliable) ? bufferLength : n;
        }

        // ---- Getting to know each other, through Photon ----

        private static unsafe bool IsHello(byte* b, int n)
        {
            return n == HelloSize && b[0] == OutsidePacket && *(uint*)(b + 1) == Magic;
        }

        private unsafe void SendHello(int actor, bool reply)
        {
            byte* b = stackalloc byte[HelloSize];
            b[0] = OutsidePacket;
            *(uint*)(b + 1) = Magic;
            b[5] = 1; // version
            b[6] = (byte)((reply ? FlagReply : 0) | (Want ? FlagWant : 0));
            b[7] = 0;
            *(ulong*)(b + 8) = me;
            NetAddress to = NetAddress.FromActorId(actor);
            inner.Send(handle, &to, b, HelloSize, true);
        }

        private void Greet(int actor)
        {
            if (!greetings.ContainsKey(actor)) greetings[actor] = new Greeting { Left = 8 };
        }

        private unsafe void OnHello(int actor, byte* b)
        {
            ulong steam = *(ulong*)(b + 8);
            if (Broken || actor <= 0 || steam == 0 || steam == me) return;
            HostHasNoMod = false;
            bool fresh = !peers.TryGetValue(actor, out Peer p) || p.Steam != steam;
            if (fresh)
            {
                if (p != null) Remove(p);
                if (bySteam.TryGetValue(steam, out Peer old)) Remove(old);
                p = new Peer { Actor = actor, Steam = steam, Created = Now };
                p.Id.SetSteamID64(steam);
                peers[actor] = p;
                bySteam[steam] = p;
                closing.Remove(steam);
                Plugin.Log.LogInfo("Steam link: player " + actor + " has the mod too, trying Steam");
            }
            p.TheyWant = (b[6] & FlagWant) != 0;
            if (greetings.TryGetValue(actor, out Greeting g)) g.Left = 0;
            else greetings[actor] = new Greeting();
            if ((b[6] & FlagReply) == 0) SendHello(actor, true);
            if (fresh) SendControlTo(p);
        }

        private void Remove(Peer p)
        {
            peers.Remove(p.Actor);
            if (bySteam.TryGetValue(p.Steam, out Peer other) && other == p) bySteam.Remove(p.Steam);
        }

        internal static void KeepOpen(ulong steam) => closing.Remove(steam);

        internal static void CloseLater(Peer p, double seconds)
        {
            closing[p.Steam] = new KeyValuePair<double, SteamNetworkingIdentity>(Now + seconds, p.Id);
        }

        // ---- Steam ----

        private static void OnSessionRequest(SteamNetworkingMessagesSessionRequest_t r)
        {
            try
            {
                SteamNetworkingIdentity id = r.m_identityRemote;
                // Only those who are in our room, the rest gets no answer
                if (Current != null && Current.bySteam.ContainsKey(id.GetSteamID64())) SteamNetworkingMessages.AcceptSessionWithUser(ref id);
            }
            catch (Exception e)
            {
                Fail("session request", e);
            }
        }

        private static bool Ready(Peer p) => p.TheyHear && Now - p.LastHeard < AliveSeconds;

        private static bool Used(Peer p) => (Want || p.TheyWant) && Ready(p);

        private unsafe bool SendSteam(Peer p, byte* data, int size, int channel, int flags)
        {
            try
            {
                EResult r = SteamNetworkingMessages.SendMessageToUser(ref p.Id, (IntPtr)data, (uint)size, flags, channel);
                if (r == EResult.k_EResultOK)
                {
                    if (channel == DataChannel) sent++;
                    return true;
                }
                if (channel == DataChannel) sendFailed++;
            }
            catch (Exception e)
            {
                Fail("send", e);
            }
            return false;
        }

        private unsafe void SendControlTo(Peer p)
        {
            p.NextControl = Now + 0.5;
            byte flags = (byte)((Want ? FlagWant : 0) | (Now - p.LastHeard < AliveSeconds ? FlagHear : 0));
            SendSteam(p, &flags, 1, ControlChannel, SendControl);
        }

        private unsafe int ReceiveSteam(NetAddress* address, byte* buffer, int bufferLength)
        {
            if (Broken || peers.Count == 0) return -1;
            try
            {
                while (true)
                {
                    if (incomingNext >= incomingCount)
                    {
                        incomingNext = 0;
                        incomingCount = SteamNetworkingMessages.ReceiveMessagesOnChannel(DataChannel, incoming, incoming.Length);
                        if (incomingCount <= 0)
                        {
                            incomingCount = 0;
                            return -1;
                        }
                    }
                    IntPtr m = incoming[incomingNext++];
                    try
                    {
                        if (!Read(m, out byte* data, out int size, out Peer p) || size <= 0 || size > bufferLength) continue;
                        Buffer.MemoryCopy(data, buffer, bufferLength, size);
                        p.LastHeard = Now;
                        *address = NetAddress.FromActorId(p.Actor);
                        received++;
                        return size;
                    }
                    finally
                    {
                        SteamNetworkingMessage_t.Release(m);
                    }
                }
            }
            catch (Exception e)
            {
                Fail("receive", e);
                return -1;
            }
        }

        // SteamNetworkingMessage_t: data pointer, size, connection, then the sender (type, size, SteamID). CheckLayout watches it.
        private unsafe bool Read(IntPtr message, out byte* data, out int size, out Peer p)
        {
            byte* m = (byte*)message;
            data = *(byte**)m;
            size = *(int*)(m + 8);
            p = null;
            return *(int*)(m + 16) == (int)ESteamNetworkingIdentityType.k_ESteamNetworkingIdentityType_SteamID
                && bySteam.TryGetValue(*(ulong*)(m + 24), out p);
        }

        private void ReleaseIncoming()
        {
            try
            {
                while (incomingNext < incomingCount) SteamNetworkingMessage_t.Release(incoming[incomingNext++]);
            }
            catch
            {
            }
            incomingNext = incomingCount = 0;
        }

        // ---- Every frame ----

        internal static void Update()
        {
            if (Broken) return;
            try
            {
                if (closing.Count > 0)
                {
                    ulong done = 0;
                    foreach (var kv in closing)
                    {
                        if (Now < kv.Value.Key) continue;
                        SteamNetworkingIdentity id = kv.Value.Value;
                        SteamNetworkingMessages.CloseSessionWithUser(ref id);
                        done = kv.Key;
                        break;
                    }
                    if (done != 0) closing.Remove(done);
                }
                if (Current != null && Current.created) Current.Tick();
            }
            catch (Exception e)
            {
                Fail("update", e);
            }
        }

        private unsafe void Tick()
        {
            double now = Now;
            foreach (var kv in greetings)
            {
                Greeting g = kv.Value;
                if (g.Left <= 0 || now < g.Next) continue;
                g.Left--;
                g.Next = now + 0.4;
                SendHello(kv.Key, false);
            }
            if (peers.Count > 0)
            {
                int n = SteamNetworkingMessages.ReceiveMessagesOnChannel(ControlChannel, control, control.Length);
                for (int i = 0; i < n; i++)
                {
                    try
                    {
                        if (!Read(control[i], out byte* data, out int size, out Peer p) || size < 1) continue;
                        p.LastHeard = now;
                        p.TheyWant = (data[0] & FlagWant) != 0;
                        p.TheyHear = (data[0] & FlagHear) != 0;
                    }
                    finally
                    {
                        SteamNetworkingMessage_t.Release(control[i]);
                    }
                }
                scratch.Clear();
                foreach (Peer p in peers.Values)
                {
                    if (now - Math.Max(p.LastHeard, p.Created) > ForgetSeconds)
                    {
                        scratch.Add(p.Actor);
                        continue;
                    }
                    if (now >= p.NextControl) SendControlTo(p);
                    bool used = Used(p);
                    if (used != p.WasUsed)
                    {
                        p.WasUsed = used;
                        Plugin.Log.LogInfo("Steam link: player " + p.Actor + (used ? ", relayed traffic goes through Steam" : ", relayed traffic is back on Photon"));
                    }
                }
                foreach (int actor in scratch)
                {
                    Peer p = peers[actor];
                    CloseLater(p, 0);
                    Remove(p);
                    greetings.Remove(actor);
                    if (!isHost && Want) Greet(actor);
                }
            }
            CheckWaiting(now);
        }

        private static void Fail(string where, Exception e)
        {
            Broken = true;
            Plugin.Log.LogError("Steam link, " + where + ", switched off: " + e);
            try { Current?.ReleaseWaiting("error"); }
            catch (Exception e2) { Plugin.Log.LogError(e2); }
        }

        // ---- Client: wait for Steam before connecting to the host ----

        private Action<bool> waiting;
        private int waitingActor;
        private double waitReply, waitReady;

        // connect(true): through the relay address, that is Steam; connect(false): the way the game wanted
        internal bool WaitForSteam(int actor, Action<bool> connect)
        {
            if (isHost || Broken || !created || actor <= 0) return false;
            if (waiting == null)
            {
                waitReply = Math.Max(Now + 1, createdAt + 2.5);
                waitReady = Now + 7;
                Plugin.Log.LogInfo("Steam link: asking the host (player " + actor + ")");
            }
            waiting = connect;
            waitingActor = actor;
            Greet(actor);
            if (!peers.ContainsKey(actor)) greetings[actor].Left = Math.Max(greetings[actor].Left, 4);
            return true;
        }

        private void CheckWaiting(double now)
        {
            if (waiting == null) return;
            if (!peers.TryGetValue(waitingActor, out Peer p))
            {
                if (now > waitReply)
                {
                    HostHasNoMod = true;
                    ReleaseWaiting("the host has no mod, or an old one");
                }
                return;
            }
            if (Ready(p))
            {
                Action<bool> connect = waiting;
                waiting = null;
                Plugin.Log.LogInfo("Steam link: ready, " + Route(p) + ", connecting");
                connect(true);
            }
            else if (now > waitReady)
            {
                ReleaseWaiting("Steam gave no connection in time, " + Route(p));
            }
        }

        private void ReleaseWaiting(string why)
        {
            if (waiting == null) return;
            Action<bool> connect = waiting;
            waiting = null;
            Plugin.Log.LogInfo("Steam link: connecting as usual, " + why);
            connect(false);
        }

        // ---- What to show ----

        internal static string Route(Peer p)
        {
            if (Now < p.NextRoute) return p.Route;
            p.NextRoute = Now + 1;
            try
            {
                ESteamNetworkingConnectionState state = SteamNetworkingMessages.GetSessionConnectionInfo(ref p.Id, out SteamNetConnectionInfo_t info,
                    out SteamNetConnectionRealTimeStatus_t status);
                if (state != ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected)
                {
                    p.Route = state.ToString().Replace("k_ESteamNetworkingConnectionState_", "");
                }
                else
                {
                    uint pop = info.m_idPOPRelay.m_SteamNetworkingPOPID;
                    p.Route = (pop == 0 ? "P2P" : Pop(pop)) + ", " + status.m_nPing + " ms, quality "
                        + (status.m_flConnectionQualityLocal * 100f).ToString("F0") + "%";
                }
            }
            catch (Exception e)
            {
                p.Route = e.GetType().Name;
            }
            return p.Route;
        }

        // Steam packs the name of a relay into a number: fra, sto, waw, the fourth letter goes to the top byte
        private static string Pop(uint id)
        {
            string s = "";
            for (int shift = 16; shift >= 0; shift -= 8)
            {
                char c = (char)((id >> shift) & 255);
                if (c != 0) s += c;
            }
            char last = (char)(id >> 24);
            return last == 0 ? s : s + last;
        }

        internal static bool IsUsed(int actor) => Current != null && Current.peers.TryGetValue(actor, out Peer p) && Used(p);

        // P2P or the name of the Steam relay
        internal static string Way(int actor)
        {
            return Current == null || !Current.peers.TryGetValue(actor, out Peer p) ? "" : Way(p);
        }

        internal static string Way(Peer p)
        {
            string r = Route(p);
            int comma = r.IndexOf(',');
            return comma > 0 ? r.Substring(0, comma) : r;
        }

        // A client talks only to the host
        internal static int HostActor
        {
            get
            {
                if (Current != null && !Current.isHost)
                {
                    foreach (int actor in Current.peers.Keys) return actor;
                }
                return -1;
            }
        }

        internal static bool DirectToHost
        {
            get
            {
                int host = HostActor;
                return host >= 0 && IsUsed(host) && Way(host) == "P2P";
            }
        }

        internal static bool AnyUsed
        {
            get
            {
                if (Current == null) return false;
                foreach (Peer p in Current.peers.Values)
                {
                    if (Used(p)) return true;
                }
                return false;
            }
        }

        internal static string TakeLog()
        {
            SteamLink s = Current;
            if (s == null) return null;
            if (s.peers.Count == 0)
            {
                if (!Want || s.silenceLogged) return null;
                s.silenceLogged = true;
                return s.isHost
                    ? "Steam link: not used, nobody who has joined asks for it (the option is off or there is no mod)"
                    : "Steam link: not used, the host has not answered (no mod or an old version)";
            }
            s.silenceLogged = false;
            string text = "Steam link: sent " + s.sent + ", received " + s.received + ", failed " + s.sendFailed;
            foreach (Peer p in s.peers.Values) text += "; player " + p.Actor + " " + (Used(p) ? "ready" : "not used") + ", " + Route(p);
            s.sent = s.received = s.sendFailed = 0;
            return text;
        }
    }

    // Parts of Fusion that are closed to us
    internal static class SteamHooks
    {
        internal static readonly Type Cloud = AccessTools.TypeByName("Fusion.CloudServices") ?? throw new TypeLoadException("Fusion.CloudServices");
        private static readonly FieldInfo metadataField = AccessTools.Field(Cloud, "_metadata") ?? throw new MissingFieldException("_metadata");
        private static readonly FieldInfo runnerField = AccessTools.Field(Cloud, "_runner") ?? throw new MissingFieldException("_runner");
        private static readonly PropertyInfo remoteInfo = AccessTools.Property(metadataField.FieldType, "RemoteReflexiveInfo") ?? throw new MissingMemberException("RemoteReflexiveInfo");
        private static readonly FieldInfo actorField = AccessTools.Field(remoteInfo.PropertyType, "ActorNr") ?? throw new MissingFieldException("ActorNr");
        private static readonly FieldInfo operation = AccessTools.Field(typeof(NetworkRunner), "_cloudOperation") ?? throw new MissingFieldException("_cloudOperation");
        private static readonly MethodInfo setCloudGone = AccessTools.PropertySetter(Cloud, "CloudServerDisconnected") ?? throw new MissingMethodException("CloudServerDisconnected");

        internal static NetworkRunner Runner(object cloud) => (NetworkRunner)runnerField.GetValue(cloud);

        internal static int HostActor(object cloud, NetAddress endPoint)
        {
            if (endPoint.IsRelayAddr) return endPoint.ActorId;
            object info = remoteInfo.GetValue(metadataField.GetValue(cloud));
            return info == null ? -1 : (int)actorField.GetValue(info);
        }

        internal static bool IsStarting(NetworkRunner runner) => operation.GetValue(runner) != null;

        internal static void SetCloudGone(object cloud) => setCloudGone.Invoke(cloud, new object[] { true });

        private static NetworkRunner lostRunner;
        private static int lost;
        private static double nextLostLog;

        // Reconnecting to a server that does not answer fails every few seconds, one line in five minutes is enough
        internal static void OnCloudLost(NetworkRunner runner, ShutdownReason reason, bool reconnecting)
        {
            if (lostRunner != runner)
            {
                lostRunner = runner;
                lost = 0;
                nextLostLog = 0;
            }
            lost++;
            if (reconnecting && SteamLink.Now < nextLostLog) return;
            nextLostLog = SteamLink.Now + 300;
            Plugin.Log.LogWarning("Photon room lost (" + reason + "), " + lost + " times so far, the game goes on, "
                + (reconnecting ? "reconnecting to the room" : "nobody new can join"));
        }

        // Those who have been through one loss stay: when the last friend leaves, the host must not be thrown out of the run
        internal static bool GoesOn(NetworkRunner runner)
        {
            try
            {
                return runner != null && (lostRunner == runner || HasDirect(runner));
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Photon room lost, the game decides itself: " + e);
                return false;
            }
        }

        private static bool HasDirect(NetworkRunner runner)
        {
            if (runner.IsShutdown || !runner.IsRunning) return false;
            if (!runner.IsServer) return runner.CurrentConnectionType == ConnectionType.Direct;
            foreach (PlayerRef player in runner.ActivePlayers)
            {
                if (player != runner.LocalPlayer && runner.GetPlayerConnectionType(player) == ConnectionType.Direct) return true;
            }
            return false;
        }
    }

    [HarmonyPatch(typeof(NetworkRunner), "CreateCloudSocket")]
    internal static class SteamSocketPatch
    {
        private static void Postfix(NetworkRunner __instance, ref INetSocket __result)
        {
            try { __result = SteamLink.Wrap(__result, __instance); }
            catch (Exception e) { Plugin.Log.LogError("Steam link is off: " + e); }
        }
    }

    // Fusion can go on without its cloud, but only when the game asks for it, and this one does not.
    // With the usual connection SteamCloudLostPatch lets it only when somebody is connected directly.
    [HarmonyPatch(typeof(NetworkRunner), "StartGame")]
    internal static class SteamStartPatch
    {
        private static readonly NetworkRunner.CloudConnectionLostHandler handler = SteamHooks.OnCloudLost;

        private static void Prefix()
        {
            if (!SteamLink.Broken)
            {
                if (NetworkRunner.CloudConnectionLost == null) NetworkRunner.CloudConnectionLost = handler;
            }
            else if (NetworkRunner.CloudConnectionLost == handler)
            {
                NetworkRunner.CloudConnectionLost = null;
            }
        }
    }

    [HarmonyPatch]
    internal static class SteamConnectPatch
    {
        private static bool passing;

        private static MethodBase TargetMethod() => AccessTools.DeclaredMethod(SteamHooks.Cloud, "Connect");

        private static bool Prefix(object __instance, object[] __args, MethodBase __originalMethod)
        {
            SteamLink link = SteamLink.Current;
            if (passing || link == null || !SteamLink.Want) return true;
            try
            {
                NetworkRunner runner = SteamHooks.Runner(__instance);
                if (runner == null || runner.GameMode != GameMode.Client) return true;
                int actor = SteamHooks.HostActor(__instance, (NetAddress)__args[1]);
                object[] usual = (object[])__args.Clone();
                return !link.WaitForSteam(actor, steam =>
                {
                    if (runner == null || runner.IsShutdown) return;
                    object[] args = steam ? new[] { Enum.Parse(usual[0].GetType(), "Relay"), NetAddress.FromActorId(actor) } : usual;
                    passing = true;
                    try { __originalMethod.Invoke(__instance, args); }
                    finally { passing = false; }
                });
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Steam link, connecting as usual: " + e);
                return true;
            }
        }
    }

    // The room in Photon is gone while the game runs through Steam or directly: keep playing
    [HarmonyPatch]
    internal static class SteamCloudLostPatch
    {
        private static MethodBase TargetMethod() => AccessTools.DeclaredMethod(SteamHooks.Cloud, "HandlePhotonCloudDisconnect");

        // Everybody goes through the Photon relay or the room is empty: as in the game, there is nothing to save
        private static bool Prefix(object __instance) => SteamLink.Want || SteamHooks.GoesOn(SteamHooks.Runner(__instance));

        private static void Postfix(object __instance, ShutdownReason __0, ref bool __result)
        {
            if (__result) return;
            bool steam = SteamLink.AnyUsed;
            if (!steam && (SteamLink.Broken || __0 == ShutdownReason.DisconnectedByPluginLogic || !SteamHooks.GoesOn(SteamHooks.Runner(__instance)))) return;
            if (__0 != ShutdownReason.PhotonCloudTimeout && __0 != ShutdownReason.DisconnectedByPluginLogic
                && __0 != ShutdownReason.GameNotFound && __0 != ShutdownReason.Error) return;
            NetworkRunner runner = SteamHooks.Runner(__instance);
            if (runner == null || runner.IsShutdown || !runner.IsRunning || SteamHooks.IsStarting(runner)) return;
            SteamHooks.SetCloudGone(__instance);
            __result = true;
            SteamHooks.OnCloudLost(runner, __0, false);
        }
    }
}
