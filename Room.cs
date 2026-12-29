using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Fusion;
using Fusion.Photon.Realtime;
using Fusion.Sockets;
using HarmonyLib;
using OctofoxGames.WildWoods.Managers;
using OctofoxGames.WildWoods.Scenes.Menu;
using Steamworks;
using UnityEngine;

namespace WildWoodsSmoothNet
{
    // A game without Photon at all. The room code carries the host's Steam account, so the game's own invitation to a friend
    // (it hands over the code) is enough to find the host. Fusion sees addresses like behind its relay: 1 is the host, 2 and up the others.
    internal sealed class SteamRoom : INetSocket
    {
        private const int DataChannel = 733;
        private const int ControlChannel = 734;
        private const int SendUnreliable = 1;       // UnreliableNoNagle
        private const int SendReliable = 8 | 1 | 32; // and reopen a broken session
        private const byte Version = 1;
        private const ulong FirstAccount = 76561197960265728;
        private const string Digits = "0123456789abcdefghijklmnopqrstuvwxyz";
        private const int AccountLength = 7;
        private const int SecretLength = 4;
        internal const int CodeLength = AccountLength + SecretLength;
        private const double JoinSeconds = 15;

        private const byte MsgJoin = 1;
        private const byte MsgRoom = 2;
        private const byte MsgRefuse = 3;
        private const byte MsgBye = 4;

        internal static SteamRoom Current;

        private static Callback<SteamNetworkingMessagesSessionRequest_t> onRequest;

        internal readonly NetworkRunner Runner;
        internal readonly SessionInfo Info;
        private readonly bool isHost;
        private readonly ulong me;
        private readonly string secret;
        private readonly Dictionary<ulong, SteamLink.Peer> bySteam = new Dictionary<ulong, SteamLink.Peer>();
        private readonly Dictionary<int, SteamLink.Peer> byActor = new Dictionary<int, SteamLink.Peer>();
        private readonly Dictionary<ulong, uint> nonces = new Dictionary<ulong, uint>();
        private readonly Dictionary<ulong, double> leaving = new Dictionary<ulong, double>();
        private readonly IntPtr[] incoming = new IntPtr[32];
        private readonly IntPtr[] control = new IntPtr[16];
        private int incomingCount, incomingNext;
        private int myActor = 1;
        private int nextActor = 2;
        private bool dirty;
        private bool closed;
        private int sent, received, sendFailed;

        // Client
        private readonly uint nonce;
        private readonly TaskCompletionSource<ShutdownReason> welcome = new TaskCompletionSource<ShutdownReason>(TaskCreationOptions.RunContinuationsAsynchronously);
        private double nextJoin, joinUntil, hostGoneAt;

        private SteamRoom(NetworkRunner runner, bool isHost, ulong me, string secret)
        {
            Runner = runner;
            Info = runner.SessionInfo;
            this.isHost = isHost;
            this.me = me;
            this.secret = secret;
            nonce = BitConverter.ToUInt32(Random(4), 0);
        }

        // ---- Room code: 7 characters of the account, 4 random ones ----

        private static byte[] Random(int n)
        {
            var b = new byte[n];
            using (var r = RandomNumberGenerator.Create()) r.GetBytes(b);
            return b;
        }

        private static string NewSecret()
        {
            uint x = BitConverter.ToUInt32(Random(4), 0);
            string s = "";
            for (int i = 0; i < SecretLength; i++, x /= 36) s += Digits[(int)(x % 36)];
            return s;
        }

        internal static string MakeCode(ulong steam, string secret)
        {
            if (steam <= FirstAccount || steam - FirstAccount > uint.MaxValue) return null;
            ulong account = steam - FirstAccount;
            var s = new char[AccountLength];
            for (int i = AccountLength - 1; i >= 0; i--, account /= 36) s[i] = Digits[(int)(account % 36)];
            return new string(s) + secret;
        }

        // The game's own codes are 5 characters long
        internal static bool ReadCode(string code, out ulong steam, out string secret)
        {
            steam = 0;
            secret = null;
            code = code?.Trim().ToLowerInvariant();
            if (code == null || code.Length != CodeLength) return false;
            ulong account = 0;
            for (int i = 0; i < CodeLength; i++)
            {
                int d = Digits.IndexOf(code[i]);
                if (d < 0) return false;
                if (i < AccountLength) account = account * 36 + (ulong)d;
            }
            if (account == 0 || account > uint.MaxValue) return false;
            steam = FirstAccount + account;
            secret = code.Substring(AccountLength);
            return true;
        }

        // ---- Start, in place of Fusion's way through Photon ----

