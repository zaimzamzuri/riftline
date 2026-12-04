// Riftline: finds a faster path to your game server, sends only the game's
// traffic through it, and says plainly when no path can help.
//
// How it works:
//  - Windows' own network event log (ETW) shows which server the game talks to.
//  - Game servers' address ranges are routed into a Wintun adapter (the
//    WireGuard project's tunnel driver). Nothing else on the PC goes there.
//  - Each new game connection is carried either through a relay (a small
//    program on a server near the game servers) or out the normal way.
//  - Every few seconds the normal path and each relay path are timed to the
//    server, and new matches take whichever is fastest.
//
// Build with build.bat: it fetches wintun.dll (www.wintun.net, pinned) and builds it
// into Riftline.exe, which writes it to Program Files when it first needs it.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("Riftline")]
[assembly: AssemblyProduct("Riftline")]
[assembly: AssemblyDescription("Finds a faster path to your game server")]
[assembly: AssemblyCopyright("GNU AGPL-3.0")]
[assembly: AssemblyVersion("1.2.1.0")]
[assembly: AssemblyFileVersion("1.2.1.0")]

namespace Riftline
{
    static class Program
    {
        public const string Version = "1.2.1";
        public const string Website = "https://github.com/zaimzamzuri/riftline";

        public static string Dir
        {
            get
            {
                string loc = Assembly.GetExecutingAssembly().Location;
                return string.IsNullOrEmpty(loc) ? AppDomain.CurrentDomain.BaseDirectory : Path.GetDirectoryName(loc);
            }
        }

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length >= 2 && args[0] == "--make-icon") { Icons.SaveIco(args[1]); return 0; }
            if (args.Length >= 2 && args[0] == "--selftest") return SelfTest.Run(args[1], args.Skip(2).ToArray());

            bool fresh;
            using (var one = new Mutex(true, "Riftline-one-window", out fresh))
            {
                if (!fresh)
                {
                    MessageBox.Show("Riftline is already open.", "Riftline", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 0;
                }
                Native.UseSystemDpi();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
            return 0;
        }

        public static bool IsAdmin()
        {
            try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
            catch (Exception) { return false; }
        }
    }

    // ------------------------------------------------------------------ log

    static class Log
    {
        static readonly object gate = new object();

