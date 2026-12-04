using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NetBond
{
    static class HttpParse
    {
        /// <summary>Index just past the first CRLFCRLF in buf[0..len), or -1.</summary>
        public static int FindHeaderEnd(byte[] buf, int len)
        {
            for (int i = 3; i < len; i++)
                if (buf[i] == 10 && buf[i - 1] == 13 && buf[i - 2] == 10 && buf[i - 3] == 13) return i + 1;
            return -1;
        }

        /// <summary>
        /// Rewrites an absolute-form proxy request ("GET http://h/p HTTP/1.1") to origin-form for the server.
        /// Forces "Connection: close" (one request per tunnel) unless the client asks for an Upgrade.
        /// </summary>
        public static bool BuildForward(string[] lines, out string host, out int port, out byte[] request, out string error)
        {
            host = null; port = 80; request = null; error = null;
            string[] parts = lines[0].Split(' ');
            if (parts.Length != 3) { error = "bad request line"; return false; }
            string method = parts[0], target = parts[1], version = parts[2];
            if (!target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) { error = "only http:// absolute URLs are supported"; return false; }
            string rest = target.Substring(7);
            int slash = rest.IndexOfAny(new[] { '/', '?' });
            string authority = slash < 0 ? rest : rest.Substring(0, slash);
            string pathq = slash < 0 ? "/" : rest.Substring(slash);
            if (pathq[0] == '?') pathq = "/" + pathq;
            int at = authority.LastIndexOf('@');
            if (at >= 0) authority = authority.Substring(at + 1);
            if (!Util.TryParseHostPort(authority, 80, out host, out port)) { error = "bad host"; return false; }

            bool hasUpgrade = false, hasHost = false;
            for (int i = 1; i < lines.Length; i++)
            {
                int c = lines[i].IndexOf(':');
                if (c <= 0) continue;
                string n = lines[i].Substring(0, c).Trim().ToLowerInvariant();
                if (n == "upgrade") hasUpgrade = true;
                if (n == "host") hasHost = true;
            }

            StringBuilder sb = new StringBuilder();
            sb.Append(method).Append(' ').Append(pathq).Append(' ').Append(version).Append("\r\n");
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Length == 0) continue;
                int c = line.IndexOf(':');
                if (c <= 0) continue;
                string n = line.Substring(0, c).Trim().ToLowerInvariant();
                if (n == "proxy-connection" || n == "proxy-authorization") continue;
                if (!hasUpgrade && (n == "connection" || n == "keep-alive")) continue;
                sb.Append(line).Append("\r\n");
            }
            if (!hasHost) sb.Append("Host: ").Append(authority).Append("\r\n");
            if (!hasUpgrade) sb.Append("Connection: close\r\n");
            sb.Append("\r\n");
            request = Util.Latin1.GetBytes(sb.ToString());
            return true;
        }
    }

    /// <summary>Local SOCKS5 + HTTP(S) proxy on 127.0.0.1 that sends every connection out through the Router.</summary>
    class ProxyServer
    {
        const int HandshakeMs = 15000;
        const int MaxHeader = 65536;

        readonly Config cfg;
        readonly Router router;
        readonly AdapterManager mgr;
        TcpListener listener;
        volatile bool running;
        public int BoundPort;
        public long TotalAccepted;

        public ProxyServer(Config cfg, Router router, AdapterManager mgr)
        {
            this.cfg = cfg;
            this.router = router;
            this.mgr = mgr;
        }

        public void Start()
        {
            listener = new TcpListener(IPAddress.Loopback, cfg.Port);
            listener.ExclusiveAddressUse = true;   // nobody else may share/hijack the port
            listener.Start(512);
            BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            running = true;
            Util.Observe(AcceptLoop());
        }

        public void Stop()
        {
            running = false;
            try { if (listener != null) listener.Stop(); } catch { }
        }

        async Task AcceptLoop()
        {
            while (running)
            {
                Socket c = null;
                try { c = await listener.AcceptSocketAsync(); }
                catch (Exception) { if (!running) return; }
                if (c == null) { await Task.Delay(50); continue; }
                Interlocked.Increment(ref TotalAccepted);
                Util.Observe(HandleClient(c));
            }
        }

        async Task HandleClient(Socket client)
        {
            try
            {
                client.NoDelay = true;
                Util.SetKeepAlive(client);
                NetworkStream cs = new NetworkStream(client, false);
                byte[] first = new byte[1];
                int n = await Util.ReadT(cs, first, 0, 1, HandshakeMs);
                if (n <= 0) return;
                if (first[0] == 5) await HandleSocks5(client, cs);
                else await HandleHttp(client, cs, first[0]);
            }
            catch (Exception ex)
            {
                Log.Debug("client error: " + ex.Message);
            }
            finally
            {
                Util.CloseQuiet(client);
            }
        }

        // ---------------------------------------------------------------- SOCKS5

        static byte[] SocksReply(byte rep)
        {
            return new byte[] { 5, rep, 0, 1, 0, 0, 0, 0, 0, 0 };
        }

        static byte SocksCode(Exception ex)
        {
            SocketException se = ex as SocketException;
            if (se != null)
            {
                switch (se.SocketErrorCode)
                {
                    case SocketError.ConnectionRefused: return 5;
                    case SocketError.NetworkUnreachable: return 3;
                    case SocketError.HostUnreachable:
                    case SocketError.HostNotFound:
                    case SocketError.NoData:
                    case SocketError.TryAgain:
                    case SocketError.TimedOut: return 4;
                }
            }
            if (ex is TimeoutException) return 4;
            return 1;
        }

        async Task HandleSocks5(Socket client, NetworkStream cs)
        {
            byte[] b = new byte[262];
            await Util.ReadExact(cs, b, 1, HandshakeMs);
            int nm = b[0];
            bool noAuth = false;
            if (nm > 0)
            {
                await Util.ReadExact(cs, b, nm, HandshakeMs);
                for (int i = 0; i < nm; i++) if (b[i] == 0) noAuth = true;
            }
            if (!noAuth)
            {
                await cs.WriteAsync(new byte[] { 5, 0xFF }, 0, 2);
                return;
            }
            await cs.WriteAsync(new byte[] { 5, 0 }, 0, 2);

            await Util.ReadExact(cs, b, 4, HandshakeMs);
            if (b[0] != 5) return;
            int cmd = b[1], atyp = b[3];
            string host = null;
            IPAddress literal = null;
            if (atyp == 1)
            {
                await Util.ReadExact(cs, b, 4, HandshakeMs);
                byte[] a = new byte[4];
                Array.Copy(b, a, 4);
                literal = new IPAddress(a);
                host = literal.ToString();
            }
            else if (atyp == 3)
            {
                await Util.ReadExact(cs, b, 1, HandshakeMs);
                int len = b[0];
                if (len == 0) { await cs.WriteAsync(SocksReply(1), 0, 10); return; }
                await Util.ReadExact(cs, b, len, HandshakeMs);
                host = Encoding.ASCII.GetString(b, 0, len);
            }
            else if (atyp == 4)
            {
                await Util.ReadExact(cs, b, 16, HandshakeMs);
                byte[] a = new byte[16];
                Array.Copy(b, a, 16);
                literal = new IPAddress(a);
                host = literal.ToString();
            }
            else
            {
                await cs.WriteAsync(SocksReply(8), 0, 10);
                return;
            }
            await Util.ReadExact(cs, b, 2, HandshakeMs);
            int port = (b[0] << 8) | b[1];
            if (cmd != 1)
            {
                // BIND / UDP ASSOCIATE are not supported (TCP only).
                await cs.WriteAsync(SocksReply(7), 0, 10);
                return;
            }
            if (port == 0) { await cs.WriteAsync(SocksReply(1), 0, 10); return; }

            Upstream up = null;
            byte rep = 0;
            try
            {
                IPAddress[] ips = literal != null ? new[] { literal } : await Resolve(host);
                up = await router.ConnectAsync(literal != null ? null : host, ips, port);
            }
            catch (Exception ex)
            {
                rep = SocksCode(ex);
                Log.Debug("socks connect to " + host + ":" + port + " failed: " + ex.Message);
            }
            if (up == null)
            {
                await cs.WriteAsync(SocksReply(rep == 0 ? (byte)1 : rep), 0, 10);
                return;
            }
            try
            {
                Log.Debug("socks " + host + ":" + port + " via " + (up.Adapter != null ? up.Adapter.Name : "direct"));
                await cs.WriteAsync(SocksReply(0), 0, 10);
                await Tunnel(client, up);
            }
            finally
            {
                router.Release(up);
            }
        }

        // ---------------------------------------------------------------- HTTP

        static byte[] HttpMsg(int code, string reason, string body)
        {
            byte[] bb = Encoding.UTF8.GetBytes(body);
            string head = "HTTP/1.1 " + code + " " + reason + "\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: " +
                          bb.Length + "\r\nConnection: close\r\n\r\n";
            byte[] h = Encoding.ASCII.GetBytes(head);
            byte[] all = new byte[h.Length + bb.Length];
            Buffer.BlockCopy(h, 0, all, 0, h.Length);
            Buffer.BlockCopy(bb, 0, all, h.Length, bb.Length);
            return all;
        }

        static async Task WriteAll(NetworkStream s, byte[] data)
        {
            await s.WriteAsync(data, 0, data.Length);
        }

        string StatusText()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("NetBond proxy is running on 127.0.0.1:").Append(BoundPort).Append("\r\n");
            sb.Append(router.Suspended
                ? "Mode: SUSPENDED (fewer than 2 usable connections; traffic uses normal routing, resumes automatically)\r\n\r\n"
                : "Mode: active\r\n\r\n");
            foreach (Adapter a in mgr.Snapshot)
            {
                sb.Append(a.Name).Append("  ").Append(a.Address).Append("  ")
                  .Append(a.Present ? (a.InCooldown ? "cooling down" : "online") : "offline")
                  .Append("  weight ").Append(a.WeightMbps.ToString("0")).Append(" Mbps  active ").Append(a.Active)
                  .Append("  down ").Append(Util.FormatBytes(Interlocked.Read(ref a.BytesDown)))
                  .Append("  up ").Append(Util.FormatBytes(Interlocked.Read(ref a.BytesUp))).Append("\r\n");
            }
            return sb.ToString();
        }

        async Task HandleHttp(Socket client, NetworkStream cs, byte firstByte)
        {
            byte[] buf = new byte[MaxHeader];
            buf[0] = firstByte;
            int len = 1;
            int end;
            while (true)
            {
                end = HttpParse.FindHeaderEnd(buf, len);
                if (end >= 0) break;
                if (len >= buf.Length) { await WriteAll(cs, HttpMsg(431, "Request Header Fields Too Large", "Header too large\r\n")); return; }
                int n = await Util.ReadT(cs, buf, len, buf.Length - len, HandshakeMs);
                if (n <= 0) return;
                len += n;
            }
            string head = Util.Latin1.GetString(buf, 0, end - 4);
            string[] lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] parts = lines[0].Split(' ');
            if (parts.Length != 3 || !parts[2].StartsWith("HTTP/", StringComparison.Ordinal))
            {
                await WriteAll(cs, HttpMsg(400, "Bad Request", "Bad request\r\n"));
                return;
            }
            byte[] leftover = new byte[len - end];
            Buffer.BlockCopy(buf, end, leftover, 0, leftover.Length);

            string host;
            int port;
            byte[] forward = null;
            bool isConnect = string.Equals(parts[0], "CONNECT", StringComparison.OrdinalIgnoreCase);

            if (isConnect)
            {
                if (!Util.TryParseHostPort(parts[1], 443, out host, out port))
                {
                    await WriteAll(cs, HttpMsg(400, "Bad Request", "Bad CONNECT target\r\n"));
                    return;
                }
            }
            else if (parts[1].StartsWith("/", StringComparison.Ordinal))
            {
                // Someone opened the proxy port in a browser: show status instead of proxying.
                await WriteAll(cs, HttpMsg(200, "OK", StatusText()));
                return;
            }
            else
            {
                string err;
                if (!HttpParse.BuildForward(lines, out host, out port, out forward, out err))
                {
                    await WriteAll(cs, HttpMsg(400, "Bad Request", err + "\r\n"));
                    return;
                }
            }

            Upstream up = null;
            string failure = null;
            try
            {
                IPAddress[] ips;
                IPAddress lit;
                if ((host.IndexOf(':') >= 0 || Util.IsDottedQuad(host)) && IPAddress.TryParse(host, out lit)) ips = new[] { lit };
                else ips = await Resolve(host);
                up = await router.ConnectAsync(PinHost(host), ips, port);
            }
            catch (Exception ex)
            {
                failure = ex.Message;
                Log.Debug("http connect to " + host + ":" + port + " failed: " + ex.Message);
            }
            if (up == null)
            {
                await WriteAll(cs, HttpMsg(502, "Bad Gateway", "NetBond could not reach " + host + ":" + port + " (" + failure + ")\r\n"));
                return;
            }
            try
            {
                Log.Debug((isConnect ? "connect " : "http ") + host + ":" + port + " via " + (up.Adapter != null ? up.Adapter.Name : "direct"));
                NetworkStream us = new NetworkStream(up.Socket, false);
                if (isConnect)
                {
                    await WriteAll(cs, Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"));
                }
                else
                {
                    await us.WriteAsync(forward, 0, forward.Length);
                }
                if (leftover.Length > 0) await us.WriteAsync(leftover, 0, leftover.Length);
                await Tunnel(client, up);
            }
            finally
            {
                router.Release(up);
            }
        }

        /// <summary>Host name to use for pin rules: null when the host is an IP literal.</summary>
        static string PinHost(string host)
        {
            if (host.IndexOf(':') >= 0 || Util.IsDottedQuad(host)) return null;
            return host;
        }

        // ---------------------------------------------------------------- shared

        /// <summary>Test hook only: fixed name -> address map consulted before DNS.</summary>
        public Dictionary<string, IPAddress> TestHostMap;

        async Task<IPAddress[]> Resolve(string host)
        {
            IPAddress mapped;
            if (TestHostMap != null && TestHostMap.TryGetValue(host, out mapped)) return new[] { mapped };
            Task<IPAddress[]> t = Dns.GetHostAddressesAsync(host);
            using (CancellationTokenSource cts = new CancellationTokenSource())
            {
                Task d = Task.Delay(cfg.ConnectTimeoutMs, cts.Token);
                Task done = await Task.WhenAny(t, d);
                if (done != t)
                {
                    Util.Observe(t);
                    throw new TimeoutException("DNS timeout for " + host);
                }
                cts.Cancel();
            }
            IPAddress[] all = await t;
            List<IPAddress> v4 = new List<IPAddress>();
            List<IPAddress> v6 = new List<IPAddress>();
            foreach (IPAddress a in all)
            {
                if (a.AddressFamily == AddressFamily.InterNetwork) v4.Add(a);
                else if (a.AddressFamily == AddressFamily.InterNetworkV6) v6.Add(a);
            }
            v4.AddRange(v6);
            if (v4.Count == 0) throw new SocketException((int)SocketError.HostNotFound);
            return v4.ToArray();
        }

        async Task Tunnel(Socket client, Upstream up)
        {
            Task c2u = Pump(client, up.Socket, up.Adapter, true);
            Task u2c = Pump(up.Socket, client, up.Adapter, false);
            Task first = await Task.WhenAny(c2u, u2c);
            if (first == u2c)
            {
                // Server finished. Give the client a grace period to finish, then cut it.
                Task grace = Task.Delay(60000);
                Task t = await Task.WhenAny(c2u, grace);
                if (t != c2u)
                {
                    Util.CloseQuiet(client);
                    Util.CloseQuiet(up.Socket);
                }
            }
            await Task.WhenAll(c2u, u2c);
        }

        async Task Pump(Socket src, Socket dst, Adapter a, bool toUpstream)
        {
            byte[] buf = new byte[32768];
            try
            {
                NetworkStream s = new NetworkStream(src, false);
                NetworkStream d = new NetworkStream(dst, false);
                while (true)
                {
                    int n = await s.ReadAsync(buf, 0, buf.Length);
                    if (n <= 0) break;
                    await d.WriteAsync(buf, 0, n);
                    if (a != null)
                    {
                        if (toUpstream) Interlocked.Add(ref a.BytesUp, n);
                        else Interlocked.Add(ref a.BytesDown, n);
                    }
                }
                try { dst.Shutdown(SocketShutdown.Send); } catch { }
            }
            catch (Exception)
            {
                Util.CloseQuiet(src);
                Util.CloseQuiet(dst);
            }
        }
    }
}