        internal static Task<StartGameResult> Host(NetworkRunner runner, StartGameArgs args)
        {
            if (!SteamLink.Prepare(out ulong me)) return null;
            string secret = NewSecret();
            string code = MakeCode(me, secret);
            if (code == null) return null;
            return HostAsync(runner, args, me, code, secret);
        }

        private static async Task<StartGameResult> HostAsync(NetworkRunner runner, StartGameArgs args, ulong me, string code, string secret)
        {
            SteamRoom room = null;
            try
            {
                NetworkProjectConfig config = RoomHooks.Begin(runner, args);
                room = Open(runner, true, me, secret);
                var properties = new Dictionary<string, SessionProperty>();
                if (args.SessionProperties != null)
                {
                    foreach (var kv in args.SessionProperties) properties[kv.Key] = kv.Value;
                }
                int slots = args.PlayerCount ?? NetworkProjectConfig.Global.Simulation.DefaultPlayers;
                RoomHooks.Fill(room.Info, code, RoomHooks.RegionFor(args), args.IsOpen ?? true, args.IsVisible ?? true, 1, slots, properties);
                await RoomHooks.Initialize(runner, args, config, SimulationModes.Host, args.PlayerCount);
                // Fusion's own start returns when the session already works and has reported the host as a player.
                // The game reports the host once more by itself, and it is not ready to hear it twice
                double until = SteamLink.Now + 2;
                while (runner != null && !runner.IsShutdown && !RoomHooks.HostJoined(runner) && SteamLink.Now < until) await Awaitable.NextFrameAsync();
                if (runner == null || runner.IsShutdown) throw new InvalidOperationException("the game has closed the session");
                Plugin.Log.LogInfo("Steam room: created without Photon, " + slots + " players at most");
                return RoomHooks.Result(ShutdownReason.Ok);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Steam room was not created: " + e);
                return await Stop(runner, room, ShutdownReason.Error);
            }
        }

        internal static Task<StartGameResult> Join(NetworkRunner runner, StartGameArgs args, ulong host, string secret)
        {
            return JoinAsync(runner, args, host, secret);
        }

        // Only the reasons the game has a message for: with any other it goes on loading without a session
        private static async Task<StartGameResult> JoinAsync(NetworkRunner runner, StartGameArgs args, ulong host, string secret)
        {
            SteamRoom room = null;
            try
            {
                NetworkProjectConfig config = RoomHooks.Begin(runner, args);
                if (!SteamLink.Prepare(out ulong me) || me == host) return await Stop(runner, null, ShutdownReason.GameNotFound);
                room = Open(runner, false, me, secret);
                room.AddPeer(1, host);
                room.joinUntil = SteamLink.Now + JoinSeconds;
                Plugin.Log.LogInfo("Steam room: asking the host");
                ShutdownReason answer = await room.welcome.Task;
                if (answer != ShutdownReason.Ok) return await Stop(runner, room, answer);

                await RoomHooks.Initialize(runner, args, config, SimulationModes.Client, room.Info.MaxPlayers);
                var connected = new TaskCompletionSource<(ShutdownReason, string)>();
                RoomHooks.SetOperation(runner, connected);
                try
                {
                    RoomHooks.Connect(runner, NetAddress.FromActorId(1), args.ConnectionToken, BitConverter.GetBytes(me));
                    while (!connected.Task.IsCompleted && runner != null && !runner.IsShutdown && !room.closed) await Awaitable.NextFrameAsync();
                }
                finally
                {
                    RoomHooks.SetOperation(runner, null);
                }
                ShutdownReason reason = connected.Task.IsCompleted ? connected.Task.Result.Item1 : ShutdownReason.ConnectionRefused;
                if (reason == ShutdownReason.Ok)
                {
                    double until = SteamLink.Now + JoinSeconds;
                    while (runner != null && runner.IsStarting && SteamLink.Now < until) await Awaitable.NextFrameAsync();
                    if (runner == null || !runner.IsRunning) reason = ShutdownReason.ConnectionRefused;
                }
                if (reason != ShutdownReason.Ok)
                {
                    Plugin.Log.LogWarning("Steam room: the host was found, but there is no connection: " + reason);
                    return await Stop(runner, room, reason == ShutdownReason.GameIsFull ? reason : ShutdownReason.ConnectionRefused);
                }
                Plugin.Log.LogInfo("Steam room: joined without Photon, " + SteamLink.Route(room.byActor[1]));
                return RoomHooks.Result(ShutdownReason.Ok);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Steam room was not joined: " + e);
                return await Stop(runner, room, ShutdownReason.ConnectionRefused);
            }
        }

        private static async Task<StartGameResult> Stop(NetworkRunner runner, SteamRoom room, ShutdownReason reason)
        {
            try
            {
                room?.Close();
                if (runner != null) await runner.Shutdown(true, reason);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Steam room, shutdown: " + e);
            }
            return RoomHooks.Result(reason);
        }

