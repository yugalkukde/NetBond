using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace NetBond
{
    /// <summary>
    /// End-to-end tests that need no internet and no admin rights. Loopback aliases 127.0.0.2 / 127.0.0.3 act as two
    /// physical adapters: the destination server sees which "adapter" address each connection really left from.
    /// </summary>
    static class SelfTest
    {
        static int pass, fail;

        static void Check(bool ok, string msg)
        {
            if (ok) { pass++; Console.WriteLine("  ok    " + msg); }
            else { fail++; Console.WriteLine("  FAIL  " + msg); }
        }

        // ------------------------------------------------------------ fixtures

        class EchoServer
        {
            readonly TcpListener l;
            public readonly int Port;
            public readonly Dictionary<string, int> Sources = new Dictionary<string, int>();
            readonly object gate = new object();

            public EchoServer()
            {
                l = new TcpListener(IPAddress.Loopback, 0);
                l.Start(256);
                Port = ((IPEndPoint)l.LocalEndpoint).Port;
                Thread t = new Thread(Loop);
                t.IsBackground = true;
                t.Start();
            }

            public int Count(string ip)
            {
                lock (gate) { int n; return Sources.TryGetValue(ip, out n) ? n : 0; }
            }

            void Loop()
            {
                while (true)
                {
                    Socket c;
                    try { c = l.AcceptSocket(); } catch { return; }
                    string ip = ((IPEndPoint)c.RemoteEndPoint).Address.ToString();
                    lock (gate) { int n; Sources.TryGetValue(ip, out n); Sources[ip] = n + 1; }
                    Thread t = new Thread(delegate() { Echo(c); });
                    t.IsBackground = true;
                    t.Start();
                }
            }

            static void Echo(Socket c)
            {
                try
                {
                    byte[] b = new byte[65536];
                    while (true)
                    {
                        int n = c.Receive(b);
                        if (n <= 0) break;
                        int sent = 0;
                        while (sent < n) sent += c.Send(b, sent, n - sent, SocketFlags.None);
                    }
                    c.Close();
                }
                catch { try { c.Close(); } catch { } }
            }
        }

        class HttpServer
        {
            readonly TcpListener l;
            public readonly int Port;
            public volatile string LastRequest;
            public string LastBody;
            public string LastSource;

            public HttpServer()
            {
                l = new TcpListener(IPAddress.Loopback, 0);
                l.Start(16);
                Port = ((IPEndPoint)l.LocalEndpoint).Port;
                Thread t = new Thread(Loop);
                t.IsBackground = true;
                t.Start();
            }

            void Loop()
            {
                while (true)
                {
                    Socket c;
                    try { c = l.AcceptSocket(); } catch { return; }
                    LastSource = ((IPEndPoint)c.RemoteEndPoint).Address.ToString();
                    try
                    {
                        c.ReceiveTimeout = 3000;
                        byte[] buf = new byte[65536];
                        int len = 0, end = -1;
                        while (end < 0 && len < buf.Length)
                        {
                            int n = c.Receive(buf, len, buf.Length - len, SocketFlags.None);
                            if (n <= 0) break;
                            len += n;
                            end = HttpParse.FindHeaderEnd(buf, len);
                        }
                        string head = Encoding.ASCII.GetString(buf, 0, end < 0 ? len : end);
                        int cl = 0;
                        foreach (string ln in head.Split(new[] { "\r\n" }, StringSplitOptions.None))
                            if (ln.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) cl = int.Parse(ln.Substring(15).Trim());
                        while (end >= 0 && len - end < cl)
                        {
                            int n = c.Receive(buf, len, buf.Length - len, SocketFlags.None);
                            if (n <= 0) break;
                            len += n;
                        }
                        LastBody = end < 0 ? "" : Encoding.ASCII.GetString(buf, end, len - end);
                        LastRequest = head;
                        c.Send(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello"));
                        c.Shutdown(SocketShutdown.Send);
                        Thread.Sleep(50);
                        c.Close();
                    }
                    catch { try { c.Close(); } catch { } }
                }
            }
        }

        static Adapter Fake(string name, string ip, double weight)
        {
            Adapter a = new Adapter();
            a.Id = "fake-" + name;
            a.Name = name;
            a.Description = name;
            a.Address = IPAddress.Parse(ip);
            a.IfIndex = 0;
            a.WeightMbps = weight;
            a.WeightSource = "test";
            a.Present = true;
            return a;
        }

        static Core MakeCore(Action<Config> tweak, params Adapter[] adapters)
        {
            Config c = new Config();
            c.Port = 0;
            c.BypassPrivate = false;
            c.VpnGuard = false;
            c.ConnectTimeoutMs = 2000;
            if (tweak != null) tweak(c);
            Core core = new Core(c);
            core.Adapters.SetFixed(adapters);
            core.Start(false, false);
            return core;
        }

        static byte[] RecvN(Socket s, int n)
        {
            byte[] b = new byte[n];
            int got = 0;
            while (got < n)
            {
                int r = s.Receive(b, got, n - got, SocketFlags.None);
                if (r <= 0) throw new IOException("closed");
                got += r;
            }
            return b;
        }

        static Socket NewClient(int proxyPort)
        {
            Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            s.ReceiveTimeout = 8000;
            s.SendTimeout = 8000;
            s.NoDelay = true;
            s.Connect(IPAddress.Loopback, proxyPort);
            return s;
        }

        /// <summary>Returns the connected socket, or null with the SOCKS reply code in rep.</summary>
        static Socket Socks5(int proxyPort, string host, int port, out int rep)
        {
            Socket s = NewClient(proxyPort);
            s.Send(new byte[] { 5, 1, 0 });
            byte[] g = RecvN(s, 2);
            if (g[0] != 5 || g[1] != 0) throw new IOException("bad socks greeting reply");
            List<byte> req = new List<byte> { 5, 1, 0 };
            IPAddress ip;
            if (IPAddress.TryParse(host, out ip)) { req.Add(1); req.AddRange(ip.GetAddressBytes()); }
            else { req.Add(3); req.Add((byte)host.Length); req.AddRange(Encoding.ASCII.GetBytes(host)); }
            req.Add((byte)(port >> 8));
            req.Add((byte)(port & 255));
            s.Send(req.ToArray());
            byte[] r = RecvN(s, 10);
            rep = r[1];
            if (rep != 0) { s.Close(); return null; }
            return s;
        }

        static string ReadHead(Socket s)
        {
            List<byte> bytes = new List<byte>();
            byte[] one = new byte[1];
            while (true)
            {
                int n = s.Receive(one, 0, 1, SocketFlags.None);
                if (n <= 0) break;
                bytes.Add(one[0]);
                int c = bytes.Count;
                if (c >= 4 && bytes[c - 1] == 10 && bytes[c - 2] == 13 && bytes[c - 3] == 10 && bytes[c - 4] == 13) break;
            }
            return Encoding.ASCII.GetString(bytes.ToArray());
        }

        static Socket HttpConnect(int proxyPort, string host, int port, out string statusLine)
        {
            Socket s = NewClient(proxyPort);
            s.Send(Encoding.ASCII.GetBytes("CONNECT " + host + ":" + port + " HTTP/1.1\r\nHost: " + host + ":" + port + "\r\n\r\n"));
            string head = ReadHead(s);
            statusLine = head.Split('\r')[0];
            if (!statusLine.Contains(" 200 ")) { s.Close(); return null; }
            return s;
        }

        static bool EchoRoundTrip(Socket s, string text)
        {
            byte[] d = Encoding.ASCII.GetBytes(text);
            s.Send(d);
            byte[] r = RecvN(s, d.Length);
            return Encoding.ASCII.GetString(r) == text;
        }

        static bool WaitFor(Func<bool> cond, int ms)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
            {
                if (cond()) return true;
                Thread.Sleep(25);
            }
            return cond();
        }

        static bool AllIdle(Core core)
        {
            foreach (Adapter a in core.Adapters.Snapshot) if (Thread.VolatileRead(ref a.Active) != 0) return false;
            return core.Router.DirectActive == 0;
        }

        // ------------------------------------------------------------ tests

        static void TestHelpers()
        {
            Console.WriteLine("[helpers]");
            Check(Util.IsPrivate(IPAddress.Parse("10.1.2.3")), "10.x is private");
            Check(Util.IsPrivate(IPAddress.Parse("172.16.0.1")) && Util.IsPrivate(IPAddress.Parse("172.31.255.255")), "172.16/12 private");
            Check(!Util.IsPrivate(IPAddress.Parse("172.32.0.1")) && !Util.IsPrivate(IPAddress.Parse("172.15.0.1")), "172.15 / 172.32 are public");
            Check(Util.IsPrivate(IPAddress.Parse("192.168.0.1")) && Util.IsPrivate(IPAddress.Parse("127.0.0.1")) && Util.IsPrivate(IPAddress.Parse("169.254.1.1")), "192.168 / loopback / APIPA private");
            Check(Util.IsPrivate(IPAddress.Parse("100.64.0.1")) && !Util.IsPrivate(IPAddress.Parse("100.63.0.1")) && !Util.IsPrivate(IPAddress.Parse("100.128.0.1")), "CGNAT 100.64/10 boundaries");
            Check(!Util.IsPrivate(IPAddress.Parse("1.1.1.1")) && !Util.IsPrivate(IPAddress.Parse("8.8.8.8")), "public addresses are not private");
            Check(Util.IsPrivate(IPAddress.Parse("224.0.0.1")), "multicast is never bonded");

            string h; int p;
            Check(Util.TryParseHostPort("example.com:8443", 443, out h, out p) && h == "example.com" && p == 8443, "host:port");
            Check(Util.TryParseHostPort("example.com", 443, out h, out p) && h == "example.com" && p == 443, "host default port");
            Check(Util.TryParseHostPort("[::1]:80", 443, out h, out p) && h == "::1" && p == 80, "[ipv6]:port");
            Check(Util.TryParseHostPort("[::1]", 443, out h, out p) && h == "::1" && p == 443, "[ipv6] default port");
            Check(!Util.TryParseHostPort("host:99999", 443, out h, out p), "port out of range rejected");
            Check(!Util.TryParseHostPort("host:", 443, out h, out p), "empty port rejected");
            Check(!Util.TryParseHostPort(":80", 443, out h, out p), "empty host rejected");

            Check(Util.IsDottedQuad("1.2.3.4") && !Util.IsDottedQuad("1.2.3") && !Util.IsDottedQuad("a.b.c.d") && !Util.IsDottedQuad("1.2.3.256"), "dotted-quad detection");

            byte[] b = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: x\r\n\r\nBODY");
            Check(HttpParse.FindHeaderEnd(b, b.Length) == b.Length - 4, "FindHeaderEnd locates end of headers");
            Check(HttpParse.FindHeaderEnd(b, 10) == -1, "FindHeaderEnd on partial headers");

            string host; int port; byte[] req; string err;
            string[] lines = "GET http://user:pw@Example.com:8080/a/b?x=1 HTTP/1.1\r\nHost: Example.com:8080\r\nProxy-Connection: keep-alive\r\nConnection: keep-alive\r\nKeep-Alive: 5\r\nX-Test: 1".Split(new[] { "\r\n" }, StringSplitOptions.None);
            bool ok = HttpParse.BuildForward(lines, out host, out port, out req, out err);
            string txt = ok ? Encoding.ASCII.GetString(req) : "";
            Check(ok && host == "Example.com" && port == 8080, "absolute URI parsed (userinfo stripped)");
            Check(txt.StartsWith("GET /a/b?x=1 HTTP/1.1\r\n") && txt.Contains("X-Test: 1") && txt.Contains("Connection: close\r\n") &&
                  !txt.Contains("Proxy-Connection") && !txt.Contains("keep-alive") && !txt.Contains("Keep-Alive") && txt.EndsWith("\r\n\r\n"),
                  "request rewritten to origin-form with Connection: close");
            lines = "GET http://h?q=1 HTTP/1.1\r\nHost: h".Split(new[] { "\r\n" }, StringSplitOptions.None);
            ok = HttpParse.BuildForward(lines, out host, out port, out req, out err);
            Check(ok && Encoding.ASCII.GetString(req).StartsWith("GET /?q=1 HTTP/1.1"), "URL without path gets '/' before the query");
            lines = "GET http://h/ws HTTP/1.1\r\nHost: h\r\nConnection: Upgrade\r\nUpgrade: websocket".Split(new[] { "\r\n" }, StringSplitOptions.None);
            ok = HttpParse.BuildForward(lines, out host, out port, out req, out err);
            txt = ok ? Encoding.ASCII.GetString(req) : "";
            Check(ok && txt.Contains("Connection: Upgrade") && txt.Contains("Upgrade: websocket") && !txt.Contains("Connection: close"), "Upgrade (WebSocket) requests keep their Connection header");
            lines = "GET https://h/ HTTP/1.1\r\nHost: h".Split(new[] { "\r\n" }, StringSplitOptions.None);
            Check(!HttpParse.BuildForward(lines, out host, out port, out req, out err), "https:// absolute form rejected");
        }

        static void TestWeightedBalance()
        {
            Console.WriteLine("[weighted balance: SOCKS5 + HTTP CONNECT, weights 3:1]");
            EchoServer echo = new EchoServer();
            Core core = MakeCore(null, Fake("A", "127.0.0.2", 300), Fake("B", "127.0.0.3", 100));
            List<Socket> open = new List<Socket>();
            bool allOk = true;
            for (int i = 0; i < 40; i++)
            {
                int rep;
                Socket s = Socks5(core.Port, "127.0.0.1", echo.Port, out rep);
                if (s == null) { allOk = false; continue; }
                open.Add(s);
                if (!EchoRoundTrip(s, "hello-" + i)) allOk = false;
            }
            Check(allOk, "40 SOCKS5 connections established and echoed correctly");
            int a = echo.Count("127.0.0.2"), b = echo.Count("127.0.0.3");
            Console.WriteLine("        adapter A got " + a + ", adapter B got " + b);
            Check(a + b == 40, "every connection left from a bonded adapter address (none direct)");
            Check(a >= 28 && a <= 32, "adapter A (weight 300) carried ~75% of connections");
            Check(Thread.VolatileRead(ref core.Adapters.Snapshot[0].Active) == a, "active counter matches open connections");
            foreach (Socket s in open) s.Close();
            Check(WaitFor(() => AllIdle(core), 4000), "active counters return to zero after close (no leak)");

            // HTTP CONNECT path, equal weights
            core.Stop();
            echo = new EchoServer();
            core = MakeCore(null, Fake("A", "127.0.0.2", 100), Fake("B", "127.0.0.3", 100));
            open.Clear();
            allOk = true;
            for (int i = 0; i < 30; i++)
            {
                string status;
                Socket s = HttpConnect(core.Port, "127.0.0.1", echo.Port, out status);
                if (s == null) { allOk = false; continue; }
                open.Add(s);
                if (!EchoRoundTrip(s, "connect-" + i)) allOk = false;
            }
            Check(allOk, "30 HTTP CONNECT tunnels established and echoed correctly");
            a = echo.Count("127.0.0.2");
            b = echo.Count("127.0.0.3");
            Console.WriteLine("        adapter A got " + a + ", adapter B got " + b);
            Check(a == 15 && b == 15, "equal weights split connections evenly");
            foreach (Socket s in open) s.Close();
            Check(WaitFor(() => AllIdle(core), 4000), "no leaked connections after CONNECT tunnels close");

            // burst of simultaneous connects must still spread (reservation logic)
            echo = new EchoServer();
            List<Thread> ts = new List<Thread>();
            List<Socket> burst = new List<Socket>();
            object g = new object();
            int port = core.Port;
            for (int i = 0; i < 20; i++)
            {
                Thread t = new Thread(delegate()
                {
                    try
                    {
                        int rep;
                        Socket s = Socks5(port, "127.0.0.1", echo.Port, out rep);
                        if (s != null && EchoRoundTrip(s, "burst")) lock (g) burst.Add(s);
                    }
                    catch { }
                });
                t.IsBackground = true;
                ts.Add(t);
            }
            foreach (Thread t in ts) t.Start();
            foreach (Thread t in ts) t.Join(10000);
            // the server counts a connection when its accept loop runs, which can lag the SOCKS reply
            WaitFor(delegate() { return echo.Count("127.0.0.2") + echo.Count("127.0.0.3") >= 20; }, 3000);
            a = echo.Count("127.0.0.2");
            b = echo.Count("127.0.0.3");
            Console.WriteLine("        burst: A " + a + ", B " + b);
            Check(burst.Count == 20 && a >= 7 && b >= 7, "20 truly simultaneous connects spread across both adapters");
            foreach (Socket s in burst) s.Close();
            Check(WaitFor(() => AllIdle(core), 4000), "no leaked connections after burst");
            core.Stop();
        }

        static void TestFewLongConnections()
        {
            Console.WriteLine("[few long-lived connections with very different adapter speeds]");
            EchoServer echo = new EchoServer();
            Core core = MakeCore(null, Fake("Fast", "127.0.0.2", 1000), Fake("Slow", "127.0.0.3", 300));
            List<Socket> open = new List<Socket>();
            for (int i = 0; i < 2; i++)
            {
                int rep;
                Socket s = Socks5(core.Port, "127.0.0.1", echo.Port, out rep);
                if (s != null && EchoRoundTrip(s, "dl-" + i)) open.Add(s);
            }
            Check(open.Count == 2 && echo.Count("127.0.0.2") == 1 && echo.Count("127.0.0.3") == 1,
                  "2 connections (like 2 downloads) use BOTH adapters, one each, even though one is 3x faster");
            int rep2;
            Socket third = Socks5(core.Port, "127.0.0.1", echo.Port, out rep2);
            Check(third != null && EchoRoundTrip(third, "dl-2") && echo.Count("127.0.0.2") == 2, "the 3rd goes to the faster adapter");
            if (third != null) open.Add(third);
            foreach (Socket s in open) s.Close();
            Check(WaitFor(() => AllIdle(core), 4000), "no leaked connections");
            core.Stop();
        }

        static void TestFailover()
        {
            Console.WriteLine("[fail-over]");
            EchoServer echo = new EchoServer();
            // 192.0.2.77 (TEST-NET-1) is not assigned to this PC, so binding to it fails like a vanished adapter.
            Adapter bad = Fake("Bad", "192.0.2.77", 1000);
            Core core = MakeCore(null, bad, Fake("A", "127.0.0.2", 100), Fake("B", "127.0.0.3", 100));
            List<Socket> open = new List<Socket>();
            bool allOk = true;
            for (int i = 0; i < 20; i++)
            {
                int rep;
                Socket s = Socks5(core.Port, "127.0.0.1", echo.Port, out rep);
                if (s == null) { allOk = false; continue; }
                open.Add(s);
                if (!EchoRoundTrip(s, "fo-" + i)) allOk = false;
            }
            Check(allOk, "all 20 connections succeed although the highest-weight adapter is broken");
            Check(echo.Count("127.0.0.2") + echo.Count("127.0.0.3") == 20, "traffic went out through the two healthy adapters");
            Check(bad.InCooldown, "broken adapter was put into cooldown after repeated failures");
            Check(Thread.VolatileRead(ref bad.Active) == 0, "no connections are accounted to the broken adapter");
            foreach (Socket s in open) s.Close();
            Check(WaitFor(() => AllIdle(core), 4000), "no leaked connections");
            core.Stop();

            // every adapter broken -> fall back to Windows routing instead of failing
            echo = new EchoServer();
            core = MakeCore(null, Fake("Bad1", "192.0.2.77", 100), Fake("Bad2", "192.0.2.78", 100));
            int rep2;
            Socket d = Socks5(core.Port, "127.0.0.1", echo.Port, out rep2);
            Check(d != null && EchoRoundTrip(d, "direct"), "if all adapters fail locally the connection falls back to direct routing");
            Check(echo.Count("127.0.0.1") == 1, "that fallback connection used the normal route");
            if (d != null) d.Close();
            core.Stop();

            // destination refusing must be reported, and must not poison adapters
            // (Windows takes ~2 s to refuse a loopback connect, hence the longer timeout here)
            core = MakeCore(delegate(Config c) { c.ConnectTimeoutMs = 8000; }, Fake("A", "127.0.0.2", 100), Fake("B", "127.0.0.3", 100));
            TcpListener tmp = new TcpListener(IPAddress.Loopback, 0);
            tmp.Start();
            int closedPort = ((IPEndPoint)tmp.LocalEndpoint).Port;
            tmp.Stop();
            int rep3 = -1;
            Socks5(core.Port, "127.0.0.1", closedPort, out rep3);
            Check(rep3 == 5, "connection refused is reported to the client as SOCKS 'connection refused' (code 5)");
            Check(!core.Adapters.Snapshot[0].InCooldown && !core.Adapters.Snapshot[1].InCooldown, "refused connections do not put adapters into cooldown");
            Check(AllIdle(core), "failed connects release their reservation");
            core.Stop();
        }

        static void TestDomainAndPins()
        {
            Console.WriteLine("[domain names + pinning]");
            EchoServer echo = new EchoServer();
            Core core = MakeCore(delegate(Config c) { c.Pins.Add(new Pin { Suffix = "localhost", Adapter = "B" }); },
                Fake("A", "127.0.0.2", 1000), Fake("B", "127.0.0.3", 10));
            List<Socket> open = new List<Socket>();
            bool allOk = true;
            for (int i = 0; i < 10; i++)
            {
                int rep;
                Socket s = Socks5(core.Port, "localhost", echo.Port, out rep);
                if (s == null) { allOk = false; continue; }
                open.Add(s);
                if (!EchoRoundTrip(s, "pin-" + i)) allOk = false;
            }
            Check(allOk, "host-name (ATYP 3) connections resolve and echo");
            Check(echo.Count("127.0.0.3") == 10 && echo.Count("127.0.0.2") == 0, "pin=localhost:B sends all 10 connections through adapter B despite its tiny weight");
            foreach (Socket s in open) s.Close();
            int rep2;
            Socket u = Socks5(core.Port, "127.0.0.1", echo.Port, out rep2);
            Check(u != null && EchoRoundTrip(u, "lit") && echo.Count("127.0.0.2") == 1, "pin applies to the host name only; IP literals use normal balancing");
            if (u != null) u.Close();
            int rep4;
            Socket nx = Socks5(core.Port, "no-such-host.invalid", 80, out rep4);
            Check(nx == null && rep4 == 4, "unresolvable host gives SOCKS 'host unreachable' (code 4)");
            core.Stop();
        }

        static void TestHttpForwarding()
        {
            Console.WriteLine("[plain HTTP proxying]");
            HttpServer web = new HttpServer();
            Core core = MakeCore(null, Fake("A", "127.0.0.2", 100), Fake("B", "127.0.0.3", 100));

            Socket s = NewClient(core.Port);
            string req = "GET http://127.0.0.1:" + web.Port + "/a/b?x=1 HTTP/1.1\r\nHost: 127.0.0.1:" + web.Port +
                         "\r\nProxy-Connection: keep-alive\r\nProxy-Authorization: Basic eHh4\r\nConnection: keep-alive\r\nUser-Agent: t\r\n\r\n";
            s.Send(Encoding.ASCII.GetBytes(req));
            StringBuilder resp = new StringBuilder();
            byte[] buf = new byte[4096];
            try { int n; while ((n = s.Receive(buf)) > 0) resp.Append(Encoding.ASCII.GetString(buf, 0, n)); } catch { }
            s.Close();
            string lr = web.LastRequest ?? "";
            Check(resp.ToString().StartsWith("HTTP/1.1 200") && resp.ToString().EndsWith("hello"), "response relayed to the client until the server closed");
            Check(lr.StartsWith("GET /a/b?x=1 HTTP/1.1"), "server saw an origin-form request line");
            Check(lr.Contains("User-Agent: t") && lr.Contains("Connection: close") && !lr.Contains("Proxy-") && !lr.Contains("keep-alive"), "hop-by-hop proxy headers stripped, Connection: close added");
            Check(web.LastSource == "127.0.0.2" || web.LastSource == "127.0.0.3", "plain HTTP request left via a bonded adapter (" + web.LastSource + ")");

            s = NewClient(core.Port);
            string post = "POST http://127.0.0.1:" + web.Port + "/p HTTP/1.1\r\nHost: x\r\nContent-Length: 5\r\n\r\nabcde";
            s.Send(Encoding.ASCII.GetBytes(post));   // header and body in ONE packet: body arrives as 'leftover'
            resp.Length = 0;
            try { int n; while ((n = s.Receive(buf)) > 0) resp.Append(Encoding.ASCII.GetString(buf, 0, n)); } catch { }
            s.Close();
            Check(web.LastBody == "abcde" && resp.ToString().EndsWith("hello"), "request body that arrived with the headers is forwarded");

            // a real .NET HTTP client talking to the proxy
            // (.NET never proxies loopback targets, so use a fake host name that the proxy maps to the test server)
            core.Server.TestHostMap = new Dictionary<string, IPAddress> { { "netbond-test.invalid", IPAddress.Loopback } };
            web.LastSource = null;
            HttpWebRequest hr = (HttpWebRequest)WebRequest.Create("http://netbond-test.invalid:" + web.Port + "/real");
            hr.Proxy = new WebProxy("127.0.0.1", core.Port);
            hr.Timeout = 8000;
            string body = null;
            try
            {
                using (HttpWebResponse r = (HttpWebResponse)hr.GetResponse())
                using (StreamReader sr = new StreamReader(r.GetResponseStream())) body = sr.ReadToEnd();
            }
            catch (Exception ex) { Console.WriteLine("        HttpWebRequest error: " + ex.Message); }
            Check(body == "hello" && (web.LastSource == "127.0.0.2" || web.LastSource == "127.0.0.3"), "System.Net.HttpWebRequest works through the proxy and uses a bonded adapter");

            // origin-form request = someone browsing the proxy port: status page
            s = NewClient(core.Port);
            s.Send(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n"));
            resp.Length = 0;
            try { int n; while ((n = s.Receive(buf)) > 0) resp.Append(Encoding.ASCII.GetString(buf, 0, n)); } catch { }
            s.Close();
            Check(resp.ToString().Contains("NetBond proxy is running") && resp.ToString().Contains("127.0.0.2"), "browsing the proxy port shows a status page");

            // garbage input must not hang or crash the server
            s = NewClient(core.Port);
            s.Send(Encoding.ASCII.GetBytes("garbage\r\n\r\n"));
            resp.Length = 0;
            try { int n; while ((n = s.Receive(buf)) > 0) resp.Append(Encoding.ASCII.GetString(buf, 0, n)); } catch { }
            s.Close();
            Check(resp.ToString().StartsWith("HTTP/1.1 400"), "malformed request answered with 400");
            core.Stop();
        }

        static void TestDataIntegrity()
        {
            Console.WriteLine("[data integrity / half-close]");
            EchoServer echo = new EchoServer();
            Core core = MakeCore(null, Fake("A", "127.0.0.2", 100), Fake("B", "127.0.0.3", 100));

            // 24 MB through the tunnel in both directions at once, byte-for-byte
            const int Total = 24 * 1024 * 1024;
            byte[] data = new byte[Total];
            new Random(12345).NextBytes(data);
            int rep;
            Socket s = Socks5(core.Port, "127.0.0.1", echo.Port, out rep);
            Stopwatch sw = Stopwatch.StartNew();
            Thread sender = new Thread(delegate()
            {
                try
                {
                    int off = 0;
                    while (off < Total) off += s.Send(data, off, Math.Min(65536, Total - off), SocketFlags.None);
                }
                catch { }
            });
            sender.IsBackground = true;
            sender.Start();
            byte[] back = new byte[Total];
            int got = 0;
            try
            {
                while (got < Total)
                {
                    int n = s.Receive(back, got, Total - got, SocketFlags.None);
                    if (n <= 0) break;
                    got += n;
                }
            }
            catch { }
            sw.Stop();
            bool same = got == Total;
            if (same) for (int i = 0; i < Total; i++) if (back[i] != data[i]) { same = false; break; }
            Check(same, "24 MB echoed through the tunnel is identical (" + (Total * 8.0 * 2 / sw.Elapsed.TotalSeconds / 1e6).ToString("0") + " Mbps both ways combined)");
            long counted = Interlocked.Read(ref core.Adapters.Snapshot[0].BytesUp) + Interlocked.Read(ref core.Adapters.Snapshot[1].BytesUp);
            Check(counted == Total, "per-adapter 'up' byte counters add up to exactly the bytes sent");
            long countedDown = Interlocked.Read(ref core.Adapters.Snapshot[0].BytesDown) + Interlocked.Read(ref core.Adapters.Snapshot[1].BytesDown);
            Check(countedDown == Total, "per-adapter 'down' byte counters add up to exactly the bytes received");
            s.Close();

            // half-close: client sends, shuts down its write side, must still receive everything
            Socket h = Socks5(core.Port, "127.0.0.1", echo.Port, out rep);
            byte[] msg = Encoding.ASCII.GetBytes("half-close-payload");
            h.Send(msg);
            h.Shutdown(SocketShutdown.Send);
            List<byte> rx = new List<byte>();
            byte[] tmp = new byte[256];
            try { int n; while ((n = h.Receive(tmp)) > 0) for (int i = 0; i < n; i++) rx.Add(tmp[i]); } catch { }
            Check(Encoding.ASCII.GetString(rx.ToArray()) == "half-close-payload", "client half-close: data still returned, then clean EOF");
            h.Close();
            Check(WaitFor(() => AllIdle(core), 4000), "no leaked connections");
            core.Stop();
        }

        static void TestCalibration()
        {
            Console.WriteLine("[speed calibration against a local streaming server (takes ~8 s)]");
            TcpListener l = new TcpListener(IPAddress.Loopback, 0);
            l.Start(64);
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            Thread acc = new Thread(delegate()
            {
                while (true)
                {
                    Socket c;
                    try { c = l.AcceptSocket(); } catch { return; }
                    Thread t = new Thread(delegate()
                    {
                        try
                        {
                            byte[] rb = new byte[4096];
                            c.Receive(rb);
                            c.Send(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2000000000\r\nConnection: close\r\n\r\n"));
                            byte[] chunk = new byte[65536];
                            while (true) c.Send(chunk);
                        }
                        catch { try { c.Close(); } catch { } }
                    });
                    t.IsBackground = true;
                    t.Start();
                }
            });
            acc.IsBackground = true;
            acc.Start();

            string calPath = AdapterManager.CalibrationPath;
            string backup = File.Exists(calPath) ? File.ReadAllText(calPath) : null;
            try
            {
                Core core = MakeCore(delegate(Config c) { c.CalibrateUrl = "http://127.0.0.1:" + port + "/speed"; },
                    Fake("SelfTest-A", "127.0.0.2", 100), Fake("SelfTest-B", "127.0.0.3", 100));
                Dictionary<string, double> r = Calibrator.Run(core, delegate(string s) { Console.WriteLine("        " + s); });
                Check(r.Count == 2 && r["SelfTest-A"] > 50 && r["SelfTest-B"] > 50, "both adapters measured (loopback speeds, > 50 Mbps each)");
                Check(File.Exists(calPath) && File.ReadAllText(calPath).Contains("SelfTest-A="), "calibration result saved to calibration.ini");
                core.Stop();
            }
            finally
            {
                try { if (backup != null) File.WriteAllText(calPath, backup); else File.Delete(calPath); } catch { }
                l.Stop();
            }
        }

        static void TestSystemProxy()
        {
            Console.WriteLine("[system proxy backup / restore (scratch registry keys only)]");
            string oldInet = SystemProxy.InetKey, oldState = SystemProxy.StateKey;
            bool oldNotify = SystemProxy.Notify;
            SystemProxy.InetKey = @"Software\NetBondSelfTest\Inet";
            SystemProxy.StateKey = @"Software\NetBondSelfTest\State";
            SystemProxy.Notify = false;
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(@"Software\NetBondSelfTest", false);
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(SystemProxy.InetKey))
                {
                    k.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                    k.SetValue("ProxyServer", "corp-proxy:8080", RegistryValueKind.String);
                    k.SetValue("AutoConfigURL", "http://pac.example/proxy.pac", RegistryValueKind.String);
                    // ProxyOverride intentionally absent
                }
                SystemProxy.Enable(1234);
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(SystemProxy.InetKey))
                {
                    Check((string)k.GetValue("ProxyServer") == "127.0.0.1:1234" && (int)k.GetValue("ProxyEnable") == 1, "Enable points the proxy at NetBond");
                    Check(k.GetValue("AutoConfigURL") == null, "Enable removes the PAC script that would override it");
                }
                SystemProxy.Enable(1235); // enabling twice must not overwrite the saved originals
                Check(SystemProxy.HasBackup(), "backup exists while enabled");
                SystemProxy.Disable();
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(SystemProxy.InetKey))
                {
                    Check((string)k.GetValue("ProxyServer") == "corp-proxy:8080" && (int)k.GetValue("ProxyEnable") == 1 &&
                          (string)k.GetValue("AutoConfigURL") == "http://pac.example/proxy.pac", "Disable restores the original values exactly");
                    Check(k.GetValue("ProxyOverride") == null, "value that did not exist originally is removed again");
                }
                Check(!SystemProxy.HasBackup(), "backup removed after restore");

                // crash recovery
                SystemProxy.Enable(1236);
                SystemProxy.RecoverStale();
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(SystemProxy.InetKey))
                    Check((string)k.GetValue("ProxyServer") == "corp-proxy:8080", "RecoverStale repairs a leftover NetBond setting");

                // no backup + proxy not ours: Disable must leave unrelated settings alone
                SystemProxy.Disable();
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(SystemProxy.InetKey))
                    Check((string)k.GetValue("ProxyServer") == "corp-proxy:8080" && (int)k.GetValue("ProxyEnable") == 1, "Disable without a backup does not touch a foreign proxy");
            }
            finally
            {
                try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\NetBondSelfTest", false); } catch { }
                SystemProxy.InetKey = oldInet;
                SystemProxy.StateKey = oldState;
                SystemProxy.Notify = oldNotify;
            }
        }

        static string ScratchProxyServer()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(SystemProxy.InetKey))
                return k == null ? null : (string)k.GetValue("ProxyServer");
        }

        static void TestAutoSuspend()
        {
            Console.WriteLine("[auto-suspend with fewer than 2 connections / auto-resume (scratch registry keys only)]");
            string oldInet = SystemProxy.InetKey, oldState = SystemProxy.StateKey;
            bool oldNotify = SystemProxy.Notify;
            SystemProxy.InetKey = @"Software\NetBondSelfTest\Inet";
            SystemProxy.StateKey = @"Software\NetBondSelfTest\State";
            SystemProxy.Notify = false;
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(@"Software\NetBondSelfTest", false);
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(SystemProxy.InetKey))
                {
                    k.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                    k.SetValue("ProxyServer", "corp-proxy:8080", RegistryValueKind.String);
                }
                EchoServer echo = new EchoServer();
                Adapter A = Fake("A", "127.0.0.2", 100), B = Fake("B", "127.0.0.3", 100);
                Core core = MakeCore(null, A, B);
                string ours = "127.0.0.1:" + core.Port;

                core.SetSystemProxy(true);
                core.EvaluateSuspension(true);
                Check(!core.Suspended && core.SystemProxyActive && ScratchProxyServer() == ours, "2 connections: active, Windows proxy points at NetBond");

                B.Present = false;                       // Ethernet unplugged
                core.EvaluateSuspension(false);
                Check(!core.Suspended && ScratchProxyServer() == ours, "first check with 1 connection does not suspend yet (debounce)");
                core.EvaluateSuspension(false);
                Check(core.Suspended && core.Router.Suspended, "second consecutive check suspends NetBond");
                Check(!core.SystemProxyActive && ScratchProxyServer() == "corp-proxy:8080", "suspended: previous Windows proxy settings restored");
                Check(core.SystemProxyWanted, "the user's 'use as system proxy' choice is remembered while suspended");

                int rep;
                Socket s = Socks5(core.Port, "127.0.0.1", echo.Port, out rep);
                Check(s != null && EchoRoundTrip(s, "paused") && echo.Count("127.0.0.1") == 1 && echo.Count("127.0.0.2") == 0,
                      "suspended: proxied traffic still works and uses normal routing, not an adapter");
                Check(Thread.VolatileRead(ref A.Active) == 0 && core.Router.DirectActive == 1, "suspended: connection is accounted as direct");
                if (s != null) s.Close();
                Check(WaitFor(() => AllIdle(core), 4000), "no leaked connections while suspended");

                // flapping: a blip of a 2nd connection must not resume
                B.Present = true;
                core.EvaluateSuspension(false);
                B.Present = false;
                core.EvaluateSuspension(false);
                B.Present = true;
                core.EvaluateSuspension(false);
                Check(core.Suspended, "a flapping adapter does not toggle NetBond (votes reset)");
                core.EvaluateSuspension(false);
                Check(!core.Suspended && !core.Router.Suspended, "2nd connection stable for two checks: resumed");
                Check(core.SystemProxyActive && ScratchProxyServer() == ours, "resumed: Windows proxy points at NetBond again");
                s = Socks5(core.Port, "127.0.0.1", echo.Port, out rep);
                bool viaAdapter = s != null && EchoRoundTrip(s, "resumed") && (echo.Count("127.0.0.2") + echo.Count("127.0.0.3")) == 1;
                Check(viaAdapter, "resumed: traffic is bonded through an adapter again");
                if (s != null) s.Close();
                WaitFor(() => AllIdle(core), 4000);

                // zero connections also suspends
                A.Present = false; B.Present = false;
                core.EvaluateSuspension(true);
                Check(core.Suspended && ScratchProxyServer() == "corp-proxy:8080", "0 connections: suspended too");
                A.Present = true; B.Present = true;
                core.EvaluateSuspension(true);
                Check(!core.Suspended && ScratchProxyServer() == ours, "back to 2: resumed");

                // switching the system proxy off while suspended must stay off after resuming
                B.Present = false;
                core.EvaluateSuspension(true);
                core.SetSystemProxy(false);
                B.Present = true;
                core.EvaluateSuspension(true);
                Check(!core.Suspended && !core.SystemProxyActive && ScratchProxyServer() == "corp-proxy:8080",
                      "proxy switched off while suspended stays off after resume");
                core.SetSystemProxy(true);
                Check(core.SystemProxyActive && ScratchProxyServer() == ours, "switching it back on works");

                // auto-suspend toggle
                B.Present = false;
                core.EvaluateSuspension(true);
                Check(core.Suspended, "1 connection: suspended");
                core.SetAutoSuspend(false);
                Check(!core.Suspended && core.SystemProxyActive, "turning auto-suspend OFF resumes immediately");
                core.EvaluateSuspension(false);
                core.EvaluateSuspension(false);
                Check(!core.Suspended, "with auto-suspend off a single connection never suspends");
                core.SetAutoSuspend(true);
                Check(core.Suspended && ScratchProxyServer() == "corp-proxy:8080", "turning auto-suspend ON with 1 connection suspends immediately");

                // shutdown while suspended must not touch the registry; shutdown while active must restore
                core.Stop();
                Check(ScratchProxyServer() == "corp-proxy:8080", "exit while suspended leaves the user's proxy settings alone");
                core = MakeCore(null, A, B);
                core.SetSystemProxy(true);
                Check(ScratchProxyServer() == "127.0.0.1:" + core.Port, "fresh core enables the proxy");
                core.Stop();
                Check(ScratchProxyServer() == "corp-proxy:8080" && !SystemProxy.HasBackup(), "exit while active restores the previous Windows proxy");
            }
            finally
            {
                try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\NetBondSelfTest", false); } catch { }
                SystemProxy.InetKey = oldInet;
                SystemProxy.StateKey = oldState;
                SystemProxy.Notify = oldNotify;
            }
        }

        static void TestGuardLogic()
        {
            Console.WriteLine("[VPN / LAN guard decisions]");
            Config c = new Config();
            c.Port = 0;
            AdapterManager mgr = new AdapterManager(c);
            Adapter a = Fake("A", "127.0.0.2", 100);
            a.IfIndex = 9999;
            mgr.SetFixed(a);
            Router r = new Router(c, mgr);
            Check(!r.ShouldBond(IPAddress.Parse("192.168.1.10")) && !r.ShouldBond(IPAddress.Parse("10.0.0.5")) && !r.ShouldBond(IPAddress.Parse("127.0.0.1")),
                  "LAN / loopback destinations are never forced onto an adapter");
            // 9999 is not the interface Windows would pick for 1.1.1.1, so the VPN guard must refuse to bond.
            int best = Interop.BestInterfaceIndex(IPAddress.Parse("1.1.1.1"));
            Console.WriteLine("        (best interface for 1.1.1.1 on this PC: index " + best + ")");
            if (best > 0) Check(!r.ShouldBond(IPAddress.Parse("1.1.1.1")), "guard ON: public traffic Windows routes elsewhere is left alone");
            a.IfIndex = best > 0 ? best : 1;
            if (best > 0) Check(r.ShouldBond(IPAddress.Parse("1.1.1.1")), "guard ON: traffic Windows routes via the bonded adapter is bonded");
            c.VpnGuard = false;
            a.IfIndex = 9999;
            Check(r.ShouldBond(IPAddress.Parse("1.1.1.1")), "guard OFF: public traffic is bonded regardless of route");
        }

        static void TestRealAdapterDiscovery()
        {
            Console.WriteLine("[real adapter discovery on this PC (informational)]");
            Config c = new Config();
            AdapterManager mgr = new AdapterManager(c);
            mgr.Refresh();
            foreach (Adapter a in mgr.Snapshot)
                Console.WriteLine("        bonded: " + a.Name + " " + a.Address + " gw " + a.Gateway + " idx " + a.IfIndex + " weight " + a.WeightMbps.ToString("0") + " (" + a.WeightSource + ")");
            bool vpnExcluded = true;
            foreach (Adapter a in mgr.Snapshot)
            {
                string d = (a.Name + a.Description).ToLowerInvariant();
                if (d.Contains("pangp") || d.Contains("vpn") || d.Contains("virtual") || d.Contains("bluetooth") || d.Contains("loopback")) vpnExcluded = false;
            }
            Check(vpnExcluded, "no VPN / virtual / Bluetooth / loopback adapter is selected for bonding");
            foreach (Adapter a in mgr.Snapshot)
                Check(a.IfIndex > 0 && a.Address != null && !Util.IsPrivate(IPAddress.Parse("8.8.8.8")), "selected adapter '" + a.Name + "' has an interface index and IPv4 address");
        }

        public static int Run()
        {
            Log.Quiet = true;
            Console.WriteLine("NetBond self-test (no internet or admin rights needed)");
            Console.WriteLine();
            TestHelpers();
            TestWeightedBalance();
            TestFewLongConnections();
            TestFailover();
            TestDomainAndPins();
            TestHttpForwarding();
            TestDataIntegrity();
            TestCalibration();
            TestSystemProxy();
            TestAutoSuspend();
            TestGuardLogic();
            TestRealAdapterDiscovery();
            Console.WriteLine();
            Console.WriteLine(fail == 0 ? "ALL " + pass + " CHECKS PASSED" : fail + " CHECK(S) FAILED, " + pass + " passed");
            return fail == 0 ? 0 : 1;
        }
    }
}
