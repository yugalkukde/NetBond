using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace NetBond
{
    class Adapter
    {
        public string Id, Name, Description;
        public IPAddress Address, Gateway;
        public int IfIndex;                       // IPv4 interface index; 0 = do not force the interface (tests only)
        public double WeightMbps = 10;
        public string WeightSource = "default";
        public volatile bool Present;

        // live state (updated with Interlocked from many threads)
        public int Active;
        public int FailStreak;
        public long TotalConnections;
        public long BytesDown;                    // upstream -> client
        public long BytesUp;                      // client -> upstream
        public long CooldownUntilTicks;
        public double DownBps, UpBps;             // smoothed bytes/second
        long lastDown, lastUp;

        public bool InCooldown { get { return DateTime.UtcNow.Ticks < Interlocked.Read(ref CooldownUntilTicks); } }

        public void Tick(double seconds)
        {
            if (seconds <= 0) return;
            long d = Interlocked.Read(ref BytesDown);
            long u = Interlocked.Read(ref BytesUp);
            double rd = (d - lastDown) / seconds;
            double ru = (u - lastUp) / seconds;
            lastDown = d;
            lastUp = u;
            DownBps = DownBps * 0.6 + rd * 0.4;
            UpBps = UpBps * 0.6 + ru * 0.4;
        }

        /// <summary>0..1 share of this adapter's estimated capacity currently in use.</summary>
        public double Utilization()
        {
            double cap = Math.Max(WeightMbps, 0.1) * 125000.0; // Mbps -> bytes/s
            double u = (DownBps + UpBps) / cap;
            if (u < 0) u = 0;
            return u > 1 ? 1 : u;
        }
    }

    class AdapterManager
    {
        readonly Config cfg;
        readonly object gate = new object();
        readonly Dictionary<string, Adapter> byId = new Dictionary<string, Adapter>();
        Dictionary<string, double> calib = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        bool isFixed;
        volatile Adapter[] snapshot = new Adapter[0];

        public AdapterManager(Config cfg)
        {
            this.cfg = cfg;
            LoadCalibration();
        }

        public Adapter[] Snapshot { get { return snapshot; } }

        public static string CalibrationPath { get { return Path.Combine(Paths.Dir, "calibration.ini"); } }

        public void LoadCalibration()
        {
            Dictionary<string, double> d = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(CalibrationPath))
                {
                    foreach (string line in File.ReadAllLines(CalibrationPath))
                    {
                        int eq = line.LastIndexOf('=');
                        double w;
                        if (eq > 0 && double.TryParse(line.Substring(eq + 1), System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out w) && w > 0)
                            d[line.Substring(0, eq).Trim()] = w;
                    }
                }
            }
            catch (Exception ex) { Log.Warn("calibration: " + ex.Message); }
            calib = d;
        }

        public static void SaveCalibration(Dictionary<string, double> values)
        {
            Directory.CreateDirectory(Paths.Dir);
            StringBuilder sb = new StringBuilder();
            foreach (KeyValuePair<string, double> kv in values)
                sb.Append(kv.Key).Append('=').Append(kv.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append("\r\n");
            File.WriteAllText(CalibrationPath, sb.ToString());
        }

        /// <summary>Test hook: use exactly these adapters and never auto-detect.</summary>
        public void SetFixed(params Adapter[] adapters)
        {
            lock (gate)
            {
                isFixed = true;
                byId.Clear();
                foreach (Adapter a in adapters) byId[a.Id] = a;
                snapshot = adapters;
            }
        }

        public bool IsBondedIndex(int idx)
        {
            if (idx <= 0) return false;
            foreach (Adapter a in snapshot) if (a.Present && a.IfIndex == idx) return true;
            return false;
        }

        static bool ContainsName(List<string> list, string name)
        {
            foreach (string s in list) if (string.Equals(s, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        static string MatchExclude(List<string> patterns, string name, string desc)
        {
            string hay = (name + " | " + desc).ToLowerInvariant();
            foreach (string p in patterns) if (p.Length > 0 && hay.Contains(p)) return p;
            return null;
        }

        /// <summary>Decides whether a NIC is a usable physical uplink. Returns null (with a reason) if not.</summary>
        public static Adapter Evaluate(NetworkInterface nic, Config cfg, out string reason)
        {
            reason = null;
            string name = nic.Name ?? "";
            string desc = nic.Description ?? "";
            bool included = cfg.Include.Count > 0 && ContainsName(cfg.Include, name);
            if (cfg.Include.Count > 0 && !included) { reason = "not in the include list"; return null; }
            if (nic.OperationalStatus != OperationalStatus.Up) { reason = "not connected (" + nic.OperationalStatus + ")"; return null; }
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback || nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
            { reason = "loopback/tunnel interface"; return null; }
            if (!included)
            {
                string hit = MatchExclude(cfg.Exclude, name, desc);
                if (hit != null) { reason = "looks virtual/VPN ('" + hit + "')"; return null; }
            }
            IPInterfaceProperties ip;
            IPv4InterfaceProperties v4;
            try
            {
                ip = nic.GetIPProperties();
                v4 = ip.GetIPv4Properties();
            }
            catch (Exception) { reason = "IPv4 not enabled"; return null; }
            if (v4 == null) { reason = "IPv4 not enabled"; return null; }

            IPAddress addr = null;
            foreach (UnicastIPAddressInformation u in ip.UnicastAddresses)
            {
                if (u.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                byte[] b = u.Address.GetAddressBytes();
                if (b[0] == 169 && b[1] == 254) continue; // APIPA = no real address
                addr = u.Address;
                break;
            }
            if (addr == null) { reason = "no usable IPv4 address"; return null; }

            IPAddress gw = null;
            foreach (GatewayIPAddressInformation g in ip.GatewayAddresses)
            {
                if (g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) { gw = g.Address; break; }
            }
            if (gw == null) { reason = "no IPv4 default gateway (no internet route)"; return null; }

            Adapter a = new Adapter();
            a.Id = nic.Id;
            a.Name = name;
            a.Description = desc;
            a.Address = addr;
            a.Gateway = gw;
            a.IfIndex = v4.Index;
            return a;
        }

        void ApplyWeight(Adapter a, NetworkInterface nic)
        {
            double w;
            if (cfg.Weights.TryGetValue(a.Name, out w)) { a.WeightMbps = w; a.WeightSource = "config"; return; }
            if (calib.TryGetValue(a.Name, out w)) { a.WeightMbps = Math.Max(w, 1); a.WeightSource = "calibrated"; return; }
            long sp = 0;
            try { sp = nic.Speed; } catch { }
            double mbps = (sp > 0 && sp < 100000000000L) ? sp / 1e6 : 10;
            a.WeightMbps = Math.Min(Math.Max(mbps, 1), 1000);
            a.WeightSource = "link speed";
        }

        public void Refresh()
        {
            if (isFixed) return;
            NetworkInterface[] nics;
            try { nics = NetworkInterface.GetAllNetworkInterfaces(); }
            catch (Exception ex) { Log.Warn("adapter scan failed: " + ex.Message); return; }

            HashSet<string> seen = new HashSet<string>();
            lock (gate)
            {
                foreach (NetworkInterface nic in nics)
                {
                    string reason;
                    Adapter cand = Evaluate(nic, cfg, out reason);
                    if (cand == null) continue;
                    seen.Add(cand.Id);
                    Adapter a;
                    if (!byId.TryGetValue(cand.Id, out a))
                    {
                        a = cand;
                        byId[a.Id] = a;
                        ApplyWeight(a, nic);
                        a.Present = true;
                        Log.Info("Adapter online: " + a.Name + " " + a.Address + " via " + a.Gateway + ", weight " +
                                 a.WeightMbps.ToString("0") + " Mbps (" + a.WeightSource + ")");
                    }
                    else
                    {
                        bool wasPresent = a.Present;
                        a.Name = cand.Name;
                        a.Description = cand.Description;
                        a.Address = cand.Address;
                        a.Gateway = cand.Gateway;
                        a.IfIndex = cand.IfIndex;
                        ApplyWeight(a, nic);
                        a.Present = true;
                        if (!wasPresent) Log.Info("Adapter back online: " + a.Name + " " + a.Address);
                    }
                }
                foreach (Adapter a in byId.Values)
                {
                    if (!seen.Contains(a.Id) && a.Present)
                    {
                        a.Present = false;
                        Log.Info("Adapter offline: " + a.Name);
                    }
                }
                List<Adapter> all = new List<Adapter>(byId.Values);
                all.Sort(delegate(Adapter x, Adapter y) { return string.Compare(x.Name, y.Name, StringComparison.OrdinalIgnoreCase); });
                snapshot = all.ToArray();
            }
        }

        public void ReloadCalibrationAndRefresh()
        {
            LoadCalibration();
            Refresh();
        }

        /// <summary>Human-readable list of every NIC and why it is (not) used.</summary>
        public List<string> Describe()
        {
            List<string> lines = new List<string>();
            NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
            foreach (NetworkInterface nic in nics)
            {
                string reason;
                Adapter a = Evaluate(nic, cfg, out reason);
                if (a != null)
                {
                    ApplyWeight(a, nic);
                    lines.Add("  USED     " + a.Name + "  [" + a.Description + "]  " + a.Address + " gw " + a.Gateway +
                              "  index " + a.IfIndex + "  weight " + a.WeightMbps.ToString("0") + " Mbps (" + a.WeightSource + ")");
                }
                else lines.Add("  skipped  " + nic.Name + "  [" + nic.Description + "]  -> " + reason);
            }
            return lines;
        }
    }
}