        public static void Write(string text)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "  " + text;
            lock (gate)
            {
                try
                {
                    Directory.CreateDirectory(Settings.Dir);
                    string path = Path.Combine(Settings.Dir, "log.txt");
                    var info = new FileInfo(path);
                    if (info.Exists && info.Length > 1000000) File.Delete(path);
                    File.AppendAllText(path, line + Environment.NewLine);
                }
                catch (Exception) { }
            }
        }
    }

    // ------------------------------------------------------------------ IPv4 helpers

    static class IP4
    {
        public static uint FromBytes(byte[] b, int at)
        {
            return ((uint)b[at] << 24) | ((uint)b[at + 1] << 16) | ((uint)b[at + 2] << 8) | b[at + 3];
        }

        public static uint FromAddress(IPAddress a)
        {
            return FromBytes(a.GetAddressBytes(), 0);
        }

        public static void Put(byte[] b, int at, uint v)
        {
            b[at] = (byte)(v >> 24); b[at + 1] = (byte)(v >> 16); b[at + 2] = (byte)(v >> 8); b[at + 3] = (byte)v;
        }

        public static IPAddress ToAddress(uint v)
        {
            return new IPAddress(new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v });
        }

        public static string Text(uint v)
        {
            return (v >> 24) + "." + ((v >> 16) & 255) + "." + ((v >> 8) & 255) + "." + (v & 255);
        }

        public static bool TryParse(string s, out uint v)
        {
            v = 0;
            IPAddress a;
            if (s == null || !IPAddress.TryParse(s.Trim(), out a) || a.AddressFamily != AddressFamily.InterNetwork) return false;
            v = FromAddress(a);
            return true;
        }

        // A public unicast address: not private, shared (CGNAT), loopback, link-local,
        // documentation, benchmarking, multicast or reserved.
        public static bool IsPublic(uint v)
        {
            uint a = v >> 24, b = (v >> 16) & 255, c = (v >> 8) & 255;
            if (a == 0 || a == 10 || a == 127 || a >= 224) return false;
            if (a == 100 && b >= 64 && b < 128) return false;
            if (a == 169 && b == 254) return false;
            if (a == 172 && b >= 16 && b < 32) return false;
            if (a == 192 && b == 168) return false;
            if (a == 192 && b == 0 && (c == 0 || c == 2)) return false;
            if (a == 198 && (b == 18 || b == 19)) return false;
            if (a == 198 && b == 51 && c == 100) return false;
            if (a == 203 && b == 0 && c == 113) return false;
            return true;
        }

        // The Internet checksum over b[at..at+len), starting from a partial sum.
        public static ushort Checksum(byte[] b, int at, int len, uint sum)
        {
            int i = at, end = at + len;
            for (; i + 1 < end; i += 2) sum += (uint)((b[i] << 8) | b[i + 1]);
            if (i < end) sum += (uint)(b[i] << 8);
            while ((sum >> 16) != 0) sum = (sum & 0xFFFF) + (sum >> 16);
            return (ushort)~sum;
        }
    }

    struct Prefix
    {
        public uint Net;
        public int Len;

        public Prefix(uint ip, int len)
        {
            Len = len;
            Net = ip & Mask(len);
        }

        public static uint Mask(int len) { return len <= 0 ? 0u : 0xFFFFFFFFu << (32 - len); }
        public bool Contains(uint ip) { return (ip & Mask(Len)) == Net; }
        public bool Covers(Prefix p) { return Len <= p.Len && Contains(p.Net); }
        public override string ToString() { return IP4.Text(Net) + "/" + Len; }

        public static bool TryParse(string s, out Prefix p)
        {
            p = new Prefix();
            if (s == null) return false;
            string[] parts = s.Trim().Split('/');
            uint ip;
            int len;
            if (parts.Length != 2 || !IP4.TryParse(parts[0], out ip) || !int.TryParse(parts[1], out len) || len < 8 || len > 32)
                return false;
            p = new Prefix(ip, len);
            return true;
        }

        // Drops prefixes that sit inside bigger ones.
        public static List<Prefix> Merge(IEnumerable<Prefix> all)
        {
            var result = new List<Prefix>();
            foreach (var p in all.Distinct().OrderBy(x => x.Len).ThenBy(x => x.Net))
                if (!result.Any(q => q.Covers(p))) result.Add(p);
            return result;
        }
    }

    // ------------------------------------------------------------------ relay protocol

    // Every packet starts with 16 bytes: "GR", protocol version 1, kind,
    // session (8 bytes) and sequence number (4 bytes), all big-endian.
    static class Wire
    {
        public const int HeaderLen = 16;
        public const byte Open = 1, Opened = 2, Refused = 3, Data = 4, Probe = 5, Ping = 6, PingResult = 7, Close = 8;
        public const int DefaultPort = 29870;

        public static void Header(byte[] b, byte kind, ulong session, uint seq)
        {
            b[0] = (byte)'G'; b[1] = (byte)'R'; b[2] = 1; b[3] = kind;
            for (int i = 0; i < 8; i++) b[4 + i] = (byte)(session >> (56 - 8 * i));
            b[12] = (byte)(seq >> 24); b[13] = (byte)(seq >> 16); b[14] = (byte)(seq >> 8); b[15] = (byte)seq;
        }

        public static bool Parse(byte[] b, int n, out byte kind, out ulong session, out uint seq)
        {
            kind = 0; session = 0; seq = 0;
            if (n < HeaderLen || b[0] != 'G' || b[1] != 'R' || b[2] != 1) return false;
            kind = b[3];
            for (int i = 0; i < 8; i++) session = (session << 8) | b[4 + i];
            seq = ((uint)b[12] << 24) | ((uint)b[13] << 16) | ((uint)b[14] << 8) | b[15];
            return true;
        }

        // Header, then flags (1), key length (1), key, address length (1), address, port (2).
        public static byte[] Target(byte kind, ulong session, byte flags, string key, uint ip, int port)
        {
            byte[] k = Encoding.ASCII.GetBytes(key ?? "");
            var b = new byte[HeaderLen + 2 + k.Length + 1 + 4 + 2];
            Header(b, kind, session, 0);
            int o = HeaderLen;
            b[o++] = flags;
            b[o++] = (byte)k.Length;
            Buffer.BlockCopy(k, 0, b, o, k.Length);
            o += k.Length;
            b[o++] = 4;
            IP4.Put(b, o, ip);
            o += 4;
            b[o++] = (byte)(port >> 8);
            b[o] = (byte)port;
            return b;
        }
    }

    // Keeps the first copy of each sequence number and drops later copies.
    class Dedup
    {
        const uint Window = 1024;
        readonly ulong[] seen = new ulong[Window / 64];
        uint top;
        bool any;

        public bool Accept(uint seq)
        {
            if (!any || seq > top)
            {
                if (!any || seq - top >= Window) Array.Clear(seen, 0, seen.Length);
                else for (uint s = top + 1; s < seq; s++) Mark(s, false);
                any = true;
                top = seq;
                Mark(seq, true);
                return true;
            }
            if (top - seq >= Window || Has(seq)) return false;
            Mark(seq, true);
            return true;
        }

        bool Has(uint s) { uint bit = s % Window; return (seen[bit / 64] & (1UL << (int)(bit % 64))) != 0; }

        void Mark(uint s, bool on)
        {
            uint bit = s % Window;
            if (on) seen[bit / 64] |= 1UL << (int)(bit % 64);
            else seen[bit / 64] &= ~(1UL << (int)(bit % 64));
        }
    }

    // ------------------------------------------------------------------ settings

    class Relay
    {
        public string Name = "My relay";
        public string Host = "";
        public int Port = Wire.DefaultPort;
        public string Key = "";
        public IPEndPoint End;
        public DateTime LastAnswer = DateTime.MinValue;
        public PathStats Self; // round trip to the relay itself

        public string Code { get { return "rift1:" + Host + ":" + Port + ":" + Key; } }
        public bool Alive { get { return (DateTime.Now - LastAnswer).TotalSeconds < 30; } }

        // rift1:<host>:<port>:<key>, as printed by the relay's setup (or gr1:, from
        // when Riftline was called Game Route, as Project OWN 0.15.0 prints it).
        public static Relay Parse(string code, out string error)
        {
            error = null;
            var m = Regex.Match((code ?? "").Trim(), @"^(?:rift1|gr1):([A-Za-z0-9.\-]+):(\d{1,5}):([A-Za-z0-9_\-]{8,64})$");
            if (!m.Success)
            {
                error = "That doesn't look like a relay code. It starts with rift1: and the relay's setup prints it at the end.";
                return null;
            }
            int port = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            if (port < 1 || port > 65535) { error = "The port in that code isn't valid."; return null; }
            var r = new Relay();
            r.Host = m.Groups[1].Value;
            r.Port = port;
            r.Key = m.Groups[3].Value;
            return r;
        }

        public bool Resolve()
        {
            try
            {
                IPAddress a;
                if (!IPAddress.TryParse(Host, out a))
                    a = Dns.GetHostAddresses(Host).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork);
                if (a == null || a.AddressFamily != AddressFamily.InterNetwork) return false;
                End = new IPEndPoint(a, Port);
                return true;
            }
            catch (Exception) { return false; }
        }
    }

    class GameDef
    {
        public string Name = "";
        public List<string> Exes = new List<string>();
        public List<int> Asns = new List<int>();      // networks that belong to the game's company
        public List<Prefix> Learned = new List<Prefix>(); // ranges seen in use, for games hosted in big clouds

        public static GameDef Valorant()
        {
            var g = new GameDef();
            g.Name = "VALORANT";
            g.Exes.Add("VALORANT-Win64-Shipping.exe");
            g.Asns.Add(6507); // Riot Direct, Riot Games' own network
            return g;
        }

        public string Serialize()
        {
            return Name + "|" + string.Join(";", Exes) + "|" + string.Join(";", Asns) + "|" +
                   string.Join(";", Learned.Select(p => p.ToString()));
        }

        public static GameDef Parse(string s)
        {
            string[] f = s.Split('|');
            if (f.Length < 2 || f[0].Trim().Length == 0) return null;
            var g = new GameDef();
            g.Name = f[0].Trim();
            g.Exes = f[1].Split(';').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            if (f.Length > 2)
                foreach (string a in f[2].Split(';')) { int n; if (int.TryParse(a, out n) && n > 0) g.Asns.Add(n); }
            if (f.Length > 3)
                foreach (string p in f[3].Split(';')) { Prefix x; if (Prefix.TryParse(p, out x)) g.Learned.Add(x); }
            return g.Exes.Count > 0 ? g : null;
        }

        public bool Runs(string processName)
        {
            return Exes.Any(e => string.Equals(Path.GetFileNameWithoutExtension(e), processName, StringComparison.OrdinalIgnoreCase));
        }
    }

    static class Settings
    {
        public static readonly string Dir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Riftline");
        public static readonly object Gate = new object();
        public static List<Relay> Relays = new List<Relay>();
        public static List<GameDef> Games = new List<GameDef>();
        public static Dictionary<string, string> LastServer = new Dictionary<string, string>();
        public static bool SendTwice, LoadTest;
        // Sharing: the key in this PC's share code, and its port.
        public static string ShareKey = "";
        public static int SharePort = Wire.DefaultPort;

        static string FilePath { get { return Path.Combine(Dir, "settings.ini"); } }

        // Riftline was called Game Route while it was being built: keep the
        // relays and games of anyone who ran it then.
        static void MoveFromGameRoute()
        {
            try
            {
                string old = Path.Combine(Path.GetDirectoryName(Dir), "GameRoute");
                if (!File.Exists(FilePath) && File.Exists(Path.Combine(old, "settings.ini")))
                {
                    Directory.CreateDirectory(Dir);
                    File.Copy(Path.Combine(old, "settings.ini"), FilePath);
                }
            }
            catch (Exception) { }
        }

        public static void Load()
        {
            lock (Gate)
            {
                MoveFromGameRoute();
                Relays.Clear();
                Games.Clear();
                LastServer.Clear();
                try
                {
                    if (File.Exists(FilePath))
                        foreach (string raw in File.ReadAllLines(FilePath))
                        {
                            int eq = raw.IndexOf('=');
                            if (eq <= 0) continue;
                            string k = raw.Substring(0, eq).Trim(), v = raw.Substring(eq + 1).Trim();
                            if (k == "relay")
                            {
                                string[] f = v.Split('|');
                                if (f.Length < 2) continue;
                                string err;
                                var r = Relay.Parse(f[1], out err);
                                if (r == null) continue;
                                r.Name = f[0].Trim().Length > 0 ? f[0].Trim() : "My relay";
                                Relays.Add(r);
                            }
                            else if (k == "game")
                            {
                                var g = GameDef.Parse(v);
                                if (g != null) Games.Add(g);
                            }
                            else if (k == "lastServer")
                            {
                                int bar = v.IndexOf('|');
                                if (bar > 0) LastServer[v.Substring(0, bar)] = v.Substring(bar + 1);
                            }
                            else if (k == "sendTwice") SendTwice = v == "1";
                            else if (k == "loadTest") LoadTest = v == "1";
                            else if (k == "shareKey") ShareKey = Regex.IsMatch(v, "^[A-Za-z0-9_-]{16,64}$") ? v : "";
                            else if (k == "sharePort")
                            {
                                int p;
                                if (int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out p) && p >= 1024 && p <= 65535) SharePort = p;
                            }
                        }
                }
                catch (Exception) { }
                if (Games.Count == 0) Games.Add(GameDef.Valorant());
            }
        }

        public static void Save()
        {
            lock (Gate)
            {
                try
                {
                    Directory.CreateDirectory(Dir);
                    var sb = new StringBuilder();
                    foreach (var r in Relays) sb.AppendLine("relay=" + r.Name.Replace("|", " ") + "|" + r.Code);
                    foreach (var g in Games) sb.AppendLine("game=" + g.Serialize());
                    foreach (var kv in LastServer) sb.AppendLine("lastServer=" + kv.Key + "|" + kv.Value);
                    sb.AppendLine("sendTwice=" + (SendTwice ? "1" : "0"));
                    sb.AppendLine("loadTest=" + (LoadTest ? "1" : "0"));
                    if (ShareKey.Length > 0) sb.AppendLine("shareKey=" + ShareKey);
                    sb.AppendLine("sharePort=" + SharePort.ToString(CultureInfo.InvariantCulture));
                    File.WriteAllText(FilePath, sb.ToString());
                }
                catch (Exception) { }
            }
        }
    }

    // Address ranges announced by a network (from RIPEstat, cached for a week).
    static class Ripe
    {
        // Big clouds and hosts: their ranges carry much more than games, so only
        // the /24s a game was seen using are routed.
        static readonly HashSet<int> Clouds = new HashSet<int>
        {
            16509, 14618, 8987, 15169, 396982, 19527, 36040, 8075, 8068, 13335, 209242, 20940, 16625, 31898,
            45102, 37963, 132203, 45090, 16276, 24940, 14061, 63949, 20473, 54113, 36351, 49544, 199524,
            60068, 9009, 46606, 12876, 51167, 197540, 2914, 3356, 174, 6939
        };

        // Riot Direct's ranges as of November 2026, used until the live list arrives.
        static readonly string[] RiotDirect =
        {
            "43.229.64.0/22", "45.7.36.0/22", "45.250.208.0/22", "103.219.128.0/22", "103.240.224.0/22",
            "104.160.128.0/19", "138.0.12.0/23", "138.0.14.0/24", "138.0.15.0/24", "151.106.246.0/23",
            "151.106.248.0/22", "151.106.252.0/23", "151.106.254.0/24", "162.249.72.0/21", "185.40.64.0/22",
            "192.64.168.0/21", "192.207.0.0/24"
        };

        public static bool IsCloud(int asn) { return Clouds.Contains(asn); }

        public static List<Prefix> Announced(int asn)
        {
            string file = Path.Combine(Settings.Dir, "asn-" + asn + ".txt");
            List<Prefix> cached = null;
            DateTime when = DateTime.MinValue;
            try
            {
                if (File.Exists(file))
                {
                    string[] lines = File.ReadAllLines(file);
                    DateTime.TryParseExact(lines.Length > 0 ? lines[0] : "", "yyyy-MM-dd", CultureInfo.InvariantCulture,
                                           DateTimeStyles.AssumeUniversal, out when);
                    cached = new List<Prefix>();
                    foreach (string l in lines.Skip(1)) { Prefix p; if (Prefix.TryParse(l, out p)) cached.Add(p); }
                }
            }
            catch (Exception) { cached = null; }
            if (cached != null && cached.Count > 0 && (DateTime.UtcNow - when).TotalDays < 7) return cached;
            try
            {
                string json = Get("https://stat.ripe.net/data/announced-prefixes/data.json?resource=AS" + asn +
                                  "&min_peers_seeing=10&sourceapp=riftline");
                var list = new List<Prefix>();
                foreach (Match m in Regex.Matches(json, "\"prefix\"\\s*:\\s*\"(\\d+\\.\\d+\\.\\d+\\.\\d+/\\d+)\""))
                {
                    Prefix p;
                    if (Prefix.TryParse(m.Groups[1].Value, out p)) list.Add(p);
                }
                list = Prefix.Merge(list);
                if (list.Count > 0)
                {
                    Directory.CreateDirectory(Settings.Dir);
                    File.WriteAllLines(file, new[] { DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }
                                             .Concat(list.Select(x => x.ToString())));
                    return list;
                }
            }
            catch (Exception ex) { Log.Write("Couldn't download the address ranges of AS" + asn + ": " + ex.Message); }
            if (cached != null && cached.Count > 0) return cached;
            if (asn == 6507)
            {
                var builtIn = new List<Prefix>();
                foreach (string s in RiotDirect) { Prefix p; if (Prefix.TryParse(s, out p)) builtIn.Add(p); }
                return builtIn;
            }
            return new List<Prefix>();
        }

        // The network (AS number) an address belongs to, or 0.
        public static int AsnOf(uint ip)
        {
            try
            {
                string json = Get("https://stat.ripe.net/data/network-info/data.json?resource=" + IP4.Text(ip) +
                                  "&sourceapp=riftline");
                var m = Regex.Match(json, "\"asns\"\\s*:\\s*\\[\\s*\"?(\\d+)");
                int asn;
                return m.Success && int.TryParse(m.Groups[1].Value, out asn) ? asn : 0;
            }
            catch (Exception) { return 0; }
        }

        static string Get(string url)
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
            using (var wc = new WebClient())
            {
                wc.Headers[HttpRequestHeader.UserAgent] = "Riftline/" + Program.Version;
                wc.Encoding = Encoding.UTF8;
                return wc.DownloadString(url);
            }
        }

        public static List<Prefix> RoutesFor(GameDef g)
        {
            var all = new List<Prefix>();
            foreach (int asn in g.Asns.ToList()) all.AddRange(Announced(asn));
            all.AddRange(g.Learned);
            return Prefix.Merge(all.Where(p => IP4.IsPublic(p.Net)));
        }
    }

    // ------------------------------------------------------------------ the PC's internet connection

    class Uplink
    {
        public int Index;
        public ulong Luid;
        public uint Local, Gateway;
        public bool WiFi;
        public string Name = "";

        public override string ToString()
        {
            return Name + " (interface " + Index + ", " + IP4.Text(Local) + ", router " + IP4.Text(Gateway) + (WiFi ? ", Wi-Fi" : "") + ")";
        }

        public static Uplink Find()
        {
            uint best;
            if (Native.GetBestInterface(0x08080808, out best) != 0) best = 0;
            Uplink found = null;
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.Name == Tunnel.AdapterName ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                IPInterfaceProperties ip;
                IPv4InterfaceProperties v4;
                try { ip = ni.GetIPProperties(); v4 = ip.GetIPv4Properties(); }
                catch (Exception) { continue; }
                if (v4 == null) continue;
                var gw = ip.GatewayAddresses.Select(g => g.Address)
                           .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
                var local = ip.UnicastAddresses.Select(u => u.Address)
                              .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (gw == null || local == null) continue;
                var u2 = new Uplink();
                u2.Index = v4.Index;
                u2.Local = IP4.FromAddress(local);
                u2.Gateway = IP4.FromAddress(gw);
                u2.WiFi = ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                u2.Name = ni.Name;
                if (found == null || v4.Index == best) found = u2;
            }
            if (found != null)
            {
                ulong luid;
                if (Native.ConvertInterfaceIndexToLuid((uint)found.Index, out luid) == 0) found.Luid = luid;
            }
            return found;
        }

        // Makes a socket send out this connection even when a route says otherwise.
        public void Pin(Socket s)
        {
            s.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31 /* IP_UNICAST_IF */, IPAddress.HostToNetworkOrder(Index));
        }

        public static void NoConnReset(Socket s)
        {
            try { s.IOControl(-1744830452 /* SIO_UDP_CONNRESET */, new byte[4], null); }
            catch (Exception) { }
        }
    }

    class PathStats
    {
        public double Ping, Jitter, Loss;
        public int Sent, Got;

        // One number per path, lower is better. Jitter makes the game buffer, and a
        // lost packet shows up as a hitch, so both count against a path.
        public double Score { get { return Ping + 1.5 * Jitter + 8 * Loss; } }

        public static PathStats From(IList<double?> rtts)
        {
            if (rtts == null || rtts.Count == 0) return null;
            var got = rtts.Where(x => x.HasValue).Select(x => x.Value).ToList();
            if (got.Count == 0) return null;
            var sorted = got.OrderBy(x => x).ToList();
            int m = sorted.Count / 2;
            var s = new PathStats();
            s.Ping = sorted.Count % 2 == 1 ? sorted[m] : (sorted[m - 1] + sorted[m]) / 2;
            for (int i = 1; i < got.Count; i++) s.Jitter += Math.Abs(got[i] - got[i - 1]);
            if (got.Count > 1) s.Jitter /= got.Count - 1;
            s.Sent = rtts.Count;
            s.Got = got.Count;
            s.Loss = 100.0 * (rtts.Count - got.Count) / rtts.Count;
            return s;
        }
    }

    // ------------------------------------------------------------------ which server a game talks to (ETW)

    class NetWatch : IDisposable
    {
        const string SessionName = "Riftline-Network";
        const int PropsSize = 120 + 512;
        static readonly Guid KernelNetwork = new Guid("7dd42a49-5329-4832-8dfd-43d979153a88");

        public class Remote
        {
            public uint Ip;
            public int Port;
            public long Packets;
            public long Last; // Stopwatch timestamp
        }

        public class UdpUser
        {
            public int Pid;
            public long Packets;
            public long Last;
            public int Remotes;
        }

        readonly object gate = new object();
        readonly Dictionary<int, long[]> traffic = new Dictionary<int, long[]>();               // pid -> bytes in, out
        readonly Dictionary<int, Dictionary<ulong, Remote>> remotes = new Dictionary<int, Dictionary<ulong, Remote>>();
        readonly Dictionary<int, UdpUser> udpUsers = new Dictionary<int, UdpUser>();
        readonly Dictionary<int, HashSet<uint>> udpUserIps = new Dictionary<int, HashSet<uint>>();
        HashSet<int> watched = new HashSet<int>();
        ulong session;
        ulong trace = ulong.MaxValue;
        IntPtr props, logfile, namePtr;
        Thread thread;
        Native.EventRecordCallback callback;
        public string Error = "";
        public long Events;

        public bool Start()
        {
            try
            {
                props = Marshal.AllocHGlobal(PropsSize);
                FillProps();
                Native.ControlTraceW(0, SessionName, props, 1); // stop a session left behind by a crash
                FillProps();
                int err = Native.StartTraceW(out session, SessionName, props);
                if (err != 0) { Error = "StartTrace error " + err; session = 0; return false; }
                Guid provider = KernelNetwork;
                err = Native.EnableTraceEx2(session, ref provider, 1, 5, 0x30 /* IPv4 | IPv6 */, 0, 0, IntPtr.Zero);
                if (err != 0) { Error = "EnableTrace error " + err; return false; }

                logfile = Marshal.AllocHGlobal(448);
                for (int i = 0; i < 448; i += 8) Marshal.WriteInt64(logfile, i, 0);
                namePtr = Marshal.StringToHGlobalUni(SessionName);
                Marshal.WriteIntPtr(logfile, 8, namePtr);                    // LoggerName
                Marshal.WriteInt32(logfile, 28, 0x100 | 0x10000000);         // real time, event records
                callback = OnEvent;
                Marshal.WriteIntPtr(logfile, 424, Marshal.GetFunctionPointerForDelegate(callback));
                trace = Native.OpenTraceW(logfile);
                if (trace == ulong.MaxValue) { Error = "OpenTrace error " + Marshal.GetLastWin32Error(); return false; }
                thread = new Thread(delegate() { Native.ProcessTrace(new[] { trace }, 1, IntPtr.Zero, IntPtr.Zero); });
                thread.IsBackground = true;
                thread.Name = "network events";
                thread.Start();
                return true;
            }
            catch (Exception ex) { Error = ex.Message; return false; }
        }

        void FillProps()
        {
            for (int i = 0; i < PropsSize; i += 4) Marshal.WriteInt32(props, i, 0);
            Marshal.WriteInt32(props, 0, PropsSize);   // Wnode.BufferSize
            Marshal.WriteInt32(props, 40, 1);          // Wnode.ClientContext: QPC clock
            Marshal.WriteInt32(props, 44, 0x20000);    // WNODE_FLAG_TRACED_GUID
            Marshal.WriteInt32(props, 48, 64);         // buffer size, KB
            Marshal.WriteInt32(props, 64, 0x100);      // EVENT_TRACE_REAL_TIME_MODE
            Marshal.WriteInt32(props, 68, 1);          // flush every second
            Marshal.WriteInt32(props, 116, 120);       // LoggerNameOffset
        }

        void OnEvent(IntPtr rec)
        {
            try
            {
                int id = (ushort)Marshal.ReadInt16(rec, 40);
                bool v6, inbound, udp;
                switch (id)
                {
                    case 10: v6 = false; inbound = false; udp = false; break; // TCPv4 send
                    case 11: v6 = false; inbound = true; udp = false; break;  // TCPv4 receive
                    case 26: v6 = true; inbound = false; udp = false; break;
                    case 27: v6 = true; inbound = true; udp = false; break;
                    case 42: v6 = false; inbound = false; udp = true; break;  // UDPv4 send
                    case 43: v6 = false; inbound = true; udp = true; break;   // UDPv4 receive
                    case 58: v6 = true; inbound = false; udp = true; break;
                    case 59: v6 = true; inbound = true; udp = true; break;
                    default: return;
                }
                int len = (ushort)Marshal.ReadInt16(rec, 86);
                IntPtr d = Marshal.ReadIntPtr(rec, 96);
                if (d == IntPtr.Zero || len < (v6 ? 44 : 20)) return;
                int pid = Marshal.ReadInt32(d, 0);
                int size = Marshal.ReadInt32(d, 4);
                long now = Stopwatch.GetTimestamp();
                lock (gate)
                {
                    Events++;
                    long[] t;
                    if (!traffic.TryGetValue(pid, out t)) traffic[pid] = t = new long[2];
                    t[inbound ? 0 : 1] += size;
                    if (!udp || v6) return;
                    // remote address and port come first (daddr, dport), in network order
                    uint ip = ((uint)Marshal.ReadByte(d, 8) << 24) | ((uint)Marshal.ReadByte(d, 9) << 16) |
                              ((uint)Marshal.ReadByte(d, 10) << 8) | Marshal.ReadByte(d, 11);
                    int port = (Marshal.ReadByte(d, 16) << 8) | Marshal.ReadByte(d, 17);
                    if (!IP4.IsPublic(ip)) return;
                    UdpUser u;
                    if (!udpUsers.TryGetValue(pid, out u)) { udpUsers[pid] = u = new UdpUser(); u.Pid = pid; udpUserIps[pid] = new HashSet<uint>(); }
                    u.Packets++;
                    u.Last = now;
                    var ips = udpUserIps[pid];
                    if (ips.Count < 64) ips.Add(ip);
                    u.Remotes = ips.Count;
                    if (!watched.Contains(pid)) return;
                    Dictionary<ulong, Remote> mine;
                    if (!remotes.TryGetValue(pid, out mine)) remotes[pid] = mine = new Dictionary<ulong, Remote>();
                    ulong key = ((ulong)ip << 16) | (uint)port;
                    Remote r;
                    if (!mine.TryGetValue(key, out r))
                    {
                        if (mine.Count > 2000) mine.Clear();
                        mine[key] = r = new Remote();
                        r.Ip = ip;
                        r.Port = port;
                    }
                    r.Packets++;
                    r.Last = now;
                }
            }
            catch (Exception) { }
        }

        public void SetWatched(IEnumerable<int> pids)
        {
            lock (gate)
            {
                watched = new HashSet<int>(pids);
                foreach (int k in remotes.Keys.ToList()) if (!watched.Contains(k)) remotes.Remove(k);
            }
        }

        public List<Remote> RemotesOf(int pid)
        {
            long old = Stopwatch.GetTimestamp() - 60 * Stopwatch.Frequency;
            lock (gate)
            {
                Dictionary<ulong, Remote> mine;
                if (!remotes.TryGetValue(pid, out mine)) return new List<Remote>();
                foreach (var k in mine.Where(kv => kv.Value.Last < old).Select(kv => kv.Key).ToList()) mine.Remove(k);
                return mine.Values.Select(r => { var c = new Remote(); c.Ip = r.Ip; c.Port = r.Port; c.Packets = r.Packets; c.Last = r.Last; return c; }).ToList();
            }
        }

        public Dictionary<int, long[]> Traffic()
        {
            lock (gate) return traffic.ToDictionary(kv => kv.Key, kv => new[] { kv.Value[0], kv.Value[1] });
        }

        public List<UdpUser> UdpUsers(int seconds)
        {
            long old = Stopwatch.GetTimestamp() - seconds * Stopwatch.Frequency;
            lock (gate)
                return udpUsers.Values.Where(u => u.Last >= old)
                               .Select(u => { var c = new UdpUser(); c.Pid = u.Pid; c.Packets = u.Packets; c.Last = u.Last; c.Remotes = u.Remotes; return c; })
                               .ToList();
        }

        public void Dispose()
        {
            if (session != 0 && props != IntPtr.Zero)
            {
                FillProps();
                Native.ControlTraceW(session, null, props, 1);
                session = 0;
            }
            if (trace != ulong.MaxValue) { Native.CloseTrace(trace); trace = ulong.MaxValue; }
            if (thread != null && !thread.Join(3000)) return; // still delivering: leave the memory alone
            if (logfile != IntPtr.Zero) { Marshal.FreeHGlobal(logfile); logfile = IntPtr.Zero; }
            if (namePtr != IntPtr.Zero) { Marshal.FreeHGlobal(namePtr); namePtr = IntPtr.Zero; }
            if (props != IntPtr.Zero) { Marshal.FreeHGlobal(props); props = IntPtr.Zero; }
        }
    }

    // ------------------------------------------------------------------ ICMP, always out the normal connection

    class Pinger : IDisposable
    {
        public class Pending
        {
            public uint Dst;
            public int Seq;
            public long Sent;
            public double Ms;
            public uint From;
            public int Type = -1; // 0 echo reply, 11 time exceeded, 3 unreachable
            public readonly ManualResetEvent Done = new ManualResetEvent(false);
        }

        static readonly byte[] Pad = Encoding.ASCII.GetBytes("riftline-timing-probe....");
        readonly Socket sock;
        readonly ushort ident;
        readonly object sendLock = new object();
        readonly Dictionary<int, Pending> pending = new Dictionary<int, Pending>();
        readonly Thread rx;
        int nextSeq;
        volatile bool running = true;
        public readonly bool Raw;

        public Pinger(Uplink up)
        {
            ident = (ushort)((Process.GetCurrentProcess().Id * 7919 + 0x4752) & 0xFFFF);
            nextSeq = new Random().Next(0xFFFF);
            if (up == null) return;
            try
            {
                sock = new Socket(AddressFamily.InterNetwork, SocketType.Raw, ProtocolType.Icmp);
                sock.Bind(new IPEndPoint(IP4.ToAddress(up.Local), 0));
                up.Pin(sock);
                sock.ReceiveBufferSize = 1 << 20;
                Raw = true;
                rx = new Thread(Loop);
                rx.IsBackground = true;
                rx.Name = "icmp";
                rx.Start();
            }
            catch (Exception ex)
            {
                Log.Write("Timing uses the slower Windows ping (" + ex.Message + ")");
                if (sock != null) sock.Close();
                sock = null;
            }
        }

        public Pending Send(uint dst, int ttl)
        {
            var p = new Pending();
            p.Dst = dst;
            if (sock == null) { FallbackSend(p, ttl); return p; }
            lock (pending)
            {
                nextSeq = (nextSeq + 1) & 0xFFFF;
                p.Seq = nextSeq;
                pending[p.Seq] = p;
            }
            var b = new byte[8 + Pad.Length];
            b[0] = 8;
            b[4] = (byte)(ident >> 8); b[5] = (byte)ident;
            b[6] = (byte)(p.Seq >> 8); b[7] = (byte)p.Seq;
            Buffer.BlockCopy(Pad, 0, b, 8, Pad.Length);
            ushort cs = IP4.Checksum(b, 0, b.Length, 0);
            b[2] = (byte)(cs >> 8); b[3] = (byte)cs;
            lock (sendLock)
            {
                try
                {
                    sock.Ttl = (short)ttl;
                    p.Sent = Stopwatch.GetTimestamp();
                    sock.SendTo(b, new IPEndPoint(IP4.ToAddress(dst), 0));
                }
                catch (Exception) { p.Done.Set(); }
            }
            return p;
        }

        void FallbackSend(Pending p, int ttl)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    using (var ping = new Ping())
                    {
                        var sw = Stopwatch.StartNew();
                        var reply = ping.Send(IP4.ToAddress(p.Dst), 1000, Pad, new PingOptions(ttl, true));
                        if (reply.Status == IPStatus.Success) p.Type = 0;
                        else if (reply.Status == IPStatus.TtlExpired) p.Type = 11;
                        if (reply.Address != null && reply.Address.AddressFamily == AddressFamily.InterNetwork)
                            p.From = IP4.FromAddress(reply.Address);
                        p.Ms = reply.Status == IPStatus.Success && reply.RoundtripTime > 0 ? reply.RoundtripTime : sw.Elapsed.TotalMilliseconds;
                    }
                }
                catch (Exception) { }
                p.Done.Set();
            });
        }

        void Forget(Pending p)
        {
            lock (pending) pending.Remove(p.Seq);
        }

        public double? Echo(uint dst, int timeoutMs)
        {
            var p = Send(dst, 128);
            bool got = p.Done.WaitOne(timeoutMs);
            Forget(p);
            return got && p.Type == 0 ? (double?)p.Ms : null;
        }

        public List<double?> EchoMany(uint dst, int count, int gapMs, int timeoutMs)
        {
            var all = new List<Pending>();
            for (int i = 0; i < count; i++)
            {
                all.Add(Send(dst, 128));
                if (i + 1 < count) Thread.Sleep(gapMs);
            }
            long deadline = Stopwatch.GetTimestamp() + timeoutMs * Stopwatch.Frequency / 1000;
            var result = new List<double?>();
            foreach (var p in all)
            {
                int left = (int)Math.Max(0, (deadline - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency);
                bool got = p.Done.WaitOne(left);
                Forget(p);
                result.Add(got && p.Type == 0 ? (double?)p.Ms : null);
            }
            return result;
        }

        // Every hop to dst at once: TTL -> reply.
        public Dictionary<int, Pending> Trace(uint dst, int maxTtl, int waitMs)
        {
            var sent = new Dictionary<int, Pending>();
            for (int ttl = 1; ttl <= maxTtl; ttl++)
            {
                sent[ttl] = Send(dst, ttl);
                Thread.Sleep(4);
            }
            long deadline = Stopwatch.GetTimestamp() + waitMs * Stopwatch.Frequency / 1000;
            foreach (var p in sent.Values)
            {
                int left = (int)Math.Max(0, (deadline - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency);
                p.Done.WaitOne(left);
                Forget(p);
            }
            return sent;
        }

        void Loop()
        {
            var buf = new byte[4096];
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            while (running)
            {
                int n;
                try { n = sock.ReceiveFrom(buf, ref from); }
                catch (SocketException) { continue; }
                catch (ObjectDisposedException) { break; }
                long now = Stopwatch.GetTimestamp();
                if (n < 28) continue;
                int ihl = (buf[0] & 15) * 4;
                if (n < ihl + 8) continue;
                int type = buf[ihl], id, seq;
                uint src = IP4.FromBytes(buf, 12);
                if (type == 0)
                {
                    id = (buf[ihl + 4] << 8) | buf[ihl + 5];
                    seq = (buf[ihl + 6] << 8) | buf[ihl + 7];
                }
                else if (type == 11 || type == 3)
                {
                    int inner = ihl + 8;
                    if (n < inner + 20) continue;
                    int ihl2 = (buf[inner] & 15) * 4;
                    int o = inner + ihl2;
                    if (buf[inner + 9] != 1 || n < o + 8 || buf[o] != 8) continue;
                    id = (buf[o + 4] << 8) | buf[o + 5];
                    seq = (buf[o + 6] << 8) | buf[o + 7];
                }
                else continue;
                if (id != ident) continue;
                Pending p;
                lock (pending)
                {
                    if (!pending.TryGetValue(seq, out p)) continue;
                    if (type == 0 && src != p.Dst) continue;
                    pending.Remove(seq);
                }
                p.Type = type;
                p.From = src;
                p.Ms = (now - p.Sent) * 1000.0 / Stopwatch.Frequency;
                p.Done.Set();
            }
        }

        public void Dispose()
        {
            running = false;
            if (sock != null) sock.Close();
        }
    }

    // ------------------------------------------------------------------ talking to relays

    class RelayHub : IDisposable
    {
        class Waiter
        {
            public long[] Sent;
            public double?[] Rtt;
            public int Left;
            public byte[] Result;
            public readonly ManualResetEvent Done = new ManualResetEvent(false);
        }

        static readonly RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider();
        readonly Socket sock;
        readonly object gate = new object();
        readonly Dictionary<ulong, Waiter> waiters = new Dictionary<ulong, Waiter>();
        Thread rx;
        volatile bool running = true;
        public Action<ulong, uint, byte[], int, int> OnData;  // session, sequence, buffer, offset, length
        public Action<ulong, bool, string> OnAnswer;          // session, opened, reason

        public RelayHub()
        {
            sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            Uplink.NoConnReset(sock);
            sock.ReceiveBufferSize = 1 << 20;
        }

        public static ulong Rand64()
        {
            var b = new byte[8];
            lock (rng) rng.GetBytes(b);
            return BitConverter.ToUInt64(b, 0) | 1;
        }

        public void Send(byte[] b, int n, IPEndPoint to)
        {
            if (to == null) return;
            try { sock.SendTo(b, 0, n, SocketFlags.None, to); }
            catch (Exception) { }
            if (rx == null)
                lock (gate)
                    if (rx == null)
                    {
                        rx = new Thread(Loop);
                        rx.IsBackground = true;
                        rx.Name = "relays";
                        rx.Start();
                    }
        }

        void Loop()
        {
            var buf = new byte[65536];
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            while (running)
            {
                int n;
                try { n = sock.ReceiveFrom(buf, ref from); }
                catch (SocketException) { continue; }
                catch (ObjectDisposedException) { break; }
                byte kind;
                ulong session;
                uint seq;
                if (!Wire.Parse(buf, n, out kind, out session, out seq)) continue;
                try
                {
                    if (kind == Wire.Data)
                    {
                        var h = OnData;
                        if (h != null) h(session, seq, buf, Wire.HeaderLen, n - Wire.HeaderLen);
                    }
                    else if (kind == Wire.Opened || kind == Wire.Refused)
                    {
                        var h = OnAnswer;
                        if (h != null) h(session, kind == Wire.Opened, Encoding.UTF8.GetString(buf, Wire.HeaderLen, n - Wire.HeaderLen));
                    }
                    else if (kind == Wire.Probe)
                    {
                        long now = Stopwatch.GetTimestamp();
                        lock (waiters)
                        {
                            Waiter w;
                            if (!waiters.TryGetValue(session, out w) || w.Sent == null || seq >= w.Sent.Length || w.Rtt[seq].HasValue) continue;
                            w.Rtt[seq] = (now - w.Sent[seq]) * 1000.0 / Stopwatch.Frequency;
                            if (--w.Left == 0) w.Done.Set();
                        }
                    }
                    else if (kind == Wire.PingResult)
                    {
                        lock (waiters)
                        {
                            Waiter w;
                            if (!waiters.TryGetValue(session, out w)) continue;
                            w.Result = new byte[n - Wire.HeaderLen];
                            Buffer.BlockCopy(buf, Wire.HeaderLen, w.Result, 0, w.Result.Length);
                            w.Done.Set();
                        }
                    }
                }
                catch (Exception) { }
            }
        }

        // Round trips to the relay itself.
        public List<double?> Probe(Relay relay, int count, int gapMs, int waitMs)
        {
            if (relay.End == null) return null;
            ulong token = Rand64();
            var w = new Waiter();
            w.Sent = new long[count];
            w.Rtt = new double?[count];
            w.Left = count;
            lock (waiters) waiters[token] = w;
            var b = new byte[Wire.HeaderLen + 8];
            for (int i = 0; i < count; i++)
            {
                Wire.Header(b, Wire.Probe, token, (uint)i);
                lock (waiters) w.Sent[i] = Stopwatch.GetTimestamp();
                Send(b, b.Length, relay.End);
                if (i + 1 < count) Thread.Sleep(gapMs);
            }
            w.Done.WaitOne(waitMs);
            List<double?> list;
            lock (waiters) { waiters.Remove(token); list = w.Rtt.ToList(); }
            if (list.Any(x => x.HasValue)) relay.LastAnswer = DateTime.Now;
            return list;
        }

        // Round trips from the relay to target, timed by the relay.
        public List<double?> PingVia(Relay relay, uint target, int count)
        {
            if (relay.End == null) return null;
            ulong token = Rand64();
            var w = new Waiter();
            lock (waiters) waiters[token] = w;
            byte[] pkt = Wire.Target(Wire.Ping, token, (byte)count, relay.Key, target, 0);
            Send(pkt, pkt.Length, relay.End);
            bool got = w.Done.WaitOne(count * 160 + 2500);
            lock (waiters) waiters.Remove(token);
            if (!got || w.Result == null || w.Result.Length < 1) return null;
            int k = Math.Min(w.Result[0], (w.Result.Length - 1) / 2);
            var list = new List<double?>();
            for (int i = 0; i < k; i++)
            {
                int v = (w.Result[1 + 2 * i] << 8) | w.Result[2 + 2 * i];
                list.Add(v == 0xFFFF ? (double?)null : v / 10.0);
            }
            return list;
        }

        public void Dispose()
        {
            running = false;
            sock.Close();
        }
    }

    // ------------------------------------------------------------------ timing every path

    class RaceResult
    {
        public uint Server;
        public uint Target;      // what was timed: the server, or the last router before it
        public int TargetHop;    // hop number when Target isn't the server
        public PathStats Direct;
        public Dictionary<Relay, PathStats> Via = new Dictionary<Relay, PathStats>();
        public Dictionary<Relay, string> Problems = new Dictionary<Relay, string>();
        public DateTime When = DateTime.Now;
    }

    class Racer
    {
        readonly Pinger pinger;
        readonly RelayHub hub;
        readonly Dictionary<uint, uint> stand = new Dictionary<uint, uint>();
        readonly Dictionary<uint, int> standHop = new Dictionary<uint, int>();

        public Racer(Pinger pinger, RelayHub hub)
        {
            this.pinger = pinger;
            this.hub = hub;
        }

        public RaceResult Run(uint server, List<Relay> relays)
        {
            var r = new RaceResult();
            r.Server = server;
            uint target;
            int hop = 0;
            lock (stand) { if (!stand.TryGetValue(server, out target)) target = 0; standHop.TryGetValue(server, out hop); }
            if (target == 0)
            {
                if (pinger.EchoMany(server, 3, 100, 1000).Any(x => x.HasValue)) target = server;
                else target = StandIn(server, out hop);
                if (target != 0) lock (stand) { stand[server] = target; standHop[server] = hop; }
            }
            r.Target = target;
            r.TargetHop = target == server ? 0 : hop;
            if (target == 0) return r;

            List<double?> direct = null;
            var threads = new List<Thread>();
            var t = new Thread(delegate() { direct = pinger.EchoMany(target, 10, 100, 1000); });
            t.IsBackground = true;
            t.Start();
            threads.Add(t);
            foreach (var relay in relays)
            {
                var rr = relay;
                var th = new Thread(delegate()
                {
                    string problem;
                    var st = Via(rr, target, out problem);
                    lock (r)
                    {
                        if (st != null) r.Via[rr] = st;
                        if (problem != null) r.Problems[rr] = problem;
                    }
                });
                th.IsBackground = true;
                th.Start();
                threads.Add(th);
            }
            foreach (var th in threads) th.Join(8000);
            r.Direct = PathStats.From(direct);
            return r;
        }

        // The last router that answers on the way to a server that ignores pings.
        uint StandIn(uint server, out int hop)
        {
            hop = 0;
            var hops = pinger.Trace(server, 30, 1500);
            uint best = 0;
            foreach (var kv in hops.OrderBy(x => x.Key))
            {
                var p = kv.Value;
                if (p.Type == 0) { hop = 0; return server; }
                if (p.Type == 11 && IP4.IsPublic(p.From)) { best = p.From; hop = kv.Key; }
            }
            return best;
        }

        PathStats Via(Relay relay, uint target, out string problem)
        {
            problem = null;
            if (relay.End == null && !relay.Resolve()) { problem = "can't find this address"; return null; }
            List<double?> toRelay = null, onward = null;
            var a = new Thread(delegate() { toRelay = hub.Probe(relay, 10, 100, 1000); });
            var b = new Thread(delegate() { onward = hub.PingVia(relay, target, 10); });
            a.IsBackground = b.IsBackground = true;
            a.Start(); b.Start();
            a.Join(8000); b.Join(8000);
            relay.Self = PathStats.From(toRelay);
            if (relay.Self == null) { problem = "no answer"; return null; }
            if (onward == null || onward.All(x => !x.HasValue)) { problem = "relay can't time the server"; return null; }
            var sum = new List<double?>();
            for (int i = 0; i < Math.Max(toRelay.Count, onward.Count); i++)
            {
                double? x = i < toRelay.Count ? toRelay[i] : null, y = i < onward.Count ? onward[i] : null;
                sum.Add(x.HasValue && y.HasValue ? (double?)(x.Value + y.Value) : null);
            }
            return PathStats.From(sum);
        }
    }

    // Picks the path for new matches. It takes the best path at once the first
    // time, then switches only when another one is clearly better twice in a row.
    class Chooser
    {
        public Relay Current;
        public bool Decided;
        Relay challenger;
        int wins;
        const double Margin = 4;

        public void Feed(RaceResult r)
        {
            if (r == null || r.Target == 0) return;
            var options = new List<KeyValuePair<Relay, PathStats>>();
            if (r.Direct != null) options.Add(new KeyValuePair<Relay, PathStats>(null, r.Direct));
            foreach (var kv in r.Via) if (kv.Value.Loss < 50) options.Add(new KeyValuePair<Relay, PathStats>(kv.Key, kv.Value));
            if (options.Count == 0) return;
            var best = options.OrderBy(x => x.Value.Score).First();
            PathStats now = null;
            foreach (var o in options) if (o.Key == Current) now = o.Value;
            if (!Decided || now == null)
            {
                Current = best.Key;
                Decided = true;
                challenger = null;
                wins = 0;
                return;
            }
            if (best.Key == Current || now.Score - best.Value.Score < Margin)
            {
                challenger = null;
                wins = 0;
                return;
            }
            wins = best.Key == challenger ? wins + 1 : 1;
            challenger = best.Key;
            if (wins >= 2)
            {
                Current = best.Key;
                challenger = null;
                wins = 0;
            }
        }
    }

    // ------------------------------------------------------------------ the tunnel

    class Flow
    {
        public uint Src, Dst;
        public int SrcPort, DstPort;
        public Relay Relay;          // null: out the normal connection
        public ulong Session;
        public uint Seq;
        public volatile bool Opened;
        public string Refused;
        public long OpenSent;
        public int OpenTries;
        public Socket Direct;
        public readonly Dedup Dedup = new Dedup();
        public long LastUp, LastDown, UpPackets, DownPackets;
        public readonly DateTime Started = DateTime.Now;
        public volatile bool Closed;

        public string PathName { get { return Relay != null ? Relay.Name : "the normal path"; } }
    }

    static class Routes
    {
        static string Journal { get { return Path.Combine(Settings.Dir, "routes-added.txt"); } }

        // Adds or deletes a route. nextHop 0 means "on the interface itself".
        public static int Change(bool add, ulong luid, Prefix p, uint nextHop)
        {
            IntPtr row = Marshal.AllocHGlobal(104);
            try
            {
                for (int i = 0; i < 104; i += 4) Marshal.WriteInt32(row, i, 0);
                Native.InitializeIpForwardEntry(row);
                Marshal.WriteInt64(row, 0, (long)luid);          // InterfaceLuid
                Marshal.WriteInt16(row, 12, 2);                  // DestinationPrefix.Prefix: AF_INET
                WriteAddress(row, 16, p.Net);
                Marshal.WriteByte(row, 40, (byte)p.Len);         // DestinationPrefix.PrefixLength
                Marshal.WriteInt16(row, 44, 2);                  // NextHop: AF_INET
                WriteAddress(row, 48, nextHop);
                Marshal.WriteInt32(row, 84, 0);                  // Metric
                Marshal.WriteInt32(row, 88, 3);                  // Protocol: MIB_IPPROTO_NETMGMT
                return add ? Native.CreateIpForwardEntry2(row) : Native.DeleteIpForwardEntry2(row);
            }
            finally { Marshal.FreeHGlobal(row); }
        }

        public static void WriteAddress(IntPtr at, int offset, uint ip)
        {
            Marshal.WriteByte(at, offset, (byte)(ip >> 24));
            Marshal.WriteByte(at, offset + 1, (byte)(ip >> 16));
            Marshal.WriteByte(at, offset + 2, (byte)(ip >> 8));
            Marshal.WriteByte(at, offset + 3, (byte)ip);
        }

        // Routes on the normal connection are written down, so a crash can't leave them behind.
        public static void Remember(ulong luid, Prefix p, uint nextHop, bool added)
        {
            lock (typeof(Routes))
            {
                try
                {
                    var lines = File.Exists(Journal) ? File.ReadAllLines(Journal).ToList() : new List<string>();
                    string line = luid + " " + p + " " + IP4.Text(nextHop);
                    lines.Remove(line);
                    if (added) lines.Add(line);
                    Directory.CreateDirectory(Settings.Dir);
                    File.WriteAllLines(Journal, lines);
                }
                catch (Exception) { }
            }
        }

        public static void CleanUpLeftovers()
        {
            try
            {
                if (!File.Exists(Journal)) return;
                foreach (string line in File.ReadAllLines(Journal))
                {
                    string[] f = line.Split(' ');
                    ulong luid;
                    Prefix p;
                    uint hop;
                    if (f.Length == 3 && ulong.TryParse(f[0], out luid) && Prefix.TryParse(f[1], out p) && IP4.TryParse(f[2], out hop))
                        Change(false, luid, p, hop);
                }
                File.Delete(Journal);
            }
            catch (Exception) { }
        }
    }

    class Tunnel : IDisposable
    {
        public const string AdapterName = "Riftline";
        public const uint Address = 0xC6124D01; // 198.18.77.1, from the range set aside for network tests
        static Guid adapterGuid = new Guid("8f6d3b2a-41c7-4e59-9d0b-7a2e6c1f5b34");

        readonly Uplink up;
        readonly RelayHub hub;
        readonly Pinger pinger;
        readonly Action<string> log;
        readonly object sendLock = new object(), gate = new object();
        readonly Dictionary<ulong, Flow> flows = new Dictionary<ulong, Flow>();
        readonly Dictionary<ulong, Flow> bySession = new Dictionary<ulong, Flow>();
        readonly List<Prefix> routes = new List<Prefix>();
        readonly Dictionary<uint, bool> bypass = new Dictionary<uint, bool>(); // address -> kept out for a match in progress
        IntPtr adapter, session, readEvent;
        ulong luid;
        Thread reader, keeper;
        volatile bool running;
        int ipId;
        public Func<uint, Relay> Choose;
        public volatile bool SendTwice;
        public List<IPEndPoint> RelayEnds = new List<IPEndPoint>();

        public Tunnel(Uplink up, RelayHub hub, Pinger pinger, Action<string> log)
        {
            string problem = WintunDll.Ensure();
            if (problem != null) throw new InvalidOperationException("its network driver (Wintun) couldn't be set up: " + problem);
            this.up = up;
            this.hub = hub;
            this.pinger = pinger;
            this.log = log;
        }

        public bool Running { get { return running; } }
        public int RouteCount { get { lock (gate) return routes.Count; } }

        public void Start()
        {
            adapter = Native.WintunCreateAdapter(AdapterName, AdapterName, ref adapterGuid);
            if (adapter == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows didn't create the Riftline network adapter");
            Native.WintunGetAdapterLUID(adapter, out luid);
            session = Native.WintunStartSession(adapter, 0x400000);
            if (session == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                Native.WintunCloseAdapter(adapter);
                adapter = IntPtr.Zero;
                throw new Win32Exception(err, "The Riftline network adapter didn't start");
            }
            readEvent = Native.WintunGetReadWaitEvent(session);
            int e = SetAddress();
            if (e != 0 && e != 5010) log("Couldn't give the adapter its address (error " + e + ")");
            hub.OnData = FromRelay;
            hub.OnAnswer = OnAnswer;
            running = true;
            reader = new Thread(ReadLoop);
            reader.IsBackground = true;
            reader.Name = "tunnel";
            reader.Priority = ThreadPriority.AboveNormal;
            reader.Start();
            keeper = new Thread(KeepLoop);
            keeper.IsBackground = true;
            keeper.Name = "tunnel upkeep";
            keeper.Start();
            log("The Riftline adapter is up.");
        }

        int SetAddress()
        {
            IntPtr row = Marshal.AllocHGlobal(80);
            try
            {
                for (int i = 0; i < 80; i += 4) Marshal.WriteInt32(row, i, 0);
                Native.InitializeUnicastIpAddressEntry(row);
                Marshal.WriteInt16(row, 0, 2);               // Address: AF_INET
                Routes.WriteAddress(row, 4, Address);
                Marshal.WriteInt64(row, 32, (long)luid);     // InterfaceLuid
                Marshal.WriteByte(row, 60, 32);              // OnLinkPrefixLength
                Marshal.WriteInt32(row, 64, 4);              // DadState: preferred
                return Native.CreateUnicastIpAddressEntry(row);
            }
            finally { Marshal.FreeHGlobal(row); }
        }

        public int AddRoutes(IEnumerable<Prefix> list)
        {
            int added = 0;
            foreach (var p in Prefix.Merge(list))
            {
                lock (gate) if (routes.Any(q => q.Covers(p))) continue;
                int err = 0;
                for (int tries = 0; tries < 15 && running; tries++)
                {
                    err = Routes.Change(true, luid, p, 0);
                    if (err == 0 || err == 5010) break;
                    Thread.Sleep(200); // the adapter can take a moment to come up
                }
                if (err == 0 || err == 5010) { lock (gate) routes.Add(p); added++; }
                else log("Couldn't route " + p + " (error " + err + ")");
            }
            foreach (var e in RelayEnds.ToList())
            {
                uint ip = IP4.FromAddress(e.Address);
                bool covered;
                lock (gate) covered = routes.Any(q => q.Contains(ip));
                if (covered) AddBypass(ip, false, "it's a relay");
            }
            return added;
        }

        public bool Covers(uint ip)
        {
            lock (gate) return routes.Any(q => q.Contains(ip)) && !bypass.ContainsKey(ip);
        }

        // Keeps a server that a match is using right now on the normal path, so the match isn't cut off.
        public void KeepDirect(uint ip) { AddBypass(ip, true, "a match is using it right now"); }

        public void ReleaseDirect(uint ip)
        {
            lock (gate)
            {
                bool keep;
                if (!bypass.TryGetValue(ip, out keep) || !keep) return;
                bypass.Remove(ip);
            }
            Routes.Change(false, up.Luid, new Prefix(ip, 32), up.Gateway);
            Routes.Remember(up.Luid, new Prefix(ip, 32), up.Gateway, false);
            log("Matches on " + IP4.Text(ip) + " can take the faster path again.");
        }

        public List<uint> KeptDirect()
        {
            lock (gate) return bypass.Where(kv => kv.Value).Select(kv => kv.Key).ToList();
        }

        void AddBypass(uint ip, bool keep, string why)
        {
            if (!IP4.IsPublic(ip)) return;
            lock (gate)
            {
                bool was;
                if (bypass.TryGetValue(ip, out was)) { if (keep && !was) bypass[ip] = true; return; }
                bypass[ip] = keep;
            }
            var p = new Prefix(ip, 32);
            int err = Routes.Change(true, up.Luid, p, up.Gateway);
            if (err == 0 || err == 5010)
            {
                Routes.Remember(up.Luid, p, up.Gateway, true);
                log(IP4.Text(ip) + " goes the normal way: " + why + ".");
            }
            else log("Couldn't send " + IP4.Text(ip) + " the normal way (error " + err + ")");
        }

        public List<Flow> Flows()
        {
            lock (gate) return flows.Values.ToList();
        }

        // ---- packets from the game

        void ReadLoop()
        {
            var buf = new byte[65536];
            while (running)
            {
                uint size;
                IntPtr p = Native.WintunReceivePacket(session, out size);
                if (p == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == 259) { Native.WaitForSingleObject(readEvent, 250); continue; } // ERROR_NO_MORE_ITEMS
                    if (running) log("The tunnel stopped reading (error " + err + ")");
                    break;
                }
                int n = (int)Math.Min(size, (uint)buf.Length);
                Marshal.Copy(p, buf, 0, n);
                Native.WintunReleaseReceivePacket(session, p);
                try { Handle(buf, n); }
                catch (Exception ex) { log("Tunnel: " + ex.Message); }
            }
        }

        void Handle(byte[] b, int n)
        {
            if (n < 20 || (b[0] >> 4) != 4) return;
            int ihl = (b[0] & 15) * 4;
            int total = (b[2] << 8) | b[3];
            if (total < n) n = total;
            if (ihl < 20 || n < ihl + 8) return;
            if ((b[6] & 0x20) != 0 || (((b[6] & 0x1F) << 8) | b[7]) != 0) return; // fragments
            uint src = IP4.FromBytes(b, 12), dst = IP4.FromBytes(b, 16);
            switch (b[9])
            {
                case 17: // UDP: the game
                {
                    int sport = (b[ihl] << 8) | b[ihl + 1], dport = (b[ihl + 2] << 8) | b[ihl + 3];
                    int ulen = (b[ihl + 4] << 8) | b[ihl + 5];
                    int plen = Math.Min(ulen - 8, n - ihl - 8);
                    if (plen < 0) return;
                    Up(GetFlow(src, sport, dst, dport), b, ihl + 8, plen);
                    break;
                }
                case 6: // TCP: logins, shops, chat. Not ours to carry: send that address the normal way.
                    if (n >= ihl + 14 && (b[ihl + 13] & 0x02) != 0) AddBypass(dst, false, "it uses TCP, not game traffic");
                    break;
                case 1: // ping: answer it with a real ping out the normal connection
                    if (b[ihl] == 8) Echo(b, ihl, n, src, dst);
                    break;
            }
        }

        Flow GetFlow(uint src, int sport, uint dst, int dport)
        {
            ulong key = ((ulong)dst << 32) | ((ulong)(uint)sport << 16) | (uint)dport;
            Flow f;
            lock (gate) if (flows.TryGetValue(key, out f) && !f.Closed) return f;
            f = new Flow();
            f.Src = src; f.SrcPort = sport; f.Dst = dst; f.DstPort = dport;
            Relay r = null;
            try { if (Choose != null) r = Choose(dst); }
            catch (Exception) { }
            if (r != null && r.End != null)
            {
                f.Relay = r;
                f.Session = RelayHub.Rand64();
                lock (gate) bySession[f.Session] = f;
                SendOpen(f);
            }
            else OpenDirect(f);
            lock (gate) flows[key] = f;
            log("New game connection to " + IP4.Text(dst) + ":" + dport + " goes through " + f.PathName + ".");
            return f;
        }

        void SendOpen(Flow f)
        {
            f.OpenSent = Stopwatch.GetTimestamp();
            f.OpenTries++;
            byte[] pkt = Wire.Target(Wire.Open, f.Session, (byte)(SendTwice ? 1 : 0), f.Relay.Key, f.Dst, f.DstPort);
            hub.Send(pkt, pkt.Length, f.Relay.End);
        }

        void OpenDirect(Flow f)
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            up.Pin(s);
            Uplink.NoConnReset(s);
            s.Connect(new IPEndPoint(IP4.ToAddress(f.Dst), f.DstPort));
            f.Direct = s;
            var t = new Thread(delegate() { DirectLoop(f, s); });
            t.IsBackground = true;
            t.Name = "normal path";
            t.Start();
        }

        void Up(Flow f, byte[] b, int at, int len)
        {
            long now = Stopwatch.GetTimestamp();
            f.LastUp = now;
            f.UpPackets++;
            if (f.Relay == null)
            {
                try { if (f.Direct != null) f.Direct.Send(b, at, len, SocketFlags.None); }
                catch (Exception) { }
                return;
            }
            if (!f.Opened && f.OpenTries < 30 && (now - f.OpenSent) * 1000 / Stopwatch.Frequency > 300) SendOpen(f);
            var pkt = new byte[Wire.HeaderLen + len];
            Wire.Header(pkt, Wire.Data, f.Session, ++f.Seq);
            Buffer.BlockCopy(b, at, pkt, Wire.HeaderLen, len);
            hub.Send(pkt, pkt.Length, f.Relay.End);
            if (SendTwice) hub.Send(pkt, pkt.Length, f.Relay.End);
        }

        // ---- packets back to the game

        void DirectLoop(Flow f, Socket s)
        {
            var buf = new byte[65536];
            s.ReceiveTimeout = 1000;
            while (running && !f.Closed)
            {
                int n;
                try { n = s.Receive(buf); }
                catch (SocketException) { continue; }
                catch (ObjectDisposedException) { break; }
                f.LastDown = Stopwatch.GetTimestamp();
                f.DownPackets++;
                Down(f, buf, 0, n);
            }
        }

        void FromRelay(ulong sessionId, uint seq, byte[] b, int at, int len)
        {
            Flow f;
            lock (gate) if (!bySession.TryGetValue(sessionId, out f)) return;
            if (f.Closed || !f.Dedup.Accept(seq)) return;
            f.Opened = true;
            f.LastDown = Stopwatch.GetTimestamp();
            f.DownPackets++;
            Down(f, b, at, len);
        }

        void OnAnswer(ulong sessionId, bool opened, string text)
        {
            Flow f;
            lock (gate) if (!bySession.TryGetValue(sessionId, out f)) return;
            if (opened) { f.Opened = true; return; }
            if (f.Refused != null) return;
            f.Refused = text;
            log(f.Relay.Name + " turned down a connection: " + text + ". It goes the normal way instead.");
            if (f.DownPackets == 0)
            {
                lock (gate) bySession.Remove(sessionId);
                f.Relay = null;
                OpenDirect(f);
            }
        }

        void Down(Flow f, byte[] data, int at, int len)
        {
            int total = 28 + len;
            var p = new byte[total];
            p[0] = 0x45;
            p[2] = (byte)(total >> 8); p[3] = (byte)total;
            int id = Interlocked.Increment(ref ipId);
            p[4] = (byte)(id >> 8); p[5] = (byte)id;
            p[8] = 64;
            p[9] = 17;
            IP4.Put(p, 12, f.Dst);
            IP4.Put(p, 16, f.Src);
            ushort ipSum = IP4.Checksum(p, 0, 20, 0);
            p[10] = (byte)(ipSum >> 8); p[11] = (byte)ipSum;
            int ulen = 8 + len;
            p[20] = (byte)(f.DstPort >> 8); p[21] = (byte)f.DstPort;
            p[22] = (byte)(f.SrcPort >> 8); p[23] = (byte)f.SrcPort;
            p[24] = (byte)(ulen >> 8); p[25] = (byte)ulen;
            Buffer.BlockCopy(data, at, p, 28, len);
            uint pseudo = (f.Dst >> 16) + (f.Dst & 0xFFFF) + (f.Src >> 16) + (f.Src & 0xFFFF) + 17u + (uint)ulen;
            ushort sum = IP4.Checksum(p, 20, ulen, pseudo);
            if (sum == 0) sum = 0xFFFF;
            p[26] = (byte)(sum >> 8); p[27] = (byte)sum;
            Inject(p, total);
        }

        void Echo(byte[] b, int ihl, int n, uint src, uint dst)
        {
            var copy = new byte[n - ihl];
            Buffer.BlockCopy(b, ihl, copy, 0, copy.Length);
            ThreadPool.QueueUserWorkItem(delegate
            {
                if (pinger == null || !pinger.Echo(dst, 1000).HasValue) return;
                int total = 20 + copy.Length;
                var p = new byte[total];
                p[0] = 0x45;
                p[2] = (byte)(total >> 8); p[3] = (byte)total;
                p[8] = 64;
                p[9] = 1;
                IP4.Put(p, 12, dst);
                IP4.Put(p, 16, src);
                ushort ipSum = IP4.Checksum(p, 0, 20, 0);
                p[10] = (byte)(ipSum >> 8); p[11] = (byte)ipSum;
                Buffer.BlockCopy(copy, 0, p, 20, copy.Length);
                p[20] = 0; // echo reply
                p[22] = 0; p[23] = 0;
                ushort sum = IP4.Checksum(p, 20, copy.Length, 0);
                p[22] = (byte)(sum >> 8); p[23] = (byte)sum;
                Inject(p, total);
            });
        }

        void Inject(byte[] p, int n)
        {
            lock (sendLock)
            {
                if (!running || session == IntPtr.Zero) return;
                IntPtr at = Native.WintunAllocateSendPacket(session, (uint)n);
                if (at == IntPtr.Zero) return; // ring full: drop, like a busy network would
                Marshal.Copy(p, 0, at, n);
                Native.WintunSendPacket(session, at);
            }
        }

        // ---- upkeep

        void KeepLoop()
        {
            while (running)
            {
                Thread.Sleep(1000);
                long now = Stopwatch.GetTimestamp();
                List<Flow> idle;
                lock (gate)
                    idle = flows.Values.Where(f => (now - Math.Max(f.LastUp, f.LastDown)) / Stopwatch.Frequency > 30).ToList();
                foreach (var f in idle) Close(f, true);
            }
        }

        void Close(Flow f, bool tellRelay)
        {
            f.Closed = true;
            lock (gate)
            {
                ulong key = ((ulong)f.Dst << 32) | ((ulong)(uint)f.SrcPort << 16) | (uint)f.DstPort;
                Flow cur;
                if (flows.TryGetValue(key, out cur) && cur == f) flows.Remove(key);
                if (f.Session != 0) bySession.Remove(f.Session);
            }
            if (f.Direct != null) try { f.Direct.Close(); } catch (Exception) { }
            if (tellRelay && f.Relay != null && f.Opened)
            {
                var b = new byte[Wire.HeaderLen];
                Wire.Header(b, Wire.Close, f.Session, 0);
                hub.Send(b, b.Length, f.Relay.End);
            }
        }

        public void Dispose()
        {
            if (adapter == IntPtr.Zero) return;
            running = false;
            foreach (var f in Flows()) Close(f, true);
            List<uint> out1;
            lock (gate) { out1 = bypass.Keys.ToList(); bypass.Clear(); routes.Clear(); }
            foreach (uint ip in out1)
            {
                Routes.Change(false, up.Luid, new Prefix(ip, 32), up.Gateway);
                Routes.Remember(up.Luid, new Prefix(ip, 32), up.Gateway, false);
            }
            if (reader != null) reader.Join(2000);
            lock (sendLock)
            {
                if (session != IntPtr.Zero) { Native.WintunEndSession(session); session = IntPtr.Zero; }
            }
            Native.WintunCloseAdapter(adapter);
            adapter = IntPtr.Zero;
            if (hub.OnData == (Action<ulong, uint, byte[], int, int>)FromRelay) hub.OnData = null;
            hub.OnAnswer = null;
            log("Riftline is off. Games use their normal path again.");
        }
    }

    // ------------------------------------------------------------------ checking the home connection

    class HomeResult
    {
        public bool WiFi;
        public string WiFiInfo = "";
        public PathStats Router;
        public double? IdleMs, DownMs, UpMs;
        public double DownMbps, UpMbps;
        public string BusyApp;
        public double BusyMBps;
        public bool BusyUploading;
        public DateTime When = DateTime.Now;
        public bool LoadTested;
    }

    static class HomeCheck
    {
        public static HomeResult Run(Uplink up, Pinger pinger, bool load, Func<HomeResult, bool> busyApps)
        {
            var h = new HomeResult();
            h.WiFi = up != null && up.WiFi;
            if (h.WiFi) h.WiFiInfo = WiFiInfo();
            if (up != null) h.Router = PathStats.From(pinger.EchoMany(up.Gateway, 30, 100, 1000));
            busyApps(h);
            if (load) BusyLine(pinger, h);
            return h;
        }

        static string WiFiInfo()
        {
            try
            {
                var psi = new ProcessStartInfo("netsh", "wlan show interfaces");
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.CreateNoWindow = true;
                string text;
                using (var p = Process.Start(psi)) { text = p.StandardOutput.ReadToEnd(); p.WaitForExit(3000); }
                var signal = Regex.Match(text, @"^\s*Signal\s*:\s*(\d+)%", RegexOptions.Multiline);
                var band = Regex.Match(text, @"^\s*Band\s*:\s*(.+)$", RegexOptions.Multiline);
                var radio = Regex.Match(text, @"^\s*Radio type\s*:\s*(.+)$", RegexOptions.Multiline);
                var parts = new List<string>();
                if (band.Success) parts.Add(band.Groups[1].Value.Trim());
                else if (radio.Success) parts.Add(radio.Groups[1].Value.Trim());
                if (signal.Success) parts.Add("signal " + signal.Groups[1].Value + "%");
                return string.Join(", ", parts);
            }
            catch (Exception) { return ""; }
        }

        // Ping while the line is full, downloading and then uploading.
        static void BusyLine(Pinger pinger, HomeResult h)
        {
            const uint target = 0x01010101; // 1.1.1.1
            h.LoadTested = true;
            h.IdleMs = Median(pinger.EchoMany(target, 20, 100, 1000));
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            ServicePointManager.DefaultConnectionLimit = Math.Max(ServicePointManager.DefaultConnectionLimit, 16);
            h.DownMs = UnderLoad(pinger, target, true, out h.DownMbps);
            h.UpMs = UnderLoad(pinger, target, false, out h.UpMbps);
        }

        static double? UnderLoad(Pinger pinger, uint target, bool download, out double mbps)
        {
            long bytes = 0;
            const long cap = 150L * 1000 * 1000;
            var stop = new ManualResetEvent(false);
            var workers = new List<Thread>();
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 4; i++)
            {
                var t = new Thread(delegate()
                {
                    var buf = new byte[65536];
                    new Random().NextBytes(buf);
                    while (!stop.WaitOne(0) && Interlocked.Read(ref bytes) < cap)
                    {
                        try
                        {
                            if (download)
                            {
                                var req = (HttpWebRequest)WebRequest.Create("https://speed.cloudflare.com/__down?bytes=50000000");
                                req.Timeout = 8000;
                                using (var resp = req.GetResponse())
                                using (var s = resp.GetResponseStream())
                                {
                                    int n;
                                    while (!stop.WaitOne(0) && (n = s.Read(buf, 0, buf.Length)) > 0)
                                        if (Interlocked.Add(ref bytes, n) >= cap) break;
                                }
                            }
                            else
                            {
                                var req = (HttpWebRequest)WebRequest.Create("https://speed.cloudflare.com/__up");
                                req.Method = "POST";
                                req.Timeout = 8000;
                                req.AllowWriteStreamBuffering = false;
                                req.ContentLength = 25 * 1000 * 1000;
                                req.ContentType = "application/octet-stream";
                                using (var s = req.GetRequestStream())
                                {
                                    long sent = 0;
                                    while (!stop.WaitOne(0) && sent < req.ContentLength)
                                    {
                                        int n = (int)Math.Min(buf.Length, req.ContentLength - sent);
                                        s.Write(buf, 0, n);
                                        sent += n;
                                        if (Interlocked.Add(ref bytes, n) >= cap) break;
                                    }
                                }
                                if (!stop.WaitOne(0)) using (req.GetResponse()) { }
                            }
                        }
                        catch (Exception) { if (stop.WaitOne(300)) break; }
                    }
                });
                t.IsBackground = true;
                t.Start();
                workers.Add(t);
            }
            Thread.Sleep(1500); // let the line fill up
            var rtts = pinger.EchoMany(target, 40, 100, 1000);
            stop.Set();
            double secs = sw.Elapsed.TotalSeconds;
            foreach (var t in workers) t.Join(3000);
            mbps = Interlocked.Read(ref bytes) * 8 / 1e6 / Math.Max(1, secs);
            return Median(rtts);
        }

        static double? Median(List<double?> rtts)
        {
            var s = PathStats.From(rtts);
            return s == null ? (double?)null : s.Ping;
        }
    }

    // ------------------------------------------------------------------ what to tell the player

    class Verdict
    {
        public string Head = "", Advice = "";
        public bool Good, Bad;
    }

    // ------------------------------------------------------------------ window

    class MainForm : Form
    {
        static readonly Color HintColor = Color.FromArgb(96, 96, 96);
        static readonly Color GoodColor = Color.FromArgb(16, 124, 16);
        static readonly Color WarnColor = Color.FromArgb(196, 43, 28);

        readonly float scale;
        readonly int contentWidth;
        readonly Font titleFont, sectionFont, smallFont, boldFont, headFont;
        readonly Label gameLabel, serverLabel, statusLabel, verdictLabel, adviceLabel, homeLabel, setupLabel;
        readonly Button toggleButton, addRelayButton, removeRelayButton, checkButton, closeButton;
        readonly LinkLabel gamesLink, relayHelpLink, logLink;
        readonly CheckBox twiceBox, loadBox;
        readonly ListView list;
        readonly System.Windows.Forms.Timer timer;

        Uplink uplink;
        Pinger pinger;
        NetWatch watch;
        RelayHub hub;
        Racer racer;
        Tunnel tunnel;
        bool ready, switching, homeBusy;
        volatile bool closing;
        string startProblem;

        readonly object state = new object();
        Chooser chooser = new Chooser();
        RaceResult race;
        GameDef game;
        int gamePid;
        uint server;
        int serverPort;
        bool inMatch;
        DateTime serverActive = DateTime.MinValue;
        Dictionary<ulong, long> lastPackets = new Dictionary<ulong, long>();
        DateTime lastSample = DateTime.MinValue;
        readonly Queue<KeyValuePair<DateTime, Dictionary<int, long[]>>> traffic =
            new Queue<KeyValuePair<DateTime, Dictionary<int, long[]>>>();
        HomeResult home;
        int ticks;
        readonly HashSet<uint> learning = new HashSet<uint>();

        int S(int px) { return (int)Math.Round(px * scale); }

        public MainForm()
        {
            scale = Native.SystemDpi() / 96f;
            contentWidth = S(660);
            Settings.Load();

            Font = SystemFonts.MessageBoxFont;
            titleFont = new Font(Font.FontFamily, Font.SizeInPoints * 1.6f, FontStyle.Bold);
            sectionFont = new Font(Font.FontFamily, Font.SizeInPoints * 1.05f, FontStyle.Bold);
            headFont = new Font(Font.FontFamily, Font.SizeInPoints * 1.2f, FontStyle.Bold);
            smallFont = new Font(Font.FontFamily, Font.SizeInPoints * 0.92f);
            boldFont = new Font(Font, FontStyle.Bold);

            Text = "Riftline";
            Icon = Icons.MakeMultiSize();
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            BackColor = SystemColors.Window;

            var root = new TableLayoutPanel();
            root.ColumnCount = 1;
            root.AutoSize = true;
            root.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            root.Padding = new Padding(S(22), S(14), S(22), S(14));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            AddLabel(root, "Riftline", titleFont, SystemColors.ControlText, 0);
            AddLabel(root, "Finds a faster path to your game server and sends only your game through it. " +
                           "When no path can help, it tells you why.", null, HintColor, S(2));

            // ---- game
            var gameHead = new Label();
            gameHead.Text = "Your game";
            gameHead.Font = sectionFont;
            gameHead.AutoSize = true;
            gameHead.Margin = new Padding(0);
            gamesLink = new LinkLabel();
            gamesLink.Text = "Add or remove games";
            gamesLink.AutoSize = true;
            gamesLink.Margin = new Padding(S(12), S(2), 0, 0);
            gamesLink.LinkClicked += delegate { ShowGames(); };
            root.Controls.Add(MakeRow(S(16), gameHead, gamesLink));
            gameLabel = AddLabel(root, "", boldFont, SystemColors.ControlText, S(4));
            serverLabel = AddLabel(root, "", null, SystemColors.ControlText, S(2));

            // ---- switch
            toggleButton = new Button();
            toggleButton.Text = "Lower my ping";
            toggleButton.Font = boldFont;
            toggleButton.UseVisualStyleBackColor = true;
            toggleButton.Size = new Size(Math.Max(S(150), TextRenderer.MeasureText("Lower my ping", boldFont).Width + S(40)), S(38));
            toggleButton.Margin = new Padding(0, 0, S(14), 0);
            toggleButton.Click += delegate { Toggle(); };
            statusLabel = new Label();
            statusLabel.AutoSize = true;
            statusLabel.MaximumSize = new Size(contentWidth - toggleButton.Width - S(20), 0);
            statusLabel.Anchor = AnchorStyles.Left;
            root.Controls.Add(MakeRow(S(16), toggleButton, statusLabel));

            verdictLabel = AddLabel(root, "", headFont, SystemColors.ControlText, S(14));
            adviceLabel = AddLabel(root, "", null, SystemColors.ControlText, S(4));

            // ---- paths
            AddLabel(root, "Paths to the server", sectionFont, SystemColors.ControlText, S(16));
            list = new ListView();
            list.View = View.Details;
            list.FullRowSelect = true;
            list.HideSelection = false;
            list.MultiSelect = false;
            list.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            list.Size = new Size(contentWidth, S(118));
            list.Margin = new Padding(0, S(6), 0, 0);
            AddColumn("Path", 150, HorizontalAlignment.Left);
            AddColumn("Through", 168, HorizontalAlignment.Left);
            AddColumn("Ping", 62, HorizontalAlignment.Right);
            AddColumn("Jitter", 62, HorizontalAlignment.Right);
            AddColumn("Lost", 56, HorizontalAlignment.Right);
            AddColumn("", 140, HorizontalAlignment.Left);
            list.SelectedIndexChanged += delegate { UpdateButtons(); };
            root.Controls.Add(list);
            AddLabel(root, "Ping to the game server along each path, timed every few seconds while the game runs. " +
                           "Lower is better. Jitter is how much the ping wobbles.", smallFont, HintColor, S(6));

            addRelayButton = MakeButton("Add a relay...");
            addRelayButton.Margin = new Padding(0, 0, S(8), 0);
            addRelayButton.Click += delegate { AddRelay(); };
            removeRelayButton = MakeButton("Remove relay");
            removeRelayButton.Margin = new Padding(0, 0, S(14), 0);
            removeRelayButton.Click += delegate { RemoveRelay(); };
            relayHelpLink = new LinkLabel();
            relayHelpLink.Text = "How to get a free relay";
            relayHelpLink.AutoSize = true;
            relayHelpLink.Anchor = AnchorStyles.Left;
            relayHelpLink.LinkClicked += delegate { OpenUrl(Program.Website + "#get-a-free-relay"); };
            var shareLink = new LinkLabel();
            shareLink.Text = "Share my connection...";
            shareLink.AutoSize = true;
            shareLink.Anchor = AnchorStyles.Left;
            shareLink.Margin = new Padding(S(14), 0, 0, 0);
            shareLink.LinkClicked += delegate { using (var d = new ShareDialog(Font, scale)) d.ShowDialog(this); };
            root.Controls.Add(MakeRow(S(10), addRelayButton, removeRelayButton, relayHelpLink, shareLink));

            twiceBox = new CheckBox();
            twiceBox.Text = "Send every packet twice (fewer lag spikes on a line that drops packets, uses twice the data)";
            twiceBox.AutoSize = true;
            twiceBox.Checked = Settings.SendTwice;
            twiceBox.Margin = new Padding(0, S(8), 0, 0);
            twiceBox.CheckedChanged += delegate
            {
                Settings.SendTwice = twiceBox.Checked;
                Settings.Save();
                if (tunnel != null) tunnel.SendTwice = twiceBox.Checked;
            };
            root.Controls.Add(twiceBox);

            // ---- home
            AddLabel(root, "Your connection", sectionFont, SystemColors.ControlText, S(16));
            AddLabel(root, "Lag that starts at home can't be fixed by any path. This checks your router, " +
                           "Wi-Fi and what else is using the connection.", null, HintColor, S(2));
            checkButton = MakeButton("Check my connection");
            checkButton.Margin = new Padding(0, 0, S(14), 0);
            checkButton.Click += delegate { CheckHome(); };
            loadBox = new CheckBox();
            loadBox.Text = "Include a busy-line test (uses up to 300 MB)";
            loadBox.AutoSize = true;
            loadBox.Anchor = AnchorStyles.Left;
            loadBox.Checked = Settings.LoadTest;
            loadBox.CheckedChanged += delegate { Settings.LoadTest = loadBox.Checked; Settings.Save(); };
            root.Controls.Add(MakeRow(S(8), checkButton, loadBox));
            homeLabel = AddLabel(root, "", null, SystemColors.ControlText, S(8));

            // ---- bottom
            closeButton = MakeButton("Close");
            closeButton.Margin = new Padding(0);
            closeButton.Click += delegate { Close(); };
            logLink = new LinkLabel();
            logLink.Text = "Show the log";
            logLink.AutoSize = true;
            logLink.Anchor = AnchorStyles.Left;
            logLink.LinkClicked += delegate
            {
                string path = Path.Combine(Settings.Dir, "log.txt");
                if (File.Exists(path)) OpenUrl(path);
            };
            var bottom = new TableLayoutPanel();
            bottom.ColumnCount = 3;
            bottom.RowCount = 1;
            bottom.AutoSize = true;
            bottom.MinimumSize = new Size(contentWidth, 0);
            bottom.Margin = new Padding(0, S(14), 0, 0);
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.Controls.Add(logLink, 0, 0);
            bottom.Controls.Add(closeButton, 2, 0);
            root.Controls.Add(bottom);
            setupLabel = AddLabel(root, "Riftline only changes how your game's traffic travels. It never touches the game " +
                                        "or its anti-cheat.", smallFont, HintColor, S(10));

            Controls.Add(root);
            CancelButton = closeButton;

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 1000;
            timer.Tick += delegate { Tick(); };

            Shown += delegate { StartServices(); };
            FormClosing += OnClosing;
            RefreshAll();
        }

        // ---------------------------------------------------------- layout helpers

        Label AddLabel(Control parent, string text, Font font, Color color, int top)
        {
            var l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.MaximumSize = new Size(contentWidth, 0);
            l.ForeColor = color;
            l.Margin = new Padding(0, top, 0, 0);
            if (font != null) l.Font = font;
            parent.Controls.Add(l);
            return l;
        }

        void AddColumn(string text, int width, HorizontalAlignment align)
        {
            var c = list.Columns.Add(text, S(width));
            c.TextAlign = align;
        }

        Button MakeButton(string text)
        {
            var b = new Button();
            b.Text = text;
            b.UseVisualStyleBackColor = true;
            b.Size = new Size(Math.Max(S(92), TextRenderer.MeasureText(text, Font).Width + S(30)), S(32));
            return b;
        }

        TableLayoutPanel MakeRow(int top, params Control[] items)
        {
            var row = new TableLayoutPanel();
            row.ColumnCount = items.Length;
            row.RowCount = 1;
            row.AutoSize = true;
            row.Margin = new Padding(0, top, 0, 0);
            for (int i = 0; i < items.Length; i++) row.Controls.Add(items[i], i, 0);
            return row;
        }

        static void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception) { }
        }

        // ---------------------------------------------------------- start and stop

        void StartServices()
        {
            gameLabel.Text = "Getting ready...";
            var t = new Thread(delegate()
            {
                string problem = null;
                try
                {
                    Routes.CleanUpLeftovers();
                    uplink = Uplink.Find();
                    if (uplink == null) problem = "This PC isn't connected to the internet.";
                    pinger = new Pinger(uplink);
                    watch = new NetWatch();
                    if (!watch.Start())
                    {
                        Log.Write("Network events: " + watch.Error);
                        if (problem == null)
                            problem = Program.IsAdmin()
                                ? "Windows didn't let Riftline watch network traffic (" + watch.Error + ")."
                                : "Riftline needs administrator permission. Close it and open it again, then click Yes when Windows asks.";
                    }
                    hub = new RelayHub();
                    racer = new Racer(pinger, hub);
                    foreach (var r in Settings.Relays) r.Resolve();
                    Log.Write("Riftline " + Program.Version + " started. Connection: " + (uplink != null ? uplink.ToString() : "none"));
                    foreach (var g in Settings.Games.ToList()) Ripe.RoutesFor(g); // fill the cache
                }
                catch (Exception ex) { problem = ex.Message; }
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        startProblem = problem;
                        ready = true;
                        timer.Start();
                        var rt = new Thread(RaceLoop);
                        rt.IsBackground = true;
                        rt.Name = "race";
                        rt.Start();
                        Tick();
                    });
                }
                catch (Exception) { }
            });
            t.IsBackground = true;
            t.Start();
        }

        void OnClosing(object sender, FormClosingEventArgs e)
        {
            if (tunnel != null && tunnel.Running)
            {
                string busy = MatchThroughRelay();
                if (busy != null && MessageBox.Show(this, "A match is going through " + busy + " right now. Closing Riftline " +
                        "will probably disconnect you from it.\n\nClose anyway?", "Riftline",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
            }
            closing = true;
            timer.Stop();
            if (tunnel != null) { tunnel.Dispose(); tunnel = null; }
            if (watch != null) watch.Dispose();
            if (hub != null) hub.Dispose();
            if (pinger != null) pinger.Dispose();
            Share.End();
        }

        // ---------------------------------------------------------- the loop

        void RaceLoop()
        {
            DateTime relayPing = DateTime.MinValue;
            while (!closing)
            {
                uint target;
                bool running;
                lock (state) { target = server; running = gamePid != 0; }
                List<Relay> relays;
                lock (Settings.Gate) relays = Settings.Relays.ToList();
                if (running && target != 0 && pinger != null)
                {
                    RaceResult r = null;
                    try { r = racer.Run(target, relays); }
                    catch (Exception ex) { Log.Write("Timing failed: " + ex.Message); }
                    lock (state)
                    {
                        if (r != null && r.Server == server)
                        {
                            race = r;
                            Relay before = chooser.Current;
                            bool decided = chooser.Decided;
                            chooser.Feed(r);
                            if (!decided || before != chooser.Current)
                                Log.Write("New matches will go through " + (chooser.Current != null ? chooser.Current.Name : "the normal path") + ".");
                        }
                    }
                    Nap(4000);
                }
                else
                {
                    if (relays.Count > 0 && (DateTime.Now - relayPing).TotalSeconds > 15 && hub != null)
                    {
                        foreach (var r in relays)
                        {
                            if (r.End == null) r.Resolve();
                            r.Self = PathStats.From(hub.Probe(r, 4, 100, 1000));
                        }
                        relayPing = DateTime.Now;
                    }
                    Nap(1000);
                }
            }
        }

        void Nap(int ms)
        {
            for (int i = 0; i < ms / 100 && !closing; i++) Thread.Sleep(100);
        }

        void Tick()
        {
            if (!ready || closing) return;
            ticks++;
            if (watch != null) DetectGame();
            SampleTraffic();
            if (tunnel != null) TunnelUpkeep();
            RefreshAll();
        }

        void DetectGame()
        {
            if (ticks % 2 == 1 || game == null)
            {
                GameDef found = null;
                int pid = 0;
                foreach (var g in Settings.Games.ToList())
                {
                    foreach (string exe in g.Exes)
                    {
                        Process[] ps;
                        try { ps = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)); }
                        catch (Exception) { continue; }
                        if (ps.Length > 0 && pid == 0) { found = g; pid = ps[0].Id; }
                        foreach (var p in ps) p.Dispose();
                    }
                    if (pid != 0) break;
                }
                lock (state)
                {
                    if (pid != gamePid)
                    {
                        if (pid != 0) Log.Write(found.Name + " started.");
                        else if (game != null) Log.Write(game.Name + " closed.");
                        gamePid = pid;
                        game = found;
                        lastPackets.Clear();
                        inMatch = false;
                        if (found != null && server == 0)
                        {
                            string last;
                            if (Settings.LastServer.TryGetValue(found.Name, out last))
                            {
                                string[] f = last.Split(':');
                                uint ip;
                                int port;
                                if (f.Length == 2 && IP4.TryParse(f[0], out ip) && int.TryParse(f[1], out port)) { server = ip; serverPort = port; }
                            }
                        }
                    }
                }
                watch.SetWatched(pid != 0 ? new[] { pid } : new int[0]);
            }
            if (gamePid == 0) return;

            DateTime now = DateTime.Now;
            double dt = lastSample == DateTime.MinValue ? 0 : (now - lastSample).TotalSeconds;
            lastSample = now;
            var counts = new Dictionary<ulong, long>();
            NetWatch.Remote best = null;
            double bestRate = 0;
            foreach (var r in watch.RemotesOf(gamePid))
            {
                ulong key = ((ulong)r.Ip << 16) | (uint)r.Port;
                counts[key] = r.Packets;
                long prev;
                if (dt <= 0 || !lastPackets.TryGetValue(key, out prev)) continue;
                double rate = (r.Packets - prev) / dt;
                if (rate > bestRate) { bestRate = rate; best = r; }
            }
            lastPackets = counts;
            if (best != null && bestRate >= 15) // a match streams dozens of packets a second
            {
                if (best.Ip != server || !inMatch) OnMatch(best.Ip, best.Port);
                serverActive = now;
            }
            else if (inMatch && (now - serverActive).TotalSeconds > 20)
            {
                inMatch = false;
                Log.Write("The match on " + IP4.Text(server) + " ended.");
            }
        }

        void OnMatch(uint ip, int port)
        {
            bool fresh;
            lock (state)
            {
                fresh = ip != server;
                server = ip;
                serverPort = port;
                inMatch = true;
                if (fresh)
                {
                    race = null;
                    chooser = new Chooser();
                }
            }
            string via = "the normal path";
            if (tunnel != null)
            {
                var f = tunnel.Flows().FirstOrDefault(x => x.Dst == ip && !x.Closed);
                if (f != null) via = f.PathName;
            }
            Log.Write("A match started on " + IP4.Text(ip) + ":" + port + " (through " + via + ").");
            var g = game;
            if (g != null)
            {
                Settings.LastServer[g.Name] = IP4.Text(ip) + ":" + port;
                Settings.Save();
                Learn(g, ip);
            }
        }

        // Makes sure a server's address range is in the game's list, so later matches can be rerouted.
        void Learn(GameDef g, uint ip)
        {
            lock (learning) { if (learning.Contains(ip)) return; learning.Add(ip); }
            var t = new Thread(delegate()
            {
                try
                {
                    if (Ripe.RoutesFor(g).Any(p => p.Contains(ip))) return;
                    int asn = Ripe.AsnOf(ip);
                    lock (Settings.Gate)
                    {
                        if (asn > 0 && !Ripe.IsCloud(asn)) { if (!g.Asns.Contains(asn)) g.Asns.Add(asn); }
                        else g.Learned.Add(new Prefix(ip, 24));
                    }
                    Settings.Save();
                    Log.Write(g.Name + " uses " + IP4.Text(ip) + (asn > 0 ? " (network AS" + asn + ")" : "") + ". Added its address range.");
                    var tun = tunnel;
                    if (tun != null && tun.Running)
                    {
                        tun.KeepDirect(ip);
                        tun.AddRoutes(Ripe.RoutesFor(g));
                    }
                }
                catch (Exception ex) { Log.Write("Couldn't look up " + IP4.Text(ip) + ": " + ex.Message); }
                finally { lock (learning) learning.Remove(ip); }
            });
            t.IsBackground = true;
            t.Start();
        }

        void SampleTraffic()
        {
            if (watch == null) return;
            traffic.Enqueue(new KeyValuePair<DateTime, Dictionary<int, long[]>>(DateTime.Now, watch.Traffic()));
            while (traffic.Count > 6) traffic.Dequeue();
        }

        // The app (other than the game) moving the most data over the last few seconds.
        bool FindBusyApp(HomeResult h)
        {
            KeyValuePair<DateTime, Dictionary<int, long[]>>[] s;
            int pid;
            lock (state) pid = gamePid;
            s = traffic.ToArray();
            if (s.Length < 2) return false;
            var a = s[0];
            var b = s[s.Length - 1];
            double secs = (b.Key - a.Key).TotalSeconds;
            if (secs <= 0) return false;
            int self = Process.GetCurrentProcess().Id;
            int bestPid = 0;
            double bestRate = 0;
            bool upload = false;
            foreach (var kv in b.Value)
            {
                if (kv.Key == pid || kv.Key == self) continue;
                long[] old;
                if (!a.Value.TryGetValue(kv.Key, out old)) old = new long[2];
                double down = (kv.Value[0] - old[0]) / secs, upr = (kv.Value[1] - old[1]) / secs;
                double weighted = Math.Max(down, upr * 4); // uploads hurt games more
                if (weighted > bestRate) { bestRate = weighted; bestPid = kv.Key; upload = upr * 4 > down; }
            }
            if (bestPid == 0 || bestRate < 1500000) return false;
            h.BusyApp = AppName(bestPid);
            h.BusyUploading = upload;
            h.BusyMBps = upload ? bestRate / 4 / 1e6 : bestRate / 1e6;
            return true;
        }

        static string AppName(int pid)
        {
            if (pid == 4) return "Windows";
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    if (p.ProcessName.Equals("svchost", StringComparison.OrdinalIgnoreCase)) return "A Windows service (often Windows Update)";
                    try
                    {
                        string d = p.MainModule.FileVersionInfo.FileDescription;
                        if (!string.IsNullOrWhiteSpace(d)) return d.Trim();
                    }
                    catch (Exception) { }
                    return p.ProcessName;
                }
            }
            catch (Exception) { return "Another app"; }
        }

        void TunnelUpkeep()
        {
            foreach (uint ip in tunnel.KeptDirect())
            {
                bool stillPlaying;
                lock (state) stillPlaying = inMatch && ip == server;
                if (!stillPlaying) tunnel.ReleaseDirect(ip);
            }
        }

        // ---------------------------------------------------------- the switch

        void Toggle()
        {
            if (switching) return;
            if (tunnel != null) { TurnOff(); return; }
            if (startProblem != null) { MessageBox.Show(this, startProblem, "Riftline", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            if (Settings.Relays.Count == 0)
            {
                MessageBox.Show(this, "Add a relay first. A relay is a small program on a server near the game servers; " +
                                "your game's traffic can take a faster path through it.\n\nYou can set one up for free: " +
                                "click \"How to get a free relay\".", "Riftline", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            switching = true;
            RefreshAll();
            var t = new Thread(delegate()
            {
                Tunnel tun = null;
                string error = null;
                try
                {
                    tun = new Tunnel(uplink, hub, pinger, Log.Write);
                    tun.Choose = ChoosePath;
                    tun.SendTwice = Settings.SendTwice;
                    lock (Settings.Gate) tun.RelayEnds = Settings.Relays.Where(r => r.End != null).Select(r => r.End).ToList();
                    tun.Start();
                    uint live;
                    bool playing;
                    lock (state) { live = server; playing = inMatch; }
                    if (playing && live != 0) tun.KeepDirect(live);
                    var all = new List<Prefix>();
                    foreach (var g in Settings.Games.ToList()) all.AddRange(Ripe.RoutesFor(g));
                    int n = tun.AddRoutes(all);
                    Log.Write("Riftline is on: " + n + " game-server address ranges go through the adapter.");
                }
                catch (DllNotFoundException) { error = "Riftline couldn't load its network driver (wintun.dll). Download Riftline.exe again."; }
                catch (Exception ex) { error = "Riftline couldn't turn on: " + ex.Message; }
                if (error != null && tun != null) { try { tun.Dispose(); } catch (Exception) { } tun = null; }
                if (error != null) Log.Write(error);
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        switching = false;
                        if (closing) { if (tun != null) tun.Dispose(); return; }
                        tunnel = tun;
                        if (error != null) MessageBox.Show(this, error, "Riftline", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        RefreshAll();
                    });
                }
                catch (Exception) { if (tun != null) tun.Dispose(); }
            });
            t.IsBackground = true;
            t.Start();
        }

        void TurnOff()
        {
            string busy = MatchThroughRelay();
            if (busy != null && MessageBox.Show(this, "A match is going through " + busy + " right now. Turning Riftline off " +
                    "will probably disconnect you from it.\n\nTurn off anyway?", "Riftline",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            var tun = tunnel;
            tunnel = null;
            switching = true;
            RefreshAll();
            var t = new Thread(delegate()
            {
                try { tun.Dispose(); } catch (Exception ex) { Log.Write("Turning off: " + ex.Message); }
                try { BeginInvoke((MethodInvoker)delegate { switching = false; RefreshAll(); }); } catch (Exception) { }
            });
            t.IsBackground = true;
            t.Start();
        }

        Relay ChoosePath(uint dst)
        {
            lock (state)
            {
                var c = chooser.Current;
                return c != null && c.Alive && c.End != null ? c : null;
            }
        }

        // The relay a match is using right now, or null.
        string MatchThroughRelay()
        {
            if (tunnel == null) return null;
            long now = Stopwatch.GetTimestamp();
            var f = tunnel.Flows().Where(x => x.Relay != null && !x.Closed && x.DownPackets > 50 &&
                                              (now - x.LastDown) < 5 * Stopwatch.Frequency)
                          .OrderByDescending(x => x.DownPackets).FirstOrDefault();
            return f != null ? f.Relay.Name : null;
        }

        // ---------------------------------------------------------- relays and games

        void AddRelay()
        {
            using (var d = new RelayDialog(Font, scale, hub))
            {
                if (d.ShowDialog(this) != DialogResult.OK || d.Result == null) return;
                lock (Settings.Gate) Settings.Relays.Add(d.Result);
                Settings.Save();
                Log.Write("Added relay " + d.Result.Name + " (" + d.Result.Host + ":" + d.Result.Port + ").");
                if (tunnel != null && d.Result.End != null) tunnel.RelayEnds.Add(d.Result.End);
                lock (state) chooser = new Chooser();
                RefreshAll();
            }
        }

        void RemoveRelay()
        {
            var r = list.SelectedItems.Count > 0 ? list.SelectedItems[0].Tag as Relay : null;
            if (r == null) return;
            if (MessageBox.Show(this, "Remove " + r.Name + " (" + r.Host + ")?", "Riftline", MessageBoxButtons.YesNo,
                                MessageBoxIcon.Question) != DialogResult.Yes) return;
            lock (Settings.Gate) Settings.Relays.Remove(r);
            Settings.Save();
            lock (state) { chooser = new Chooser(); if (race != null) race.Via.Remove(r); }
            RefreshAll();
        }

        void ShowGames()
        {
            using (var d = new GamesDialog(Font, scale, watch))
            {
                d.ShowDialog(this);
                lock (state) game = null; // detect again
                Settings.Save();
                foreach (var g in Settings.Games.ToList())
                {
                    var gg = g;
                    if (tunnel != null)
                    {
                        var tun = tunnel;
                        var t = new Thread(delegate() { tun.AddRoutes(Ripe.RoutesFor(gg)); });
                        t.IsBackground = true;
                        t.Start();
                    }
                }
                RefreshAll();
            }
        }

        // ---------------------------------------------------------- home check

        void CheckHome()
        {
            if (homeBusy || pinger == null) return;
            homeBusy = true;
            bool load = loadBox.Checked;
            homeLabel.ForeColor = HintColor;
            homeLabel.Text = load ? "Checking... the busy-line test takes about 15 seconds." : "Checking... this takes about 3 seconds.";
            UpdateButtons();
            var t = new Thread(delegate()
            {
                HomeResult h = null;
                try { h = HomeCheck.Run(uplink, pinger, load, FindBusyApp); }
                catch (Exception ex) { Log.Write("Home check failed: " + ex.Message); }
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        homeBusy = false;
                        home = h;
                        if (h != null) Log.Write("Home check: " + HomeText(h).Replace(Environment.NewLine, " "));
                        RefreshAll();
                    });
                }
                catch (Exception) { }
            });
            t.IsBackground = true;
            t.Start();
        }

        static string Ms(double v) { return Math.Round(v).ToString(CultureInfo.InvariantCulture) + " ms"; }

        string HomeText(HomeResult h)
        {
            var lines = new List<string>();
            string link = h.WiFi ? "Wi-Fi" + (h.WiFiInfo.Length > 0 ? " (" + h.WiFiInfo + ")" : "") : "a cable";
            if (h.Router != null)
                lines.Add("To your router over " + link + ": " + Ms(h.Router.Ping) + ", jitter " + Ms(h.Router.Jitter) + ", " +
                          Math.Round(h.Router.Loss) + "% lost.");
            else lines.Add("Your router didn't answer pings, so the link to it couldn't be timed.");
            if (h.BusyApp != null)
                lines.Add(h.BusyApp + " is " + (h.BusyUploading ? "uploading" : "downloading") + " about " +
                          h.BusyMBps.ToString("0.0", CultureInfo.InvariantCulture) + " MB a second.");
            else lines.Add("Nothing else is using much of your connection.");
            if (h.LoadTested && h.IdleMs.HasValue)
            {
                string d = h.DownMs.HasValue ? "+" + Ms(Math.Max(0, h.DownMs.Value - h.IdleMs.Value)) + " while downloading at " +
                                               Math.Round(h.DownMbps) + " Mbit/s" : "no answer while downloading";
                string u = h.UpMs.HasValue ? "+" + Ms(Math.Max(0, h.UpMs.Value - h.IdleMs.Value)) + " while uploading at " +
                                             Math.Round(h.UpMbps) + " Mbit/s" : "no answer while uploading";
                lines.Add("Busy line: ping " + Ms(h.IdleMs.Value) + " when quiet, " + d + ", " + u + ".");
            }
            return string.Join(Environment.NewLine, lines);
        }

        double Bufferbloat(HomeResult h)
        {
            if (h == null || !h.LoadTested || !h.IdleMs.HasValue) return 0;
            double worst = 0;
            if (h.DownMs.HasValue) worst = Math.Max(worst, h.DownMs.Value - h.IdleMs.Value);
            if (h.UpMs.HasValue) worst = Math.Max(worst, h.UpMs.Value - h.IdleMs.Value);
            return worst;
        }

        // ---------------------------------------------------------- showing it

        Verdict Judge()
        {
            var v = new Verdict();
            GameDef g;
            int pid;
            uint srv;
            bool match;
            RaceResult r;
            Relay current;
            bool decided;
            lock (state) { g = game; pid = gamePid; srv = server; match = inMatch; r = race; current = chooser.Current; decided = chooser.Decided; }
            var h = home != null && (DateTime.Now - home.When).TotalMinutes < 15 ? home : null;
            int relays = Settings.Relays.Count;

            if (startProblem != null) { v.Head = "Riftline can't run yet."; v.Advice = startProblem; v.Bad = true; return v; }
            if (h != null)
            {
                bool shaky = h.Router != null && (h.Router.Loss >= 1 || h.Router.Jitter >= 10);
                if (shaky && h.WiFi)
                {
                    v.Head = "Your Wi-Fi is the weak spot."; v.Bad = true;
                    v.Advice = "Lag starts between your PC and your router, so no other path can fix it. Use a cable, or move closer to the router.";
                    return v;
                }
                if (shaky)
                {
                    v.Head = "The link to your router is unsteady."; v.Bad = true;
                    v.Advice = "Lag starts inside your home, so no other path can fix it. Check the cable and restart the router.";
                    return v;
                }
                if (h.BusyApp != null)
                {
                    v.Head = h.BusyApp + " is using your connection."; v.Bad = true;
                    v.Advice = "Pause it while you play. A full connection lags on every path.";
                    return v;
                }
                double bloat = Bufferbloat(h);
                if (bloat >= 40)
                {
                    v.Head = "Your connection lags when it's busy."; v.Bad = true;
                    v.Advice = "Ping rose by " + Ms(bloat) + " while the line was full. Turn on QoS or SQM in your router, " +
                               "or pause big downloads and uploads while you play.";
                    return v;
                }
            }
            if (pid == 0 && srv == 0)
            {
                v.Head = "Start your game and play a match.";
                v.Advice = "Riftline finds the game's server from its traffic, then times every path to it.";
                return v;
            }
            if (srv == 0)
            {
                v.Head = "Waiting for a match.";
                v.Advice = "When a match starts, Riftline finds the server and times every path to it.";
                return v;
            }
            if (pid == 0)
            {
                v.Head = "Start " + (g != null ? g.Name : "your game") + " to time the paths again.";
                v.Advice = "Paths are timed while the game runs.";
                return v;
            }
            if (r == null)
            {
                v.Head = "Timing the paths to the server...";
                v.Advice = "This takes a few seconds.";
                return v;
            }
            if (r.Target == 0)
            {
                v.Head = "This server can't be timed.";
                v.Advice = "It doesn't answer pings and neither do the routers in front of it, so Riftline can't compare paths to it.";
                return v;
            }
            if (r.Direct == null)
            {
                v.Head = "The normal path to the server isn't answering right now.";
                v.Advice = "If the game still plays fine, the server just stopped answering pings for a moment.";
                return v;
            }
            if (relays == 0)
            {
                v.Head = "Normal path: " + Ms(r.Direct.Ping) + " to the server.";
                v.Advice = "Add a relay to see whether a faster path exists. You can set one up for free: see \"How to get a free relay\".";
                return v;
            }
            if (decided && current != null)
            {
                PathStats via;
                r.Via.TryGetValue(current, out via);
                double saved = via != null ? r.Direct.Ping - via.Ping : 0;
                v.Good = true;
                if (saved >= 3)
                {
                    v.Head = "Faster through " + current.Name + ": about " + Ms(saved) + " less.";
                    v.Advice = "Your normal path takes a longer way to this server." +
                               (tunnel == null ? " Click Lower my ping to use the faster path." : "");
                }
                else
                {
                    v.Head = "Steadier through " + current.Name + ".";
                    v.Advice = "About the same ping, but fewer lost packets and less jitter." +
                               (tunnel == null ? " Click Lower my ping to use it." : "");
                }
                return v;
            }
            if (r.Via.Count == 0)
            {
                v.Head = "Your relays couldn't time this server.";
                v.Advice = string.Join(" ", r.Problems.Select(kv => kv.Key.Name + ": " + kv.Value + "."));
                return v;
            }
            v.Head = "Your normal path is already the fastest.";
            v.Advice = "None of your relays beat it for this server, so rerouting won't help. Don't pay for a ping booster either.";
            return v;
        }

        void RefreshAll()
        {
            GameDef g;
            int pid;
            uint srv;
            int port;
            bool match;
            RaceResult r;
            Relay current;
            lock (state) { g = game; pid = gamePid; srv = server; port = serverPort; match = inMatch; r = race; current = chooser.Current; }

            // game
            if (!ready) gameLabel.Text = "Getting ready...";
            else if (pid != 0) gameLabel.Text = g.Name + (match ? " is in a match." : " is running.");
            else
            {
                var names = Settings.Games.Select(x => x.Name).ToList();
                gameLabel.Text = "Waiting for " + (names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " or " + names.Last()) + " to start.";
            }
            if (srv == 0) serverLabel.Text = "The server shows up here when a match starts.";
            else
            {
                string where = (match ? "Server: " : "Last server: ") + IP4.Text(srv) + " port " + port;
                if (r != null && r.Target != 0 && r.Target != srv)
                    where += ". It ignores pings, so the router just before it (hop " + r.TargetHop + ") is timed instead.";
                serverLabel.Text = where;
            }

            // switch
            toggleButton.Enabled = ready && !switching;
            toggleButton.Text = tunnel != null ? "Turn off" : "Lower my ping";
            if (switching) { statusLabel.Text = tunnel != null ? "Turning off..." : "Turning on..."; statusLabel.ForeColor = HintColor; }
            else if (tunnel == null) { statusLabel.Text = "Off. Your game uses its normal path."; statusLabel.ForeColor = HintColor; }
            else
            {
                string now = null;
                if (match)
                {
                    var f = tunnel.Flows().Where(x => x.Dst == srv && !x.Closed).OrderByDescending(x => x.DownPackets).FirstOrDefault();
                    if (f != null) now = "This match goes through " + f.PathName + ".";
                    else if (tunnel.KeptDirect().Contains(srv)) now = "This match started before Riftline was on, so it stays on the normal path.";
                }
                string next = current != null && current.Alive ? "New matches go through " + current.Name + "."
                                                               : "New matches use the normal path until a relay proves faster.";
                statusLabel.Text = "On. " + (now != null ? now + " " : "") + next;
                statusLabel.ForeColor = GoodColor;
            }

            // verdict
            var v = Judge();
            verdictLabel.Text = v.Head;
            verdictLabel.ForeColor = v.Bad ? WarnColor : v.Good ? GoodColor : SystemColors.ControlText;
            adviceLabel.Text = v.Advice;

            // paths
            FillList(r, current);

            // home
            if (!homeBusy)
            {
                if (home != null) { homeLabel.Text = HomeText(home); homeLabel.ForeColor = SystemColors.ControlText; }
                else { homeLabel.Text = ""; }
            }
            UpdateButtons();
        }

        void FillList(RaceResult r, Relay current)
        {
            object selected = list.SelectedItems.Count > 0 ? list.SelectedItems[0].Tag : null;
            list.BeginUpdate();
            list.Items.Clear();
            bool decided;
            lock (state) decided = chooser.Decided;
            var normal = new ListViewItem("Normal path");
            normal.Tag = "normal";
            normal.SubItems.Add("your internet provider");
            AddStats(normal, r != null ? r.Direct : null, r == null ? "" : r.Target == 0 ? "can't be timed" : r.Direct == null ? "no answer" : "");
            if (r != null && r.Direct != null && decided && current == null) Best(normal);
            list.Items.Add(normal);
            List<Relay> relays;
            lock (Settings.Gate) relays = Settings.Relays.ToList();
            foreach (var relay in relays)
            {
                var it = new ListViewItem(relay.Name);
                it.Tag = relay;
                it.SubItems.Add("relay " + relay.Host);
                PathStats st = null;
                string note = "";
                if (r != null && r.Target != 0)
                {
                    if (!r.Via.TryGetValue(relay, out st))
                    {
                        string p;
                        note = r.Problems.TryGetValue(relay, out p) ? p : "";
                    }
                }
                else if (relay.Self != null) note = "relay answers in " + Ms(relay.Self.Ping);
                else if (relay.End == null) note = "address not found";
                AddStats(it, st, note);
                if (st != null && decided && current == relay) Best(it);
                list.Items.Add(it);
            }
            if (relays.Count == 0)
            {
                var hint = new ListViewItem("(no relays yet)");
                hint.ForeColor = HintColor;
                hint.SubItems.Add("add one to try faster paths");
                list.Items.Add(hint);
            }
            foreach (ListViewItem it in list.Items) if (it.Tag != null && it.Tag.Equals(selected)) it.Selected = true;
            list.EndUpdate();
        }

        void AddStats(ListViewItem it, PathStats s, string note)
        {
            it.SubItems.Add(s != null ? Ms(s.Ping) : "");
            it.SubItems.Add(s != null ? Ms(s.Jitter) : "");
            it.SubItems.Add(s != null ? Math.Round(s.Loss) + "%" : "");
            it.SubItems.Add(note);
        }

        void Best(ListViewItem it)
        {
            it.Font = boldFont;
            it.SubItems[5].Text = "fastest";
        }

        void UpdateButtons()
        {
            removeRelayButton.Enabled = list.SelectedItems.Count > 0 && list.SelectedItems[0].Tag is Relay;
            checkButton.Enabled = ready && !homeBusy && pinger != null;
            addRelayButton.Enabled = ready;
        }
    }

    // ------------------------------------------------------------------ dialogs

    class RelayDialog : Form
    {
        public Relay Result;
        readonly TextBox nameBox, codeBox;
        readonly Label problem;
        readonly RelayHub hub;
        readonly float scale;

        int S(int px) { return (int)Math.Round(px * scale); }

        public RelayDialog(Font font, float scale, RelayHub hub)
        {
            this.scale = scale;
            this.hub = hub;
            Font = font;
            Text = "Add a relay";
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            BackColor = SystemColors.Window;
            int w = S(460);

            var root = new TableLayoutPanel();
            root.ColumnCount = 1;
            root.AutoSize = true;
            root.Padding = new Padding(S(18), S(14), S(18), S(14));
            Label(root, "Paste the relay code. The relay's setup prints it at the end, starting with rift1:", w, 0);
            codeBox = new TextBox();
            codeBox.Width = w;
            codeBox.Margin = new Padding(0, S(6), 0, 0);
            root.Controls.Add(codeBox);
            Label(root, "Name it after where the relay is, for example \"Singapore\":", w, S(12));
            nameBox = new TextBox();
            nameBox.Width = S(220);
            nameBox.Text = "My relay";
            nameBox.Margin = new Padding(0, S(6), 0, 0);
            root.Controls.Add(nameBox);
            problem = Label(root, "", w, S(10));
            problem.ForeColor = Color.FromArgb(196, 43, 28);

            var ok = new Button();
            ok.Text = "Add";
            ok.Size = new Size(S(92), S(30));
            ok.Click += delegate { TryAdd(); };
            var cancel = new Button();
            cancel.Text = "Cancel";
            cancel.Size = new Size(S(92), S(30));
            cancel.DialogResult = DialogResult.Cancel;
            var row = new FlowLayoutPanel();
            row.AutoSize = true;
            row.FlowDirection = FlowDirection.RightToLeft;
            row.MinimumSize = new Size(w, 0);
            row.Margin = new Padding(0, S(12), 0, 0);
            row.Controls.Add(cancel);
            row.Controls.Add(ok);
            root.Controls.Add(row);
            Controls.Add(root);
            AcceptButton = ok;
            CancelButton = cancel;
        }

        Label Label(Control parent, string text, int width, int top)
        {
            var l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.MaximumSize = new Size(width, 0);
            l.Margin = new Padding(0, top, 0, 0);
            parent.Controls.Add(l);
            return l;
        }

        void TryAdd()
        {
            string err;
            var r = Relay.Parse(codeBox.Text, out err);
            if (r == null) { problem.Text = err; return; }
            r.Name = nameBox.Text.Trim().Length > 0 ? nameBox.Text.Trim() : "My relay";
            if (Settings.Relays.Any(x => x.Host == r.Host && x.Port == r.Port)) { problem.Text = "That relay is already in your list."; return; }
            Cursor = Cursors.WaitCursor;
            problem.ForeColor = SystemColors.ControlText;
            problem.Text = "Checking the relay...";
            Refresh();
            bool found = r.Resolve();
            List<double?> answers = found && hub != null ? hub.Probe(r, 4, 100, 1500) : null;
            Cursor = Cursors.Default;
            problem.ForeColor = Color.FromArgb(196, 43, 28);
            if (!found) { problem.Text = "Couldn't find " + r.Host + ". Check the code."; return; }
            if (answers == null || !answers.Any(x => x.HasValue))
            {
                if (MessageBox.Show(this, "The relay at " + r.Host + " didn't answer. Check that it's running and that UDP port " + r.Port +
                                    " is open in the server's firewall.\n\nAdd it anyway?", "Add a relay", MessageBoxButtons.YesNo,
                                    MessageBoxIcon.Warning) != DialogResult.Yes)
                {
                    problem.Text = "";
                    return;
                }
            }
            else r.Self = PathStats.From(answers);
            Result = r;
            DialogResult = DialogResult.OK;
        }
    }

    // ------------------------------------------------------------------ sharing

    // A token bucket: rate a second, up to burst at once.
    class Bucket
    {
        readonly double rate, burst;
        double tokens;
        DateTime at = DateTime.UtcNow;
        public DateTime Used = DateTime.UtcNow;

        public Bucket(double rate, double burst) { this.rate = rate; this.burst = burst; tokens = burst; }

        public bool Take(double amount)
        {
            var now = DateTime.UtcNow;
            tokens = Math.Min(burst, tokens + (now - at).TotalSeconds * rate);
            at = now;
            Used = now;
            if (tokens < amount) return false;
            tokens -= amount;
            return true;
        }
    }

    class ShareSession
    {
        public ulong Id;
        public uint Ip;
        public int Port;
        public List<IPEndPoint> Paths = new List<IPEndPoint>();
        public Socket Up;
        public bool Twice;
        public uint Seq;
        public DateTime Last = DateTime.UtcNow;
        public readonly Dedup Seen = new Dedup();
        public readonly Bucket Packets = new Bucket(1500, 1500);
        public readonly Bucket Bytes = new Bucket(1000000, 1000000);
    }

    // "Share my connection": the Riftline relay, inside the app, so a friend
    // can use this PC as their route. It speaks exactly what relay.py speaks:
    // only clients with the key, only public game servers on ports 1024 and
    // up, rate-limited, so it can't be used as an open proxy.
    class ShareServer : IDisposable
    {
        public const int MaxSessions = 16, PerClient = 4;
        public const double IdleSeconds = 120;
        // Bind is where it listens: every address (tests use 127.0.0.1).
        public static IPAddress Bind = IPAddress.Any;

        public int Port;
        public string Key = "";
        public long BytesIn, BytesOut;
        public volatile bool Running;
        public string Error;

        Socket sock;
        Thread loop;
        readonly object gate = new object();
        readonly Dictionary<ulong, ShareSession> sessions = new Dictionary<ulong, ShareSession>();
        readonly Dictionary<string, Bucket> probeLimits = new Dictionary<string, Bucket>();
        readonly Dictionary<string, Bucket> pingLimits = new Dictionary<string, Bucket>();

        public int Sessions { get { lock (gate) return sessions.Count; } }

        public int Friends
        {
            get { lock (gate) return sessions.Values.Select(s => s.Paths[0].Address.ToString()).Distinct().Count(); }
        }

        // Start listens on the port, on every address of this PC.
        public bool Start(int port, string key)
        {
            Port = port;
            Key = key;
            try
            {
                sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                sock.Bind(new IPEndPoint(Bind, port));
                // An ICMP "port unreachable" mustn't turn into an error on the next read.
                sock.IOControl(-1744830452 /* SIO_UDP_CONNRESET */, new byte[] { 0 }, null);
            }
            catch (SocketException ex)
            {
                Error = ex.SocketErrorCode == SocketError.AddressAlreadyInUse
                    ? "Port " + port + " is already in use on this PC. Pick another port."
                    : "Couldn't listen on port " + port + ": " + ex.Message;
                if (sock != null) sock.Close();
                return false;
            }
            Running = true;
            loop = new Thread(Loop) { IsBackground = true, Name = "share" };
            loop.Start();
            Log.Write("sharing on UDP " + port);
            return true;
        }

        public void Dispose()
        {
            Running = false;
            if (loop != null) loop.Join(2000);
            lock (gate)
            {
                foreach (var s in sessions.Values) s.Up.Close();
                sessions.Clear();
            }
            if (sock != null) sock.Close();
            Log.Write("sharing stopped");
        }

        void Loop()
        {
            var buf = new byte[65535];
            var swept = DateTime.UtcNow;
            while (Running)
            {
                var read = new List<Socket> { sock };
                lock (gate) read.AddRange(sessions.Values.Select(s => s.Up));
                try { Socket.Select(read, null, null, 1000000); }
                catch (Exception) { Thread.Sleep(50); continue; }
                foreach (var r in read)
                {
                    if (!Running) return;
                    if (r == sock) FromClient(buf);
                    else
                    {
                        ShareSession s;
                        lock (gate) s = sessions.Values.FirstOrDefault(x => x.Up == r);
                        if (s != null) FromServer(s, buf);
                    }
                }
                if ((DateTime.UtcNow - swept).TotalSeconds >= 5)
                {
                    Sweep();
                    swept = DateTime.UtcNow;
                }
            }
        }

        void Send(byte[] b, int n, EndPoint to)
        {
            try { sock.SendTo(b, n, SocketFlags.None, to); Interlocked.Add(ref BytesOut, n); }
            catch (Exception) { }
        }

        void Reply(byte kind, ulong sid, string text, EndPoint to)
        {
            byte[] t = Encoding.ASCII.GetBytes(text);
            var b = new byte[Wire.HeaderLen + t.Length];
            Wire.Header(b, kind, sid, 0);
            Buffer.BlockCopy(t, 0, b, Wire.HeaderLen, t.Length);
            Send(b, b.Length, to);
        }

        bool Allow(Dictionary<string, Bucket> limits, string ip, double rate, double burst)
        {
            lock (gate)
            {
                Bucket b;
                if (!limits.TryGetValue(ip, out b)) limits[ip] = b = new Bucket(rate, burst);
                return b.Take(1);
            }
        }

        void FromClient(byte[] buf)
        {
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            int n;
            try { n = sock.ReceiveFrom(buf, ref from); }
            catch (Exception) { return; }
            Interlocked.Add(ref BytesIn, n);
            byte kind; ulong sid; uint seq;
            if (!Wire.Parse(buf, n, out kind, out sid, out seq)) return;
            var addr = (IPEndPoint)from;
            if (kind == Wire.Data)
            {
                ShareSession s;
                lock (gate) sessions.TryGetValue(sid, out s);
                if (s == null || !s.Paths.Contains(addr)) return;
                s.Last = DateTime.UtcNow;
                int body = n - Wire.HeaderLen;
                if (!s.Seen.Accept(seq) || !s.Packets.Take(1) || !s.Bytes.Take(body)) return;
                try { s.Up.Send(buf, Wire.HeaderLen, body, SocketFlags.None); } catch (Exception) { }
            }
            else if (kind == Wire.Probe)
            {
                if (Allow(probeLimits, addr.Address.ToString(), 60, 120)) Send(buf, n, addr);
            }
            else if (kind == Wire.Open) Open(sid, buf, n, addr);
            else if (kind == Wire.Ping) Ping(sid, buf, n, addr);
            else if (kind == Wire.Close)
            {
                lock (gate)
                {
                    ShareSession s;
                    if (sessions.TryGetValue(sid, out s) && s.Paths.Contains(addr)) Close(s);
                }
            }
        }

        // ParseTarget reads flags (or a ping count), the key, an IPv4 address and a port.
        static bool ParseTarget(byte[] b, int n, out byte flags, out string key, out uint ip, out int port)
        {
            flags = 0; key = null; ip = 0; port = 0;
            int o = Wire.HeaderLen;
            if (n < o + 2) return false;
            flags = b[o++];
            int kl = b[o++];
            if (n < o + kl + 1) return false;
            key = Encoding.ASCII.GetString(b, o, kl);
            o += kl;
            int al = b[o++];
            if (al != 4 || n < o + 4 + 2) return false;
            ip = IP4.FromBytes(b, o);
            o += 4;
            port = (b[o] << 8) | b[o + 1];
            return true;
        }

        bool KeyMatches(string key)
        {
            byte[] a = Encoding.ASCII.GetBytes(key ?? ""), b = Encoding.ASCII.GetBytes(Key);
            int diff = a.Length ^ b.Length;
            for (int i = 0; i < Math.Min(a.Length, b.Length); i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        void Open(ulong sid, byte[] buf, int n, IPEndPoint addr)
        {
            byte flags; string key; uint ip; int port;
            if (!ParseTarget(buf, n, out flags, out key, out ip, out port)) return;
            if (!KeyMatches(key)) { Reply(Wire.Refused, sid, "wrong key", addr); return; }
            lock (gate)
            {
                ShareSession s;
                if (sessions.TryGetValue(sid, out s))
                {
                    if (s.Ip != ip || s.Port != port) { Reply(Wire.Refused, sid, "a session has one game server", addr); return; }
                    if (!s.Paths.Contains(addr))
                    {
                        if (s.Paths.Count >= 2) { Reply(Wire.Refused, sid, "a session has at most two paths", addr); return; }
                        s.Paths.Add(addr);
                    }
                    s.Last = DateTime.UtcNow;
                    Reply(Wire.Opened, sid, "ok", addr);
                    return;
                }
                if (port < 1024) { Reply(Wire.Refused, sid, "ports below 1024 are not relayed", addr); return; }
                if (!IP4.IsPublic(ip)) { Reply(Wire.Refused, sid, "not a public address", addr); return; }
                int mine = sessions.Values.Count(x => x.Paths[0].Address.Equals(addr.Address));
                if (sessions.Count >= MaxSessions || mine >= PerClient) { Reply(Wire.Refused, sid, "too many sessions", addr); return; }
                var up = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                try
                {
                    up.IOControl(-1744830452, new byte[] { 0 }, null);
                    up.Connect(new IPEndPoint(IP4.ToAddress(ip), port));
                    up.Blocking = false;
                }
                catch (Exception ex)
                {
                    up.Close();
                    Reply(Wire.Refused, sid, "can't reach the server: " + ex.Message, addr);
                    return;
                }
                s = new ShareSession { Id = sid, Ip = ip, Port = port, Up = up, Twice = (flags & 1) != 0 };
                s.Paths.Add(addr);
                sessions[sid] = s;
                Log.Write("share: open " + sid.ToString("x16") + " " + addr.Address + " -> " + IP4.Text(ip) + ":" + port);
            }
            Reply(Wire.Opened, sid, "ok", addr);
        }

        void FromServer(ShareSession s, byte[] buf)
        {
            int n;
            try { n = s.Up.Receive(buf, Wire.HeaderLen, buf.Length - Wire.HeaderLen, SocketFlags.None); }
            catch (Exception) { return; }
            s.Seq++;
            Wire.Header(buf, Wire.Data, s.Id, s.Seq);
            List<IPEndPoint> paths;
            lock (gate) paths = s.Paths.ToList();
            foreach (var p in paths)
            {
                Send(buf, Wire.HeaderLen + n, p);
                if (s.Twice) Send(buf, Wire.HeaderLen + n, p);
            }
        }

        void Ping(ulong sid, byte[] buf, int n, IPEndPoint addr)
        {
            byte count; string key; uint ip; int port;
            if (!ParseTarget(buf, n, out count, out key, out ip, out port)) return;
            if (!KeyMatches(key) || !Allow(pingLimits, addr.Address.ToString(), 2, 6) || !IP4.IsPublic(ip)) return;
            int c = Math.Max(1, Math.Min((int)count, 10));
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var rtts = new List<int>();
                using (var p = new System.Net.NetworkInformation.Ping())
                    for (int i = 0; i < c; i++)
                    {
                        try
                        {
                            var r = p.Send(IP4.ToAddress(ip), 1000);
                            rtts.Add(r.Status == System.Net.NetworkInformation.IPStatus.Success ? (int)Math.Min(0xFFFE, r.RoundtripTime * 10) : 0xFFFF);
                        }
                        catch (Exception) { rtts.Add(0xFFFF); }
                        Thread.Sleep(150);
                    }
                var b = new byte[Wire.HeaderLen + 1 + 2 * rtts.Count];
                Wire.Header(b, Wire.PingResult, sid, 0);
                b[Wire.HeaderLen] = (byte)rtts.Count;
                for (int i = 0; i < rtts.Count; i++)
                {
                    b[Wire.HeaderLen + 1 + 2 * i] = (byte)(rtts[i] >> 8);
                    b[Wire.HeaderLen + 2 + 2 * i] = (byte)rtts[i];
                }
                Send(b, b.Length, addr);
            });
        }

        void Close(ShareSession s)
        {
            sessions.Remove(s.Id);
            s.Up.Close();
            Log.Write("share: close " + s.Id.ToString("x16"));
        }

        void Sweep()
        {
            lock (gate)
            {
                foreach (var s in sessions.Values.Where(x => (DateTime.UtcNow - x.Last).TotalSeconds > IdleSeconds).ToList()) Close(s);
                foreach (var limits in new[] { probeLimits, pingLimits })
                    foreach (var ip in limits.Where(kv => (DateTime.UtcNow - kv.Value.Used).TotalSeconds > 60).Select(kv => kv.Key).ToList())
                        limits.Remove(ip);
            }
        }

        // NewKey is a random key for the share code: 32 URL-safe characters.
        public static string NewKey()
        {
            var b = new byte[24];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return Convert.ToBase64String(b).Replace('+', '-').Replace('/', '_');
        }
    }

    // What sharing needs from the network: the router's port opened (UPnP),
    // Windows Firewall's permission, and the address friends will use.
    static class ShareNet
    {
        public const string RuleName = "Riftline (sharing)";

        // ---- Windows Firewall: an inbound rule for this program and port only.
        public static bool AllowFirewall(int port, out string error)
        {
            error = null;
            RemoveFirewall();
            string exe = Process.GetCurrentProcess().MainModule.FileName;
            string args = "advfirewall firewall add rule name=\"" + RuleName + "\" dir=in action=allow protocol=UDP localport=" + port +
                " program=\"" + exe + "\" profile=any";
            if (Netsh(args)) return true;
            error = "Windows Firewall didn't take the rule";
            return false;
        }

        public static void RemoveFirewall()
        {
            Netsh("advfirewall firewall delete rule name=\"" + RuleName + "\"");
        }

        static bool Netsh(string args)
        {
            try
            {
                var psi = new ProcessStartInfo("netsh.exe", args) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
                using (var p = Process.Start(psi))
                {
                    p.StandardOutput.ReadToEnd();
                    p.WaitForExit(15000);
                    return p.ExitCode == 0;
                }
            }
            catch (Exception) { return false; }
        }

        // ---- UPnP: ask the router to forward the port to this PC.
        public class Router
        {
            public string ControlUrl, Service, LocalIP, ExternalIP;
        }

        // FindRouter looks for a UPnP Internet Gateway on the local network.
        public static Router FindRouter(out string error)
        {
            error = null;
            string location = null, local = null;
            // Ask on every network adapter that has a gateway: on a PC with WSL
            // or Hyper-V, the default one for multicast may be a virtual one.
            string search = "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\n" +
                "ST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n\r\n";
            byte[] req = Encoding.ASCII.GetBytes(search);
            var to = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
            var locals = new List<IPAddress>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    var props = ni.GetIPProperties();
                    if (!props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))) continue;
                    locals.AddRange(props.UnicastAddresses.Where(x => x.Address.AddressFamily == AddressFamily.InterNetwork).Select(x => x.Address));
                }
            }
            catch (Exception) { }
            if (locals.Count == 0) locals.Add(IPAddress.Any);
            var clients = new List<UdpClient>();
            try
            {
                foreach (var addr in locals)
                {
                    try
                    {
                        var u = new UdpClient(new IPEndPoint(addr, 0));
                        u.Send(req, req.Length, to);
                        u.Send(req, req.Length, to);
                        clients.Add(u);
                    }
                    catch (Exception) { }
                }
                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < deadline && location == null)
                {
                    var ready = clients.Select(c => c.Client).ToList();
                    if (ready.Count == 0) break;
                    Socket.Select(ready, null, null, 250000);
                    foreach (var r in ready)
                    {
                        var buf = new byte[4096];
                        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                        int n;
                        try { n = r.ReceiveFrom(buf, ref from); } catch (SocketException) { continue; }
                        var m = Regex.Match(Encoding.ASCII.GetString(buf, 0, n), @"(?im)^location:\s*(\S+)");
                        if (m.Success) { location = m.Groups[1].Value; break; }
                    }
                }
            }
            catch (Exception ex) { error = ex.Message; }
            finally { foreach (var c in clients) c.Close(); }
            if (location == null)
            {
                error = "No router answered: UPnP may be turned off in the router's settings";
                return null;
            }
            try
            {
                var uri = new Uri(location);
                // the address of this PC that reaches the router
                using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    s.Connect(uri.Host, uri.Port);
                    local = ((IPEndPoint)s.LocalEndPoint).Address.ToString();
                }
                string xml;
                using (var wc = new WebClient()) xml = wc.DownloadString(uri);
                foreach (string svc in new[] { "urn:schemas-upnp-org:service:WANIPConnection:1", "urn:schemas-upnp-org:service:WANIPConnection:2", "urn:schemas-upnp-org:service:WANPPPConnection:1" })
                {
                    var m = Regex.Match(xml, "<serviceType>" + Regex.Escape(svc) + @"</serviceType>[\s\S]*?<controlURL>([^<]+)</controlURL>");
                    if (!m.Success) continue;
                    var r = new Router { ControlUrl = new Uri(uri, m.Groups[1].Value.Trim()).ToString(), Service = svc, LocalIP = local };
                    string reply;
                    if (Soap(r, "GetExternalIPAddress", "", out reply))
                    {
                        var ip = Regex.Match(reply, @"<NewExternalIPAddress>([^<]*)<");
                        if (ip.Success) r.ExternalIP = ip.Groups[1].Value.Trim();
                    }
                    return r;
                }
                error = "The router answered, but doesn't offer port forwarding over UPnP";
            }
            catch (Exception ex) { error = "The router didn't answer properly: " + ex.Message; }
            return null;
        }

        public static bool Map(Router r, int port, out string error)
        {
            string reply;
            string body = "<NewRemoteHost></NewRemoteHost><NewExternalPort>" + port + "</NewExternalPort><NewProtocol>UDP</NewProtocol>" +
                "<NewInternalPort>" + port + "</NewInternalPort><NewInternalClient>" + r.LocalIP + "</NewInternalClient>" +
                "<NewEnabled>1</NewEnabled><NewPortMappingDescription>Riftline</NewPortMappingDescription><NewLeaseDuration>0</NewLeaseDuration>";
            if (Soap(r, "AddPortMapping", body, out reply)) { error = null; return true; }
            var code = Regex.Match(reply ?? "", @"<errorDescription>([^<]*)<");
            error = "The router refused to forward the port" + (code.Success ? " (" + code.Groups[1].Value + ")" : "");
            return false;
        }

        public static void Unmap(Router r, int port)
        {
            string reply;
            Soap(r, "DeletePortMapping", "<NewRemoteHost></NewRemoteHost><NewExternalPort>" + port + "</NewExternalPort><NewProtocol>UDP</NewProtocol>", out reply);
        }

        static bool Soap(Router r, string action, string args, out string reply)
        {
            reply = null;
            string env = "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                "<s:Body><u:" + action + " xmlns:u=\"" + r.Service + "\">" + args + "</u:" + action + "></s:Body></s:Envelope>";
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(r.ControlUrl);
                req.Method = "POST";
                req.Timeout = 5000;
                req.ContentType = "text/xml; charset=\"utf-8\"";
                req.Headers.Add("SOAPACTION", "\"" + r.Service + "#" + action + "\"");
                byte[] b = Encoding.UTF8.GetBytes(env);
                using (var s = req.GetRequestStream()) s.Write(b, 0, b.Length);
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var rd = new StreamReader(resp.GetResponseStream())) reply = rd.ReadToEnd();
                return true;
            }
            catch (WebException ex)
            {
                if (ex.Response != null)
                    using (var rd = new StreamReader(ex.Response.GetResponseStream())) reply = rd.ReadToEnd();
                return false;
            }
            catch (Exception) { return false; }
        }

        // ---- the address friends use: this PC's public IPv4, as STUN sees it.
        public static string PublicIP()
        {
            foreach (var host in new[] { "stun.l.google.com", "stun.cloudflare.com" })
            {
                try
                {
                    var a = Dns.GetHostAddresses(host).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork);
                    if (a == null) continue;
                    using (var u = new UdpClient(AddressFamily.InterNetwork))
                    {
                        u.Client.ReceiveTimeout = 2500;
                        var tid = new byte[12];
                        new Random().NextBytes(tid);
                        var req = new byte[20];
                        req[1] = 1;
                        req[4] = 0x21; req[5] = 0x12; req[6] = 0xA4; req[7] = 0x42;
                        Buffer.BlockCopy(tid, 0, req, 8, 12);
                        var to = new IPEndPoint(a, host.StartsWith("stun.l.google") ? 19302 : 3478);
                        for (int attempt = 0; attempt < 2; attempt++)
                        {
                            u.Send(req, req.Length, to);
                            IPEndPoint from = null;
                            byte[] resp;
                            try { resp = u.Receive(ref from); } catch (SocketException) { continue; }
                            if (resp.Length < 20 || resp[0] != 1 || resp[1] != 1) continue;
                            int o = 20;
                            while (o + 4 <= resp.Length)
                            {
                                int type = (resp[o] << 8) | resp[o + 1], len = (resp[o + 2] << 8) | resp[o + 3];
                                if (type == 0x20 && len >= 8) return IP4.Text(IP4.FromBytes(resp, o + 8) ^ 0x2112A442);
                                o += 4 + ((len + 3) & ~3);
                            }
                        }
                    }
                }
                catch (Exception) { }
            }
            return null;
        }

        // CarrierNAT says whether the router's outside address is a shared one
        // (CGNAT, 100.64.0.0/10) or a private one, or isn't the public address:
        // then friends can't reach this PC, whatever the router does.
        public static bool CarrierNAT(string routerIP, string publicIP)
        {
            if (string.IsNullOrEmpty(routerIP) || string.IsNullOrEmpty(publicIP)) return false;
            IPAddress a;
            if (!IPAddress.TryParse(routerIP, out a) || a.AddressFamily != AddressFamily.InterNetwork) return false;
            return !IP4.IsPublic(IP4.FromAddress(a)) || routerIP != publicIP;
        }
    }

    // Sharing lives as long as Riftline does: the window can close and open again.
    static class Share
    {
        public static ShareServer Server;
        public static ShareNet.Router Router;
        public static bool Mapped, Firewall;
        public static string PublicIP, RouterError, Warning;

        public static bool On { get { return Server != null && Server.Running; } }

        public static string Code
        {
            get { return PublicIP == null || Server == null ? null : "rift1:" + PublicIP + ":" + Server.Port + ":" + Server.Key; }
        }

        // Begin starts the relay, then asks Windows Firewall and the router to
        // let friends in. Only the relay starting is required: the rest says
        // what to do by hand if it can't be done here.
        public static string Begin(int port)
        {
            if (string.IsNullOrEmpty(Settings.ShareKey))
            {
                Settings.ShareKey = ShareServer.NewKey();
                Settings.Save();
            }
            // The firewall rule first, so Windows doesn't ask when it starts listening.
            string err;
            Firewall = ShareNet.AllowFirewall(port, out err);
            var s = new ShareServer();
            if (!s.Start(port, Settings.ShareKey))
            {
                if (Firewall) ShareNet.RemoveFirewall();
                Firewall = false;
                return s.Error;
            }
            Server = s;
            Router = ShareNet.FindRouter(out RouterError);
            Mapped = Router != null && ShareNet.Map(Router, port, out RouterError);
            PublicIP = ShareNet.PublicIP();
            Warning = null;
            if (PublicIP == null)
                Warning = "Couldn't find this PC's public address: check the internet connection.";
            else if (Router != null && ShareNet.CarrierNAT(Router.ExternalIP, PublicIP))
                Warning = "Your internet provider shares one public address between many homes (carrier-grade NAT, " + Router.ExternalIP +
                          " on the router), so friends can't reach this PC directly. Ask the provider for a public IP address, or let your friend share instead.";
            return null;
        }

        public static void End()
        {
            if (Server != null) Server.Dispose();
            Server = null;
            if (Router != null && Mapped) ShareNet.Unmap(Router, Settings.SharePort);
            Mapped = false;
            if (Firewall) ShareNet.RemoveFirewall();
            Firewall = false;
        }
    }

    class ShareDialog : Form
    {
        readonly float scale;
        readonly TextBox portBox, codeBox;
        readonly Button toggle, copy, newCode;
        readonly Label status, users;
        readonly System.Windows.Forms.Timer tick;

        int S(int px) { return (int)Math.Round(px * scale); }

        public ShareDialog(Font font, float scale)
        {
            this.scale = scale;
            Font = font;
            Text = "Share my connection";
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            BackColor = SystemColors.Window;
            int w = S(500);

            var root = new TableLayoutPanel();
            root.ColumnCount = 1;
            root.AutoSize = true;
            root.Padding = new Padding(S(18), S(14), S(18), S(14));
            Label(root, "Let a friend play through your internet connection, as a relay: their game's traffic comes to this PC, then goes on to the game server. " +
                        "Handy when you're closer to the server, or your route to it is better.", w, 0);
            Label(root, "Only Riftline users with your code can use it, only for games (no websites, nothing on your home network), and it stops when you close Riftline.", w, S(8)).ForeColor = SystemColors.GrayText;

            var portRow = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, S(12), 0, 0) };
            portRow.Controls.Add(new Label { Text = "UDP port:", AutoSize = true, Margin = new Padding(0, S(6), S(6), 0) });
            portBox = new TextBox { Width = S(80), Text = Settings.SharePort.ToString(CultureInfo.InvariantCulture) };
            portRow.Controls.Add(portBox);
            toggle = new Button { Size = new Size(S(150), S(30)), Margin = new Padding(S(12), 0, 0, 0) };
            toggle.Click += delegate { Toggle(); };
            portRow.Controls.Add(toggle);
            root.Controls.Add(portRow);

            status = Label(root, "", w, S(12));

            Label(root, "Send your friend this code. They paste it into Riftline with Add a relay:", w, S(12));
            var codeRow = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, S(6), 0, 0) };
            codeBox = new TextBox { Width = S(330), ReadOnly = true };
            codeRow.Controls.Add(codeBox);
            copy = new Button { Text = "Copy", Size = new Size(S(70), S(26)) };
            copy.Click += delegate { if (codeBox.Text.Length > 0) Clipboard.SetText(codeBox.Text); };
            codeRow.Controls.Add(copy);
            newCode = new Button { Text = "New code", Size = new Size(S(90), S(26)) };
            newCode.Click += delegate
            {
                if (MessageBox.Show(this, "A new code stops the old one working, for everyone who has it.", Text, MessageBoxButtons.OKCancel) != DialogResult.OK) return;
                Settings.ShareKey = ShareServer.NewKey();
                Settings.Save();
                if (Share.On) { Share.End(); Share.Begin(Settings.SharePort); }
                Refresh2();
            };
            codeRow.Controls.Add(newCode);
            root.Controls.Add(codeRow);
            users = Label(root, "", w, S(10));

            var close = new Button { Text = "Close", Size = new Size(S(92), S(30)), DialogResult = DialogResult.Cancel };
            var row = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, MinimumSize = new Size(w, 0), Margin = new Padding(0, S(12), 0, 0) };
            row.Controls.Add(close);
            root.Controls.Add(row);
            Controls.Add(root);
            CancelButton = close;

            tick = new System.Windows.Forms.Timer { Interval = 2000 };
            tick.Tick += delegate { ShowUsers(); };
            tick.Start();
            FormClosed += delegate { tick.Stop(); };
            Refresh2();
        }

        Label Label(Control parent, string text, int width, int top)
        {
            var l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.MaximumSize = new Size(width, 0);
            l.Margin = new Padding(0, top, 0, 0);
            parent.Controls.Add(l);
            return l;
        }

        void Toggle()
        {
            if (Share.On)
            {
                Share.End();
                Refresh2();
                return;
            }
            int port;
            if (!int.TryParse(portBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port) || port < 1024 || port > 65535)
            {
                status.ForeColor = Color.FromArgb(196, 43, 28);
                status.Text = "Pick a port from 1024 to 65535 (29870 is Riftline's usual one).";
                return;
            }
            Settings.SharePort = port;
            Settings.Save();
            Cursor = Cursors.WaitCursor;
            status.ForeColor = SystemColors.ControlText;
            status.Text = "Starting, and asking the router to open the port...";
            Refresh();
            string err = Share.Begin(port);
            Cursor = Cursors.Default;
            if (err != null)
            {
                status.ForeColor = Color.FromArgb(196, 43, 28);
                status.Text = err;
                return;
            }
            Refresh2();
        }

        void Refresh2()
        {
            bool on = Share.On;
            toggle.Text = on ? "Stop sharing" : "Start sharing";
            portBox.Enabled = !on;
            codeBox.Text = on && Share.Code != null ? Share.Code : "";
            copy.Enabled = codeBox.Text.Length > 0;
            if (!on)
            {
                status.ForeColor = SystemColors.GrayText;
                status.Text = "Not sharing.";
                users.Text = "";
                return;
            }
            var lines = new List<string>();
            lines.Add("\u2713 Listening on UDP " + Share.Server.Port + ".");
            lines.Add(Share.Firewall ? "\u2713 Windows Firewall lets friends in (for Riftline only)." : "\u2717 Windows Firewall didn't take the rule: allow Riftline in Windows Security, Firewall, Allow an app.");
            if (Share.Mapped) lines.Add("\u2713 Your router forwards UDP " + Share.Server.Port + " to this PC (UPnP).");
            else lines.Add("\u2717 " + (Share.RouterError ?? "The router didn't open the port") + ". Open it by hand: in your router's settings (Port Forwarding or Virtual Server), forward UDP " +
                           Share.Server.Port + " to " + (Share.Router != null ? Share.Router.LocalIP : "this PC's address") + ".");
            if (Share.PublicIP != null) lines.Add("Your public address: " + Share.PublicIP + ".");
            if (Share.Warning != null) lines.Add("\u26A0 " + Share.Warning);
            status.ForeColor = SystemColors.ControlText;
            status.Text = string.Join("\n", lines);
            ShowUsers();
        }

        void ShowUsers()
        {
            if (!Share.On) return;
            var s = Share.Server;
            users.Text = s.Friends == 0 ? "No one is using it yet."
                : s.Friends + (s.Friends == 1 ? " friend" : " friends") + " playing through you (" + s.Sessions + (s.Sessions == 1 ? " game" : " games") + "), " +
                  (Interlocked.Read(ref s.BytesIn) + Interlocked.Read(ref s.BytesOut)) / (1024 * 1024) + " MB so far.";
        }
    }

    class GamesDialog : Form
    {
        class Candidate
        {
            public string Exe, Name;
            public double Rate;
            public override string ToString() { return Name + "  (" + Exe + ")"; }
        }

        readonly ListBox mine, running;
        readonly TextBox exeBox;
        readonly NetWatch watch;
        readonly float scale;

        int S(int px) { return (int)Math.Round(px * scale); }

        public GamesDialog(Font font, float scale, NetWatch watch)
        {
            this.scale = scale;
            this.watch = watch;
            Font = font;
            Text = "Your games";
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            BackColor = SystemColors.Window;
            int w = S(480);

            var root = new TableLayoutPanel();
            root.ColumnCount = 1;
            root.AutoSize = true;
            root.Padding = new Padding(S(18), S(14), S(18), S(14));
            Note(root, "Games Riftline watches for:", w, 0, true);
            mine = new ListBox();
            mine.Size = new Size(w, S(84));
            mine.Margin = new Padding(0, S(6), 0, 0);
            root.Controls.Add(mine);
            var remove = new Button();
            remove.Text = "Remove";
            remove.Size = new Size(S(92), S(30));
            remove.Margin = new Padding(0, S(6), 0, 0);
            remove.Click += delegate
            {
                var g = mine.SelectedItem as GameItem;
                if (g == null) return;
                lock (Settings.Gate) Settings.Games.Remove(g.Game);
                if (Settings.Games.Count == 0) Settings.Games.Add(GameDef.Valorant());
                FillMine();
            };
            root.Controls.Add(remove);

            Note(root, "Add a game: start it and get into a match or a lobby, then pick it here. These programs are sending " +
                       "game-style traffic right now:", w, S(16), true);
            running = new ListBox();
            running.Size = new Size(w, S(100));
            running.Margin = new Padding(0, S(6), 0, 0);
            root.Controls.Add(running);
            var refresh = new Button();
            refresh.Text = "Refresh";
            refresh.Size = new Size(S(92), S(30));
            refresh.Click += delegate { FillRunning(); };
            var add = new Button();
            add.Text = "Add";
            add.Size = new Size(S(92), S(30));
            add.Click += delegate
            {
                var c = running.SelectedItem as Candidate;
                if (c != null) AddGame(c.Name, c.Exe);
            };
            var row = new FlowLayoutPanel();
            row.AutoSize = true;
            row.Margin = new Padding(0, S(6), 0, 0);
            row.Controls.Add(add);
            row.Controls.Add(refresh);
            root.Controls.Add(row);

            Note(root, "Or type the game's program name, for example cs2.exe:", w, S(14), false);
            exeBox = new TextBox();
            exeBox.Width = S(260);
            var addExe = new Button();
            addExe.Text = "Add";
            addExe.Size = new Size(S(92), S(28));
            addExe.Click += delegate
            {
                string exe = exeBox.Text.Trim();
                if (exe.Length == 0) return;
                if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) exe += ".exe";
                AddGame(Path.GetFileNameWithoutExtension(exe), exe);
                exeBox.Text = "";
            };
            var row2 = new FlowLayoutPanel();
            row2.AutoSize = true;
            row2.Margin = new Padding(0, S(6), 0, 0);
            row2.Controls.Add(exeBox);
            row2.Controls.Add(addExe);
            root.Controls.Add(row2);

            var done = new Button();
            done.Text = "Done";
            done.Size = new Size(S(92), S(30));
            done.DialogResult = DialogResult.OK;
            var row3 = new FlowLayoutPanel();
            row3.AutoSize = true;
            row3.FlowDirection = FlowDirection.RightToLeft;
            row3.MinimumSize = new Size(w, 0);
            row3.Margin = new Padding(0, S(14), 0, 0);
            row3.Controls.Add(done);
            root.Controls.Add(row3);
            Controls.Add(root);
            AcceptButton = done;
            CancelButton = done;
            FillMine();
            FillRunning();
        }

        class GameItem
        {
            public GameDef Game;
            public override string ToString() { return Game.Name + "  (" + string.Join(", ", Game.Exes) + ")"; }
        }

        void Note(Control parent, string text, int width, int top, bool bold)
        {
            var l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.MaximumSize = new Size(width, 0);
            l.Margin = new Padding(0, top, 0, 0);
            parent.Controls.Add(l);
        }

        void FillMine()
        {
            mine.Items.Clear();
            foreach (var g in Settings.Games) { var it = new GameItem(); it.Game = g; mine.Items.Add(it); }
        }

        void FillRunning()
        {
            running.Items.Clear();
            if (watch == null) return;
            int self = Process.GetCurrentProcess().Id;
            foreach (var u in watch.UdpUsers(60).OrderByDescending(x => x.Packets))
            {
                if (u.Pid == self || u.Pid <= 4 || u.Packets < 50) continue;
                try
                {
                    using (var p = Process.GetProcessById(u.Pid))
                    {
                        string name = p.ProcessName;
                        if (name.Equals("svchost", StringComparison.OrdinalIgnoreCase) || name.Equals("System", StringComparison.OrdinalIgnoreCase)) continue;
                        if (Settings.Games.Any(g => g.Runs(name))) continue;
                        string desc = name;
                        try { string d = p.MainModule.FileVersionInfo.FileDescription; if (!string.IsNullOrWhiteSpace(d)) desc = d.Trim(); }
                        catch (Exception) { }
                        var c = new Candidate();
                        c.Exe = name + ".exe";
                        c.Name = desc;
                        running.Items.Add(c);
                    }
                }
                catch (Exception) { }
            }
            if (running.Items.Count == 0) running.Items.Add("(none right now)");
        }

        void AddGame(string name, string exe)
        {
            if (Settings.Games.Any(g => g.Runs(Path.GetFileNameWithoutExtension(exe)))) return;
            var gd = new GameDef();
            gd.Name = name;
            gd.Exes.Add(exe);
            lock (Settings.Gate) Settings.Games.Add(gd);
            Log.Write("Added game " + name + " (" + exe + ").");
            FillMine();
            FillRunning();
        }
    }

    // ------------------------------------------------------------------ self test (run elevated by the developer)

    static class SelfTest
    {
        static StreamWriter log;
        static bool allOk = true;

        static void W(string s)
        {
            log.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + s);
            log.Flush();
        }

        static void Check(string name, bool ok, string extra)
        {
            W((ok ? "PASS " : "FAIL ") + name + (string.IsNullOrEmpty(extra) ? "" : "   [" + extra + "]"));
            if (!ok) allOk = false;
        }

        public static int Run(string path, string[] rest)
        {
            var watchdog = new Thread(delegate()
            {
                Thread.Sleep(150000);
                try { W("TIMEOUT: stopping the test"); } catch (Exception) { }
                Environment.Exit(2);
            });
            watchdog.IsBackground = true;
            watchdog.Start();
            using (log = new StreamWriter(path, false, new UTF8Encoding(false)))
            {
                try { Body(rest); }
                catch (Exception ex) { W("CRASH " + ex); allOk = false; }
                W(allOk ? "ALL PASS" : "SOME FAILED");
            }
            return allOk ? 0 : 1;
        }

        static uint Resolve(string host)
        {
            return IP4.FromAddress(Dns.GetHostAddresses(host).First(a => a.AddressFamily == AddressFamily.InterNetwork));
        }

        static bool Stun(uint ip, out string mapped)
        {
            mapped = "";
            using (var u = new UdpClient(AddressFamily.InterNetwork))
            {
                u.Client.ReceiveTimeout = 3000;
                var tid = new byte[12];
                new Random().NextBytes(tid);
                var req = new byte[20];
                req[1] = 1;
                req[4] = 0x21; req[5] = 0x12; req[6] = 0xA4; req[7] = 0x42;
                Buffer.BlockCopy(tid, 0, req, 8, 12);
                var to = new IPEndPoint(IP4.ToAddress(ip), 19302);
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    u.Send(req, req.Length, to);
                    try
                    {
                        IPEndPoint from = null;
                        byte[] resp = u.Receive(ref from);
                        if (resp.Length < 20 || resp[0] != 1 || resp[1] != 1) continue;
                        for (int i = 0; i < 12; i++) if (resp[8 + i] != tid[i]) return false;
                        int o = 20;
                        while (o + 4 <= resp.Length)
                        {
                            int type = (resp[o] << 8) | resp[o + 1], len = (resp[o + 2] << 8) | resp[o + 3];
                            if (type == 0x20 && len >= 8)
                            {
                                uint a = IP4.FromBytes(resp, o + 8) ^ 0x2112A442;
                                int port = ((resp[o + 6] << 8) | resp[o + 7]) ^ 0x2112;
                                mapped = IP4.Text(a).Substring(0, IP4.Text(a).LastIndexOf('.')) + ".x:" + port;
                            }
                            o += 4 + ((len + 3) & ~3);
                        }
                        return true;
                    }
                    catch (SocketException) { }
                }
                return false;
            }
        }

        static void Body(string[] rest)
        {
            W("elevated: " + Program.IsAdmin() + ", 64-bit: " + Environment.Is64BitProcess);
            var up = Uplink.Find();
            W("uplink: " + (up != null ? up.ToString() : "none"));
            if (up == null) { Check("internet connection", false, null); return; }

            // ---- network events
            var watch = new NetWatch();
            bool started = watch.Start();
            Check("network events start", started, watch.Error);
            int me = Process.GetCurrentProcess().Id;
            watch.SetWatched(new[] { me });
            using (var u = new UdpClient())
                for (int i = 0; i < 6; i++) { u.Send(new byte[24], 24, "1.1.1.1", 5353); Thread.Sleep(50); }
            Thread.Sleep(3000);
            var seen = watch.RemotesOf(me);
            W("  events so far: " + watch.Events + "; our UDP remotes: " +
              string.Join(", ", seen.Select(r => IP4.Text(r.Ip) + ":" + r.Port + " x" + r.Packets)));
            Check("network events show our UDP to 1.1.1.1:5353", seen.Any(r => r.Ip == 0x01010101 && r.Port == 5353 && r.Packets >= 6), null);
            var tr = watch.Traffic();
            W("  processes with traffic: " + tr.Count);

            // ---- timing
            var pinger = new Pinger(up);
            Check("raw ICMP socket", pinger.Raw, null);
            var gw = PathStats.From(pinger.EchoMany(up.Gateway, 5, 100, 1000));
            Check("ping the router", gw != null, gw != null ? Math.Round(gw.Ping, 2) + " ms" : null);
            var cf = PathStats.From(pinger.EchoMany(0x01010101, 5, 100, 1000));
            Check("ping 1.1.1.1", cf != null, cf != null ? Math.Round(cf.Ping, 1) + " ms" : null);
            var hops = pinger.Trace(0x01010101, 20, 1500);
            W("  trace to 1.1.1.1: " + string.Join("  ", hops.OrderBy(k => k.Key).Where(k => k.Value.Type >= 0)
                .Select(k => k.Key + ":" + (k.Value.Type == 0 ? "END " : "") + IP4.Text(k.Value.From) + " " + Math.Round(k.Value.Ms) + "ms")));
            Check("trace finds routers on the way", hops.Values.Count(p => p.Type == 11) >= 2, null);

            // ---- relay
            Process relayProc = null;
            if (rest.Length >= 2)
            {
                var psi = new ProcessStartInfo(rest[0], "\"" + rest[1] + "\" --listen 127.0.0.1 --port 29872 --key selftest-key --bind-ifindex " + up.Index);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                relayProc = Process.Start(psi);
                Thread.Sleep(1500);
            }
            var hub = new RelayHub();
            var relay = new Relay();
            relay.Name = "local relay";
            relay.Host = "127.0.0.1";
            relay.Port = 29872;
            relay.Key = "selftest-key";
            relay.Resolve();
            var pr = PathStats.From(hub.Probe(relay, 4, 50, 1000));
            Check("relay answers probes", pr != null, pr != null ? Math.Round(pr.Ping, 2) + " ms" : null);
            var via = hub.PingVia(relay, 0x01010101, 4);
            Check("relay times 1.1.1.1", via != null && via.Any(x => x.HasValue), via != null ? string.Join(",", via.Select(x => x.HasValue ? Math.Round(x.Value, 1).ToString(CultureInfo.InvariantCulture) : "-")) : null);

            // ---- tunnel
            uint stun = Resolve("stun.l.google.com");
            uint tcpTarget = 0x01000001;  // 1.0.0.1
            uint icmpTarget = 0x08080404; // 8.8.4.4
            W("  stun server: " + IP4.Text(stun));
            var tunnel = new Tunnel(up, hub, pinger, delegate(string s) { W("  tunnel: " + s); });
            Relay chosen = relay;
            tunnel.Choose = delegate(uint d) { return chosen; };
            tunnel.RelayEnds.Add(relay.End);
            try
            {
                tunnel.Start();
                Check("adapter up", tunnel.Running, null);
                int n = tunnel.AddRoutes(new[] { new Prefix(stun, 32), new Prefix(tcpTarget, 32), new Prefix(icmpTarget, 32) });
                Check("routes added", n == 3, n + " of 3");
                uint best;
                Native.GetBestInterface(SwapBytes(stun), out best);
                W("  best interface for the stun server: " + best + " (uplink " + up.Index + ")");
                Thread.Sleep(1000);

                string mapped;
                var sw = Stopwatch.StartNew();
                bool ok1 = Stun(stun, out mapped);
                var f1 = tunnel.Flows().FirstOrDefault(f => f.Dst == stun);
                Check("STUN through the relay", ok1 && f1 != null && f1.Relay == relay, sw.ElapsedMilliseconds + " ms, mapped " + mapped +
                      ", flow " + (f1 != null ? f1.PathName + " up " + f1.UpPackets + " down " + f1.DownPackets : "none"));

                chosen = null;
                sw.Restart();
                bool ok2 = Stun(stun, out mapped);
                var f2 = tunnel.Flows().FirstOrDefault(f => f.Dst == stun && f.Relay == null);
                Check("STUN through the normal path (new connection)", ok2 && f2 != null, sw.ElapsedMilliseconds + " ms, mapped " + mapped);

                tunnel.SendTwice = true;
                chosen = relay;
                bool ok3 = Stun(stun, out mapped);
                Check("STUN through the relay, every packet twice", ok3, mapped);

                sw.Restart();
                bool tcpOk = false;
                using (var tc = new TcpClient())
                {
                    var ar = tc.BeginConnect(IP4.ToAddress(tcpTarget), 443, null, null);
                    tcpOk = ar.AsyncWaitHandle.WaitOne(10000) && tc.Connected;
                }
                Check("TCP still works (sent the normal way)", tcpOk, sw.ElapsedMilliseconds + " ms");

                using (var ping = new Ping())
                {
                    var reply = ping.Send(IP4.ToAddress(icmpTarget), 3000);
                    Check("ping through the adapter is answered", reply.Status == IPStatus.Success, reply.Status + " " + reply.RoundtripTime + " ms");
                }

                tunnel.KeepDirect(stun);
                Check("keep a live server on the normal path", !tunnel.Covers(stun), null);
                tunnel.ReleaseDirect(stun);
                Check("and release it", tunnel.Covers(stun), null);

                var racer = new Racer(pinger, hub);
                var rr = racer.Run(0x01010101, new List<Relay> { relay });
                PathStats v;
                rr.Via.TryGetValue(relay, out v);
                W("  race to 1.1.1.1: target " + IP4.Text(rr.Target) + ", normal " + (rr.Direct != null ? Math.Round(rr.Direct.Ping, 1) + " ms" : "-") +
                  ", via relay " + (v != null ? Math.Round(v.Ping, 1) + " ms" : "-") + " " + string.Join(" ", rr.Problems.Values));
                Check("race times both paths", rr.Direct != null && v != null, null);
                var silent = racer.Run(0x2BE54101 /* 43.229.65.1, Riot Direct */, new List<Relay>());
                W("  race to a server: target " + IP4.Text(silent.Target) + " hop " + silent.TargetHop);
            }
            finally
            {
                tunnel.Dispose();
            }
            Thread.Sleep(1500);
            bool gone = !NetworkInterface.GetAllNetworkInterfaces().Any(ni => ni.Name == Tunnel.AdapterName);
            Check("adapter removed afterwards", gone, null);
            uint after;
            Native.GetBestInterface(SwapBytes(stun), out after);
            Check("routes removed afterwards", (int)after == up.Index, "best interface " + after);
            Check("no routes left in the journal", !File.Exists(Path.Combine(Settings.Dir, "routes-added.txt")) ||
                  File.ReadAllText(Path.Combine(Settings.Dir, "routes-added.txt")).Trim().Length == 0, null);

            hub.Dispose();
            pinger.Dispose();
            watch.Dispose();
            if (relayProc != null)
            {
                try { relayProc.Kill(); } catch (Exception) { }
                W("  relay log: " + relayProc.StandardOutput.ReadToEnd().Trim().Replace("\n", " | ") + " " + relayProc.StandardError.ReadToEnd().Trim());
            }
        }

        static uint SwapBytes(uint v)
        {
            return (v >> 24) | ((v >> 8) & 0xFF00) | ((v << 8) & 0xFF0000) | (v << 24);
        }
    }

    // ------------------------------------------------------------------ icon

    // Riftline.exe carries wintun.dll inside it, so it's one file to download.
    // The first time it's needed, it's written to Program Files, where only
    // administrators can change it (Riftline runs as administrator, so a copy
    // anyone could swap would be a way in), checked against its SHA-256, and
    // loaded from there before anything else can load a wintun.dll.
    static class WintunDll
    {
        // Wintun 0.14.1, amd64, from www.wintun.net/builds/wintun-0.14.1.zip.
        public const string Sha256 = "e5da8447dc2c320edc0fc52fa01885c103de8c118481f683643cacc3220dafce";
        static readonly object gate = new object();
        static bool loaded;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibraryExW(string path, IntPtr reserved, uint flags);

        public static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Riftline"); }
        }

        public static byte[] Inside(string name)
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Riftline." + name))
            {
                if (s == null) return null;
                var ms = new MemoryStream();
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }

        public static string Hash(byte[] data)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
        }

        // Ensure returns null once wintun.dll is loaded, or why it isn't.
        public static string Ensure()
        {
            lock (gate)
            {
                if (loaded) return null;
                try
                {
                    string path = Path.Combine(Dir, "wintun.dll");
                    if (!File.Exists(path) || Hash(File.ReadAllBytes(path)) != Sha256)
                    {
                        byte[] dll = Inside("wintun.dll");
                        if (dll == null || Hash(dll) != Sha256) return "this Riftline.exe doesn't carry it; download Riftline again";
                        Directory.CreateDirectory(Dir);
                        File.WriteAllBytes(path, dll);
                        byte[] licence = Inside("wintun-LICENSE.txt");
                        if (licence != null) File.WriteAllBytes(Path.Combine(Dir, "wintun-LICENSE.txt"), licence);
                        if (Hash(File.ReadAllBytes(path)) != Sha256) return "the copy written to " + Dir + " doesn't match";
                    }
                    if (LoadLibraryExW(path, IntPtr.Zero, 0) == IntPtr.Zero)
                        return "Windows wouldn't load it (error " + Marshal.GetLastWin32Error() + ")";
                    loaded = true;
                    return null;
                }
                catch (Exception ex) { return ex.Message; }
            }
        }
    }

    static class Icons
    {
        static readonly int[] IcoSizes = { 16, 20, 24, 32, 40, 48, 64 };

        // Riftline's mark, "Warp": on a night tile, a faint wireframe globe and
        // a tunnel of cyan rings closing in on a bright core, with your route
        // leaving amber (the detour) and diving straight in. Drawn on a 64-unit
        // grid; under 24 pixels the globe's fine lines are left out.
        static Bitmap Render(int size)
        {
            var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                g.ScaleTransform(size / 64f, size / 64f);
                var cyan = Color.FromArgb(47, 216, 234);
                using (var tile = Rounded(new RectangleF(3, 3, 58, 58), 14))
                {
                    using (var night = new SolidBrush(Color.FromArgb(10, 17, 32))) g.FillPath(night, tile);
                    var state = g.Save();
                    g.SetClip(tile);
                    if (size >= 24)
                    {
                        // the globe: outline, two meridians, the equator and four parallels
                        using (var mesh = new Pen(Color.FromArgb(56, cyan), size >= 48 ? 1f : 1.4f))
                        {
                            g.DrawEllipse(mesh, 29 - 30, 36 - 30, 60, 60);
                            g.DrawEllipse(mesh, 29 - 15, 36 - 30, 30, 60);
                            g.DrawEllipse(mesh, 29 - 26, 36 - 30, 52, 60);
                            g.DrawLine(mesh, 29, 6, 29, 66);
                            g.DrawLine(mesh, -1, 36, 59, 36);
                            g.DrawLine(mesh, 3, 21, 55, 21);
                            g.DrawLine(mesh, 3, 51, 55, 51);
                            g.DrawLine(mesh, 14, 10, 44, 10);
                            g.DrawLine(mesh, 14, 62, 44, 62);
                        }
                    }
                    else
                    {
                        using (var rim = new Pen(Color.FromArgb(70, cyan), 2f)) g.DrawEllipse(rim, 29 - 30, 36 - 30, 60, 60);
                    }
                    // the tunnel: rings closing in on the core, brighter as they go
                    float small = size < 32 ? 1.35f : 1f; // thicker when tiny
                    var rings = new[] {
                        new { x = 32f, y = 33f, r = 22f, w = 2.0f, a = 0.30f },
                        new { x = 35f, y = 29.5f, r = 15f, w = 1.8f, a = 0.45f },
                        new { x = 37.6f, y = 26.6f, r = 9.5f, w = 1.6f, a = 0.65f },
                        new { x = 39.6f, y = 24.5f, r = 5.4f, w = 1.4f, a = 0.85f } };
                    foreach (var ring in rings)
                        using (var pen = new Pen(Color.FromArgb((int)(Math.Min(1f, ring.a * (size < 32 ? 1.3f : 1f)) * 255), cyan), ring.w * small))
                            g.DrawEllipse(pen, ring.x - ring.r, ring.y - ring.r, ring.r * 2, ring.r * 2);
                    // the core's glow
                    using (var core = new GraphicsPath())
                    {
                        core.AddEllipse(41 - 9, 23 - 9, 18, 18);
                        using (var glow = new PathGradientBrush(core))
                        {
                            glow.CenterPoint = new PointF(41, 23);
                            glow.InterpolationColors = new ColorBlend
                            {
                                Colors = new[] { Color.FromArgb(0, cyan), Color.FromArgb(200, 127, 239, 250), Color.White },
                                Positions = new[] { 0f, 0.6f, 1f }
                            };
                            g.FillPath(glow, core);
                        }
                    }
                    // the route: amber where it starts, cyan, then white as it dives in
                    // (the gradient runs past both ends, so the round caps don't wrap)
                    using (var line = new LinearGradientBrush(new PointF(6, 60), new PointF(44, 20), Color.White, Color.White))
                    {
                        line.WrapMode = WrapMode.TileFlipXY;
                        line.InterpolationColors = new ColorBlend
                        {
                            Colors = new[] { Color.FromArgb(246, 166, 35), Color.FromArgb(246, 166, 35), cyan, Color.White, Color.White },
                            Positions = new[] { 0f, 0.14f, 0.34f, 0.9f, 1f }
                        };
                        using (var pen = new Pen(line, size < 32 ? 4.4f : 3.6f))
                        {
                            pen.StartCap = pen.EndCap = LineCap.Round;
                            g.DrawLine(pen, 9.5f, 56.5f, 41, 23);
                        }
                    }
                    g.Restore(state);
                    using (var edge = new Pen(Color.FromArgb(34, 48, 76), 1f)) g.DrawPath(edge, tile);
                }
            }
            return bmp;
        }

        public static Icon MakeMultiSize()
        {
            return new Icon(new MemoryStream(BuildIco(false)));
        }

        public static void SaveIco(string path)
        {
            File.WriteAllBytes(path, BuildIco(true));
        }

        static byte[] BuildIco(bool withLargePng)
        {
            var images = new List<byte[]>();
            var sizes = new List<int>();
            foreach (int s in IcoSizes)
            {
                using (var bmp = Render(s)) images.Add(ToDib(bmp));
                sizes.Add(s);
            }
            if (withLargePng)
            {
                using (var bmp = Render(256))
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Png);
                    images.Add(ms.ToArray());
                    sizes.Add(256);
                }
            }
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write((short)0);
                w.Write((short)1);
                w.Write((short)images.Count);
                int offset = 6 + 16 * images.Count;
                for (int i = 0; i < images.Count; i++)
                {
                    int s = sizes[i];
                    w.Write((byte)(s >= 256 ? 0 : s));
                    w.Write((byte)(s >= 256 ? 0 : s));
                    w.Write((byte)0);
                    w.Write((byte)0);
                    w.Write((short)1);
                    w.Write((short)32);
                    w.Write(images[i].Length);
                    w.Write(offset);
                    offset += images[i].Length;
                }
                foreach (var img in images) w.Write(img);
                w.Flush();
                return ms.ToArray();
            }
        }

        static byte[] ToDib(Bitmap bmp)
        {
            int s = bmp.Width;
            int maskStride = ((s + 31) / 32) * 4;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(40); w.Write(s); w.Write(s * 2);
                w.Write((short)1); w.Write((short)32);
                w.Write(0); w.Write(s * s * 4 + maskStride * s);
                w.Write(0); w.Write(0); w.Write(0); w.Write(0);
                var data = bmp.LockBits(new Rectangle(0, 0, s, s), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                var row = new byte[s * 4];
                for (int y = s - 1; y >= 0; y--)
                {
                    Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                    w.Write(row);
                }
                bmp.UnlockBits(data);
                w.Write(new byte[maskStride * s]);
                w.Flush();
                return ms.ToArray();
            }
        }

        static GraphicsPath Rounded(RectangleF r, float radius)
        {
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // ------------------------------------------------------------------ Win32

    static class Native
    {
        [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern uint GetDpiForSystem();

        public static void UseSystemDpi()
        {
            try { if (SetProcessDpiAwarenessContext(new IntPtr(-2))) return; }
            catch (EntryPointNotFoundException) { }
            try { SetProcessDPIAware(); } catch (EntryPointNotFoundException) { }
        }

        public static float SystemDpi()
        {
            try { uint d = GetDpiForSystem(); if (d > 0) return d; }
            catch (EntryPointNotFoundException) { }
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX;
        }

        // ---- IP helper
        [DllImport("iphlpapi.dll")] public static extern int GetBestInterface(uint destAddr, out uint bestIfIndex);
        [DllImport("iphlpapi.dll")] public static extern int ConvertInterfaceIndexToLuid(uint index, out ulong luid);
        [DllImport("iphlpapi.dll")] public static extern void InitializeIpForwardEntry(IntPtr row);
        [DllImport("iphlpapi.dll")] public static extern int CreateIpForwardEntry2(IntPtr row);
        [DllImport("iphlpapi.dll")] public static extern int DeleteIpForwardEntry2(IntPtr row);
        [DllImport("iphlpapi.dll")] public static extern void InitializeUnicastIpAddressEntry(IntPtr row);
        [DllImport("iphlpapi.dll")] public static extern int CreateUnicastIpAddressEntry(IntPtr row);
        [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(IntPtr handle, uint ms);

        // ---- Wintun (loaded first by WintunDll.Ensure, from Program Files)
        [DllImport("wintun.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr WintunCreateAdapter(string name, string tunnelType, ref Guid requestedGuid);
        [DllImport("wintun.dll")] public static extern void WintunCloseAdapter(IntPtr adapter);
        [DllImport("wintun.dll")] public static extern void WintunGetAdapterLUID(IntPtr adapter, out ulong luid);
        [DllImport("wintun.dll", SetLastError = true)] public static extern IntPtr WintunStartSession(IntPtr adapter, uint capacity);
        [DllImport("wintun.dll")] public static extern void WintunEndSession(IntPtr session);
        [DllImport("wintun.dll")] public static extern IntPtr WintunGetReadWaitEvent(IntPtr session);
        [DllImport("wintun.dll", SetLastError = true)] public static extern IntPtr WintunReceivePacket(IntPtr session, out uint size);
        [DllImport("wintun.dll")] public static extern void WintunReleaseReceivePacket(IntPtr session, IntPtr packet);
        [DllImport("wintun.dll", SetLastError = true)] public static extern IntPtr WintunAllocateSendPacket(IntPtr session, uint size);
        [DllImport("wintun.dll")] public static extern void WintunSendPacket(IntPtr session, IntPtr packet);

        // ---- Event tracing
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void EventRecordCallback(IntPtr record);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] public static extern int StartTraceW(out ulong handle, string name, IntPtr props);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] public static extern int ControlTraceW(ulong handle, string name, IntPtr props, uint code);
        [DllImport("advapi32.dll")]
        public static extern int EnableTraceEx2(ulong handle, ref Guid provider, uint controlCode, byte level,
                                                ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, IntPtr parameters);
        [DllImport("advapi32.dll", SetLastError = true)] public static extern ulong OpenTraceW(IntPtr logfile);
        [DllImport("advapi32.dll")] public static extern int ProcessTrace(ulong[] handles, uint count, IntPtr start, IntPtr end);
        [DllImport("advapi32.dll")] public static extern int CloseTrace(ulong handle);
    }
}
