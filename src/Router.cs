using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace NetBond
{
    class Upstream
    {
        public Socket Socket;
        public Adapter Adapter;   // null = connected directly through normal Windows routing
    }

    enum Fault { Destination = 0, Ambiguous = 1, Local = 2 }

    /// <summary>
    /// Picks the physical adapter for every new connection and opens the upstream socket
    /// pinned to that adapter (source address + IP_UNICAST_IF), with fail-over.
    /// </summary>
    class Router
    {
        const int IP_UNICAST_IF = 31;
        const int OverallMs = 20000;

        readonly Config cfg;
        readonly AdapterManager mgr;
        readonly object rankGate = new object();
        int rr;
        public volatile bool Suspended;   // true: do not pin connections to adapters, use normal Windows routing
        public int DirectActive;
        public long DirectTotal;

        public Router(Config cfg, AdapterManager mgr)
        {
            this.cfg = cfg;
            this.mgr = mgr;
        }

        /// <summary>Whether a destination should be spread across the bonded adapters at all.</summary>
        public bool ShouldBond(IPAddress ip)
        {
            if (cfg.BypassPrivate && Util.IsPrivate(ip)) return false;
            if (cfg.VpnGuard)
            {
                int best = Interop.BestInterfaceIndex(ip);
                if (best > 0 && !mgr.IsBondedIndex(best)) return false; // Windows routes this elsewhere (VPN etc.): do not interfere
            }
            return true;
        }

        public Socket CreateBound(Adapter a)
        {
            Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                s.NoDelay = true;
                Util.SetKeepAlive(s);
                if (a.IfIndex > 0)
                    s.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)IP_UNICAST_IF, IPAddress.HostToNetworkOrder(a.IfIndex));
                s.Bind(new IPEndPoint(a.Address, 0));
                return s;
            }
            catch
            {
                Util.CloseQuiet(s);
                throw;
            }
        }

        Adapter FindPin(string host, List<Adapter> candidates)
        {
            if (host == null || cfg.Pins.Count == 0) return null;
            string h = host.ToLowerInvariant();
            foreach (Pin p in cfg.Pins)
            {
                if (h == p.Suffix || h.EndsWith("." + p.Suffix))
                {
                    foreach (Adapter a in candidates)
                        if (string.Equals(a.Name, p.Adapter, StringComparison.OrdinalIgnoreCase)) return a;
                }
            }
            return null;
        }

        /// <summary>Adapters in preference order: least loaded relative to their weight first.</summary>
        List<Adapter> Rank(string host)
        {
            Adapter[] snap = mgr.Snapshot;
            List<Adapter> cand = new List<Adapter>();
            foreach (Adapter a in snap) if (a.Present && !a.InCooldown) cand.Add(a);
            if (cand.Count == 0) foreach (Adapter a in snap) if (a.Present) cand.Add(a); // everything cooling down: try anyway
            if (cand.Count == 0) return cand;

            int n = cand.Count;
            int off = (int)((uint)Interlocked.Increment(ref rr) % (uint)n);
            List<Adapter> ordered = new List<Adapter>();
            List<double> scores = new List<double>();
            for (int i = 0; i < n; i++)
            {
                Adapter a = cand[(off + i) % n];
                double w = Math.Max(a.WeightMbps, 0.1);
                int active = Thread.VolatileRead(ref a.Active);
                double score = (active + 1 + 8.0 * a.Utilization()) / w;
                // An idle line is always worth using before piling more onto a busy one (long downloads are
                // few connections; pure weight ratios would put the first several all on the fastest adapter).
                // Among idle adapters the faster one still goes first.
                if (active == 0) score -= 1e9;
                int pos = ordered.Count;
                while (pos > 0 && score < scores[pos - 1] - 1e-12) pos--; // stable insertion by score
                ordered.Insert(pos, a);
                scores.Insert(pos, score);
            }
            Adapter pinned = FindPin(host, ordered);
            if (pinned != null)
            {
                ordered.Remove(pinned);
                ordered.Insert(0, pinned);
            }
            return ordered;
        }

        public static Fault Classify(Exception ex)
        {
            SocketException se = ex as SocketException;
            if (se == null) return Fault.Ambiguous;
            switch (se.SocketErrorCode)
            {
                case SocketError.ConnectionRefused:
                case SocketError.ConnectionReset:
                case SocketError.ConnectionAborted:
                    return Fault.Destination;
                case SocketError.AddressNotAvailable:
                case SocketError.NetworkDown:
                case SocketError.NetworkUnreachable:
                case SocketError.AccessDenied:
                case SocketError.AddressFamilyNotSupported:
                    return Fault.Local;
                default:
                    return Fault.Ambiguous;
            }
        }

        void Penalize(Adapter a, string why)
        {
            int n = Interlocked.Increment(ref a.FailStreak);
            Log.Debug("adapter " + a.Name + " fault #" + n + ": " + why);
            if (n >= 3)
            {
                Interlocked.Exchange(ref a.CooldownUntilTicks, DateTime.UtcNow.AddSeconds(30).Ticks);
                a.FailStreak = 0;
                Log.Warn("Adapter '" + a.Name + "' failed 3 times in a row (" + why + "); skipping it for 30 s.");
            }
        }

        public async Task<Upstream> ConnectAsync(string host, IPAddress[] ips, int port)
        {
            List<IPAddress> v4 = new List<IPAddress>();
            foreach (IPAddress ip in ips) if (ip.AddressFamily == AddressFamily.InterNetwork) v4.Add(ip);
            if (Suspended || v4.Count == 0 || !ShouldBond(v4[0])) return await ConnectDirect(ips, port);

            List<Adapter> ranked;
            lock (rankGate)
            {
                ranked = Rank(host);
                // Reserve the winner immediately so a burst of simultaneous connects spreads out.
                if (ranked.Count > 0) Interlocked.Increment(ref ranked[0].Active);
            }
            if (ranked.Count == 0) return await ConnectDirect(ips, port);

            Stopwatch sw = Stopwatch.StartNew();
            Exception last = null;
            List<Adapter> deferred = new List<Adapter>();
            bool allLocal = true;

            for (int i = 0; i < ranked.Count; i++)
            {
                Adapter a = ranked[i];
                if (i > 0)
                {
                    if (sw.ElapsedMilliseconds > OverallMs) break;
                    Interlocked.Increment(ref a.Active);
                }
                Fault worst = Fault.Destination;
                string why = null;
                int tried = 0;
                foreach (IPAddress ip in v4)
                {
                    if (tried++ >= 2) break;
                    Socket s = null;
                    try
                    {
                        s = CreateBound(a);
                        await Util.ConnectT(s, new IPEndPoint(ip, port), cfg.ConnectTimeoutMs);
                        a.FailStreak = 0;
                        Interlocked.Increment(ref a.TotalConnections);
                        // Adapters that timed out where this one worked really were at fault.
                        foreach (Adapter d in deferred) Penalize(d, "timed out where '" + a.Name + "' connected");
                        return new Upstream { Socket = s, Adapter = a };   // reservation stays until the tunnel ends
                    }
                    catch (Exception ex)
                    {
                        Util.CloseQuiet(s);
                        last = ex;
                        why = ex.Message;
                        Fault f = Classify(ex);
                        if (f > worst) worst = f;
                        if (f == Fault.Local) break;
                    }
                }
                Interlocked.Decrement(ref a.Active);
                if (worst != Fault.Local) allLocal = false;
                if (worst == Fault.Local) Penalize(a, why);
                else if (worst == Fault.Ambiguous) deferred.Add(a);
            }

            // Every adapter failed locally (bind/route errors): Windows' own routing is the safest last resort.
            if (allLocal && last != null) return await ConnectDirect(ips, port);
            throw last ?? new IOException("no adapter could connect");
        }

        async Task<Upstream> ConnectDirect(IPAddress[] ips, int port)
        {
            Exception last = null;
            int tried = 0;
            foreach (IPAddress ip in ips)
            {
                if (tried++ >= 3) break;
                Socket s = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    s.NoDelay = true;
                    Util.SetKeepAlive(s);
                    await Util.ConnectT(s, new IPEndPoint(ip, port), cfg.ConnectTimeoutMs);
                    Interlocked.Increment(ref DirectActive);
                    Interlocked.Increment(ref DirectTotal);
                    return new Upstream { Socket = s, Adapter = null };
                }
                catch (Exception ex)
                {
                    Util.CloseQuiet(s);
                    last = ex;
                }
            }
            throw last ?? new IOException("no address to connect to");
        }

        public void Release(Upstream up)
        {
            if (up == null) return;
            Util.CloseQuiet(up.Socket);
            if (up.Adapter != null) Interlocked.Decrement(ref up.Adapter.Active);
            else Interlocked.Decrement(ref DirectActive);
        }
    }
}
