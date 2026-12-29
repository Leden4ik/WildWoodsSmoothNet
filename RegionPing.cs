using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using ExitGames.Client.Photon;
using Fusion.Photon.Realtime;
using HarmonyLib;
using OctofoxGames.WildWoods.Utils.Network.FusionHelper;
using UnityEngine;

namespace WildWoodsSmoothNet
{
    // The ping to every region of Photon for the line above the room list. Photon's name server gives the addresses,
    // the ping itself is Photon's own: 13 bytes that come back as they were. Nothing is joined for that.
    internal static class RegionPing
    {
        private const float KeepSeconds = 180f;
        private const float RetrySeconds = 30f;
        private const float AskSeconds = 10f;
        private const int Tries = 4;
        private const int WaitMs = 800;

        private static readonly object gate = new object();
        private static readonly Dictionary<string, int> pings = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        private static object client;
        private static MethodInfo service, disconnect;
        private static FieldInfo handler;
        private static float askUntil, next;
        private static volatile bool measuring;
        private static volatile int version;
        private static volatile string report;
        private static bool broken;

        // Goes up when there is something new to show
        internal static int Version => version;

        // Behind the name of a region; empty while it is not known
        internal static string Text(string region)
        {
            lock (gate)
            {
                if (!pings.TryGetValue(region, out int ms)) return "";
                return ms < 0 ? ", " + Lang.T("roomDead") : ", " + Lang.F("ping", ms);
            }
        }

        // Every frame while the list is on the screen
        internal static void Update()
        {
            if (broken) return;
            try
            {
                string line = report;
                if (line != null)
                {
                    report = null;
                    Plugin.Log.LogInfo(line);
                }
                if (client != null) Ask();
                else if (!measuring && Time.unscaledTime >= next) Begin();
            }
            catch (Exception e)
            {
                broken = true;
                Plugin.Log.LogWarning("No pings of the regions: " + e.GetBaseException().Message);
                try { Close(); }
                catch { client = null; }
            }
        }

        // The list is closed: no reason to keep the connection
        internal static void Stop()
        {
            if (client == null) return;
            try { Close(); }
            catch { client = null; }
            next = 0f;
        }

        private static void Begin()
        {
            AppSettings settings = new AppSettingsBuilder().BuildAppSettingsByRegion();
            Type type = AccessTools.TypeByName("Fusion.Photon.Realtime.LoadBalancingClient") ?? throw new MissingMemberException("LoadBalancingClient");
            service = AccessTools.Method(type, "Service", Type.EmptyTypes) ?? throw new MissingMethodException("Service");
            disconnect = AccessTools.Method(type, "Disconnect", Type.EmptyTypes) ?? throw new MissingMethodException("Disconnect");
            handler = AccessTools.Field(type, "RegionHandler") ?? throw new MissingFieldException("RegionHandler");
            object made = Activator.CreateInstance(type, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new object[] { ConnectionProtocol.Udp }, null);
            AccessTools.Property(type, "AppId").SetValue(made, settings.AppIdFusion);
            AccessTools.Property(type, "AppVersion").SetValue(made, settings.AppVersion);
            // The same ports the game uses
            FieldInfo ports = AccessTools.Field(type, "ServerPortOverrides");
            FieldInfo alternative = AccessTools.Field(ports.FieldType, "AlternativeUdpPorts");
            if (alternative != null) ports.SetValue(made, alternative.GetValue(null));
            next = Time.unscaledTime + RetrySeconds;
            if (!(bool)AccessTools.Method(type, "ConnectToNameServer").Invoke(made, null)) return;
            client = made;
            askUntil = Time.unscaledTime + AskSeconds;
        }

        private static void Ask()
        {
            service.Invoke(client, null);
            object regions = handler.GetValue(client);
            var found = regions == null ? null : AccessTools.Property(regions.GetType(), "EnabledRegions").GetValue(regions) as System.Collections.IEnumerable;
            if (found == null)
            {
                if (Time.unscaledTime > askUntil) Close();
                return;
            }
            var servers = new List<KeyValuePair<string, string>>();
            foreach (object r in found)
            {
                string code = (string)AccessTools.Property(r.GetType(), "Code").GetValue(r);
                string host = (string)AccessTools.Property(r.GetType(), "HostAndPort").GetValue(r);
                int port = host.LastIndexOf(':');
                servers.Add(new KeyValuePair<string, string>(code, port > 0 ? host.Substring(0, port) : host));
            }
            Close();
            if (servers.Count == 0) return;
            next = Time.unscaledTime + KeepSeconds;
            measuring = true;
            Task.Run(() => MeasureAll(servers));
        }

        private static void Close()
        {
            object old = client;
            client = null;
            disconnect.Invoke(old, null);
            // Sends the goodbye
            service.Invoke(old, null);
        }

        private static async Task MeasureAll(List<KeyValuePair<string, string>> servers)
        {
            try
            {
                int[] all = await Task.WhenAll(servers.Select(s => Task.Factory.StartNew(() => Measure(s.Value), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
                lock (gate)
                {
                    pings.Clear();
                    for (int i = 0; i < all.Length; i++) pings[servers[i].Key] = all[i];
                }
                report = "Region pings: " + string.Join(", ", servers.Select((s, i) => s.Key + " " + (all[i] < 0 ? "no answer" : all[i] + " ms")));
                version++;
            }
            catch (Exception e)
            {
                report = "Region pings: " + e.GetBaseException().Message;
            }
            finally
            {
                measuring = false;
            }
        }

        // The usual ping, a single slow answer does not count. -1: no answer
        private static int Measure(string host)
        {
            try
            {
                IPAddress ip = IPAddress.TryParse(host, out IPAddress parsed) ? parsed : Dns.GetHostAddresses(host).First(a => a.AddressFamily == AddressFamily.InterNetwork);
                foreach (int port in new[] { 27001, 5055 })
                {
                    var times = new List<int>();
                    for (int i = 0; i < Tries; i++)
                    {
                        int ms = Once(ip, port, (byte)(i + 1));
                        if (ms >= 0) times.Add(ms);
                        else if (i == 1 && times.Count == 0) break;
                    }
                    if (times.Count == 0) continue;
                    times.Sort();
                    return times[(times.Count - 1) / 2];
                }
            }
            catch
            {
            }
            return -1;
        }

        private static int Once(IPAddress ip, int port, byte id)
        {
            using (var socket = new Socket(ip.AddressFamily, SocketType.Dgram, ProtocolType.Udp))
            {
                byte[] data = new byte[13];
                for (int i = 0; i < 12; i++) data[i] = 125;
                data[12] = id;
                socket.ReceiveTimeout = WaitMs;
                try
                {
                    socket.Connect(ip, port);
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    socket.Send(data);
                    byte[] answer = new byte[64];
                    int n = socket.Receive(answer);
                    return n == 13 && answer[12] == id ? (int)watch.ElapsedMilliseconds : -1;
                }
                catch (SocketException)
                {
                    return -1;
                }
            }
        }
    }
}
