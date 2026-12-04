using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NetBond
{
    static class Paths
    {
        public static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NetBond"); }
        }
    }

    static class Log
    {
        static readonly object Gate = new object();
        static string path;
        public static bool Verbose;
        public static bool Quiet;
        public static bool ToConsole = true;

        public static void Init()
        {
            try
            {
                Directory.CreateDirectory(Paths.Dir);
                path = Path.Combine(Paths.Dir, "netbond.log");
                if (File.Exists(path) && new FileInfo(path).Length > 1024 * 1024) File.Delete(path);
            }
            catch { path = null; }
        }

        public static void Info(string m) { Write("INFO ", m); }
        public static void Warn(string m) { Write("WARN ", m); }
        public static void Debug(string m) { if (Verbose) Write("DEBUG", m); }

        static void Write(string level, string m)
        {
            if (Quiet) return;
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + level + " " + m;
            lock (Gate)
            {
                if (ToConsole) { try { Console.WriteLine(line); } catch { } }
                if (path != null) { try { File.AppendAllText(path, line + Environment.NewLine); } catch { } }
            }
        }
    }

    static class Interop
    {
        [DllImport("iphlpapi.dll")]
        static extern int GetBestInterface(uint dwDestAddr, out uint pdwBestIfIndex);

        [DllImport("wininet.dll", SetLastError = true)]
        static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool DestroyIcon(IntPtr hIcon);

        /// <summary>Index of the interface Windows would use to reach this IPv4 address, or 0 if unknown.</summary>
        public static int BestInterfaceIndex(IPAddress ip)
        {
            try
            {
                if (ip.AddressFamily != AddressFamily.InterNetwork) return 0;
                uint idx;
                uint addr = BitConverter.ToUInt32(ip.GetAddressBytes(), 0); // network byte order as stored
                if (GetBestInterface(addr, out idx) == 0) return (int)idx;
            }
            catch { }
            return 0;
        }

        public static string InterfaceNameForIndex(int index)
        {
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    try
                    {
                        IPv4InterfaceProperties p = nic.GetIPProperties().GetIPv4Properties();
                        if (p != null && p.Index == index) return nic.Name + " (" + nic.Description + ")";
                    }
                    catch { }
                }
            }
            catch { }
            return "interface #" + index;
        }

        public static void NotifyProxyChanged()
        {
            try
            {
                InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0); // INTERNET_OPTION_SETTINGS_CHANGED
                InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0); // INTERNET_OPTION_REFRESH
            }
            catch { }
        }

        public static void EnableDpiAwareness()
        {
            try { SetProcessDPIAware(); } catch { }
        }
    }

    static class Util
    {
        public static readonly Encoding Latin1 = Encoding.GetEncoding(28591);

        public static void CloseQuiet(Socket s)
        {
            if (s == null) return;
            try { s.Close(); } catch { }
        }

        /// <summary>Marks a task's exception as observed so abandoned tasks never surface later.</summary>
        public static void Observe(Task t)
        {
            t.ContinueWith(delegate(Task x) { Exception e = x.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        }

        public static void SetKeepAlive(Socket s)
        {
            try
            {
                byte[] ka = new byte[12];
                BitConverter.GetBytes(1u).CopyTo(ka, 0);       // on
                BitConverter.GetBytes(60000u).CopyTo(ka, 4);   // idle ms before first probe
                BitConverter.GetBytes(10000u).CopyTo(ka, 8);   // probe interval ms
                s.IOControl(IOControlCode.KeepAliveValues, ka, null);
            }
            catch { }
        }

        public static async Task<int> ReadT(Stream s, byte[] buf, int off, int cnt, int ms)
        {
            using (CancellationTokenSource cts = new CancellationTokenSource())
            {
                Task<int> rt = s.ReadAsync(buf, off, cnt);
                Task d = Task.Delay(ms, cts.Token);
                Task done = await Task.WhenAny(rt, d);
                if (done != rt)
                {
                    Observe(rt);
                    throw new TimeoutException("read timeout");
                }
                cts.Cancel();
                return await rt;
            }
        }

        public static async Task ReadExact(Stream s, byte[] buf, int cnt, int ms)
        {
            int got = 0;
            while (got < cnt)
            {
                int n = await ReadT(s, buf, got, cnt - got, ms);
                if (n <= 0) throw new EndOfStreamException();
                got += n;
            }
        }

        public static async Task ConnectT(Socket s, EndPoint ep, int ms)
        {
            Task t = Task.Factory.FromAsync(
                new Func<AsyncCallback, object, IAsyncResult>(delegate(AsyncCallback cb, object st) { return s.BeginConnect(ep, cb, st); }),
                new Action<IAsyncResult>(s.EndConnect),
                (object)null);
            using (CancellationTokenSource cts = new CancellationTokenSource())
            {
                Task d = Task.Delay(ms, cts.Token);
                Task done = await Task.WhenAny(t, d);
                if (done != t)
                {
                    CloseQuiet(s);
                    Observe(t);
                    throw new TimeoutException("connect timeout");
                }
                cts.Cancel();
            }
            await t;
        }

        public static bool IsDottedQuad(string h)
        {
            string[] p = h.Split('.');
            if (p.Length != 4) return false;
            foreach (string x in p)
            {
                if (x.Length == 0 || x.Length > 3) return false;
                foreach (char c in x) if (c < '0' || c > '9') return false;
                if (int.Parse(x) > 255) return false;
            }
            return true;
        }

        /// <summary>Addresses that must never be forced onto a bonded adapter (LAN, loopback, link-local, CGNAT, multicast...).</summary>
        public static bool IsPrivate(IPAddress ip)
        {
            if (ip.AddressFamily != AddressFamily.InterNetwork) return true;
            byte[] b = ip.GetAddressBytes();
            if (b[0] == 0 || b[0] == 10 || b[0] == 127) return true;
            if (b[0] == 169 && b[1] == 254) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true;
            if (b[0] >= 224) return true;
            return false;
        }

        public static bool TryParseHostPort(string s, int defPort, out string host, out int port)
        {
            host = null;
            port = defPort;
            if (string.IsNullOrEmpty(s)) return false;
            s = s.Trim();
            if (s.Length == 0) return false;
            if (s[0] == '[')
            {
                int e = s.IndexOf(']');
                if (e < 0) return false;
                host = s.Substring(1, e - 1);
                string rest = s.Substring(e + 1);
                if (rest.Length > 0)
                {
                    if (rest[0] != ':') return false;
                    if (!int.TryParse(rest.Substring(1), out port)) return false;
                }
            }
            else
            {
                int c = s.LastIndexOf(':');
                if (c >= 0 && s.IndexOf(':') == c)
                {
                    host = s.Substring(0, c);
                    if (!int.TryParse(s.Substring(c + 1), out port)) return false;
                }
                else host = s; // no port, or a bare IPv6 literal
            }
            if (host.Length == 0 || port < 1 || port > 65535) return false;
            return true;
        }

        public static string FormatBytes(long b)
        {
            string[] u = { "B", "KB", "MB", "GB", "TB" };
            double v = b;
            int i = 0;
            while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
            return v.ToString(i == 0 ? "0" : "0.0") + " " + u[i];
        }

        public static string Mbps(double bytesPerSec)
        {
            return (bytesPerSec * 8 / 1e6).ToString("0.0");
        }
    }
}
