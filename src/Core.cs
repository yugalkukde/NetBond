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
        bool proxyActive;      // the Windows proxy is currently pointed at NetBond
        bool proxyWanted;      // the user wants it pointed at NetBond (applied only while not suspended)
        bool suspended;
        int flipVotes;         // consecutive checks that disagree with the current suspended state

        public Core(Config cfg)
        {
            Cfg = cfg;
            Adapters = new AdapterManager(cfg);
            Router = new Router(cfg, Adapters);
            Server = new ProxyServer(cfg, Router, Adapters);
        }

        public bool SystemProxyActive { get { return proxyActive; } }
        public bool SystemProxyWanted { get { return proxyWanted; } }
        public bool Suspended { get { return suspended; } }
        public int Port { get { return Server.BoundPort; } }

        /// <summary>Number of internet-capable adapters that are currently up.</summary>
        public int UsableCount()
        {
            int n = 0;
            foreach (Adapter a in Adapters.Snapshot) if (a.Present) n++;
            return n;
        }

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
                proxyWanted = wantSystemProxy;
                EvaluateSuspension(true);   // decide immediately at start-up: no waiting period
                try { lock (gate) { ApplyProxyState(); } }
                catch (Exception ex) { Log.Warn("could not set the Windows proxy: " + ex.Message); }
                if (!proxyActive) SystemProxy.RecoverStale();
                refreshTimer = new Timer(delegate { SafeRefresh(); }, null, 5000, 5000);
            }
            Log.Info("NetBond proxy listening on 127.0.0.1:" + Server.BoundPort + " (SOCKS5 and HTTP/HTTPS on the same port).");
        }

        void SafeRefresh()
        {
            try
            {
                Adapters.Refresh();
                EvaluateSuspension(false);
            }
            catch (Exception ex) { Log.Warn("refresh: " + ex.Message); }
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

        /// <summary>The Windows proxy should be on only when wanted AND not suspended. Call with 'gate' held.</summary>
        void ApplyProxyState()
        {
            bool shouldBeOn = proxyWanted && !suspended && !stopped;
            if (shouldBeOn && !proxyActive) { SystemProxy.Enable(Server.BoundPort); proxyActive = true; }
            else if (!shouldBeOn && proxyActive) { SystemProxy.Disable(); proxyActive = false; }
        }

        public void SetSystemProxy(bool on)
        {
            lock (gate)
            {
                if (stopped) return;
                bool prev = proxyWanted;
                proxyWanted = on;
                try { ApplyProxyState(); }
                catch { proxyWanted = prev; throw; }
            }
        }

        public void SetAutoSuspend(bool on)
        {
            Cfg.AutoSuspend = on;
            EvaluateSuspension(true);
        }

        /// <summary>
        /// Suspends NetBond while fewer than 2 internet connections are up (nothing to combine), and resumes it when a second one
        /// appears. While suspended the Windows proxy is restored to its previous settings and new connections use normal Windows
        /// routing. A change needs two consecutive checks (about 10 s) unless 'immediate', so a flapping Wi-Fi does not toggle it.
        /// </summary>
        public void EvaluateSuspension(bool immediate)
        {
            int n = UsableCount();
            bool shouldSuspend = Cfg.AutoSuspend && n < 2;
            bool changed = false;
            lock (gate)
            {
                if (stopped) return;
                if (shouldSuspend == suspended) { flipVotes = 0; return; }
                if (!immediate && ++flipVotes < 2) return;
                flipVotes = 0;
                suspended = shouldSuspend;
                Router.Suspended = shouldSuspend;
                changed = true;
                try { ApplyProxyState(); }
                catch (Exception ex) { Log.Warn("could not update the Windows proxy: " + ex.Message); }
            }
            if (!changed) return;
            if (shouldSuspend)
                Log.Info("SUSPENDED: only " + n + " usable connection" + (n == 1 ? "" : "s") +
                         ", nothing to combine. Windows proxy restored, new connections use normal routing. " +
                         "Resumes automatically when a second connection is up.");
            else if (!Cfg.AutoSuspend)
                Log.Info("RESUMED (auto-suspend is turned off).");
            else
                Log.Info("RESUMED: " + n + " usable connections.");
        }

        public void Stop()
        {
            lock (gate)
            {
                if (stopped) return;
                stopped = true;
                if (proxyActive)
                {
                    try { SystemProxy.Disable(); proxyActive = false; } catch (Exception ex) { Log.Warn("could not restore proxy: " + ex.Message); }
                }
            }
            try { if (tickTimer != null) tickTimer.Dispose(); } catch { }
            try { if (refreshTimer != null) refreshTimer.Dispose(); } catch { }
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
                Log.Warn(Cfg.AutoSuspend
                    ? "Fewer than 2 usable adapters: NetBond stays suspended until a second connection is up. Run 'NetBondCli adapters' to see why others were skipped."
                    : "Fewer than 2 usable adapters: nothing to combine yet. Run 'NetBondCli adapters' to see why others were skipped.");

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