        private static SteamRoom Open(NetworkRunner runner, bool isHost, ulong me, string secret)
        {
            Current?.Close();
            if (onRequest == null) onRequest = Callback<SteamNetworkingMessagesSessionRequest_t>.Create(OnSessionRequest);
            Current = new SteamRoom(runner, isHost, me, secret);
            return Current;
        }

        private void Close()
        {
            if (closed) return;
            closed = true;
            ReleaseIncoming();
            foreach (SteamLink.Peer p in bySteam.Values)
            {
                SendControl(p, MsgBye, null);
                SteamLink.CloseLater(p, 2);
            }
            bySteam.Clear();
            byActor.Clear();
            nonces.Clear();
            leaving.Clear();
            if (Current == this) Current = null;
            welcome.TrySetResult(ShutdownReason.GameNotFound);
        }

        // ---- INetSocket ----

        public bool SupportsMultiThreading => false;

        public void Initialize(NetConfig config)
        {
        }

        public NetSocket Create(NetConfig config)
        {
            NetSocket s = default;
            s.Handle = Math.Max(1, Environment.TickCount & int.MaxValue);
            return s;
        }

        public NetAddress Bind(NetSocket socket, NetConfig config) => NetAddress.FromActorId(myActor);

        public bool CanFragment(NetAddress address) => true;

        public bool Poll(NetSocket socket, long timeout) => incomingNext < incomingCount || FetchIncoming();

        public void Destroy(NetSocket socket) => Close();

        public unsafe int Receive(NetSocket socket, NetAddress* address, byte* buffer, int bufferLength)
        {
            while (!closed && (incomingNext < incomingCount || FetchIncoming()))
            {
                IntPtr m = incoming[incomingNext++];
                try
                {
                    if (!Read(m, out byte* data, out int size, out ulong from) || !bySteam.TryGetValue(from, out SteamLink.Peer p)
                        || size <= 0 || size > bufferLength) continue;
                    Buffer.MemoryCopy(data, buffer, bufferLength, size);
                    p.LastHeard = SteamLink.Now;
                    *address = NetAddress.FromActorId(p.Actor);
                    received++;
                    return size;
                }
                finally
                {
                    SteamNetworkingMessage_t.Release(m);
                }
            }
            return -1;
        }

        public unsafe int Send(NetSocket socket, NetAddress* address, byte* buffer, int bufferLength, bool reliable = false)
        {
            if (closed || !address->IsRelayAddr || !byActor.TryGetValue(address->ActorId, out SteamLink.Peer p)) return -1;
            EResult r = SteamNetworkingMessages.SendMessageToUser(ref p.Id, (IntPtr)buffer, (uint)bufferLength, reliable ? SendReliable : SendUnreliable, DataChannel);
            if (r != EResult.k_EResultOK)
            {
                sendFailed++;
                return -1;
            }
            sent++;
            return bufferLength;
        }

        private bool FetchIncoming()
        {
            incomingNext = 0;
            incomingCount = closed ? 0 : Math.Max(0, SteamNetworkingMessages.ReceiveMessagesOnChannel(DataChannel, incoming, incoming.Length));
            return incomingCount > 0;
        }

        private void ReleaseIncoming()
        {
            while (incomingNext < incomingCount) SteamNetworkingMessage_t.Release(incoming[incomingNext++]);
            incomingNext = incomingCount = 0;
        }

        // Layout is checked by SteamLink.Prepare
        private static unsafe bool Read(IntPtr message, out byte* data, out int size, out ulong from)
        {
            byte* m = (byte*)message;
            data = *(byte**)m;
            size = *(int*)(m + 8);
            from = *(ulong*)(m + 24);
            return *(int*)(m + 16) == (int)ESteamNetworkingIdentityType.k_ESteamNetworkingIdentityType_SteamID;
        }

        // ---- Players ----

        private static void OnSessionRequest(SteamNetworkingMessagesSessionRequest_t r)
        {
            try
            {
                SteamRoom room = Current;
                if (room == null) return;
                SteamNetworkingIdentity id = r.m_identityRemote;
                // The host has to hear everybody to check the code, a client hears only the host
                if (room.isHost || room.bySteam.ContainsKey(id.GetSteamID64())) SteamNetworkingMessages.AcceptSessionWithUser(ref id);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Steam room, session request: " + e);
            }
        }

        private SteamLink.Peer AddPeer(int actor, ulong steam)
        {
            var p = new SteamLink.Peer { Actor = actor, Steam = steam, Created = SteamLink.Now };
            p.Id.SetSteamID64(steam);
            byActor[actor] = p;
            bySteam[steam] = p;
            SteamLink.KeepOpen(steam);
            return p;
        }

