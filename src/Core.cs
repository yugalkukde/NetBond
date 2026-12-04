using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Threading;

namespace NetBond
{
    /// <summary>Owns the adapter list, router, proxy listener and background timers.</summary>
    class Core
    {
        public readonly Config Cfg;
        public readonly AdapterManager Adapters;
        public readonly Router Router;
        public readonly ProxyServer Server;

        Timer refreshTimer, tickTimer;
        readonly Stopwatch tickWatch = new Stopwatch();
        readonly object gate = new object();
        bool stopped;
        bool proxyActive;

        public Core(Config cfg)
        {
            Cfg = cfg;
            Adapters = new AdapterManager(cfg);
            Router = new Router(cfg, Adapters);
            Server = new ProxyServer(cfg, Router, Adapters);
        }

        public bool SystemProxyActive { get { return proxyActive; } }
        public int Port { get { return Server.BoundPort; } }

        /// <summary>production = false is used by the self-test (fixed adapters, no registry or timers touching the system).</summary>
        public void Start(bool wantSystemProxy, bool production)
        {
            if (production)
            {
                Adapters.Refresh();
                Summarize();
            }
            Server.Start();
            tickWatch.Start();
            tickTimer = new Timer(delegate { SafeTick(); }, null, 1000, 1000);
            if (production)
            {
                refreshTimer = new Timer(delegate { try { Adapters.Refresh(); } catch (Exception ex) { Log.Warn("refresh: " + ex.Message); } }, null, 5000, 5000);
                if (wantSystemProxy) SetSystemProxy(true);
                else SystemProxy.RecoverStale();
            }
            Log.Info("NetBond proxy listening on 127.0.0.1:" + Server.BoundPort + " (SOCKS5 and HTTP/HTTPS on the same port).");
        }

        void SafeTick()
        {
            try
            {
                double secs = tickWatch.Elapsed.TotalSeconds;
                tickWatch.Restart();
                foreach (Adapter a in Adapters.Snapshot) a.Tick(secs);
            }
            catch { }
        }

        public void SetSystemProxy(bool on)
        {
            lock (gate)
            {
                if (on) { SystemProxy.Enable(Server.BoundPort); proxyActive = true; }
                else { SystemProxy.Disable(); proxyActive = false; }
            }
        }

        public void Stop()
        {
            lock (gate)
            {
                if (stopped) return;
                stopped = true;
            }
            try { if (tickTimer != null) tickTimer.Dispose(); } catch { }
            try { if (refreshTimer != null) refreshTimer.Dispose(); } catch { }
            if (proxyActive)
            {
                try { SystemProxy.Disable(); proxyActive = false; } catch (Exception ex) { Log.Warn("could not restore proxy: " + ex.Message); }
            }
            Server.Stop();
        }

        void Summarize()
        {
            Adapter[] list = Adapters.Snapshot;
            int n = 0;
            foreach (Adapter a in list) if (a.Present) n++;
            Log.Info("Bonding " + n + " adapter(s).");
            foreach (Adapter a in list)
                if (a.Present)
                    Log.Info("  " + a.Name + "  " + a.Address + "  gw " + a.Gateway + "  weight " + a.WeightMbps.ToString("0") +
                             " Mbps (" + a.WeightSource + ")");
            if (n < 2)
                Log.Warn("Fewer than 2 usable adapters: nothing to combine yet. Run 'NetBondCli adapters' to see why others were skipped.");

            // Adapters behind the same gateway almost always share one internet line.
            for (int i = 0; i < list.Length; i++)
                for (int j = i + 1; j < list.Length; j++)
                    if (list[i].Present && list[j].Present && list[i].Gateway != null && list[i].Gateway.Equals(list[j].Gateway))
                        Log.Warn("'" + list[i].Name + "' and '" + list[j].Name + "' use the same gateway (" + list[i].Gateway +
                                 "); they probably share one internet line, so combining them will not add speed.");

            if (Cfg.VpnGuard)
            {
                IPAddress probe = IPAddress.Parse("1.1.1.1");
                int best = Interop.BestInterfaceIndex(probe);
                if (best > 0 && n > 0 && !Adapters.IsBondedIndex(best))
                    Log.Warn("Windows sends internet traffic through '" + Interop.InterfaceNameForIndex(best) +
                             "', which is not a bonded adapter (VPN full tunnel?). VPN guard is ON, so NetBond leaves that traffic " +
                             "untouched and bonding stays inactive. Set vpnGuard=false only if your VPN policy allows bypassing it.");
            }
            else
                Log.Warn("VPN guard is OFF: traffic is forced onto the physical adapters even if Windows would route it through a VPN.");
        }
    }
}
