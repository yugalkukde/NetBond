using System;
using System.Collections.Generic;
using System.IO;

namespace NetBond
{
    class Pin
    {
        public string Suffix;
        public string Adapter;
    }

    class Config
    {
        public static readonly string[] DefaultExclude =
        {
            "vpn", "pangp", "globalprotect", "anyconnect", "fortinet", "forticlient", "openvpn", "wireguard",
            "wintun", "tailscale", "zerotier", "nordlynx", "tap-windows", "virtual", "vmware", "virtualbox",
            "vbox", "hyper-v", "vethernet", "docker", "wsl", "bluetooth", "npcap", "teredo", "isatap", "6to4",
            "loopback", "pseudo"
        };

        public int Port = 1080;
        public bool BypassPrivate = true;     // never force LAN/loopback/link-local traffic onto an adapter
        public bool VpnGuard = true;          // leave traffic alone when Windows routes it via a non-bonded adapter (VPN)
        public bool SystemProxy = false;      // default for "use as Windows system proxy"
        public bool AutoSuspend = true;       // pause NetBond while fewer than 2 internet connections are up
        public int ConnectTimeoutMs = 8000;
        public string CalibrateUrl = "https://speed.cloudflare.com/__down?bytes=100000000";
        public List<string> Exclude = new List<string>(DefaultExclude);
        public List<string> Include = new List<string>();
        public Dictionary<string, double> Weights = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        public List<Pin> Pins = new List<Pin>();

        public static string FilePath { get { return Path.Combine(Paths.Dir, "config.ini"); } }

        static bool ParseBool(string v)
        {
            v = v.Trim().ToLowerInvariant();
            return v == "1" || v == "true" || v == "yes" || v == "on";
        }

        public static Config Load()
        {
            Config c = new Config();
            try
            {
                if (!File.Exists(FilePath))
                {
                    WriteTemplate();
                    return c;
                }
                foreach (string raw in File.ReadAllLines(FilePath))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) { Log.Warn("config: ignoring line '" + line + "'"); continue; }
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = line.Substring(eq + 1).Trim();
                    switch (k)
                    {
                        case "port":
                            int p;
                            if (int.TryParse(v, out p) && p >= 1 && p <= 65535) c.Port = p;
                            else Log.Warn("config: bad port '" + v + "'");
                            break;
                        case "bypassprivate": c.BypassPrivate = ParseBool(v); break;
                        case "vpnguard": c.VpnGuard = ParseBool(v); break;
                        case "systemproxy": c.SystemProxy = ParseBool(v); break;
                        case "autosuspend": c.AutoSuspend = ParseBool(v); break;
                        case "connecttimeoutms":
                            int t;
                            if (int.TryParse(v, out t) && t >= 500 && t <= 120000) c.ConnectTimeoutMs = t;
                            else Log.Warn("config: bad connectTimeoutMs '" + v + "'");
                            break;
                        case "calibrateurl": if (v.Length > 0) c.CalibrateUrl = v; break;
                        case "exclude":
                            foreach (string s in v.Split(',')) { string x = s.Trim().ToLowerInvariant(); if (x.Length > 0) c.Exclude.Add(x); }
                            break;
                        case "include":
                            foreach (string s in v.Split(',')) { string x = s.Trim(); if (x.Length > 0) c.Include.Add(x); }
                            break;
                        case "weight":
                            {
                                int i = v.LastIndexOf(':');
                                double w;
                                if (i > 0 && double.TryParse(v.Substring(i + 1), System.Globalization.NumberStyles.Float,
                                        System.Globalization.CultureInfo.InvariantCulture, out w) && w > 0)
                                    c.Weights[v.Substring(0, i).Trim()] = w;
                                else Log.Warn("config: bad weight '" + v + "' (expected AdapterName:Mbps)");
                                break;
                            }
                        case "pin":
                            {
                                int i = v.IndexOf(':');
                                if (i > 0 && i < v.Length - 1)
                                    c.Pins.Add(new Pin { Suffix = v.Substring(0, i).Trim().ToLowerInvariant(), Adapter = v.Substring(i + 1).Trim() });
                                else Log.Warn("config: bad pin '" + v + "' (expected host.suffix:AdapterName)");
                                break;
                            }
                        default: Log.Warn("config: unknown key '" + k + "'"); break;
                    }
                }
            }
            catch (Exception ex) { Log.Warn("config: " + ex.Message); }
            return c;
        }

        static void WriteTemplate()
        {
            try
            {
                Directory.CreateDirectory(Paths.Dir);
                File.WriteAllText(FilePath,
@"# NetBond configuration. Lines starting with # are comments. Defaults are shown.

# Local proxy port (listens on 127.0.0.1 only, never on the network).
#port=1080

# Leave LAN / loopback / link-local traffic to Windows (strongly recommended).
#bypassPrivate=true

# If Windows routes a destination through an adapter that is NOT bonded (typically a VPN),
# leave that traffic alone. Setting this to false forces traffic out of the physical adapters
# and therefore BYPASSES your VPN. Only do that if your VPN policy allows it.
#vpnGuard=true

# Turn the Windows system proxy on automatically at start-up.
#systemProxy=false

# Pause NetBond while fewer than 2 internet connections are up (nothing to combine): the Windows proxy
# is restored and traffic uses normal routing. It resumes by itself when a second connection appears.
#autoSuspend=true

#connectTimeoutMs=8000

# Extra substrings (matched against adapter name + description) to treat as non-bondable:
#exclude=hotspot,my-vm-nic

# Only bond these adapters (exact names, comma separated). Empty = auto-detect.
#include=Wi-Fi,Ethernet

# Manual speed weights (Mbps) -> Name:Mbps . Overrides calibration and link speed.
#weight=Ethernet:900
#weight=Wi-Fi:300

# Pin a site (and its sub-domains) to one adapter so it always sees the same public IP
# (useful for banking / logins that dislike IP changes):  host.suffix:AdapterName
#pin=mybank.com:Ethernet
");
            }
            catch { }
        }
    }
}