        private void RemovePeer(ulong steam)
        {
            if (!bySteam.TryGetValue(steam, out SteamLink.Peer p)) return;
            bySteam.Remove(steam);
            byActor.Remove(p.Actor);
            nonces.Remove(steam);
            leaving.Remove(steam);
        }

        private static unsafe void SendControl(SteamLink.Peer p, byte type, Action<BinaryWriter> body)
        {
            try
            {
                var stream = new MemoryStream();
                var w = new BinaryWriter(stream);
                w.Write(type);
                w.Write(Version);
                body?.Invoke(w);
                w.Flush();
                byte[] bytes = stream.ToArray();
                fixed (byte* b = bytes)
                {
                    SteamNetworkingMessages.SendMessageToUser(ref p.Id, (IntPtr)b, (uint)bytes.Length, SendReliable, ControlChannel);
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Steam room, send: " + e);
            }
        }

        private void SendRoom(SteamLink.Peer p)
        {
            nonces.TryGetValue(p.Steam, out uint n);
            SendControl(p, MsgRoom, w =>
            {
                w.Write(n);
                w.Write((byte)p.Actor);
                w.Write(Info.Name ?? "");
                w.Write(Info.IsOpen);
                w.Write(Info.IsVisible);
                w.Write((byte)Info.PlayerCount);
                w.Write((byte)Info.MaxPlayers);
                var list = Info.Properties;
                w.Write((byte)(list == null ? 0 : list.Count));
                if (list == null) return;
                foreach (var kv in list)
                {
                    w.Write(kv.Key);
                    w.Write(kv.Value.IsInt);
                    if (kv.Value.IsInt) w.Write((int)kv.Value);
                    else w.Write((string)kv.Value ?? "");
                }
            });
        }

        internal static void Update()
        {
            SteamRoom room = Current;
            if (room == null) return;
            try
            {
                room.Tick();
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Steam room: " + e);
            }
        }

        private void Tick()
        {
            double now = SteamLink.Now;
            // The game may throw the runner away without a word
            if (Runner == null)
            {
                Close();
                return;
            }
            int n = SteamNetworkingMessages.ReceiveMessagesOnChannel(ControlChannel, control, control.Length);
            for (int i = 0; i < n; i++)
            {
                byte[] bytes = null;
                ulong from = 0;
                try
                {
                    unsafe
                    {
                        if (Read(control[i], out byte* data, out int size, out from) && size >= 2 && size <= 4096)
                        {
                            bytes = new byte[size];
                            Marshal.Copy((IntPtr)data, bytes, 0, size);
                        }
                    }
                }
                finally
                {
                    SteamNetworkingMessage_t.Release(control[i]);
                }
                if (bytes == null || closed) continue;
                try
                {
                    var r = new BinaryReader(new MemoryStream(bytes));
                    byte type = r.ReadByte();
                    byte version = r.ReadByte();
                    if (isHost) OnClientMessage(from, type, version, r);
                    else if (bySteam.ContainsKey(from)) OnHostMessage(type, version, r);
                }
                catch (EndOfStreamException)
                {
                    Plugin.Log.LogWarning("Steam room: a broken message");
                }
            }
            if (closed) return;
            if (isHost) TickHost(now);
            else TickClient(now);
        }

        // ---- Host ----

        private void OnClientMessage(ulong from, byte type, byte version, BinaryReader r)
        {
            if (type == MsgBye)
            {
                // The last game packets of the one who leaves may come a little later
                if (bySteam.ContainsKey(from)) leaving[from] = SteamLink.Now + 2;
                return;
            }
            if (type != MsgJoin) return;
            uint n = r.ReadUInt32();
            string theirSecret = r.ReadString();
            string theirGame = version == Version ? r.ReadString() : "?";
            if (bySteam.TryGetValue(from, out SteamLink.Peer known) && nonces.TryGetValue(from, out uint old) && old == n)
            {
                SendRoom(known);
                return;
            }
            ShutdownReason refuse = ShutdownReason.Ok;
            string why = null;
            if (theirSecret != secret) { refuse = ShutdownReason.GameNotFound; why = "wrong code"; }
            else if (version != Version) { refuse = ShutdownReason.ConnectionRefused; why = "another version of the mod"; }
            else if (theirGame != Application.version) { refuse = ShutdownReason.ConnectionRefused; why = "another version of the game, " + theirGame; }
            else if (!Info.IsOpen) { refuse = ShutdownReason.ConnectionRefused; why = "the room is closed"; }
            else if (known == null && Runner.IsRunning && Runner.ActivePlayers.Count() >= Info.MaxPlayers) { refuse = ShutdownReason.GameIsFull; why = "no free places"; }
            if (refuse != ShutdownReason.Ok)
            {
                Plugin.Log.LogInfo("Steam room: a player was not let in, " + why);
                var stranger = known ?? new SteamLink.Peer { Steam = from };
                stranger.Id.SetSteamID64(from);
                SendControl(stranger, MsgRefuse, w => { w.Write(n); w.Write((byte)refuse); });
                if (known == null) SteamLink.CloseLater(stranger, 2);
                return;
            }
            // Came back: a new number, Fusion may still hold the old connection
            RemovePeer(from);
            SteamLink.Peer p = AddPeer(nextActor++, from);
            nonces[from] = n;
            Plugin.Log.LogInfo("Steam room: player " + p.Actor + " is coming in");
            SendRoom(p);
        }

        private void TickHost(double now)
        {
            if (Runner.IsRunning)
            {
                int count = Runner.ActivePlayers.Count();
                if (count != Info.PlayerCount)
                {
                    RoomHooks.SetPlayerCount(Info, count);
                    dirty = true;
                }
            }
            ulong gone = 0;
            foreach (var kv in leaving)
            {
                if (now >= kv.Value) gone = kv.Key;
            }
            // Photon remembers nobody who was away that long, Fusion gives up after 10 seconds
            foreach (SteamLink.Peer p in bySteam.Values)
            {
                if (now - Math.Max(p.LastHeard, p.Created) > 60) gone = p.Steam;
            }
            if (gone != 0 && bySteam.TryGetValue(gone, out SteamLink.Peer left))
            {
                Plugin.Log.LogInfo("Steam room: player " + left.Actor + " has left");
                SteamLink.CloseLater(left, 0);
                RemovePeer(gone);
            }
            if (!dirty) return;
            dirty = false;
            foreach (SteamLink.Peer p in bySteam.Values) SendRoom(p);
        }

        // ---- Client ----

        private void OnHostMessage(byte type, byte version, BinaryReader r)
        {
            if (type == MsgBye)
            {
                hostGoneAt = SteamLink.Now + 1;
                welcome.TrySetResult(ShutdownReason.GameNotFound);
                return;
            }
            if (type != MsgRoom && type != MsgRefuse) return;
            if (r.ReadUInt32() != nonce) return;
            if (type == MsgRefuse)
            {
                var reason = (ShutdownReason)r.ReadByte();
                Plugin.Log.LogInfo("Steam room: the host refused, " + reason);
                welcome.TrySetResult(reason == ShutdownReason.GameNotFound || reason == ShutdownReason.GameIsFull ? reason : ShutdownReason.ConnectionRefused);
                return;
            }
            if (version != Version) return;
            myActor = r.ReadByte();
            string name = r.ReadString();
            bool open = r.ReadBoolean();
            bool visible = r.ReadBoolean();
            int players = r.ReadByte();
            int slots = r.ReadByte();
            var properties = new Dictionary<string, SessionProperty>();
            for (int i = r.ReadByte(); i > 0; i--)
            {
                string key = r.ReadString();
                properties[key] = r.ReadBoolean() ? (SessionProperty)r.ReadInt32() : (SessionProperty)r.ReadString();
            }
            RoomHooks.Fill(Info, name, RoomHooks.SteamRegion, open, visible, players, slots, properties);
            welcome.TrySetResult(ShutdownReason.Ok);
        }

        private void TickClient(double now)
        {
            if (!welcome.Task.IsCompleted)
            {
                if (now > joinUntil)
                {
                    Plugin.Log.LogInfo("Steam room: no answer from the host, " + SteamLink.Route(byActor[1]));
                    welcome.TrySetResult(ShutdownReason.GameNotFound);
                }
                else if (now >= nextJoin)
                {
                    nextJoin = now + 1;
                    SendControl(byActor[1], MsgJoin, w => { w.Write(nonce); w.Write(secret); w.Write(Application.version); });
                }
                return;
            }
            // Normally Fusion has heard the goodbye by itself
            if (hostGoneAt > 0 && now > hostGoneAt)
            {
                hostGoneAt = 0;
                if (Runner.IsRunning && !Runner.IsShutdown) Runner.Shutdown(true, ShutdownReason.DisconnectedByPluginLogic);
                else Close();
            }
        }

        // ---- Changes of the room, they went to Photon before ----

        private static bool Mine(SessionInfo info, out SteamRoom room)
        {
            room = Current;
            return room != null && room.Info == info;
        }

        internal static bool SetOpen(SessionInfo info, bool value)
        {
            if (!Mine(info, out SteamRoom room)) return false;
            if (room.isHost && info.IsOpen != value)
            {
                RoomHooks.IsOpen(info) = value;
                room.dirty = true;
            }
            return true;
        }

        internal static bool SetVisible(SessionInfo info, bool value)
        {
            if (!Mine(info, out SteamRoom room)) return false;
            if (room.isHost && info.IsVisible != value)
            {
                RoomHooks.IsVisible(info) = value;
                room.dirty = true;
            }
            return true;
        }

        internal static bool SetProperties(SessionInfo info, Dictionary<string, SessionProperty> changes, ref bool result)
        {
            if (!Mine(info, out SteamRoom room)) return false;
            result = room.isHost && changes != null;
            if (result)
            {
                var all = new Dictionary<string, SessionProperty>();
                if (info.Properties != null)
                {
                    foreach (var kv in info.Properties) all[kv.Key] = kv.Value;
                }
                foreach (var kv in changes) all[kv.Key] = kv.Value;
                RoomHooks.SetProperties(info, all);
                room.dirty = true;
            }
            return true;
        }

        // ---- What to show ----

        internal static bool Is(NetworkRunner runner) => Current != null && Current.Runner == runner;

        internal static bool DirectToHost => Current != null && !Current.isHost && Current.byActor.TryGetValue(1, out SteamLink.Peer p) && SteamLink.Way(p) == "P2P";

        internal static string Way(NetworkRunner runner, PlayerRef player)
        {
            SteamRoom room = Current;
            if (room == null) return "?";
            SteamLink.Peer p = null;
            if (room.isHost) room.bySteam.TryGetValue(RoomHooks.UniqueId(runner, player), out p);
            else room.byActor.TryGetValue(1, out p);
            return p == null ? "?" : SteamLink.Way(p);
        }

        internal static string TakeLog()
        {
            SteamRoom room = Current;
            if (room == null) return null;
            string text = "Steam room: sent " + room.sent + ", received " + room.received + ", failed " + room.sendFailed;
            foreach (SteamLink.Peer p in room.bySteam.Values) text += "; player " + p.Actor + " " + SteamLink.Route(p);
            room.sent = room.received = room.sendFailed = 0;
            return text;
        }
    }

    // Closed parts of Fusion the Steam room needs
    internal static class RoomHooks
    {
        internal const string SteamRegion = "steam";

        private static readonly Type argsType = AccessTools.TypeByName("Fusion.NetworkRunnerInitializeArgs") ?? throw new TypeLoadException("NetworkRunnerInitializeArgs");
        private static readonly MethodInfo initialize = Method(typeof(NetworkRunner), "Initialize", argsType);
        private static readonly MethodInfo connect = Method(typeof(NetworkRunner), "Connect", typeof(NetAddress), typeof(byte[]), typeof(byte[]));
        private static readonly MethodInfo initLog = Method(typeof(NetworkRunner), "InitFusionLogSystem");
        private static readonly MethodInfo copyConfig = Method(typeof(NetworkProjectConfig), "Copy");
        private static readonly MethodInfo uniqueId = Method(typeof(Simulation), "GetPlayerUniqueId", typeof(PlayerRef));
        private static readonly MethodInfo setMode = Setter(typeof(NetworkRunner), "GameMode");
        private static readonly MethodInfo setSession = Setter(typeof(NetworkRunner), "SessionInfo");
        private static readonly MethodInfo setName = Setter(typeof(SessionInfo), "Name");
        private static readonly MethodInfo setRegion = Setter(typeof(SessionInfo), "Region");
        private static readonly MethodInfo setProperties = Setter(typeof(SessionInfo), "Properties");
        private static readonly MethodInfo setPlayers = Setter(typeof(SessionInfo), "PlayerCount");
        private static readonly MethodInfo setSlots = Setter(typeof(SessionInfo), "MaxPlayers");
        private static readonly FieldInfo shutdownFlags = Field(typeof(NetworkRunner), "_simulationShutdown");
        private static readonly FieldInfo operation = Field(typeof(NetworkRunner), "_cloudOperation");
        private static readonly FieldInfo cloud = Field(typeof(NetworkRunner), "_cloudServices");
        private static readonly ConstructorInfo newSession = AccessTools.Constructor(typeof(SessionInfo), new[] { typeof(NetworkRunner) }) ?? throw new MissingMethodException("SessionInfo");
        private static readonly ConstructorInfo newResult = AccessTools.Constructor(typeof(StartGameResult), new[] { typeof(ShutdownReason), typeof(string) }) ?? throw new MissingMethodException("StartGameResult");
        internal static readonly AccessTools.FieldRef<SessionInfo, bool> IsOpen = AccessTools.FieldRefAccess<SessionInfo, bool>("_isOpen");
        internal static readonly AccessTools.FieldRef<SessionInfo, bool> IsVisible = AccessTools.FieldRefAccess<SessionInfo, bool>("_isVisible");
        private static readonly AccessTools.FieldRef<SessionInfo, bool> isValid = AccessTools.FieldRefAccess<SessionInfo, bool>("_isValid");
        private static readonly string[] argNames =
        {
            "SimulationMode", "Scene", "Address", "Config", "PlayerCount", "Initialized", "ObjectPool", "SceneManager", "CustomCallbackInterfaces", "ConnectionToken"
        };
        private static readonly FieldInfo[] argFields = argNames.Select(n => Field(argsType, n)).ToArray();

        // The invitation hands the region over too, and a friend without the mod would look for a Photon region that does not exist
        internal static bool InviteRegionFixed;

        // Set when the host button was pressed: quick play that found nobody must stay in Photon, or nobody finds it
        internal static bool ByButton;

        private static MethodInfo Method(Type t, string name, params Type[] args) => AccessTools.DeclaredMethod(t, name, args) ?? throw new MissingMethodException(t.Name, name);

        private static MethodInfo Setter(Type t, string name) => AccessTools.PropertySetter(t, name) ?? throw new MissingMethodException(t.Name, "set_" + name);

        private static FieldInfo Field(Type t, string name) => AccessTools.DeclaredField(t, name) ?? throw new MissingFieldException(t.Name, name);

        private static readonly FieldInfo hostJoined = AccessTools.Field(AccessTools.Inner(typeof(Simulation), "Server"), "_joinedHostPlayer");

        internal static bool HostJoined(NetworkRunner runner)
        {
            object simulation = runner.Simulation;
            return hostJoined == null || simulation != null && hostJoined.DeclaringType.IsInstanceOfType(simulation) && (bool)hostJoined.GetValue(simulation);
        }

        internal static bool IsFresh(NetworkRunner runner) => cloud.GetValue(runner) == null && runner.IsShutdown;

        // The beginning of NetworkRunner.StartGame
        internal static NetworkProjectConfig Begin(NetworkRunner runner, StartGameArgs args)
        {
            initLog.Invoke(runner, null);
            setMode.Invoke(runner, new object[] { args.GameMode });
            shutdownFlags.SetValue(runner, Enum.ToObject(shutdownFlags.FieldType, 0));
            setSession.Invoke(runner, new[] { newSession.Invoke(new object[] { runner }) });
            var config = (NetworkProjectConfig)copyConfig.Invoke(args.Config ?? NetworkProjectConfig.Global, null);
            config.Simulation.Topology = SimulationConfig.Topologies.ClientServer;
            return config;
        }

        internal static async Task Initialize(NetworkRunner runner, StartGameArgs args, NetworkProjectConfig config, SimulationModes mode, int? players)
        {
            object a = Activator.CreateInstance(argsType);
            object[] values =
            {
                mode, args.Scene, args.Address ?? NetAddress.Any(0), config, players, args.Initialized, args.ObjectPool, args.SceneManager,
                args.CustomCallbackInterfaces, args.ConnectionToken
            };
            for (int i = 0; i < values.Length; i++) argFields[i].SetValue(a, values[i]);
            Task<bool> t;
            try
            {
                t = (Task<bool>)initialize.Invoke(runner, new[] { a });
            }
            catch (TargetInvocationException e)
            {
                throw new InvalidOperationException("Fusion did not start", e.InnerException);
            }
            if (!await t) throw new InvalidOperationException("Fusion did not start");
        }

        internal static void Connect(NetworkRunner runner, NetAddress address, byte[] token, byte[] id) => connect.Invoke(runner, new object[] { address, token, id });

        internal static void SetOperation(NetworkRunner runner, TaskCompletionSource<(ShutdownReason, string)> value)
        {
            if ((object)runner != null) operation.SetValue(runner, value);
        }

        internal static StartGameResult Result(ShutdownReason reason) => (StartGameResult)newResult.Invoke(new object[] { reason, null });

        // UniqueId of a connection is whatever the client has sent, ours sends its SteamID. Only for the labels on the screen.
        internal static ulong UniqueId(NetworkRunner runner, PlayerRef player) => unchecked((ulong)(long)uniqueId.Invoke(runner.Simulation, new object[] { player }));

        internal static string RealRegion = "eu";

        internal static string RegionFor(StartGameArgs args)
        {
            string fixedRegion = args.CustomPhotonAppSettings?.FixedRegion;
            RealRegion = string.IsNullOrEmpty(fixedRegion) ? "eu" : fixedRegion;
            return InviteRegionFixed ? SteamRegion : RealRegion;
        }

        internal static void Fill(SessionInfo info, string name, string region, bool open, bool visible, int players, int slots, Dictionary<string, SessionProperty> properties)
        {
            setName.Invoke(info, new object[] { name });
            setRegion.Invoke(info, new object[] { region });
            IsOpen(info) = open;
            IsVisible(info) = visible;
            SetPlayerCount(info, players);
            setSlots.Invoke(info, new object[] { slots });
            SetProperties(info, properties);
            isValid(info) = true;
        }

        internal static void SetPlayerCount(SessionInfo info, int players) => setPlayers.Invoke(info, new object[] { players });

        internal static void SetProperties(SessionInfo info, Dictionary<string, SessionProperty> all)
        {
            setProperties.Invoke(info, new object[] { new ReadOnlyDictionary<string, SessionProperty>(all) });
        }
    }

    // The host reported as a player twice gets two room objects, and then every button in the lobby works twice
    [HarmonyPatch(typeof(GlobalGameSessionManager), nameof(GlobalGameSessionManager.OnPlayerJoined))]
    internal static class HostTwicePatch
    {
        private static bool Prefix(GlobalGameSessionManager __instance, NetworkRunner runner, PlayerRef player)
        {
            if (!runner.IsServer || player != runner.LocalPlayer) return true;
            foreach (NetworkObject o in __instance.RoomClients)
            {
                if (o == null || !o.IsValid || o.InputAuthority != player) continue;
                Plugin.Log.LogInfo("The host is in the room already, the second report is skipped");
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(GameStarter), nameof(GameStarter.StartHostGame))]
    internal static class RoomButtonPatch
    {
        private static void Prefix(string code) => RoomHooks.ByButton = code == null;
    }

    [HarmonyPatch(typeof(NetworkRunner), "StartGame")]
    internal static class RoomStartPatch
    {
        private static bool Prefix(NetworkRunner __instance, StartGameArgs args, ref Task<StartGameResult> __result)
        {
            if (Plugin.RoomBroken || args.HostMigrationToken != null) return true;
            try
            {
                if (args.GameMode == GameMode.Client)
                {
                    // An invitation to a Steam room works with any choice in the settings
                    if (!SteamRoom.ReadCode(args.SessionName, out ulong host, out string secret) || !RoomHooks.IsFresh(__instance)) return true;
                    __result = SteamRoom.Join(__instance, args, host, secret);
                    return false;
                }
                if (args.GameMode != GameMode.Host || Plugin.SteamMode.Value != Connection.SteamOnly || !RoomHooks.ByButton) return true;
                Task<StartGameResult> started = RoomHooks.IsFresh(__instance) ? SteamRoom.Host(__instance, args) : null;
                if (started == null)
                {
                    Plugin.Log.LogWarning("Steam room: Steam is not ready, the room is made in Photon");
                    return true;
                }
                __result = started;
                return false;
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Steam room, the game goes through Photon: " + e);
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(NetworkRunner), "CreateCloudSocket")]
    internal static class RoomSocketPatch
    {
        private static bool Prefix(NetworkRunner __instance, ref INetSocket __result)
        {
            if (!SteamRoom.Is(__instance)) return true;
            __result = SteamRoom.Current;
            return false;
        }
    }

    [HarmonyPatch(typeof(SessionInfo), nameof(SessionInfo.IsOpen), MethodType.Setter)]
    internal static class RoomOpenPatch
    {
        private static bool Prefix(SessionInfo __instance, bool value) => !SteamRoom.SetOpen(__instance, value);
    }

    [HarmonyPatch(typeof(SessionInfo), nameof(SessionInfo.IsVisible), MethodType.Setter)]
    internal static class RoomVisiblePatch
    {
        private static bool Prefix(SessionInfo __instance, bool value) => !SteamRoom.SetVisible(__instance, value);
    }

    [HarmonyPatch(typeof(SessionInfo), nameof(SessionInfo.UpdateCustomProperties))]
    internal static class RoomPropertiesPatch
    {
        private static bool Prefix(SessionInfo __instance, Dictionary<string, SessionProperty> customProperties, ref bool __result)
        {
            return !SteamRoom.SetProperties(__instance, customProperties, ref __result);
        }
    }

    // Not a part of the group: without it the room only shows a Photon region
    [HarmonyPatch]
    internal static class InviteRegionPatch
    {
        private static MethodBase TargetMethod() => AccessTools.DeclaredMethod(
            Type.GetType("Game.Scripts.OctofoxGames.Core.Runtime.Platforms.Steam.SteamFriendInviteController, OctofoxGames.Core.Steam.Runtime"), "SetFriendInviteData");

        private static void Prefix(ref string __1)
        {
            if (__1 == RoomHooks.SteamRegion) __1 = RoomHooks.RealRegion;
        }
    }
}
